using System.Diagnostics;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Tests;

/// <summary>Chain orchestration on fakes: order, idempotence, link failures.</summary>
public partial class ChainSupervisorTests
{
    /// <summary>
    /// The cross-process operation lock: an operation of another process (a held lock file) makes
    /// the waiter wait, and the operation proceeds as soon as the holder lets go.
    /// </summary>
    [Fact]
    public async Task OperationWaitsForTheCrossProcessLockAndProceedsOnRelease()
    {
        var lockPath = Path.Combine(Path.GetDirectoryName(_logPath)!, "chain-operation.lock");
        using var holder = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var supervisor = Create();

        var operation = supervisor.StopAsync(null, CancellationToken.None);
        await Task.Delay(300);
        Assert.False(operation.IsCompleted); // the foreign lock is held: the waiter waits

        holder.Dispose(); // the other process finished its operation
        await operation;
        Assert.Contains("keeper.kill", _calls); // the stop ran to its steps, not just failed open
    }

    /// <summary>
    /// A held lock is waited on with no deadline (a bring-up holds it through a login) but on the
    /// caller's token — a stop included: the card's Stop and Ctrl+C end the wait, and a cancelled
    /// waiter runs no step beside the holder's operation.
    /// </summary>
    [Fact]
    public async Task AWaitForAHeldCrossProcessLockEndsOnTheCallersToken()
    {
        var lockPath = Path.Combine(Path.GetDirectoryName(_logPath)!, "chain-operation.lock");
        var holder = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var supervisor = Create();
        var steps = new StepCollector();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var stop = supervisor.StopAsync(steps, cts.Token);
        await Task.Delay(1000);
        holder.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop);
        Assert.Empty(_calls);
        Assert.Contains(steps.Steps, step => step.Component == "Lock" && step.Status == ChainStepStatus.Active);
    }

    /// <summary>
    /// A bring-up cancelled while another process's operation held the lock never started: the
    /// record says so, and the card's cancel then brings down nothing — the chain that other
    /// operation raised is not its own. One that got the lock is marked started.
    /// </summary>
    [Fact]
    public async Task ABringUpCancelledWhileWaitingForTheLockIsNotStarted()
    {
        var lockPath = Path.Combine(Path.GetDirectoryName(_logPath)!, "chain-operation.lock");
        var holder = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var supervisor = Create();
        var waiting = new ChainRaisedLinks();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => supervisor.EnsureRunningAsync(null, waiting, cts.Token));
        holder.Dispose();

        Assert.False(waiting.Started);
        Assert.False(waiting.Any);
        Assert.Empty(_calls);

        var started = new ChainRaisedLinks();
        await supervisor.EnsureRunningAsync(null, started, CancellationToken.None);
        Assert.True(started.Started);
    }

    /// <summary>
    /// The proxy handover waits for another process's chain operation (a stop must not find the
    /// listener mid-handover) and runs as soon as that operation is over.
    /// </summary>
    [Fact]
    public async Task ProxyHandoverWaitsForAnotherProcessesChainOperation()
    {
        var lockPath = Path.Combine(Path.GetDirectoryName(_logPath)!, "chain-operation.lock");
        var holder = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var supervisor = Create();
        var detached = false;

        var handover = supervisor.HandOverProxyAsync(_ => { detached = true; return Task.CompletedTask; }, TimeSpan.FromSeconds(30), CancellationToken.None);
        await Task.Delay(300);
        Assert.False(detached); // the other process's stop is still running

        holder.Dispose();
        await handover.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(detached);
    }

    /// <summary>An exit does not hang behind a long operation (a login): past the bound the handover runs without the lock.</summary>
    [Fact]
    public async Task ProxyHandoverStopsWaitingAfterTheBound()
    {
        var lockPath = Path.Combine(Path.GetDirectoryName(_logPath)!, "chain-operation.lock");
        using var holder = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var supervisor = Create();
        var detached = false;

        await supervisor.HandOverProxyAsync(_ => { detached = true; return Task.CompletedTask; }, TimeSpan.FromMilliseconds(300), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(detached);
        using var reader = new StreamReader(new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        Assert.Contains("handing the proxy over without waiting", reader.ReadToEnd());
    }

    /// <summary>A lock file that cannot be opened at all is not "held": the operation runs without it at once.</summary>
    [Fact]
    public async Task AnUnopenableCrossProcessLockIsLoggedAndIgnoredAtOnce()
    {
        var lockPath = Path.Combine(Path.GetDirectoryName(_logPath)!, "chain-operation.lock");
        Directory.CreateDirectory(lockPath); // a path that never opens as a file
        try
        {
            var supervisor = Create();

            await supervisor.StopAsync(null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Contains("keeper.kill", _calls); // fail-open: the stop ran its steps
        }
        finally
        {
            Directory.Delete(lockPath);
        }
    }

    [Fact]
    public async Task FullyAliveChainIsSkipped()
    {
        var daemon = new FakeDaemon(_calls) { IsHttpListening = true, IsProcessAlive = true };
        var keeper = new FakeKeeper(_calls) { IsRunning = true };
        var cli = new FakeCli(_calls) { BackendState = "Running" };
        var proxy = new FakeProxy(_calls) { IsRunning = true };
        var supervisor = Create(proxy, daemon, keeper, cli);

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);

        Assert.Empty(_calls); // no action at all, everything is skipped
        Assert.False(supervisor.RaisedByThisProcess.Any);
        var state = await supervisor.GetStateAsync(CancellationToken.None);
        Assert.True(state.IsFullyUp);
    }

#pragma warning disable xUnit1031 // the point of the test is a blocking wait on a "UI thread"
    [Fact]
    public void ChainOperationsDoNotRunOrCaptureOnTheCallersSynchronizationContext()
    {
        var previous = SynchronizationContext.Current;
        var trapped = new TrappedContext();
        SynchronizationContext.SetSynchronizationContext(trapped);
        try
        {
            var callerThread = Environment.CurrentManagedThreadId;
            var healthThreads = new List<int>();
            var healthContexts = new List<SynchronizationContext?>();
            var supervisor = Create(
                proxy: new FakeProxy(_calls) { IsRunning = true },
                health: _ =>
                {
                    healthThreads.Add(Environment.CurrentManagedThreadId);
                    healthContexts.Add(SynchronizationContext.Current);
                    return Task.FromResult(true);
                });

            // blocking waits on the "UI thread": a continuation posted to the trapped context would deadlock them
            Assert.True(supervisor.GetStateAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(10)), "GetStateAsync deadlocked");
            Assert.True(supervisor.EnsureRunningAsync(null, CancellationToken.None).Wait(TimeSpan.FromSeconds(10)), "EnsureRunningAsync deadlocked");
            Assert.True(supervisor.StopAsync(null, CancellationToken.None).Wait(TimeSpan.FromSeconds(10)), "StopAsync deadlocked");

            Assert.NotEmpty(healthThreads);
            Assert.All(healthThreads, id => Assert.NotEqual(callerThread, id));
            Assert.All(healthContexts, Assert.Null);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }
#pragma warning restore xUnit1031

    [Fact]
    public async Task ColdChainStateIsStoppedNotPartial()
    {
        var supervisor = Create();

        var state = await supervisor.GetStateAsync(CancellationToken.None);

        Assert.False(state.IsFullyUp);
        Assert.True(state.IsStopped); // nothing is up — "stopped", not "partial"
    }

    [Fact]
    public async Task PartiallyUpChainIsNeitherFullyUpNorStopped()
    {
        var daemon = new FakeDaemon(_calls) { IsHttpListening = true, IsProcessAlive = true };
        var supervisor = Create(daemon: daemon);

        var state = await supervisor.GetStateAsync(CancellationToken.None);

        Assert.False(state.IsFullyUp);
        Assert.False(state.IsStopped); // the daemon alone is up
    }

    [Fact]
    public void Socks5StoppedChainIsStoppedEvenWithUntestedUpstream()
    {
        // the external upstream was never checked (null) and the proxy is down — stopped
        var state = new ChainState(
            DaemonHttpListening: false,
            DaemonProcessAlive: false,
            KeeperRunning: false,
            BackendState: null,
            ProxyRunning: false,
            ProxyHealthy: false,
            UpstreamReachable: null);
        Assert.True(state.IsStopped);

        var reachable = state with { UpstreamReachable = true };
        Assert.True(reachable.IsStopped); // the upstream is not ours: over a stopped proxy there is nothing to stop
    }

    [Fact]
    public async Task ColdStartRunsInOrder()
    {
        var cli = new FakeCli(_calls) { BackendState = "NeedsLogin" };
        var supervisor = Create(cli: cli);

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);

        Assert.Equal(
            ["daemon.ensure", "keeper.ensure", "cli.login", "cli.up", "proxy.start"],
            _calls);
        Assert.Equal("Running", cli.BackendState); // after up the node must become Running
    }

    [Fact]
    public async Task NeedsLoginRunsInteractiveLoginBeforeUp()
    {
        var cli = new FakeCli(_calls) { BackendState = "NeedsLogin", AuthUrl = "https://login.example/a/0123456789abcdef" };
        var collector = new StepCollector();
        var supervisor = Create(cli: cli);

        await supervisor.EnsureRunningAsync(collector, CancellationToken.None);

        Assert.Equal(
            ["daemon.ensure", "keeper.ensure", "cli.login", "cli.up", "proxy.start"],
            _calls);
        var loginStep = collector.Steps.Single(s => s.Component == "Node" && s.AuthUrl is not null);
        Assert.Equal(ChainStepStatus.Active, loginStep.Status);
        Assert.Contains("https://login.example/a/0123456789abcdef", loginStep.Detail);
    }

    /// <summary>
    /// A daemon killed without a `down` connects by itself on the next start: until the control
    /// server answers it says NoState (a read may also fail), and only the state after it decides.
    /// </summary>
    [Theory]
    [InlineData("Running", false, false)]
    [InlineData("Stopped", false, true)]
    [InlineData("NeedsLogin", true, true)]
    public async Task ANodeStillConnectingIsWaitedForNotLoggedIn(string settled, bool login, bool up)
    {
        var cli = new FakeCli(_calls) { BackendState = settled };
        cli.EarlierStates.Enqueue("NoState");
        cli.EarlierStates.Enqueue(null);
        cli.EarlierStates.Enqueue("NoState");
        var supervisor = Create(cli: cli);

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);

        Assert.Equal(login, _calls.Contains("cli.login"));
        Assert.Equal(up, _calls.Contains("cli.up"));
        Assert.Contains("proxy.start", _calls);
    }

    /// <summary>A control server that never answers is named as such, and the key stays: no login, no up.</summary>
    [Fact]
    public async Task ASilentControlServerFailsTheNodeWithoutALogin()
    {
        var cli = new FakeCli(_calls) { BackendState = "NoState" };
        var supervisor = Create(cli: cli, upTimeoutSeconds: 1);

        var error = await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.EnsureRunningAsync(null, CancellationToken.None));

        Assert.Equal("node", error.Component);
        Assert.Contains("control server did not answer", error.Message);
        Assert.DoesNotContain("cli.login", _calls);
        Assert.DoesNotContain("cli.up", _calls);
        Assert.DoesNotContain("proxy.start", _calls);
    }

    [Fact]
    public async Task DownedNodeWithAKeySkipsTheLogin()
    {
        var cli = new FakeCli(_calls) { BackendState = "Stopped" }; // downed earlier, the key is intact
        var supervisor = Create(cli: cli);

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);

        Assert.DoesNotContain("cli.login", _calls);
        Assert.Contains("cli.up", _calls);
    }

    [Fact]
    public async Task ConfiguredLoginServerWinsOverTheSystemOne()
    {
        var cli = new FakeCli(_calls) { BackendState = "NeedsLogin" };
        var supervisor = Create(
            cli: cli,
            systemControlUrl: _ => Task.FromResult<string?>("https://system.example/control"),
            loginServer: "https://config.example/control");

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);

        Assert.Contains("cli.login:https://config.example/control", _calls);
        Assert.Equal("https://config.example/control", cli.LastLoginServer);
    }

    [Fact]
    public async Task LoginServerIsStolenFromTheSystemTailscale()
    {
        var cli = new FakeCli(_calls) { BackendState = "NeedsLogin" };
        var lookups = 0;
        var supervisor = Create(
            cli: cli,
            systemControlUrl: _ =>
            {
                lookups++;
                return Task.FromResult<string?>("https://system.example/control");
            });

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);

        Assert.Equal(1, lookups); // only the login needs it — up takes the server from the node state
        Assert.Contains("cli.login:https://system.example/control", _calls);
        Assert.Equal("https://system.example/control", cli.LastUpServer); // up mentions the server the login bound
    }

    /// <summary>
    /// A downed node bound to a custom control server: `up` must mention it, or tailscale rejects
    /// the up ("requires mentioning all non-default flags"). The node's own prefs win over the
    /// system tailscale's guess.
    /// </summary>
    [Fact]
    public async Task UpMentionsTheControlServerTheNodeIsBoundTo()
    {
        var cli = new FakeCli(_calls) { BackendState = "Stopped", ControlUrl = "https://node.example/control" };
        var supervisor = Create(
            cli: cli,
            systemControlUrl: _ => Task.FromResult<string?>("https://system.example/control"));

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);

        Assert.DoesNotContain(_calls, c => c.StartsWith("cli.login", StringComparison.Ordinal));
        Assert.Equal("https://node.example/control", cli.LastUpServer);
    }
}
