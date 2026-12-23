using System.Diagnostics;
using System.Net;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.Net.Proxy;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Tests;

/// <summary>Chain orchestration on fakes: order, idempotence, link failures.</summary>
public partial class ChainSupervisorTests
{
    [Fact]
    public async Task StopRaisedOfAChainThatWasFullyDownIsTheFullStop()
    {
        var stoppedHooks = 0;
        var supervisor = Create(
            proxy: new FakeProxy(_calls) { StartThrows = new OperationCanceledException() },
            cli: new FakeCli(_calls) { BackendState = "Stopped" },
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

        Assert.Equal(["proxy.stop", "cli.down", "daemon.kill", "keeper.kill"], _calls);
        Assert.Equal(1, stoppedHooks); // nothing of ours is left — the idle stopper goes too
    }

    [Fact]
    public async Task StopRaisedOfAChainThatWasFullyUpDoesNothing()
    {
        var supervisor = Create(
            proxy: new FakeProxy(_calls) { IsRunning = true },
            daemon: new FakeDaemon(_calls) { IsHttpListening = true, IsProcessAlive = true },
            keeper: new FakeKeeper(_calls) { IsRunning = true },
            cli: new FakeCli(_calls) { BackendState = "Running" });
        var raised = new ChainRaisedLinks();
        await supervisor.EnsureRunningAsync(null, raised, CancellationToken.None);

        await supervisor.StopRaisedAsync(raised, null, CancellationToken.None);

        Assert.False(raised.Any);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task TheSupervisorRemembersWhatAFailedBringUpStarted()
    {
        var supervisor = Create(
            proxy: new FakeProxy(_calls) { StartThrows = new OperationCanceledException() },
            daemon: new FakeDaemon(_calls) { IsHttpListening = false, IsProcessAlive = false },
            keeper: new FakeKeeper(_calls) { IsRunning = false },
            cli: new FakeCli(_calls) { BackendState = "Running" });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            supervisor.EnsureRunningAsync(null, CancellationToken.None));

        Assert.True(supervisor.RaisedByThisProcess.Daemon);
    }

    /// <summary>A stale daemon (alive without its listener) is killed and started anew by the bring-up: it is the bring-up's to roll back.</summary>
    [Fact]
    public async Task AStaleDaemonRestartedByTheBringUpIsRecordedAsRaised()
    {
        var supervisor = Create(
            proxy: new FakeProxy(_calls) { StartThrows = new OperationCanceledException() },
            daemon: new FakeDaemon(_calls) { IsHttpListening = false, IsProcessAlive = true },
            keeper: new FakeKeeper(_calls) { IsRunning = true },
            cli: new FakeCli(_calls) { BackendState = "Running" });
        var raised = new ChainRaisedLinks();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            supervisor.EnsureRunningAsync(null, raised, CancellationToken.None));
        _calls.Clear();

        await supervisor.StopRaisedAsync(raised, null, CancellationToken.None);

        Assert.True(raised.Daemon);
        Assert.False(raised.Keeper);
        Assert.Equal(["proxy.stop", "daemon.kill"], _calls);
    }

    /// <summary>
    /// The record is made under the operation lock: a bring-up that waited for another one in
    /// flight finds the links up and records nothing — the other caller's links are not its own.
    /// </summary>
    [Fact]
    public async Task AConcurrentBringUpIsNotAttributedToTheWaitingOne()
    {
        var gate = new TaskCompletionSource();
        var daemon = new FakeDaemon(_calls) { EnsureGate = gate };
        var supervisor = Create(daemon: daemon, cli: new FakeCli(_calls) { BackendState = "Stopped" });
        var first = new ChainRaisedLinks();
        var second = new ChainRaisedLinks();

        var firstRun = supervisor.EnsureRunningAsync(null, first, CancellationToken.None);
        while (daemon.ConcurrentEnsures == 0)
        {
            await Task.Delay(10);
        }

        var secondRun = supervisor.EnsureRunningAsync(null, second, CancellationToken.None);
        gate.SetResult();
        await Task.WhenAll(firstRun, secondRun);

        Assert.True(first.Daemon && first.Keeper && first.Node && first.Proxy);
        Assert.False(second.Any);
    }

