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
public partial class UpdaterTests : IDisposable
{
    private const string MatchingPublisher = "CN=Anthropic LLM";
    private static readonly Uri JournalUrl = new("https://downloads.claude.ai/releases/win32/x64/2.26455.1/Claude-abc123.msix");

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"pnr-upd-{Guid.NewGuid():N}");
    private readonly FileLog _log;
    private readonly AppConfig _config;
    private readonly FakeChain _chain = new();
    private readonly FakeAppxSource _appx = new()
    {
        Installed = new("Claude", "2.26454.2.0", MatchingPublisher, @"C:\WindowsApps\Claude", "Claude_abc123"),
        AfterInstall = new("Claude", "2.26455.1.0", MatchingPublisher, @"C:\WindowsApps\Claude", "Claude_abc123"),
    };
    private readonly FakeDownloader _downloader = new();
    private readonly FakeClaudeSource _claude = new();
    private readonly ActivityMarker _marker;

    public UpdaterTests()
    {
        Directory.CreateDirectory(_root);
        _log = new FileLog(Path.Combine(_root, "updater.log"));
        _config = new AppConfig
        {
            Claude = new ClaudeConfig
            {
                Update = new ClaudeUpdateConfig { CacheDir = Path.Combine(_root, "cache") },
            },
            CloseWaitSeconds = 1,
            KillSettleSeconds = 0,
        };
        _marker = new ActivityMarker(Path.Combine(_root, "activity"), TimeSpan.Zero);
    }

    private FakeUrlFinder _journal = null!;

    private ClaudeUpdater Create(
        bool healthy = true,
        string? journalUrl = null,
        IUpdateUrlFinder? feed = null,
        Func<bool>? health = null,
        Func<string, long>? freeSpace = null,
        bool journalEmpty = false)
    {
        _journal = new FakeUrlFinder(journalEmpty ? null : journalUrl ?? JournalUrl.ToString());
        return new ClaudeUpdater(
            _config,
            _chain,
            _ => Task.FromResult(health is not null ? health() : healthy),
            _appx,
            _journal,
            feed,
            _downloader,
            _marker,
            _claude,
            _log,
            freeSpace);
    }

    // --- Version check ---

    [Fact]
    public async Task ABringUpFromTheWindowRecordsWhatItRaisedAndWhetherItFinished()
    {
        var alive = false;
        var updater = Create(health: () => alive);
        _chain.OnEnsure = () => alive = true;
        var raised = new ChainRaisedLinks();

        await updater.EnsureChainAsync(null, null, CancellationToken.None, raised);

        Assert.Same(raised, _chain.RaisedSeen);
        Assert.True(raised.BroughtUp);

        alive = false;
        _chain.OnEnsure = () => throw new OperationCanceledException();
        var cancelled = new ChainRaisedLinks();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => updater.EnsureChainAsync(null, null, CancellationToken.None, cancelled));

        Assert.Same(cancelled, _chain.RaisedSeen);
        Assert.False(cancelled.BroughtUp); // the cancel landed on the bring-up: the window rolls it back
    }

    // --- Full cycle (CLI) ---

    // --- Install and closing Claude ---

    // --- Download: URL, space, marker ---

    // --- Package verification ---

    // --- URL and JSON parsing ---

    // --- A-03: a package URL must name the package host itself ---

    [Fact]
    public async Task AForeignManualUrlIsRefusedBeforeTheChain()
    {
        var updater = Create(healthy: false);
        var options = new UpdateOptions { ManualUrl = "https://packages.example/releases/2.26455.1/Claude-abc.msix" };

        var error = await Assert.ThrowsAsync<IOException>(
            () => updater.RunAsync(options, null, null, CancellationToken.None));

        Assert.Contains("does not point at the package host", error.Message);
        Assert.Equal(0, _chain.EnsureCalls);
    }

    private sealed class ScriptCapturingPowerShell(List<string> scripts, (int Code, string Output) answer) : IPowerShellExecutor
    {
        public Task<(int Code, string Output)> RunScriptAsync(string script, CancellationToken ct)
        {
            scripts.Add(script);
            return Task.FromResult(answer);
        }
    }

    public void Dispose()
    {
        _log.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Synchronous collector (Progress&lt;T&gt; posts asynchronously — unusable in asserts).</summary>
    private sealed class SyncProgress(Action<UpdateProgress> report) : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value) => report(value);
    }

    private async Task<string> WritePackageAsync(string publisher, string name = "Claude", string architecture = "x64")
    {
        var path = Path.Combine(_root, $"pkg-{Guid.NewGuid():N}.msix");
        await Task.Run(() => WritePackage(path, publisher, name, architecture));
        return path;
    }

    private static string WritePackageSync(string publisher, string root) =>
        WritePackage(Path.Combine(root, $"pnr-pkg-{Guid.NewGuid():N}.msix"), publisher);

    private static string WritePackage(string path, string publisher, string name = "Claude", string architecture = "x64")
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        var entry = zip.CreateEntry("AppxManifest.xml");
        using var writer = new StreamWriter(entry.Open());
        writer.Write($"""
            <?xml version="1.0" encoding="utf-8"?>
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
              <Identity Name="{name}" Version="2.26455.1.0" Publisher="{publisher}" ProcessorArchitecture="{architecture}"/>
            </Package>
            """);
        return path;
    }

    private sealed class FakeUrlFinder(string? url) : IUpdateUrlFinder
    {
        public int Calls { get; private set; }

        public Task<string?> FindLatestPackageUrlAsync(string? installedVersion, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(url);
        }
    }

    private sealed class FakeDownloader : IMsixDownloader
    {
        public string Publisher { get; set; } = MatchingPublisher;

        public List<string> Downloads { get; } = [];

        public Task<long> GetLengthAsync(string url, CancellationToken ct) => Task.FromResult(1_000L);

        public async Task DownloadAsync(string url, string targetFile, long expectedLength, IProgress<(long DoneBytes, long TotalBytes)>? progress, CancellationToken ct)
        {
            Downloads.Add(url);
            progress?.Report((expectedLength / 2, expectedLength));
            await Task.Run(() => WritePackage(targetFile, Publisher));
            progress?.Report((expectedLength, expectedLength));
        }
    }

    private sealed class FakeClaudeProcess : IClaudeProcessHandle
    {
        public int Closes { get; private set; }

        public int Kills { get; private set; }

        public int KillAttempts { get; private set; }

        /// <summary>The process exits between the find and the kill (the kill throws).</summary>
        public bool KillThrows { get; set; }

        /// <summary>The kill fails and the process stays.</summary>
        public Exception? KillError { get; set; }

        public int DisposeCalls { get; private set; }

        public bool CloseMainWindow()
        {
            Closes++;
            return true;
        }

        public void Kill()
        {
            KillAttempts++;
            if (KillThrows)
            {
                throw new InvalidOperationException("process has already exited");
            }

            if (KillError is not null)
            {
                throw KillError;
            }

            Kills++;
        }

        public void Dispose() => DisposeCalls++;
    }

    private sealed class FakeClaudeSource : IClaudeProcessSource
    {
        public IReadOnlyList<FakeClaudeProcess> Processes { get; set; } = [];

        /// <summary>Processes disappear as soon as they are asked to close (polite exit).</summary>
        public bool CloseAfterRequest { get; set; }

        public int FindCalls { get; private set; }

        public IReadOnlyList<IClaudeProcessHandle> Find(string processName)
        {
            FindCalls++;
            if (CloseAfterRequest && Processes.All(p => p.Closes > 0))
            {
                return [];
            }

            return Processes.Cast<IClaudeProcessHandle>().ToList();
        }
    }
}
