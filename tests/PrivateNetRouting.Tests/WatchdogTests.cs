using System.Text;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Watchdog;

namespace PrivateNetRouting.Tests;

/// <summary>
/// Idle-stop watchdog on fakes: the "WSL host → chain" order, skipping WSL without a distro,
/// waiting for the interval before the first check, the stopper output parser and usage-probe semantics.
/// </summary>
public class WatchdogTests : IDisposable
{
    private readonly string _logPath = Path.Combine(Path.GetTempPath(), $"pnr-watchdog-{Guid.NewGuid():N}.log");
    private readonly List<FileLog> _logs = [];

    [Fact]
    public async Task IdleStopsWslHostBeforeChain()
    {
        var events = new List<string>();
        var wsl = new FakeWsl(events);
        var chain = new FakeChain(events);
        var watchdog = Create(usage: new FakeUsage(null), wsl: wsl, chain: chain);

        await watchdog.RunAsync(null, CancellationToken.None);

        Assert.Equal(["wsl.stop:pnr-test", "chain.stop"], events);
    }

    [Fact]
    public async Task FirstCheckHappensAfterInterval()
    {
        var events = new List<string>();
        var usage = new FakeUsage(null, events: events);
        var watchdog = Create(usage: usage, wsl: new FakeWsl(events), chain: new FakeChain(events), events: events);

        await watchdog.RunAsync(null, CancellationToken.None);

        Assert.Equal(["delay", "usage.check", "wsl.stop:pnr-test", "usage.check", "usage.check", "chain.stop"], events);
    }

    [Fact]
    public async Task InUseKeepsLoopThenIdleStops()
    {
        var events = new List<string>();
        var usage = new FakeUsage("claude processes: 3", thenNull: true, events: events);
        var chain = new FakeChain(events);
        var watchdog = Create(usage: usage, wsl: new FakeWsl(events), chain: chain, events: events);

        await watchdog.RunAsync(null, CancellationToken.None);

        Assert.Equal(4, usage.Checks);
        Assert.Equal(
            ["delay", "usage.check", "delay", "usage.check", "wsl.stop:pnr-test", "usage.check", "usage.check", "chain.stop"],
            events);
    }

    [Fact]
    public async Task ActivityRegainedDuringTheWslPassKeepsTheChain()
    {
        var events = new List<string>();
        // idle, then busy again after the WSL pass (a shortcut click meanwhile), then idle twice
        var usage = new SequenceUsage([null, "claude processes: 1", null, null]);
        var watchdog = Create(usage: usage, wsl: new FakeWsl(events), chain: new FakeChain(events));

        await watchdog.RunAsync(null, CancellationToken.None);

        // the first pass stops nothing beyond WSL: the chain goes only on the next idle tick
        Assert.Equal(["wsl.stop:pnr-test", "wsl.stop:pnr-test", "chain.stop"], events);
    }

    [Fact]
    public async Task AFailingWslStopStillStopsTheChain()
    {
        var events = new List<string>();
        var log = new FileLog(_logPath);
        _logs.Add(log);
        var watchdog = new WatchdogService(
            new WatchdogConfig { CheckSeconds = 600 },
            new FakeUsage(null),
            new BrokenAppHost(),
            new FakeChain(events),
            log,
            delay: (_, _) => Task.CompletedTask);

        await watchdog.RunAsync(null, CancellationToken.None);

        Assert.Equal(["chain.stop"], events);
    }

    private sealed class BrokenAppHost : IWslAppHost
    {
        public Task<WslHostStopResult> StopAsync(CancellationToken ct) => throw new IOException("wsl is broken");
    }

    [Fact]
    public async Task MissingWslDistroSkipsWslStop()
    {
        var events = new List<string>();
        var chain = new FakeChain(events);
        var watchdog = Create(usage: new FakeUsage(null), wsl: null, chain: chain);

        await watchdog.RunAsync(null, CancellationToken.None);

        Assert.Equal(["chain.stop"], events);
    }

