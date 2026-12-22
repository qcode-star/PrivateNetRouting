using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.Runtime;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Updater;

namespace PrivateNetRouting.Tests;

/// <summary>
/// Update orchestration: version comparison by prefix, "nothing to install" does not touch
/// the chain, manual URL, Publisher check, closing Claude, flags, disk space,
/// parsing URLs from the journal and Get-AppxPackage JSON.
/// </summary>
public partial class UpdaterTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"releases\":[]}")]
    [InlineData("{\"releases\":[{\"version\":\"2.2\",\"updateTo\":{\"url\":\"https://evil.example.com/x.msix\"}}]}")]
    [InlineData("{\"releases\":[{\"version\":\"2.2\",\"updateTo\":{\"url\":\"https://downloads.claude.ai/x.zip\"}}]}")]
    [InlineData("{\"releases\":[{\"version\":\"2.2\"}]}")]
    public void FeedManifestWithoutUsableUrlYieldsNull(string json)
    {
        using var doc = JsonDocument.Parse(json);

        Assert.Null(UpdateFeedUrlFinder.ExtractLatestUrl(doc.RootElement, "downloads.claude.ai"));
    }

    [Fact]
    public void FeedManifestRejectsAPackageUrlThatOnlyContainsTheHost()
    {
        using var doc = JsonDocument.Parse(
            """
            {"releases":[
              {"version":"2.2","updateTo":{"url":"https://downloads.claude.ai@evil.example/x.msix"}},
              {"version":"2.3","updateTo":{"url":"https://evil.downloads.claude.ai/x.msix"}}]}
            """);

        Assert.Null(UpdateFeedUrlFinder.ExtractLatestUrl(doc.RootElement, "downloads.claude.ai"));
    }

    [Theory]
    [InlineData("https://downloads.claude.ai/releases/win32/x64/2.2/Claude.msix", true)]
    [InlineData("HTTPS://DOWNLOADS.CLAUDE.AI/Claude.msix", true)] // scheme and host are case-insensitive
    [InlineData("https://downloads.claude.ai@evil.example/x.msix", false)] // userinfo trick
    [InlineData("https://evil.downloads.claude.ai/x.msix", false)] // a different host, not a suffix match
    [InlineData("https://evil.example/x.msix", false)]
    [InlineData("http://downloads.claude.ai/x.msix", false)]
    [InlineData("ftp://downloads.claude.ai/x.msix", false)]
    [InlineData("not a url", false)]
    public void APackageUrlMustBeHttpsToThePackageHostWithoutUserinfo(string url, bool expected) =>
        Assert.Equal(expected, PackageUrl.IsTrustedPackageUrl(url, "downloads.claude.ai"));

    [Fact]
    public async Task DownloadRejectsAPackageUrlOffThePackageHost()
    {
        var updater = Create();

        var error = await Assert.ThrowsAsync<IOException>(() =>
            updater.DownloadAsync("https://downloads.claude.ai@evil.example/x.msix", null, CancellationToken.None));

        Assert.Contains("package host", error.Message);
        Assert.Empty(_downloader.Downloads);
    }

    /// <summary>
    /// Redirects are not followed (AllowAutoRedirect=false on the updater client): a 302 to
    /// another host is a failed request, never a download of whatever the Location named.
    /// </summary>
    [Fact]
    public async Task DownloaderDoesNotFollowARedirectOffThePackageHost()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        using var client = await listener.AcceptTcpClientAsync();
                        var stream = client.GetStream();
                        // the request head is drained before answering: a response written over
                        // an unread request races the client's own write and the connection can
                        // die (RST) before the answer is ever received
                        var buffer = new byte[8192];
                        var received = 0;
                        while (received < buffer.Length)
                        {
                            var read = await stream.ReadAsync(buffer.AsMemory(received));
                            if (read == 0)
                            {
                                break;
                            }

                            received += read;
                            if (Encoding.ASCII.GetString(buffer, 0, received).Contains("\r\n\r\n"))
                            {
                                break;
                            }
                        }

                        await stream.WriteAsync(Encoding.ASCII.GetBytes(
                            "HTTP/1.1 302 Found\r\nLocation: https://evil.example/x.msix\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                    }
                }
                catch (Exception)
                {
                    // the listener was stopped: the accept loop ends
                }
            });
            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
            var downloader = new FragmentDownloader(
                http,
                new ClaudeUpdateConfig { HeadTimeoutSeconds = 2, ChunkTimeoutSeconds = 2 },
                _log);

            var error = await Assert.ThrowsAsync<IOException>(() =>
                downloader.GetLengthAsync($"http://127.0.0.1:{port}/pkg.msix", CancellationToken.None));

            Assert.Contains("302", error.Message);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task FeedDisabledByEmptyUrlYieldsNothingWithoutRequests()
    {
        _config.Claude.Update.UpdateFeedUrl = "";
        using var http = new System.Net.Http.HttpClient();
        var finder = new UpdateFeedUrlFinder(http, _config.Claude.Update, _log);

        Assert.Null(await finder.FindLatestPackageUrlAsync("2.26454.2.0", CancellationToken.None));
    }

    [Theory]
    [InlineData("https://downloads.claude.ai/x/Claude-a.msix?sig=123", "Claude-a.msix")]
    [InlineData("https://downloads.claude.ai/x/Claude-a.zip", "")]
    [InlineData("https://downloads.claude.ai/", "")]
    public void FileNameIgnoresQueryAndRequiresMsix(string url, string expected)
    {
        Assert.Equal(expected, PackageUrl.ParseFileName(url));
    }

    [Theory]
    [InlineData("https://downloads.claude.ai/x/Claude-a.msix", true)]
    [InlineData("https://downloads.claude.ai/x/Claude-a.msix?sig=1", true)]
    [InlineData("http://downloads.claude.ai/x/Claude-a.msix", false)]
    [InlineData("https://downloads.claude.ai/x/Claude-a.zip", false)]
    public void ManualUrlValidityRequiresHttpsAndMsix(string url, bool expected)
    {
        Assert.Equal(expected, PackageUrl.IsValidPackageUrl(url));
    }

    [Fact]
    public void PackageJsonParsesSingleObject()
    {
        var package = PowerShellAppxPackageSource.ParsePackageJson(
            """
            {"Name":"Claude","Version":"2.26454.2.0","Publisher":"CN=Anthropic","InstallLocation":"C:\\Program Files\\WindowsApps\\Claude_1.0.2.0_x64__anthropic"}
            """);

        Assert.NotNull(package);
        Assert.Equal("Claude", package.Name);
        Assert.Equal("2.26454.2.0", package.Version);
        Assert.Equal("CN=Anthropic", package.Publisher);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("[]")]
    public void PackageJsonEmptyOutputMeansNoPackage(string json)
    {
        Assert.Null(PowerShellAppxPackageSource.ParsePackageJson(json));
    }

    /// <summary>A string Sort-Object puts 2.9.0.0 above 2.26454.2.0 — the script must cast to [version].</summary>
    [Fact]
    public async Task InstalledPackageQuerySortsByNumericVersion()
    {
        var scripts = new List<string>();
        var source = new PowerShellAppxPackageSource(
            new ScriptCapturingPowerShell(scripts, (0, """{"Name":"Claude","Version":"2.26454.2.0"}""")),
            new FileLog(Path.Combine(_root, $"appx-{Guid.NewGuid():N}.log")));

        await source.GetInstalledAsync("Claude", CancellationToken.None);

        Assert.Contains(scripts, script => script.Contains("Sort-Object { if ($_.Version) { [version]$_.Version }", StringComparison.Ordinal));
    }

    [Fact]
    public void MsixIdentityIsReadFromManifest()
    {
        var package = WritePackageSync(MatchingPublisher, _root);

        var identity = MsixPackage.TryReadIdentity(package);

        Assert.NotNull(identity);
        Assert.Equal("Claude", identity.Name);
        Assert.Equal("2.26455.1.0", identity.Version);
        Assert.Equal(MatchingPublisher, identity.Publisher);
        Assert.Equal("x64", identity.Architecture);
    }

    [Fact]
    public async Task ACorruptCachedPackageIsDiscardedSoTheNextRunRedownloadsIt()
    {
        var target = Path.Combine(_config.Claude.Update.CacheDir, "Claude-broken.msix");
        Directory.CreateDirectory(_config.Claude.Update.CacheDir);
        await File.WriteAllBytesAsync(target, new byte[4096]); // right size, not a ZIP
        var updater = Create();

        var error = await Assert.ThrowsAsync<PackageVerificationException>(() => updater.VerifyAsync(target, CancellationToken.None));

        Assert.Contains("damaged", error.Message);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task InstallReusesTheVerifiedPackageWithoutReReadingTheInstalledPackage()
    {
        var updater = Create();
        var package = await WritePackageAsync(MatchingPublisher);
        var verified = await updater.VerifyWithInstalledAsync(package, CancellationToken.None);
        var readsAfterVerify = _appx.GetInstalledCalls;

        await updater.InstallAsync(package, UpdateOptions.Default, null, CancellationToken.None, verified);

        Assert.Equal(readsAfterVerify + 1, _appx.GetInstalledCalls); // only the post-install read
    }

    [Fact]
    public void DiscardDownloadedRemovesThePartsDirectoryToo()
    {
        var updater = Create();
        var file = Path.Combine(_config.Claude.Update.CacheDir, "Claude-partial.msix");
        var parts = file + ".parts";
        Directory.CreateDirectory(parts);
        File.WriteAllText(file, "partial");
        File.WriteAllText(Path.Combine(parts, "part0000"), "chunk");

        updater.DiscardDownloaded(file);

        Assert.False(File.Exists(file));
        Assert.False(Directory.Exists(parts));
    }

    [Fact]
    public void MsixWithoutManifestYieldsNullIdentity()
    {
        var path = Path.Combine(_root, "empty.msix");
        using (ZipFile.Open(path, ZipArchiveMode.Create))
        {
        }

        Assert.Null(MsixPackage.TryReadIdentity(path));
    }
}
