using System.Diagnostics;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Tests;

/// <summary>Chain orchestration on fakes: order, idempotence, link failures.</summary>
public partial class ChainSupervisorTests
{
    [Fact]
    public async Task UpFallsBackToTheSystemControlServerWhenTheNodeIsSilent()
    {
        var cli = new FakeCli(_calls) { BackendState = "Stopped" };
        var supervisor = Create(
            cli: cli,
            systemControlUrl: _ => Task.FromResult<string?>("https://system.example/control"));

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);

        Assert.Equal("https://system.example/control", cli.LastUpServer);
    }

    [Fact]
    public async Task UpMentionsTheConfiguredLoginServer()
    {
        var cli = new FakeCli(_calls) { BackendState = "Stopped", ControlUrl = "https://node.example/control" };
        var supervisor = Create(cli: cli, loginServer: "https://config.example/control");

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);

        Assert.Equal("https://config.example/control", cli.LastUpServer);
    }

    [Fact]
    public async Task UpWithoutAnyKnownServerLeavesTheDefault()
    {
        var cli = new FakeCli(_calls) { BackendState = "Stopped" };
        var supervisor = Create(cli: cli);

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);

        Assert.Contains("cli.up", _calls);
        Assert.Null(cli.LastUpServer);
    }

    [Fact]
    public async Task SilentSystemTailscaleLeavesTheDefaultControlServer()
    {
        var cli = new FakeCli(_calls) { BackendState = "NeedsLogin" };
        var supervisor = Create(cli: cli, systemControlUrl: _ => Task.FromResult<string?>(null));

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);

        Assert.Contains("cli.login", _calls); // no server suffix — the default control server
    }

    [Fact]
    public async Task LoginFailureFailsTheNodeStepBeforeUp()
    {
        var cli = new FakeCli(_calls) { BackendState = "NeedsLogin", LoginThrows = new IOException("login timed out") };
        var supervisor = Create(cli: cli);

        var ex = await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.EnsureRunningAsync(null, CancellationToken.None));

        Assert.Contains("node", ex.Message);
        Assert.DoesNotContain("cli.up", _calls);
    }

    [Fact]
    public async Task SuccessfulRaiseFiresTheHookAndFailureDoesNot()
    {
        var raised = new List<int>();
        var cli = new FakeCli(_calls) { BackendState = "NeedsLogin" };
        var supervisor = Create(cli: cli, chainRaised: () => raised.Add(1));

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);
        Assert.Single(raised); // a full raise ends with the hook (the idle stopper re-arms through it)

        raised.Clear();
        var failing = Create(
            daemon: new FakeDaemon(_calls) { EnsureThrows = new IOException("UAC declined") },
            chainRaised: () => raised.Add(1));
        await Assert.ThrowsAsync<ChainException>(() =>
            failing.EnsureRunningAsync(null, CancellationToken.None));
        Assert.Empty(raised); // a failed raise has no "fully up" — no hook
    }

    [Fact]
    public async Task DaemonStepCarriesUacFlagOnlyWhenElevating()
    {
        var elevating = new StepCollector();
        var supervisor = Create(daemon: new FakeDaemon(_calls) { NeedsUac = true });
        await supervisor.EnsureRunningAsync(elevating, CancellationToken.None);

        var step = elevating.Steps.Single(s => s.Component == "Daemon" && s.Status == ChainStepStatus.Active);
        Assert.True(step.NeedsUac);
        Assert.Equal("starting (confirm UAC)", step.Detail);

        var direct = new StepCollector();
        var plain = Create(daemon: new FakeDaemon(_calls));
        await plain.EnsureRunningAsync(direct, CancellationToken.None);

        var plainStep = direct.Steps.Single(s => s.Component == "Daemon" && s.Status == ChainStepStatus.Active);
        Assert.False(plainStep.NeedsUac);
        Assert.Equal("starting", plainStep.Detail);
    }

    [Fact]
    public async Task DaemonFailureStopsEverything()
    {
        var daemon = new FakeDaemon(_calls)
        {
            EnsureThrows = new IOException("UAC declined"),
        };
        var supervisor = Create(daemon: daemon);

        await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.EnsureRunningAsync(null, CancellationToken.None));

        Assert.Equal(["daemon.ensure"], _calls);
    }

    [Fact]
    public async Task KeeperCrashFailsBeforeUp()
    {
        var keeper = new FakeKeeper(_calls) { EnsureThrows = new IOException("crashed immediately") };
        var supervisor = Create(keeper: keeper);

        await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.EnsureRunningAsync(null, CancellationToken.None));

        Assert.Equal(["daemon.ensure", "keeper.ensure"], _calls);
    }

    [Fact]
    public async Task UpNotLeadingToRunningFails()
    {
        var cli = new FakeCli(_calls) { BackendState = "NeedsLogin", BackendStateAfterUp = "NeedsLogin" };
        var supervisor = Create(cli: cli);

        await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.EnsureRunningAsync(null, CancellationToken.None));

        Assert.DoesNotContain("proxy.start", _calls);
    }

    [Fact]
    public async Task HealthIsPolledUntilAlive()
    {
        var attempts = 0;
        Task<bool> Health(CancellationToken _)
        {
            attempts++;
            return Task.FromResult(attempts >= 3);
        }

        var supervisor = Create(health: Health);

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);

        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task HealthTimeoutFails()
    {
        var supervisor = Create(health: _ => Task.FromResult(false));

        await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.EnsureRunningAsync(null, CancellationToken.None));
    }

    /// <summary>
    /// A probe that hangs past the deadline is cut off by it: the phase must end at the deadline,
    /// not a full probe timeout later (ProxyHealthCheck folds cancellation into "not alive" the
    /// same way this fake does).
    /// </summary>
    [Fact]
    public async Task HealthDeadlineCapsAHangingProbe()
    {
        async Task<bool> Health(CancellationToken ct)
        {
            try
            {
                await Task.Delay(5000, ct); // longer than the whole phase budget
            }
            catch (OperationCanceledException)
            {
                // the probe reports "not alive" on cancellation instead of throwing
            }

            return false;
        }

        var supervisor = Create(health: Health, healthWaitSeconds: 1);
        var stopwatch = Stopwatch.StartNew();

        await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.EnsureRunningAsync(null, CancellationToken.None));

        stopwatch.Stop();
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(4),
            $"the health phase took {stopwatch.Elapsed}, the deadline must cap it");
    }

    [Fact]
    public async Task StopRunsInReverseOrder()
    {
        var supervisor = Create(daemon: new FakeDaemon(_calls) { IsProcessAlive = true });

        await supervisor.StopAsync(null, CancellationToken.None);

        Assert.Equal(
            ["proxy.stop", "cli.down", "daemon.kill", "keeper.kill"],
            _calls);
    }

    /// <summary>
    /// A chain that is already down: the daemon's pipe does not answer, so there is no node to
    /// take down. The stop is a success (the CLI exits 0) and the chain-stopped hook still runs.
    /// </summary>
    [Fact]
    public async Task StopOfAnAlreadyStoppedChainSucceedsAndFiresTheHook()
    {
        var hookRan = false;
        var daemon = new FakeDaemon(_calls); // not alive, nothing listening
        var supervisor = Create(daemon: daemon, chainStopped: _ =>
        {
            hookRan = true;
            return Task.CompletedTask;
        });

        await supervisor.StopAsync(null, CancellationToken.None);

        Assert.DoesNotContain("cli.down", _calls); // no down against a dead daemon
        Assert.Equal(["proxy.stop", "daemon.kill", "keeper.kill"], _calls);
        Assert.True(hookRan);
    }

    [Fact]
    public async Task AFullStopFiresTheHookWhenAForeignListenerKeepsTheProxyPort()
    {
        var hookRan = false;
        var supervisor = Create(
            proxy: new FakeProxy(_calls) { IsRunning = true, PortStaysHeld = true },
            daemon: new FakeDaemon(_calls) { IsHttpListening = true, IsProcessAlive = true },
            keeper: new FakeKeeper(_calls) { IsRunning = true },
            chainStopped: _ =>
            {
                hookRan = true;
                return Task.CompletedTask;
            });

        await supervisor.StopAsync(null, CancellationToken.None);

        Assert.Contains("daemon.kill", _calls);
        Assert.True(hookRan); // the stoppers do not outlive a full stop over a foreign port holder
    }

    [Fact]
    public async Task AFailingHookDoesNotReplaceTheStepFailure()
    {
        var supervisor = Create(
            daemon: new FakeDaemon(_calls) { KillThrows = new IOException("UAC declined") },
            chainStopped: _ => throw new InvalidOperationException("hook broke"));

        var error = await Assert.ThrowsAsync<ChainException>(() => supervisor.StopAsync(null, CancellationToken.None));

        Assert.StartsWith("chain: daemon:", error.Message);
    }

    [Fact]
    public async Task StopRaisedLeavesTheLinksThatWereUpBefore()
    {
        var stoppedHooks = 0;
        // daemon, keeper and node were up before the launch; only the proxy was missing, and the
        // launch was cancelled while the proxy was starting
        var supervisor = Create(
            proxy: new FakeProxy(_calls) { StartThrows = new OperationCanceledException() },
            daemon: new FakeDaemon(_calls) { IsHttpListening = true, IsProcessAlive = true },
            keeper: new FakeKeeper(_calls) { IsRunning = true },
            cli: new FakeCli(_calls) { BackendState = "Running" },
            chainStopped: _ =>
            {
                stoppedHooks++;
                return Task.CompletedTask;
            });
        var raised = new ChainRaisedLinks();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            supervisor.EnsureRunningAsync(null, raised, CancellationToken.None));
        _calls.Clear();

        await supervisor.StopRaisedAsync(raised, null, CancellationToken.None);

        Assert.True(raised.Proxy);
        Assert.False(raised.Daemon || raised.Keeper || raised.Node);
        Assert.Equal(["proxy.stop"], _calls);
        Assert.Equal(0, stoppedHooks); // the chain is still partly up — its idle stopper stays
    }
}
