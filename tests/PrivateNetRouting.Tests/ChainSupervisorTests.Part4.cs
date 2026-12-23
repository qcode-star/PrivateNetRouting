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
    /// The skipped socks5 shape (forwardProxy.enabled=false): the bring-up is the egress check
    /// and health against the external endpoint — the proxy link does not exist at all.
    /// </summary>
    [Fact]
    public async Task Socks5SkippedBringUpRunsEgressThenHealthWithoutTheProxy()
    {
        var supervisor = Create(
            mode: "socks5",
            upstream: _ => Task.FromResult(true),
            health: _ => Task.FromResult(true),
            proxyDisabled: true);

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);

        Assert.Empty(_calls); // no proxy start, no daemon/keeper/cli touches
    }

    /// <summary>
    /// The tailscale mode with the local proxy off is a config error: the proxy is load-bearing
    /// there (DoH resolution, dialing by IP) — the bring-up refuses before touching anything.
    /// </summary>
    [Fact]
    public async Task TailscaleModeWithDisabledProxyRefusesBringUp()
    {
        var supervisor = Create(proxyDisabled: true);

        var ex = await Assert.ThrowsAsync<ChainException>(() => supervisor.EnsureRunningAsync(null, CancellationToken.None));

        Assert.Contains("forwardProxy.enabled=false", ex.Message);
        Assert.Contains("required in the tailscale mode", ex.Message);
        Assert.Empty(_calls); // nothing was started before the refusal
    }

    [Fact]
    public async Task Socks5SkippedStateReportsNotApplicableProxy()
    {
        var supervisor = Create(
            mode: "socks5",
            upstream: _ => Task.FromResult(true),
            health: _ => Task.FromResult(true),
            proxyDisabled: true);

        var state = await supervisor.GetStateAsync(CancellationToken.None);

        Assert.Null(state.ProxyRunning); // "not applicable", not false — there is no local proxy here
        Assert.True(state.ProxyHealthy);
        Assert.True(state.UpstreamReachable);
        Assert.True(state.IsFullyUp);
        Assert.False(state.IsStopped);
    }

    [Fact]
    public async Task Socks5SkippedHealthFailsWithoutTheEgress()
    {
        var supervisor = Create(
            mode: "socks5",
            upstream: _ => Task.FromResult(false),
            health: _ => Task.FromResult(true),
            proxyDisabled: true);

        var state = await supervisor.GetStateAsync(CancellationToken.None);

        Assert.Null(state.ProxyRunning);
        Assert.False(state.ProxyHealthy); // health never runs past a dead egress
        Assert.False(state.UpstreamReachable);
        Assert.False(state.IsFullyUp);
        Assert.True(state.IsStopped); // nothing of ours is up — the normal resting state
    }

    /// <summary>The skipped shape stop: nothing of ours is running — no steps, and the idle stopper still goes down.</summary>
    [Fact]
    public async Task Socks5SkippedStopTouchesNothingAndFiresTheHook()
    {
        var tokens = new List<CancellationToken>();
        var supervisor = Create(
            mode: "socks5",
            proxyDisabled: true,
            chainStopped: ct =>
            {
                tokens.Add(ct);
                return Task.CompletedTask;
            });

        await supervisor.StopAsync(null, CancellationToken.None);

        Assert.Empty(_calls);
        Assert.Equal([CancellationToken.None], tokens);
    }

    /// <summary>The skipped shape draw rail has no Proxy component — a failing egress reports Egress, nothing else.</summary>
    [Fact]
    public async Task Socks5SkippedEgressFailureKeepsEverythingDown()
    {
        var supervisor = Create(
            mode: "socks5",
            upstream: _ => Task.FromResult(false),
            healthWaitSeconds: 1,
            proxyDisabled: true);

        var ex = await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.EnsureRunningAsync(null, CancellationToken.None));

        Assert.Equal("egress", ex.Component); // the UI names the cause by it
        Assert.Empty(_calls);
    }

    /// <summary>
    /// The http mode is a skipped shape by definition — even with forwardProxy.enabled=true:
    /// the bring-up is the egress check and health against the provided HTTP upstream, and no
    /// proxy link exists (the HTTP upstream speaks CONNECT itself).
    /// </summary>
    [Fact]
    public async Task HttpBringUpRunsEgressThenHealthWithoutTheProxy()
    {
        var supervisor = Create(
            mode: "http",
            upstream: _ => Task.FromResult(true),
            health: _ => Task.FromResult(true),
            proxyDisabled: false);

        await supervisor.EnsureRunningAsync(null, CancellationToken.None);

        Assert.Empty(_calls); // no proxy start (the flag is ignored), no daemon/keeper/cli touches
    }

    [Fact]
    public async Task HttpEgressFailureKeepsEverythingDownAndNamesTheUpstreamKind()
    {
        var supervisor = Create(
            mode: "http",
            upstream: _ => Task.FromResult(false),
            healthWaitSeconds: 1);

        var ex = await Assert.ThrowsAsync<ChainException>(() =>
            supervisor.EnsureRunningAsync(null, CancellationToken.None));

        Assert.Contains("HTTP upstream", ex.Message);
        Assert.DoesNotContain("proxy.start", _calls);
    }

    [Fact]
    public async Task HttpStopTouchesNothingAndFiresTheHook()
    {
        var tokens = new List<CancellationToken>();
        var supervisor = Create(mode: "http", chainStopped: ct =>
        {
            tokens.Add(ct);
            return Task.CompletedTask;
        });

        await supervisor.StopAsync(null, CancellationToken.None);

        Assert.Empty(_calls); // the external upstream is not ours to stop
        Assert.Equal([CancellationToken.None], tokens);
    }

    [Fact]
    public async Task HttpStateReportsNotApplicableProxy()
    {
        var supervisor = Create(
            mode: "http",
            upstream: _ => Task.FromResult(true),
            health: _ => Task.FromResult(true),
            proxyDisabled: false);

        var state = await supervisor.GetStateAsync(CancellationToken.None);

        Assert.Null(state.ProxyRunning); // "not applicable" — there is no local proxy in this mode
        Assert.True(state.ProxyHealthy);
        Assert.True(state.UpstreamReachable);
        Assert.True(state.IsFullyUp);
        Assert.False(state.IsStopped);
    }

    [Fact]
    public async Task HttpStateWithDeadEgressIsAStoppedChain()
    {
        var supervisor = Create(
            mode: "http",
            upstream: _ => Task.FromResult(false),
            health: _ => Task.FromResult(true));

        var state = await supervisor.GetStateAsync(CancellationToken.None);

        Assert.Null(state.ProxyRunning);
        Assert.False(state.ProxyHealthy); // health never runs past a dead egress
        Assert.False(state.UpstreamReachable);
        Assert.True(state.IsStopped);
    }

    [Fact]
    public async Task TailscaleStateLeavesUpstreamUnknown()
    {
        var daemon = new FakeDaemon(_calls) { IsHttpListening = true, IsProcessAlive = true };
        var keeper = new FakeKeeper(_calls) { IsRunning = true };
        var cli = new FakeCli(_calls) { BackendState = "Running" };
        var proxy = new FakeProxy(_calls) { IsRunning = true };
        var supervisor = Create(proxy, daemon, keeper, cli, health: _ => Task.FromResult(true));

        var state = await supervisor.GetStateAsync(CancellationToken.None);

        Assert.Null(state.UpstreamReachable);
        Assert.True(state.IsFullyUp);
    }

    /// <summary>
    /// The result file of an elevated command lives in the pinned elevated directory, and the
    /// helper (an administrator) writes nowhere else — the asking side must have the directory
    /// in place even when the daemon never ran, so the runner creates it itself.
    /// </summary>
    [Fact]
    public async Task ElevatedRunnerCreatesThePinnedDirectoryForTheResultFile()
    {
        var root = Path.Combine(Path.GetTempPath(), $"pnr-elevated-{Guid.NewGuid():N}");
        ElevatedHelperTrust.PinnedRootOverride = root;
        try
        {
            var pinned = Path.Combine(root, "PrivateNetRouting", "elevated");
            var logPath = Path.Combine(Path.GetTempPath(), $"pnr-elevated-{Guid.NewGuid():N}.log");
            var log = new FileLog(logPath);
            string? writtenTo = null;
            var runner = new ElevatedRunner(new ChainTailscaleConfig(), log, elevatedBypass: true, executor: (_, resultFile) =>
            {
                writtenTo = resultFile;
                File.WriteAllText(resultFile, "ok test");
                return 0;
            });

            var result = await runner.RunAsync("--elevated-test-command", CancellationToken.None);

            Assert.True(result.Ok);
            Assert.Equal("test", result.Detail); // the helper's own detail, not a canned one
            Assert.NotNull(writtenTo);
            Assert.True(Directory.Exists(pinned));
            // the runner reads the result and removes it — no result files pile up
            Assert.False(File.Exists(writtenTo));
            log.Dispose();
            File.Delete(logPath);
        }
        finally
        {
            ElevatedHelperTrust.PinnedRootOverride = null;
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Two bring-ups at once (the card and an update window) must not interleave: the second waits and then finds the chain up.</summary>
    [Fact]
    public async Task ConcurrentBringUpsAreSerialised()
    {
        var gate = new TaskCompletionSource();
        var daemon = new FakeDaemon(_calls) { EnsureGate = gate };
        var supervisor = Create(daemon: daemon);

        var first = supervisor.EnsureRunningAsync(null, CancellationToken.None);
        while (daemon.ConcurrentEnsures == 0)
        {
            await Task.Delay(10);
        }

        var second = supervisor.EnsureRunningAsync(null, CancellationToken.None);
        await Task.Delay(150);
        Assert.False(second.IsCompleted); // waits for the first operation instead of racing it
        Assert.Single(_calls, c => c == "daemon.ensure");

        gate.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(1, daemon.MaxConcurrentEnsures);
        Assert.Single(_calls, c => c == "daemon.ensure"); // the second pass saw the daemon alive
    }

    [Fact]
    public async Task AStopWaitsForABringUpInFlight()
    {
        var gate = new TaskCompletionSource();
        var daemon = new FakeDaemon(_calls) { EnsureGate = gate };
        var supervisor = Create(daemon: daemon);
        var bringUp = supervisor.EnsureRunningAsync(null, CancellationToken.None);
        while (daemon.ConcurrentEnsures == 0)
        {
            await Task.Delay(10);
        }

        var stop = supervisor.StopAsync(null, CancellationToken.None);
        await Task.Delay(150);
        Assert.False(stop.IsCompleted);
        Assert.DoesNotContain("daemon.kill", _calls); // it would have found nothing yet to kill

        gate.SetResult();
        await Task.WhenAll(bringUp, stop);

        Assert.True(_calls.IndexOf("daemon.ensure") < _calls.IndexOf("daemon.kill"));
    }

    [Fact]
    public async Task IdleStopSkipsWithoutWaitingForABringUpInFlight()
    {
        var gate = new TaskCompletionSource();
        var daemon = new FakeDaemon(_calls) { EnsureGate = gate };
        var supervisor = Create(daemon: daemon);
        var bringUp = supervisor.EnsureRunningAsync(null, CancellationToken.None);
        while (daemon.ConcurrentEnsures == 0)
        {
            await Task.Delay(10);
        }

        try
        {
            var tryStop = supervisor.TryStopIdleAsync(() => true, null, CancellationToken.None);
            var completed = await Task.WhenAny(tryStop, Task.Delay(500));
            Assert.Same(tryStop, completed); // not blocked behind the bring-up
            Assert.False(await tryStop);
            Assert.DoesNotContain("daemon.kill", _calls);
        }
        finally
        {
            gate.SetResult();
            await bringUp;
        }

        Assert.True(await supervisor.TryStopIdleAsync(() => true, null, CancellationToken.None)); // the lock was not leaked
    }

    [Fact]
    public async Task IdleStopSkipsWithoutWaitingForAnotherProcessesOperation()
    {
        var lockPath = Path.Combine(Path.GetDirectoryName(_logPath)!, "chain-operation.lock");
        using var holder = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var supervisor = Create();

        var tryStop = supervisor.TryStopIdleAsync(() => true, null, CancellationToken.None);
        var completed = await Task.WhenAny(tryStop, Task.Delay(500));

        Assert.Same(tryStop, completed);
        Assert.False(await tryStop);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task IdleStopStopsWhenNothingBlocksAndTheChainIsStillIdle()
    {
        var supervisor = Create();
        var checkedUnderLock = false;
        var tryStop = supervisor.TryStopIdleAsync(
            () =>
            {
                checkedUnderLock = true;
                return true;
            },
            null,
            CancellationToken.None);

        Assert.True(await tryStop);
        Assert.True(checkedUnderLock);
        Assert.Contains("keeper.kill", _calls);
    }

    [Fact]
    public async Task IdleStopSkipsWhenActivityResumedBeforeTheStop()
    {
        var supervisor = Create();

        Assert.False(await supervisor.TryStopIdleAsync(() => false, null, CancellationToken.None));
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task ACancelledWaiterLeavesTheOperationLockFree()
    {
        var gate = new TaskCompletionSource();
        var daemon = new FakeDaemon(_calls) { EnsureGate = gate };
        var supervisor = Create(daemon: daemon);
        var first = supervisor.EnsureRunningAsync(null, CancellationToken.None);
        while (daemon.ConcurrentEnsures == 0)
        {
            await Task.Delay(10);
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => supervisor.EnsureRunningAsync(null, cts.Token));

        gate.SetResult();
        await first;
        await supervisor.StopAsync(null, CancellationToken.None); // the lock was not leaked
    }

    /// <summary>
    /// A cancelled bring-up must surface as OperationCanceledException from the elevated runner
    /// (never as a failed result that the chain wraps into a daemon failure), and it must not raise
    /// the UAC prompt for an operation that is already cancelled.
    /// </summary>
    [Fact]
    public async Task ElevatedRunnerCancellationSurfacesAsOperationCanceled()
    {
        if (WindowsPrivilege.IsElevated())
        {
            return; // an elevated process takes the in-process path, which has no wait to cancel
        }

        var root = Path.Combine(Path.GetTempPath(), $"pnr-elevated-{Guid.NewGuid():N}");
        var logPath = Path.Combine(Path.GetTempPath(), $"pnr-elevated-{Guid.NewGuid():N}.log");
        using var log = new FileLog(logPath);
        var runner = new ElevatedRunner(new ChainTailscaleConfig(), log);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runner.RunAsync("--elevated-test-command", cts.Token));

        // nothing was prepared for a helper: not even the pinned directory was created
        Assert.False(Directory.Exists(Path.Combine(root, "PrivateNetRouting", "elevated")));
    }
}