    /// <summary>
    /// A completed stop ends with the chain-stopped hook — the idle stopper is taken down through
    /// it, in both modes. The hook runs even when the caller's token is already cancelled (a
    /// cancelled chain stop must still leave no stoppers): the stop links receive
    /// <see cref="CancellationToken.None"/> — the fakes honor their token, so this passes only
    /// when the supervisor really detaches the stop from the caller's cancellation — and the hook
    /// receives no leftover token.
    /// </summary>
    [Fact]
    public async Task CompletedStopFiresTheChainStoppedHook()
    {
        var daemon = new FakeDaemon(_calls) { IsProcessAlive = true };
        var keeper = new FakeKeeper(_calls);
        var cli = new FakeCli(_calls);
        var tokens = new List<CancellationToken>();
        var supervisor = Create(daemon: daemon, keeper: keeper, cli: cli, chainStopped: ct =>
        {
            tokens.Add(ct);
            return Task.CompletedTask;
        });

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await supervisor.StopAsync(null, cancelled.Token);

        Assert.Equal(["proxy.stop", "cli.down", "daemon.kill", "keeper.kill"], _calls);
        Assert.Equal([CancellationToken.None], daemon.KillTokens);
        Assert.Equal([CancellationToken.None], keeper.KillTokens);
        Assert.Equal([CancellationToken.None], cli.DownTokens);
        Assert.Equal([CancellationToken.None], tokens);

        _calls.Clear();
        tokens.Clear();
        var socks5 = Create(mode: "socks5", chainStopped: ct =>
        {
            tokens.Add(ct);
            return Task.CompletedTask;
        });
        await socks5.StopAsync(null, CancellationToken.None);

        Assert.Equal(["proxy.stop"], _calls);
        Assert.Equal([CancellationToken.None], tokens);
    }

    /// <summary>A failed stop is not a completed stop: the daemon is still alive, the hook waits.</summary>
    [Fact]
    public async Task FailedStopDoesNotFireTheChainStoppedHook()
    {
        var stopped = false;
        var daemon = new FakeDaemon(_calls) { IsProcessAlive = true, KillThrows = new IOException("access denied") };
        var supervisor = Create(daemon: daemon, chainStopped: _ =>
        {
            stopped = true;
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.StopAsync(null, CancellationToken.None));

        Assert.False(stopped);
    }

    /// <summary>A daemon that refuses to die must not leave the keeper behind: every stop step still runs.</summary>
    [Fact]
    public async Task FailedDaemonKillStillStopsTheKeeper()
    {
        var daemon = new FakeDaemon(_calls) { IsProcessAlive = true, KillThrows = new IOException("access denied") };
        var supervisor = Create(daemon: daemon);

        var error = await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.StopAsync(null, CancellationToken.None));

        Assert.Contains("daemon", error.Message);
        Assert.Equal(["proxy.stop", "cli.down", "daemon.kill", "keeper.kill"], _calls);
    }

    /// <summary>A surviving keeper is a stop failure (Q-04): the stop reports it and the hook waits.</summary>
    [Fact]
    public async Task ASurvivingKeeperFailsTheStopAndHoldsTheHook()
    {
        var keeper = new FakeKeeper(_calls) { RefusesToDie = true };
        var hookRan = false;
        var supervisor = Create(keeper: keeper, chainStopped: _ =>
        {
            hookRan = true;
            return Task.CompletedTask;
        });

        var error = await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.StopAsync(null, CancellationToken.None));