    [Fact]
    public async Task FailedChainStopIsRetriedOnTheNextTick()
    {
        var events = new List<string>();
        var chain = new FakeChain(events)
        {
            StopThrows = new ChainException("daemon", new IOException("UAC declined")),
            StopFailures = 1,
        };
        var watchdog = Create(usage: new FakeUsage(null), wsl: new FakeWsl(events), chain: chain);

        await watchdog.RunAsync(null, CancellationToken.None);

        // the declined stop does not end the stopper: the second tick stops the chain and exits
        Assert.Equal(["wsl.stop:pnr-test", "chain.stop", "wsl.stop:pnr-test", "chain.stop"], events);
    }

    [Fact]
    public async Task ChainStopThatKeepsFailingGivesUpAfterThreeTries()
    {
        var events = new List<string>();
        var chain = new FakeChain(events) { StopThrows = new ChainException("daemon", new IOException("UAC declined")) };
        var watchdog = Create(usage: new FakeUsage(null), wsl: null, chain: chain);

        var ex = await Assert.ThrowsAsync<ChainException>(() => watchdog.RunAsync(null, CancellationToken.None));

        Assert.Same(chain.StopThrows, ex);
        Assert.Equal(["chain.stop", "chain.stop", "chain.stop"], events);
        using (var reader = new StreamReader(new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
        {
            Assert.Contains("giving up", reader.ReadToEnd());
        }
    }

    [Fact]
    public async Task RegainedActivityResetsTheFailedStopCount()
    {
        var events = new List<string>();
        var chain = new FakeChain(events) { StopThrows = new ChainException("daemon", new IOException("UAC declined")), StopFailures = 4 };
        // idle, idle, busy, idle, idle, idle: two failures, a reset, two more failures, then success;
        // every idle tick also re-checks activity under the stop lock
        var usage = new SequenceUsage([null, null, null, null, "claude processes: 1", null, null, null, null, null, null]);
        var watchdog = Create(usage: usage, wsl: null, chain: chain);

        await watchdog.RunAsync(null, CancellationToken.None);

        Assert.Equal(5, events.Count(e => e == "chain.stop"));
    }

    [Fact]
    public async Task IdleStopSkippedWhileAnotherOperationRunsIsNotAFailure()
    {
        var events = new List<string>();
        var chain = new FakeChain(events) { IdleStopRefusals = 3 };
        var watchdog = Create(usage: new FakeUsage(null), wsl: null, chain: chain);

        await watchdog.RunAsync(null, CancellationToken.None);

        // three skipped ticks do not count as stop failures: the next idle tick still stops the chain
        Assert.Equal(["chain.stop"], events);
    }

    [Fact]
    public async Task ActivityRegainedBeforeTheStopLockKeepsTheChain()
    {
        var events = new List<string>();
        // the initial check sees idle, the re-check under the stop lock sees activity, then idle again
        var usage = new SequenceUsage([null, "claude processes: 1", null, null]);
        var watchdog = Create(usage: usage, wsl: null, chain: new FakeChain(events));

        await watchdog.RunAsync(null, CancellationToken.None);

        Assert.Equal(["chain.stop"], events); // the first tick skipped the stop, the second stopped
    }

    [Fact]
    public async Task OnlyAChangeOfTheUsageSourcesIsLoggedAtInfo()
    {
        var usage = new SequenceUsage(
            ["claude processes: 1", "claude processes: 7", "proxy activity 3s ago", "proxy activity 59s ago", "claude processes: 2", null, null]);
        var watchdog = Create(usage: usage, wsl: null, chain: new FakeChain([]));

        await watchdog.RunAsync(null, CancellationToken.None);

        using var reader = new StreamReader(new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        var lines = reader.ReadToEnd().Split('\n').Where(line => line.Contains("watchdog: in use", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, lines.Count);
        Assert.Contains("claude processes: 1", lines[0]); // the numbers stay in the record
        Assert.Contains("proxy activity 3s ago", lines[1]);
        Assert.Contains("claude processes: 2", lines[2]);
    }

    private sealed class SequenceUsage(IReadOnlyList<string?> reasons) : IClaudeUsageProbe
    {
        private int _index;

        public string? GetInUseReason(TimeSpan idleWindow) => reasons[Math.Min(_index++, reasons.Count - 1)];
    }

    [Fact]
    public async Task ThrowingProbeDoesNotKillTheLoop()
    {
        var events = new List<string>();
        var usage = new FakeUsage(null, throwOnFirst: true);
        var watchdog = Create(usage: usage, wsl: null, chain: new FakeChain(events));

        await watchdog.RunAsync(null, CancellationToken.None);

        Assert.Equal(["chain.stop"], events);
        Assert.Equal(3, usage.Checks); // the failed tick, the next tick's check and its re-check under the stop lock
    }

    [Fact]
    public async Task DistroNotRunningSkipsBash()
    {
        var wsl = new FakeWsl([]) { ListResponse = "Ubuntu\r\n" };
        var stopper = new WslAppHostStopper(["pnr-test"], stopClaude: true, stopCodex: true, wsl);

        var result = await stopper.StopAsync(CancellationToken.None);

        Assert.Equal(WslHostState.None, result.State);
        Assert.Contains("no configured distro is running", result.Detail);
        Assert.Single(wsl.Calls); // bash was not started; the distro is not brought up just for the check
    }

    [Fact]
    public async Task DistroListingNulsAreStripped()
    {
        var wsl = new FakeWsl([]) { ListResponse = "pnr\0-test\r\n" }; // UTF-16LE-like junk
        var stopper = new WslAppHostStopper(["pnr-test"], stopClaude: true, stopCodex: true, wsl);

        await stopper.StopAsync(CancellationToken.None);

        Assert.Equal(2, wsl.Calls.Count); // listing + bash stop
    }

    [Fact]
    public void ScriptInputIsNormalizedToLf()
    {
        // raw string literals capture the source line endings; bash dies on CR
        Assert.Equal("a\nb\nc\n", WslProcessRunner.NormalizeScript("a\r\nb\rc\n"));
        Assert.Equal("a\nb\n", WslProcessRunner.NormalizeScript("a\nb\n"));
    }

    [Theory]
    [InlineData("STATE=none", WslHostState.None)]
    [InlineData("STATE=stopped", WslHostState.Stopped)]
    [InlineData("STATE=stuck", WslHostState.Stuck)]
    [InlineData("STOP pid=7 -> ok\nREMAIN=0\nSTATE=stopped", WslHostState.Stopped)]
    [InlineData("wsl: some error", WslHostState.Stuck)]
    public void ParseReadsState(string output, WslHostState expected) =>
        Assert.Equal(expected, WslAppHostStopper.Parse(output).State);

    [Fact]
    public void ParseKeepsDetailWithoutStateLine()
    {
        var result = WslAppHostStopper.Parse("wsl: error\r\n");
        Assert.Equal(WslHostState.Stuck, result.State);
        Assert.Contains("no STATE", result.Detail);
    }

    /// <summary>The stop script semantics: identifying the daemon/sessions,
    /// RPC shutdown with its own binary, SIGTERM → SIGKILL escalation with a wait.</summary>
    [Fact]
    public void StopScriptPortsSourceSemantics()
    {
        Assert.Contains(@"\/\.claude\/remote\/srv\/[^/]+\/server$", WslAppHostStopper.Script(true, true));
        Assert.Contains(@"\/\.claude\/remote\/ccd-cli\/", WslAppHostStopper.Script(true, true));
        Assert.Contains("--stop --socket", WslAppHostStopper.Script(true, true));
        Assert.Contains("kill -TERM", WslAppHostStopper.Script(true, true));
        Assert.Contains("kill -KILL", WslAppHostStopper.Script(true, true));
        Assert.Contains("wait_empty 15", WslAppHostStopper.Script(true, true)); // wait after RPC
        Assert.Contains("wait_empty 10", WslAppHostStopper.Script(true, true)); // wait after SIGTERM
        Assert.Contains("STATE=", WslAppHostStopper.Script(true, true));
    }

    /// <summary>The Codex pass keys on the desktop app's signature — a codex app-server whose
    /// environment carries CODEX_HOME, plus its descendants — and never on CODEX_HOME alone (a
    /// user who exports it has it in every shell, tmux and a manual codex) nor on a bare codex
    /// process name.</summary>
    [Fact]
    public void StopScriptTargetsOnlyTheCodexAppServerTrees()
    {
        var script = WslAppHostStopper.Script(true, true);
        Assert.Contains("CODEX_HOME=*) home=1", script);
        Assert.Contains("< \"$p/environ\"", script);
        Assert.Contains("[ \"$home\" = \"1\" ] || continue", script);
        Assert.Contains("[ \"$arg\" = \"app-server\" ]", script);
        Assert.Contains("< \"$p/cmdline\"", script);
        Assert.Contains("[ -n \"${target[${parent[$pid]}]:-}\" ]", script); // descendants
        Assert.DoesNotContain("pgrep codex", script);
        Assert.DoesNotContain("pkill codex", script);
    }

    /// <summary>The wait after a signal follows the pids of the first scan: a child the signal
    /// orphaned is no longer a descendant of the root but is still alive, and the escalation must
    /// reach it.</summary>
    [Fact]
    public void StopScriptWaitsOnTheTargetsOfTheFirstScan()
    {
        var script = WslAppHostStopper.Script(false, true);
        var term = script.IndexOf("kill -TERM $CODEX_PIDS", StringComparison.Ordinal);
        Assert.True(term >= 0);
        Assert.Contains("codex_wait_gone 10", script[term..]);
        Assert.DoesNotContain("codex_scan", script[term..]);
    }

    /// <summary>The app gates are baked into the script: an app disabled in the config
    /// leaves its whole pass inert.</summary>
    [Fact]
    public void StopScriptGatesTheAppPassesByFlags()
    {
        var both = WslAppHostStopper.Script(true, true);
        Assert.Contains("STOP_CLAUDE=1", both);
        Assert.Contains("STOP_CODEX=1", both);

        var claudeOnly = WslAppHostStopper.Script(stopClaude: true, stopCodex: false);
        Assert.Contains("STOP_CLAUDE=1", claudeOnly);
        Assert.Contains("STOP_CODEX=0", claudeOnly);

        var neither = WslAppHostStopper.Script(false, false);
        Assert.Contains("STOP_CLAUDE=0", neither);
        Assert.Contains("STOP_CODEX=0", neither);
    }

    /// <summary>
    /// The final verdict counts only the passes that ran: a Codex-only stop (the owner's manual
    /// button) must not report the Claude hosts it was never asked to stop as its own leftovers.
    /// </summary>
    [Fact]
    public void StopScriptCountsOnlyTheSelectedPass()
    {
        var codexOnly = WslAppHostStopper.Script(stopClaude: false, stopCodex: true);

        Assert.Contains("claude_left=0", codexOnly);
        Assert.Contains("if [ \"$STOP_CLAUDE\" = \"1\" ]; then", codexOnly);
        Assert.Contains("claude_left=$(count_all)", codexOnly);
    }

    /// <summary>Every RUNNING configured distro is visited; a distro that is not running
    /// is not started for the stop. The aggregate state is the worst of the distros.</summary>
    [Fact]
    public async Task StopperVisitsEveryRunningConfiguredDistroAndAggregates()
    {
        var wsl = new FakeWsl([]) { ListResponse = "Ubuntu\r\npnr-a\r\npnr-b\r\n" };
        var stopper = new WslAppHostStopper(["pnr-a", "pnr-b", "pnr-c"], stopClaude: true, stopCodex: true, wsl);

        var result = await stopper.StopAsync(CancellationToken.None);

        Assert.Equal(WslHostState.Stopped, result.State);
        Assert.Equal(3, wsl.Calls.Count); // listing + two bash stops; pnr-c is not running
        Assert.Contains("[pnr-a]", result.Detail);
        Assert.Contains("[pnr-b]", result.Detail);
        Assert.DoesNotContain("[pnr-c]", result.Detail);
    }

    /// <summary>A wedged distro must not hold the idle stop (and the chain stop behind it) forever.</summary>
    [Fact]
    public async Task StopperTimesOutAWedgedDistroAndMovesOn()
    {
        var wsl = new HangingWsl("pnr-a", "pnr-a\r\npnr-b\r\n");
        var stopper = new WslAppHostStopper(
            ["pnr-a", "pnr-b"], stopClaude: true, stopCodex: true, wsl, distroTimeout: TimeSpan.FromMilliseconds(200));

        var result = await stopper.StopAsync(CancellationToken.None);

        Assert.Equal(WslHostState.Stuck, result.State);
        Assert.Contains("[pnr-a] Stuck: timed out", result.Detail);
        Assert.Contains("[pnr-b] Stopped", result.Detail); // the next distro was still visited
    }

    [Fact]
    public async Task StopperReportsABrokenDistroAsStuckAndMovesOn()
    {
        var wsl = new BrokenDistroWsl("pnr-a", "pnr-a\r\npnr-b\r\n");
        var stopper = new WslAppHostStopper(["pnr-a", "pnr-b"], stopClaude: true, stopCodex: true, wsl);

        var result = await stopper.StopAsync(CancellationToken.None);

        Assert.Equal(WslHostState.Stuck, result.State);
        Assert.Contains("[pnr-a] Stuck: the distro is broken", result.Detail);
        Assert.Contains("[pnr-b] Stopped", result.Detail);
    }

    /// <summary>wsl.exe that cannot be run for one distro and answers STATE=stopped for the others.</summary>
    private sealed class BrokenDistroWsl(string brokenDistro, string listing) : IWslProcessRunner
    {
        public Task<string> RunAsync(IReadOnlyList<string> arguments, string? standardInput, Encoding outputEncoding, CancellationToken ct)
        {
            if (arguments[0] == "--list")
            {
                return Task.FromResult(listing);
            }

            return arguments[1] == brokenDistro
                ? Task.FromException<string>(new IOException("the distro is broken"))
                : Task.FromResult("STOP pid=1 -> ok\nREMAIN=0\nSTATE=stopped\n");
        }
    }

    [Fact]
    public async Task StopperDoesNotSwallowTheCallersCancellation()
    {
        var wsl = new HangingWsl("pnr-a", "pnr-a\r\n");
        var stopper = new WslAppHostStopper(["pnr-a"], stopClaude: true, stopCodex: true, wsl);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopper.StopAsync(cts.Token));
    }

    [Fact]
    public void StopScriptBoundsTheClaudeRpcStop()
    {
        Assert.Contains("timeout 20 \"$exe\" --stop", WslAppHostStopper.Script(stopClaude: true, stopCodex: false));
    }

    [Fact]
    public void StopScriptRunsTheClaudeRpcStopAsTheConfiguredUser()
    {
        var script = WslAppHostStopper.Script(stopClaude: true, stopCodex: false, user: "alice");

        Assert.Contains("EXPECTED_USER='alice'", script);
        Assert.Contains("runuser -u \"$EXPECTED_USER\" -- timeout 20 \"$exe\" --stop --socket \"$sock\"", script);
        Assert.Contains("owner_uid=$(awk '/^Uid:/{print $2; exit}' \"/proc/$p/status\"", script);
        Assert.Contains("\"${exe#\"$EXPECTED_HOME\"/.claude/remote/srv/}\" = \"$exe\"", script);
    }

    [Fact]
    public async Task ListingFailureIsARunFailureNotNothingRunning()
    {
        var stopper = new WslAppHostStopper(["d1"], stopClaude: true, stopCodex: false, new FailingListingWsl());

        var error = await Assert.ThrowsAsync<IOException>(() => stopper.StopAsync(CancellationToken.None));

        Assert.Contains("exit 5", error.Message);
    }

    [Fact]
    public void DistroListingParsesTheDefaultMarkerAndNuls()
    {
        var names = WslDistroListing.Parse("* Debian-12\0\r\nUbuntu\0\r\n");

        Assert.Equal(["Debian-12", "Ubuntu"], names);
    }

    private sealed class FailingListingWsl : IWslProcessRunner
    {
        public Task<string> RunAsync(IReadOnlyList<string> arguments, string? standardInput, Encoding outputEncoding, CancellationToken ct) =>
            Task.FromResult("");

        public Task<WslProcessResult> RunWithResultAsync(IReadOnlyList<string> arguments, string? standardInput, Encoding outputEncoding, CancellationToken ct) =>
            Task.FromResult(new WslProcessResult(5, "", "WSL service is unavailable"));
    }

    /// <summary>wsl.exe that never returns for the hanging distro and answers STATE=stopped for the others.</summary>
    private sealed class HangingWsl(string hangingDistro, string listing) : IWslProcessRunner
    {
        public async Task<string> RunAsync(IReadOnlyList<string> arguments, string? standardInput, Encoding outputEncoding, CancellationToken ct)
        {
            if (arguments[0] == "--list")
            {
                return listing;
            }

            if (arguments[1] == hangingDistro)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            return "STOP pid=1 -> ok\nREMAIN=0\nSTATE=stopped\n";
        }
    }

    [Fact]
    public void UsageProbePriorityProcessesOverConnectionsOverMarker()
    {
        var marker = Path.Combine(Path.GetTempPath(), $"pnr-marker-{Guid.NewGuid():N}");
        File.WriteAllText(marker, "x");
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow - TimeSpan.FromSeconds(30));
        var probe = new ClaudeUsageProbe(
            new FakeFinder(2),
            new FakeCounter(5),
            proxyPort: 18082,
            activityMarkerPath: marker);

        Assert.Equal("claude processes: 2", probe.GetInUseReason(TimeSpan.FromMinutes(10)));

        probe = new ClaudeUsageProbe(new FakeFinder(0), new FakeCounter(5), 18082, marker);
        Assert.Equal("established connections to 18082: 5", probe.GetInUseReason(TimeSpan.FromMinutes(10)));

        probe = new ClaudeUsageProbe(new FakeFinder(0), new FakeCounter(0), 18082, marker);
        Assert.StartsWith("proxy activity", probe.GetInUseReason(TimeSpan.FromMinutes(10)));
        Assert.Null(probe.GetInUseReason(TimeSpan.FromSeconds(10))); // the marker is older than the window, so idle
    }

    [Fact]
    public void UsageProbeFailsClosedWhenASourceFails()
    {
        var probe = new ClaudeUsageProbe(
            new ThrowingFinder(),
            new FakeCounter(1),
            proxyPort: 18082,
            activityMarkerPath: "Z:\\definitely\\missing");

        Assert.Equal("established connections to 18082: 1", probe.GetInUseReason(TimeSpan.FromMinutes(10)));

        // a failed source with nothing positive elsewhere is not an idle verdict: the chain stays up
        probe = new ClaudeUsageProbe(new ThrowingFinder(), new FakeCounter(0), 18082, "Z:\\definitely\\missing");
        Assert.StartsWith("probe failed", probe.GetInUseReason(TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void UsageProbeCountsTheEgressListenerOfTheBrowserProfile()
    {
        // The browser profile goes straight to the chain's egress, past the application proxy:
        // its live connections must keep the chain from being stopped under an open browser.
        var ports = new Dictionary<int, int> { [18081] = 0, [18083] = 3 };
        var probe = new ClaudeUsageProbe(
            new FakeFinder(0),
            new PortsCounter(ports),
            proxyPort: 18081,
            activityMarkerPath: "Z:\\definitely\\missing",
            codexProcessName: "",
            egressPort: 18083);

        Assert.Equal("established connections to the egress 18083: 3", probe.GetInUseReason(TimeSpan.FromMinutes(10)));

        // Without an egress port (the socks5 mode: stopping the chain does not cut the browser)
        // the same connections mean nothing.
        var withoutEgress = new ClaudeUsageProbe(
            new FakeFinder(0),
            new PortsCounter(ports),
            proxyPort: 18081,
            activityMarkerPath: "Z:\\definitely\\missing");
        Assert.Null(withoutEgress.GetInUseReason(TimeSpan.FromMinutes(10)));
    }

    /// <summary>
    /// The skipped socks5 shape: no local proxy exists, nobody touches the marker — the signal
    /// is skipped (a fresh marker file on disk must not look like activity), while connections
    /// to the external endpoint's port still count.
    /// </summary>
    [Fact]
    public void UsageProbeWithoutMarkerCountsOnlyConnections()
    {
        var marker = Path.Combine(Path.GetTempPath(), $"pnr-marker-{Guid.NewGuid():N}");
        File.WriteAllText(marker, "x"); // fresh mtime — would read as activity if consulted
        try
        {
            var ports = new Dictionary<int, int> { [7080] = 4 };
            var probe = new ClaudeUsageProbe(
                new FakeFinder(0),
                new PortsCounter(ports),
                proxyPort: 7080,
                activityMarkerPath: null);

            Assert.Equal("established connections to 7080: 4", probe.GetInUseReason(TimeSpan.FromMinutes(10)));

            var idle = new ClaudeUsageProbe(
                new FakeFinder(0),
                new PortsCounter(new Dictionary<int, int> { [7080] = 0 }),
                proxyPort: 7080,
                activityMarkerPath: null);
            Assert.Null(idle.GetInUseReason(TimeSpan.FromMinutes(10)));
        }
        finally
        {
            File.Delete(marker);
        }
    }

    [Fact]
    public void StopScriptNeverTargetsItselfOrItsAncestors()
    {
        var script = WslAppHostStopper.Script(stopClaude: true, stopCodex: true);

        Assert.Contains("q=$$", script);
        Assert.Contains("case \"$self_pids\" in *\" $pid \"*) continue ;; esac", script);
        Assert.DoesNotContain("\r", script);
    }

    /// <summary>
    /// /proc/&lt;pid&gt;/environ is the exec-time environment: a forked subshell of the script shows
    /// the inherited CODEX_HOME, so a scan wrapped in $(…) or a pipeline would count itself and
    /// never reach 0. The variable is dropped up front and the scan is called directly.
    /// </summary>
    [Fact]
    public void StopScriptScansCodexWithoutForkedCopiesOfItself()
    {
        var script = WslAppHostStopper.Script(stopClaude: false, stopCodex: true);

        var unset = script.IndexOf("unset CODEX_HOME", StringComparison.Ordinal);
        Assert.True(unset >= 0);
        Assert.True(unset < script.IndexOf("codex_scan() {", StringComparison.Ordinal));
        Assert.DoesNotContain("$(codex", script);
        Assert.DoesNotContain("codex_scan |", script);
        Assert.Contains("read -r -d '' entry", script);
        Assert.Contains("kill -TERM $CODEX_PIDS", script);
        Assert.Contains("kill -KILL $CODEX_PIDS", script);
        Assert.DoesNotContain("\r", script);
    }

    private WatchdogService Create(
        IClaudeUsageProbe usage,
        FakeWsl? wsl,
        FakeChain chain,
        List<string>? events = null)
    {
        var log = new FileLog(_logPath);
        _logs.Add(log);
        IWslAppHost? host = wsl is null ? null : new WslAppHostStopper(["pnr-test"], stopClaude: true, stopCodex: true, wsl);
        return new WatchdogService(
            new WatchdogConfig { CheckSeconds = 600 },
            usage,
            host,
            chain,
            log,
            delay: (_, ct) =>
            {
                events?.Add("delay");
                return Task.CompletedTask;
            });
    }

    protected virtual void Dispose(bool disposing)
    {
        foreach (var log in _logs)
        {
            log.Dispose();
        }

        if (File.Exists(_logPath))
        {
            File.Delete(_logPath);
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    private sealed class FakeUsage(string? reason, bool thenNull = false, List<string>? events = null, bool throwOnFirst = false) : IClaudeUsageProbe
    {
        public int Checks { get; private set; }

        public string? GetInUseReason(TimeSpan idleWindow)
        {
            Checks++;
            events?.Add("usage.check");
            if (throwOnFirst && Checks == 1)
            {
                throw new UnauthorizedAccessException("marker denied");
            }

            if (thenNull && Checks > 1)
            {
                return null;
            }

            return reason;
        }
    }

    private sealed class FakeWsl(List<string> events) : IWslProcessRunner
    {
        public List<string> Calls { get; } = [];

        public string ListResponse { get; set; } = "pnr-test\r\n";

        public string BashResponse { get; set; } = "STOP pid=1 -> ok\nREMAIN=0\nSTATE=stopped\n";

        public Task<string> RunAsync(IReadOnlyList<string> arguments, string? standardInput, Encoding outputEncoding, CancellationToken ct)
        {
            Calls.Add(string.Join(' ', arguments));
            if (arguments[0] == "--list")
            {
                return Task.FromResult(ListResponse);
            }

            events.Add("wsl.stop:" + arguments[1]);
            // root: the app hosts of any user must be visible and signalable
            Assert.Equal(["-d", "-u", "root", "--", "bash", "-s"], [arguments[0], arguments[2], arguments[3], arguments[4], arguments[5], arguments[6]]);
            return Task.FromResult(BashResponse);
        }
    }


    private sealed class FakeFinder(int count) : IProcessFinder
    {
        public IReadOnlyList<FoundProcess> Find(string processName, string commandLineContains) =>
            Enumerable.Range(0, count).Select(i => new FoundProcess(i, "")).ToList();

        public IReadOnlyList<FoundProcess> FindByNameContains(string namePart) =>
            Enumerable.Range(0, count).Select(i => new FoundProcess(i, "")).ToList();

        public FoundProcess? FindById(int processId) => null;
    }

    private sealed class ThrowingFinder : IProcessFinder
    {
        public IReadOnlyList<FoundProcess> Find(string processName, string commandLineContains) => throw new System.Management.ManagementException("wmi down");

        public IReadOnlyList<FoundProcess> FindByNameContains(string namePart) => throw new System.Management.ManagementException("wmi down");

        public FoundProcess? FindById(int processId) => throw new System.Management.ManagementException("wmi down");
    }

    private sealed class FakeCounter(int count) : IEstablishedConnectionCounter
    {
        public int CountOnLocalPort(int port) => count;
    }

    /// <summary>
    /// The real TCP table: a loopback client and its listener are two rows, and only the
    /// listener-side row carries our port on the local end — the count is 1, not 2. An unrelated
    /// outbound connection to a remote port of the same number (the client's row) proves nothing.
    /// </summary>
    [Fact]
    public async Task EstablishedConnectionsCountTheListeningSideOnly()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
        var counter = new TcpEstablishedConnectionCounter();

        Assert.Equal(1, counter.CountOnLocalPort(port));
        listener.Stop();
    }

    [Fact]
    public void WslStartInfoSetsInputEncodingOnlyWhenStdinIsRedirected()
    {
        var listing = WslProcessRunner.CreateStartInfo(["--list", "--running", "--quiet"], redirectStandardInput: false, Encoding.Unicode);
        Assert.False(listing.RedirectStandardInput);
        Assert.Null(listing.StandardInputEncoding);

        var script = WslProcessRunner.CreateStartInfo(["-d", "d1", "--", "bash", "-s"], redirectStandardInput: true, Encoding.UTF8);
        Assert.True(script.RedirectStandardInput);
        Assert.NotNull(script.StandardInputEncoding);
        Assert.Equal(Encoding.UTF8.CodePage, script.StandardInputEncoding.CodePage);
        Assert.Empty(script.StandardInputEncoding.GetPreamble());
    }

    /// <summary>Connection counts per local port - the probe asks about the proxy and the egress separately.</summary>
    private sealed class PortsCounter(Dictionary<int, int> counts) : IEstablishedConnectionCounter
    {
        public int CountOnLocalPort(int port) => counts.TryGetValue(port, out var count) ? count : 0;
    }
}
