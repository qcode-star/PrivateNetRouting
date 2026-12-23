using System.Net;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Guard;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Watchdog;

namespace PrivateNetRouting.Tests;

/// <summary>Edge cases of the idle stopper's usage probe: foreign Codex-named processes, external proxy clients, a marker from the future.</summary>
public class UsageProbeEdgeTests
{
    private const string CodexMarker = @"\WindowsApps\OpenAI.Codex_";

    [Fact]
    public void ForeignProcessWithTheCodexImageNameDoesNotKeepTheChain()
    {
        var finder = new NamedFinder(
            new FoundProcess(10, @"""C:\Program Files\WindowsApps\Other.ChatGPT_1.0_x64\app\ChatGPT.exe"""));
        var probe = new ClaudeUsageProbe(
            finder,
            new Counter(0, 0),
            proxyPort: 18081,
            activityMarkerPath: null,
            codexProcessName: "ChatGPT",
            codexCommandLineMarker: CodexMarker);

        Assert.Null(probe.GetInUseReason(TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void CodexProcessFromItsPackageKeepsTheChain()
    {
        var finder = new NamedFinder(
            new FoundProcess(11, @"""C:\Program Files\WindowsApps\OpenAI.Codex_1.0_x64\app\ChatGPT.exe"""));
        var probe = new ClaudeUsageProbe(
            finder,
            new Counter(0, 0),
            proxyPort: 18081,
            activityMarkerPath: null,
            codexProcessName: "ChatGPT",
            codexCommandLineMarker: CodexMarker);

        Assert.Equal("codex processes: 1", probe.GetInUseReason(TimeSpan.FromMinutes(10)));
    }

    /// <summary>
    /// A profile owns one app: the other app's processes belong to the other profile's chain and
    /// must not keep this one alive (both apps run side by side in the two-profile setup).
    /// </summary>
    [Fact]
    public void OnlyTheEnabledAppsProcessesKeepTheChain()
    {
        var both = new MixedFinder();

        var none = new ClaudeUsageProbe(
            both,
            new Counter(0, 0),
            proxyPort: 18091,
            activityMarkerPath: null,
            codexProcessName: "ChatGPT",
            codexCommandLineMarker: CodexMarker,
            countClaude: false,
            countCodex: false);
        Assert.Null(none.GetInUseReason(TimeSpan.FromMinutes(10)));

        var claudeOnly = new ClaudeUsageProbe(
            both,
            new Counter(0, 0),
            proxyPort: 18091,
            activityMarkerPath: null,
            codexProcessName: "ChatGPT",
            codexCommandLineMarker: CodexMarker,
            countClaude: true,
            countCodex: false);
        Assert.Equal("claude processes: 1", claudeOnly.GetInUseReason(TimeSpan.FromMinutes(10)));

        var codexOnly = new ClaudeUsageProbe(
            both,
            new Counter(0, 0),
            proxyPort: 18091,
            activityMarkerPath: null,
            codexProcessName: "ChatGPT",
            codexCommandLineMarker: CodexMarker,
            countClaude: false,
            countCodex: true);
        Assert.Equal("codex processes: 1", codexOnly.GetInUseReason(TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void ExternalProxyClientsAreCountedByTheRemoteEndpoint()
    {
        var upstream = IPAddress.Parse("192.0.2.10");
        var probe = new ClaudeUsageProbe(
            new NamedFinder(),
            new Counter(localPortMatches: 7, remoteMatches: 0),
            proxyPort: 1080,
            activityMarkerPath: null,
            externalProxyAddress: upstream);

        // unrelated traffic to the same port number elsewhere must not count as a client
        Assert.Null(probe.GetInUseReason(TimeSpan.FromMinutes(10)));

        probe = new ClaudeUsageProbe(
            new NamedFinder(),
            new Counter(localPortMatches: 7, remoteMatches: 2),
            proxyPort: 1080,
            activityMarkerPath: null,
            externalProxyAddress: upstream);
        Assert.Equal("established connections to 1080: 2", probe.GetInUseReason(TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void MarkerStampedFarInTheFutureIsNotActivity()
    {
        var marker = Path.Combine(Path.GetTempPath(), $"pnr-marker-{Guid.NewGuid():N}");
        File.WriteAllText(marker, "x");
        try
        {
            File.SetLastWriteTimeUtc(marker, DateTime.UtcNow + TimeSpan.FromHours(3)); // the clock was stepped back
            var probe = new ClaudeUsageProbe(new NamedFinder(), new Counter(0, 0), 18081, marker);
            Assert.Null(probe.GetInUseReason(TimeSpan.FromMinutes(10)));

            File.SetLastWriteTimeUtc(marker, DateTime.UtcNow + TimeSpan.FromSeconds(20)); // a small skew still counts
            Assert.StartsWith("proxy activity", probe.GetInUseReason(TimeSpan.FromMinutes(10)));
        }
        finally
        {
            File.Delete(marker);
        }
    }

    [Fact]
    public void AnUnreadableActivityMarkerCountsAsInUse()
    {
        var probe = new ClaudeUsageProbe(new NamedFinder(), new Counter(0, 0), 18081, "marker")
        {
            MarkerWriteTime = _ => throw new UnauthorizedAccessException("denied"),
        };

        Assert.Equal("probe failed (activity marker), assuming in use", probe.GetInUseReason(TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void AMissingActivityMarkerIsNoSignal()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"pnr-none-{Guid.NewGuid():N}", "marker");

        var probe = new ClaudeUsageProbe(new NamedFinder(), new Counter(0, 0), 18081, missing);

        Assert.Null(probe.GetInUseReason(TimeSpan.FromMinutes(10)));
    }

    /// <summary>
    /// With the system proxy on and pointing at the local proxy, other Windows programs depend on
    /// the chain: stopping it on idle would leave them without a network.
    /// </summary>
    [Theory]
    [InlineData(true, "127.0.0.1:18081", true)]
    [InlineData(true, "http=127.0.0.1:18081;https=127.0.0.1:18081", true)]
    [InlineData(true, "localhost:18081", true)]
    [InlineData(true, "192.0.2.10:18081", false)]
    [InlineData(true, "127.0.0.1:8080", false)]
    [InlineData(false, "127.0.0.1:18081", false)]
    public void TheSystemProxyPointingAtTheLocalProxyKeepsTheChain(bool enabled, string server, bool inUse)
    {
        var store = new FakeSystemProxyStore { Status = new SystemProxyStatus(enabled, server, null) };

        var reason = SystemProxyProbe(new AppConfig(), store).GetInUseReason(TimeSpan.FromMinutes(10));

        Assert.Equal(inUse ? "the system proxy points at the local proxy" : null, reason);
    }

    [Fact]
    public void TheSystemProxyMeansNothingWithoutALocalProxy()
    {
        var config = new AppConfig();
        config.Chain.Mode = "http";
        config.Chain.Http.Upstream = "192.0.2.10:8080";
        var store = new FakeSystemProxyStore { Status = new SystemProxyStatus(true, "192.0.2.10:8080", null) };

        Assert.Null(SystemProxyProbe(config, store).GetInUseReason(TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void AnUnreadableSystemProxyCountsAsInUse()
    {
        var store = new FakeSystemProxyStore { ReadError = new IOException("registry") };

        var reason = SystemProxyProbe(new AppConfig(), store).GetInUseReason(TimeSpan.FromMinutes(10));

        Assert.Equal("probe failed (system proxy), assuming in use", reason);
    }

    private static ClaudeUsageProbe SystemProxyProbe(AppConfig config, ISystemProxyStore store) =>
        new(
            new NamedFinder(),
            new Counter(0, 0),
            proxyPort: 18081,
            activityMarkerPath: null,
            systemProxyUsesUs: () => SystemProxyRoute.UsesLocalProxy(config, store));

    private sealed class NamedFinder(params FoundProcess[] named) : IProcessFinder
    {
        public IReadOnlyList<FoundProcess> Find(string processName, string commandLineContains) => [];

        public IReadOnlyList<FoundProcess> FindByNameContains(string namePart) =>
            namePart.Equals("claude", StringComparison.OrdinalIgnoreCase) ? [] : named;

        public FoundProcess? FindById(int processId) => null;
    }

    /// <summary>Both apps are running: one Claude-named process and one Codex package process.</summary>
    private sealed class MixedFinder : IProcessFinder
    {
        public IReadOnlyList<FoundProcess> Find(string processName, string commandLineContains) => [];

        public IReadOnlyList<FoundProcess> FindByNameContains(string namePart) =>
            namePart.Equals("claude", StringComparison.OrdinalIgnoreCase)
                ? [new FoundProcess(21, @"""C:\Program Files\Claude\Claude.exe""")]
                : [new FoundProcess(22, @"""C:\Program Files\WindowsApps\OpenAI.Codex_1.0_x64\app\ChatGPT.exe""")];

        public FoundProcess? FindById(int processId) => null;
    }

    private sealed class Counter(int localPortMatches, int remoteMatches) : IEstablishedConnectionCounter
    {
        public int CountOnLocalPort(int port) => localPortMatches;

        public int CountToRemote(IPAddress address, int port) => remoteMatches;
    }
}