        Assert.Contains("keeper", error.Message);
        Assert.False(hookRan);
    }

    /// <summary>
    /// A failed `tailscale down` is a real failure: it is raised naming the node after every link
    /// was stopped. The end state is still "nothing of ours running", so the chain-stopped hook
    /// runs first — a stopper must not outlive the chain it watches.
    /// </summary>
    [Fact]
    public async Task AFailedDownFailsTheStopAfterRunningToTheEnd()
    {
        var cli = new FakeCli(_calls) { DownExitCode = 1 };
        var hookRan = false;
        var supervisor = Create(
            daemon: new FakeDaemon(_calls) { IsProcessAlive = true },
            cli: cli,
            chainStopped: _ =>
            {
                hookRan = true;
                return Task.CompletedTask;
            });

        var error = await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.StopAsync(null, CancellationToken.None));

        Assert.Contains("node", error.Message);
        Assert.Contains("exit 1", error.Message);
        Assert.Equal(["proxy.stop", "cli.down", "daemon.kill", "keeper.kill"], _calls);
        Assert.True(hookRan);
    }

    /// <summary>
    /// A foreign listener holding the daemon port is not a surviving daemon: the pipe decides —
    /// the stop succeeds and the chain-stopped hook (the idle stopper's end) still fires.
    /// </summary>
    [Fact]
    public async Task AForeignListenerOnTheDaemonPortDoesNotFailTheStop()
    {
        var daemon = new FakeDaemon(_calls) { IsProcessAlive = true, PortStaysForeignAfterKill = true };
        var keeper = new FakeKeeper(_calls);
        var hookRan = false;
        var supervisor = Create(daemon: daemon, keeper: keeper, chainStopped: _ =>
        {
            hookRan = true;
            return Task.CompletedTask;
        });

        await supervisor.StopAsync(null, CancellationToken.None);

        Assert.Equal(["proxy.stop", "cli.down", "daemon.kill", "keeper.kill"], _calls);
        Assert.True(hookRan);
    }

    /// <summary>socks5 egress: instead of the three tailscale links, one check of the provided upstream.</summary>
    [Fact]
    public async Task Socks5ColdStartChecksEgressThenStartsProxy()
    {
        var supervisor = Create(mode: "socks5", upstream: _ => Task.FromResult(true), healthWaitSeconds: 1);

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);

        Assert.Equal(["proxy.start"], _calls); // no daemon/keeper/cli touches at all
    }

    [Fact]
    public async Task Socks5EgressStepRunsBeforeProxyAndHealth()
    {
        var steps = new StepCollector();
        var supervisor = Create(mode: "socks5", upstream: _ => Task.FromResult(true), healthWaitSeconds: 1);

        await supervisor.EnsureRunningAsync(steps, CancellationToken.None);

        Assert.Equal("Egress", steps.Steps[0].Component);
        Assert.Equal(ChainStepStatus.Active, steps.Steps[0].Status);
        Assert.Equal("Egress", steps.Steps.First(s => s.Status == ChainStepStatus.Done).Component);
        Assert.Contains(steps.Steps, s => s.Component == "Proxy" && s.Status == ChainStepStatus.Done);
        Assert.Contains(steps.Steps, s => s.Component == "Health" && s.Status == ChainStepStatus.Done);
        Assert.DoesNotContain(steps.Steps, s => s.Component is "Daemon" or "Keeper" or "Node");
    }

    [Fact]
    public async Task Socks5EgressFailureKeepsTheProxyDown()
    {
        var supervisor = Create(mode: "socks5", upstream: _ => Task.FromResult(false), healthWaitSeconds: 1);

        var ex = await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.EnsureRunningAsync(null, CancellationToken.None));

        Assert.Equal("egress", ex.Component); // the UI names the cause by it
        Assert.DoesNotContain("proxy.start", _calls);
    }

    [Fact]
    public async Task Socks5StopOnlyStopsTheProxy()
    {
        var supervisor = Create(mode: "socks5");

        await supervisor.StopAsync(null, CancellationToken.None);

        Assert.Equal(["proxy.stop"], _calls);
    }

    /// <summary>
    /// The GUI stop during a bring-up cancels it: the cancellation must reach the caller as
    /// cancellation, not as a link failure (the UI then brings down what got raised). A link
    /// phase must not fold it into ChainException.
    /// </summary>
    [Fact]
    public async Task CancellationSurfacesUnwrappedFromEveryPhase()
    {
        var daemon = new FakeDaemon(_calls) { EnsureThrows = new OperationCanceledException() };
        var daemonSupervisor = Create(daemon: daemon);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            daemonSupervisor.EnsureRunningAsync(null, CancellationToken.None));
        Assert.DoesNotContain("proxy.start", _calls);

        _calls.Clear();
        var proxy = new FakeProxy(_calls) { StartThrows = new OperationCanceledException() };
        var proxySupervisor = Create(proxy: proxy);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            proxySupervisor.EnsureRunningAsync(null, CancellationToken.None));
        // the cancellation hit at the proxy phase — the last one of the tailscale order
        Assert.Equal(["daemon.ensure", "keeper.ensure", "cli.up", "proxy.start"], _calls);
    }

    /// <summary>socks5: the stop lands while the egress check keeps polling to its deadline.</summary>
    [Fact]
    public async Task Socks5EgressCheckIsCancellable()
    {
        using var cts = new CancellationTokenSource();
        async Task<bool> Upstream(CancellationToken ct)
        {
            cts.Cancel(); // the stop arrives while the check runs
            await Task.Delay(5000, ct); // the next poll attempt is cut by the cancellation
            return false;
        }

        var supervisor = Create(mode: "socks5", upstream: Upstream, healthWaitSeconds: 30);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            supervisor.EnsureRunningAsync(null, cts.Token));

        Assert.DoesNotContain("proxy.start", _calls); // the proxy never came up past a cancelled egress
    }

    /// <summary>
    /// A hanging upstream must end as a <see cref="ChainException"/> at the health deadline, never
    /// as a cancellation: the egress check's own deadlines (its SOCKS timeout, the attempt
    /// deadline) fire while the caller token is live, and the caller would see a false
    /// "Cancelled" instead of "the upstream does not pass the check".
    /// </summary>
    [Fact]
    public async Task HangingUpstreamEgressEndsAtTheDeadlineNotAsACancellation()
    {
        using var caller = new CancellationTokenSource();
        async Task<bool> Upstream(CancellationToken attempt)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, attempt);
            }
            catch (OperationCanceledException) when (!caller.IsCancellationRequested)
            {
                return false; // the check's internal deadline, folded into "not reachable yet"
            }

            return false;
        }

        var supervisor = Create(mode: "socks5", upstream: Upstream, healthWaitSeconds: 2);

        var error = await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.EnsureRunningAsync(null, caller.Token));

        Assert.Equal("egress", error.Component); // the UI names the cause by it
        Assert.DoesNotContain("proxy.start", _calls); // nothing came up past a dead egress
    }

    [Fact]
    public async Task Socks5StateOnlyCoversProxyAndEgress()
    {
        var proxy = new FakeProxy(_calls) { IsRunning = true };
        var supervisor = Create(
            proxy: proxy,
            mode: "socks5",
            upstream: _ => Task.FromResult(true),
            health: _ => Task.FromResult(true));

        var state = await supervisor.GetStateAsync(CancellationToken.None);

        Assert.True(state.UpstreamReachable);
        Assert.True(state.ProxyRunning == true);
        Assert.True(state.ProxyHealthy);
        Assert.True(state.IsFullyUp);
        Assert.Empty(_calls); // the tailscale links were not consulted for the state either
    }

    [Theory]
    [InlineData(@"""C:\app\pnr.exe"" --proxy-worker --listen 127.0.0.1:18081", true)]
    [InlineData(@"""C:\app\pnr.exe"" --proxy-worker --listen 127.0.0.1:18081 --profile other", false)]
    [InlineData("", true)] // an elevated owner: the command line cannot be read
    public async Task DefaultProfileCountsOnlyAProxyThatMayBeItsOwn(string commandLine, bool accepted)
    {
        var ports = new FakePortProbe { Listening = true };
        var tcp = new FakeTcpTable();
        tcp.Listeners[18081] = [new TcpListenerEntry(IPAddress.Loopback, 18081, 91, "pnr.exe")];
        var processes = new FakeFinderById();
        processes.CommandLineById[91] = commandLine;
        var log = new FileLog(_logPath);
        _logs.Add(log);
        var proxy = new ForwardProxySupervisor(
            new ForwardProxyConfig(),
            new FakeProxyInstance(),
            ports,
            tcp,
            processes,
            log);
        var supervisor = Create(
            proxy: proxy,
            mode: "socks5",
            upstream: _ => Task.FromResult(true),
            health: _ => Task.FromResult(true),
            healthWaitSeconds: 1);

        var state = await supervisor.GetStateAsync(CancellationToken.None);
        Assert.Equal(accepted, state.ProxyRunning == true);

        var bringUp = () => supervisor.EnsureRunningAsync(null, new ChainRaisedLinks(), CancellationToken.None);
        if (accepted)
        {
            await bringUp();
        }
        else
        {
            var error = await Assert.ThrowsAsync<ChainException>(bringUp);
            Assert.Contains("another process", error.Message);
        }
    }

    [Fact]
    public async Task NamedProfileForeignListenerIsNotReportedAsRunningInState()
    {
        var ports = new FakePortProbe { Listening = true };
        var tcp = new FakeTcpTable();
        tcp.Listeners[18081] = [new TcpListenerEntry(IPAddress.Loopback, 18081, 91, "pnr.exe")];
        var processes = new FakeFinderById();
        processes.CommandLineById[91] = @"""C:\app\pnr.exe"" --proxy-worker --listen 127.0.0.1:18081 --profile other";
        var log = new FileLog(_logPath);
        _logs.Add(log);
        var proxy = new ForwardProxySupervisor(
            new ForwardProxyConfig(),
            new FakeProxyInstance(),
            ports,
            tcp,
            processes,
            log,
            profile: AppProfile.Resolve("codex"));
        var supervisor = Create(
            proxy: proxy,
            mode: "socks5",
            upstream: _ => Task.FromResult(true),
            health: _ => Task.FromResult(true),
            healthWaitSeconds: 1);

        var socks5 = await supervisor.GetStateAsync(CancellationToken.None);
        Assert.False(socks5.ProxyRunning == true);
        Assert.False(socks5.ProxyHealthy);

        var tailscale = Create(
            proxy: proxy,
            health: _ => Task.FromResult(true),
            healthWaitSeconds: 1);
        var state = await tailscale.GetStateAsync(CancellationToken.None);
        Assert.False(state.ProxyRunning == true);
        Assert.False(state.ProxyHealthy);
    }

    [Fact]
    public async Task NamedProfileForeignListenerFailsBringUpAndRollbackLeavesItAlone()
    {
        var port = StopChannelPort.Next();
        var ports = new FakePortProbe { Listening = true };
        var tcp = new FakeTcpTable();
        tcp.Listeners[port] = [new TcpListenerEntry(IPAddress.Loopback, port, 91, "pnr.exe")];
        var processes = new FakeFinderById();
        processes.CommandLineById[91] = $@"""C:\app\pnr.exe"" --proxy-worker --listen 127.0.0.1:{port} --profile other";
        var channel = new NamedEventProxyStopChannel();
        var foreignSignalled = false;
        using var foreign = channel.Listen(ProfileContext.Default, port, () =>
        {
            foreignSignalled = true;
            return Task.CompletedTask;
        });
        var log = new FileLog(_logPath);
        _logs.Add(log);
        var proxy = new ForwardProxySupervisor(
            new ForwardProxyConfig { Listen = $"127.0.0.1:{port}" },
            new FakeProxyInstance(),
            ports,
            tcp,
            processes,
            log,
            stopChannel: channel,
            profile: AppProfile.Resolve("codex"));
        var supervisor = Create(
            proxy: proxy,
            mode: "socks5",
            upstream: _ => Task.FromResult(true),
            health: _ => Task.FromResult(true),
            healthWaitSeconds: 1);
        var raised = new ChainRaisedLinks();

        var error = await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.EnsureRunningAsync(null, raised, CancellationToken.None));

        Assert.Contains("chain: proxy:", error.Message);
        Assert.Contains("another process", error.Message);
        Assert.False(raised.Proxy);
        await supervisor.StopRaisedAsync(raised, null, CancellationToken.None);
        Assert.True(ports.Listening);
        Assert.False(foreignSignalled);
    }
}
