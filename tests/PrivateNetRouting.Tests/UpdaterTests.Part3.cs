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
    [Fact]
    public void AddPackageScriptCarriesTheForcedShutdownOnlyWhenAsked()
    {
        Assert.Equal(
            "Add-AppxPackage -Path 'C:\\pkg\\it''s.msix' -ForceApplicationShutdown",
            PowerShellAppxPackageSource.AddPackageScript(@"C:\pkg\it's.msix", forceApplicationShutdown: true));
        Assert.Equal(
            "Add-AppxPackage -Path 'C:\\pkg\\it''s.msix'",
            PowerShellAppxPackageSource.AddPackageScript(@"C:\pkg\it's.msix", forceApplicationShutdown: false));
    }

    [Fact]
    public async Task InstallWithoutClaudeRunningDoesNotCloseAnything()
    {
        var updater = Create();
        var package = await WritePackageAsync(MatchingPublisher);

        await updater.InstallAsync(package, UpdateOptions.Default, null, CancellationToken.None);

        Assert.Equal(1, _claude.FindCalls); // a single "is it running" poll, and nothing after
        Assert.Empty(_claude.Processes);
    }

    /// <summary>
    /// A downloaded package that fails the verification would fail every retry the same way (the
    /// full target is reused): it is removed from the cache, unless --keep-file asked to keep it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACachedPackageThatFailsTheVerificationIsRemovedUnlessKept(bool keepFile)
    {
        _downloader.Publisher = "CN=Someone Else";
        var updater = Create();

        await Assert.ThrowsAsync<PackageVerificationException>(() =>
            updater.RunAsync(new UpdateOptions { KeepFile = keepFile }, null, null, CancellationToken.None));

        Assert.Equal(keepFile, Directory.EnumerateFiles(_config.Claude.Update.CacheDir, "*.msix").Any());
        Assert.Empty(_appx.AddedFiles);
    }

    [Fact]
    public async Task AFileOutsideTheCacheIsNeverRemovedOnAFailedVerification()
    {
        var package = await WritePackageAsync("CN=Someone Else"); // a file the user pointed at
        var updater = Create();

        await Assert.ThrowsAsync<PackageVerificationException>(() => updater.VerifyAsync(package, CancellationToken.None));

        Assert.True(File.Exists(package));
    }

    [Fact]
    public async Task ACachedPackageTheInstallerRefusedIsRemovedUnlessKept()
    {
        _appx.AddFailure = new IOException("deployment blocked (0x80073CF9)");
        var updater = Create();

        var error = await Assert.ThrowsAsync<IOException>(() =>
            updater.RunAsync(UpdateOptions.Default, null, null, CancellationToken.None));

        Assert.Contains("deployment blocked", error.Message);
        Assert.Contains("removed from the cache", error.Message);
        Assert.Empty(Directory.EnumerateFiles(_config.Claude.Update.CacheDir, "*.msix"));

        var kept = Create();
        await Assert.ThrowsAsync<IOException>(() =>
            kept.RunAsync(new UpdateOptions { KeepFile = true }, null, null, CancellationToken.None));
        Assert.Single(Directory.EnumerateFiles(_config.Claude.Update.CacheDir, "*.msix"));
    }

    [Fact]
    public async Task InstallFailsWhenAddPackageFails()
    {
        _appx.AddFailure = new IOException("deployment blocked (0x80073CF9)");
        var updater = Create();
        var package = await WritePackageAsync(MatchingPublisher);

        var error = await Assert.ThrowsAsync<IOException>(() =>
            updater.InstallAsync(package, UpdateOptions.Default, null, CancellationToken.None));

        Assert.Contains("deployment blocked", error.Message); // the engine text is passed through as is
        Assert.True(File.Exists(package)); // on failure the package is not deleted
    }

    [Fact]
    public async Task DownloadRejectsNonMsixUrl()
    {
        var updater = Create();

        await Assert.ThrowsAsync<IOException>(() =>
            updater.DownloadAsync("https://downloads.claude.ai/releases/win32/x64/2.26455.1/Claude.zip", null, CancellationToken.None));
    }

    [Fact]
    public async Task DownloadChecksDiskSpaceBeforeStarting()
    {
        string? asked = null;
        var updater = Create(freeSpace: dir =>
        {
            asked = dir;
            return 1024; // no free space
        });

        var error = await Assert.ThrowsAsync<IOException>(() =>
            updater.DownloadAsync(JournalUrl.ToString(), null, CancellationToken.None));

        Assert.Contains("not enough disk space", error.Message);
        Assert.Equal(_config.Claude.Update.CacheDir, asked);
        Assert.Empty(_downloader.Downloads);
    }

    /// <summary>
    /// The assembly writes the package while every part is still on disk: room for one copy of
    /// the package is not enough, the download needs two (minus the parts already downloaded).
    /// </summary>
    [Fact]
    public async Task DownloadCountsTheAssemblyCopyInTheDiskSpace()
    {
        const long headroom = 300L * 1024 * 1024;
        var updater = Create(freeSpace: _ => 1_000 + headroom + 500); // the fake package is 1000 bytes

        var error = await Assert.ThrowsAsync<IOException>(() =>
            updater.DownloadAsync(JournalUrl.ToString(), null, CancellationToken.None));

        Assert.Contains("not enough disk space", error.Message);
        Assert.Empty(_downloader.Downloads);
    }

    [Fact]
    public void TheDiskSpaceOfAResumeCountsOnlyTheRestOfTheParts()
    {
        const string url = "https://packages.example/space.msix";
        var file = Path.Combine(_root, "space.msix");
        Assert.Equal(2_000, ClaudeUpdater.DownloadSpaceNeeded(file, url, 1_000));

        Directory.CreateDirectory(file + ".parts");
        File.WriteAllBytes(Path.Combine(file + ".parts", "part0000"), new byte[400]);
        Assert.Equal(1_600, ClaudeUpdater.DownloadSpaceNeeded(file, url, 1_000));

        // the size alone proves nothing: the downloader assembles such a file anew
        File.WriteAllBytes(file, new byte[1_000]);
        Assert.Equal(1_600, ClaudeUpdater.DownloadSpaceNeeded(file, url, 1_000));
        File.WriteAllText(
            FragmentDownloader.CompleteManifestPath(file),
            FragmentDownloader.CompleteManifest("https://packages.example/other.msix", 1_000));
        Assert.Equal(1_600, ClaudeUpdater.DownloadSpaceNeeded(file, url, 1_000));

        File.WriteAllText(
            FragmentDownloader.CompleteManifestPath(file), FragmentDownloader.CompleteManifest(url, 1_000));
        Assert.Equal(0, ClaudeUpdater.DownloadSpaceNeeded(file, url, 1_000)); // reused as is
    }

    /// <summary>
    /// `pnr update` refuses a flag its mode would silently ignore: --check installs nothing (only
    /// --url still means something there), --install-from never downloads.
    /// </summary>
    [Fact]
    public void UpdateModesRefuseTheFlagsTheyWouldIgnore()
    {
        Assert.Null(UpdateOptions.Default.ConflictWith(checkOnly: true, installFrom: false));
        Assert.Null(new UpdateOptions { ManualUrl = "https://example.invalid/x.msix" }.ConflictWith(checkOnly: true, installFrom: false));
        Assert.Null(new UpdateOptions { Force = true, KeepFile = true, KeepRunning = true }.ConflictWith(checkOnly: false, installFrom: true));
        Assert.Null(new UpdateOptions { DownloadOnly = true, ManualUrl = "https://example.invalid/x.msix" }.ConflictWith(false, false));

        Assert.Equal(
            "--check cannot be combined with --download-only, --force, --keep-file, --keep-running",
            new UpdateOptions { DownloadOnly = true, Force = true, KeepFile = true, KeepRunning = true }.ConflictWith(true, false));
        Assert.Equal("--check cannot be combined with --install-from", UpdateOptions.Default.ConflictWith(true, true));
        Assert.Equal(
            "--install-from cannot be combined with --download-only, --url",
            new UpdateOptions { DownloadOnly = true, ManualUrl = "https://example.invalid/x.msix" }.ConflictWith(false, true));
    }

    [Fact]
    public async Task DownloadKeepsActivityMarkerFresh()
    {
        var updater = Create();

        await updater.DownloadAsync(JournalUrl.ToString(), null, CancellationToken.None);

        Assert.True(File.Exists(_marker.Path)); // the idle stop will not shut the chain down under the download
    }

    [Fact]
    public async Task IsClaudeRunningReflectsProcessSource()
    {
        var updater = Create();
        Assert.False(updater.IsClaudeRunning());
        var process = new FakeClaudeProcess();
        _claude.Processes = [process];
        Assert.True(updater.IsClaudeRunning());
        Assert.Equal(1, process.DisposeCalls); // the handle does not outlive the question
    }

    [Fact]
    public async Task VerifyFailsWithoutManifest()
    {
        // archive without AppxManifest.xml, not a single MSIX
        var plain = Path.Combine(_root, "no-manifest.msix");
        using (ZipFile.Open(plain, ZipArchiveMode.Create))
        {
            // empty archive
        }

        var updater = Create();

        var error = await Assert.ThrowsAsync<PackageVerificationException>(() => updater.VerifyAsync(plain, CancellationToken.None));

        Assert.Contains("no AppxManifest.xml", error.Message);
    }

    [Theory]
    [InlineData(
        "failed to acquire a placement session for https://downloads.claude.ai/\nreleases/win32/x64/2.26455.1/Claude-abc.msix",
        "https://downloads.claude.ai/releases/win32/x64/2.26455.1/Claude-abc.msix")]
    [InlineData("error 0x80072EE2 for 'https://downloads.claude.ai/pkg/Claude-x.msix?token=1'", "https://downloads.claude.ai/pkg/Claude-x.msix")]
    [InlineData("some other error about https://example.com/a.msix", null)]
    [InlineData(
        "download of https://downloads.claude.ai/a/Claude-1.msix failed, retry https://downloads.claude.ai/b/Claude-2.msix",
        "https://downloads.claude.ai/a/Claude-1.msix")] // two URLs — one whole, not one malformed span
    public void JournalMessageYieldsPackageUrl(string message, string? expected)
    {
        Assert.Equal(expected, PackageUrl.ExtractFromMessage(message, "downloads.claude.ai"));
    }

    [Theory]
    [InlineData("https://downloads.claude.ai/releases/win32/x64/2.26455.1/Claude-abc.msix", "2.26455.1")]
    [InlineData("https://downloads.claude.ai/releases/win32/arm64/2.26455.1/Claude-abc.msix", "2.26455.1")]
    [InlineData("https://downloads.claude.ai/somewhere/else/Claude-abc.msix", null)]
    public void OfferedVersionComesFromReleasePath(string url, string? expected)
    {
        Assert.Equal(expected, PackageUrl.ParseOfferedVersion(url));
    }

    [Fact]
    public void FeedManifestYieldsCurrentReleaseUrl()
    {
        using var doc = JsonDocument.Parse(
            """
            {"currentRelease":"2.31226.1","releases":[{"version":"2.31226.1","updateTo":{
              "name":"Claude 2.31226.1","version":"2.31226.1","pub_date":"2026-10-09T18:47:13.771693",
              "url":"https://downloads.claude.ai/releases/win32/x64/2.31226.1/Claude-abc.msix",
              "notes":"Production Release - No Notes"}}]}
            """);

        Assert.Equal(
            "https://downloads.claude.ai/releases/win32/x64/2.31226.1/Claude-abc.msix",
            UpdateFeedUrlFinder.ExtractLatestUrl(doc.RootElement, "downloads.claude.ai"));
    }

    [Fact]
    public void FeedManifestPrefersCurrentReleaseAmongMany()
    {
        using var doc = JsonDocument.Parse(
            """
            {"currentRelease":"2.2","releases":[
              {"version":"2.1","updateTo":{"url":"https://downloads.claude.ai/releases/win32/x64/2.1/Claude-one.msix"}},
              {"version":"2.2","updateTo":{"url":"https://downloads.claude.ai/releases/win32/x64/2.2/Claude-two.msix"}}]}
            """);

        Assert.Equal(
            "https://downloads.claude.ai/releases/win32/x64/2.2/Claude-two.msix",
            UpdateFeedUrlFinder.ExtractLatestUrl(doc.RootElement, "downloads.claude.ai"));
    }
}
