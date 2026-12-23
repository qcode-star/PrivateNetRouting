using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.Net.Proxy;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Core.Chain;

public enum ChainStepStatus
{
    Pending,
    Active,
    Done,
    Skipped,
    Failed,
}

/// <summary>
/// Bring-up/shutdown step for UI and CLI: component, status, detail; NeedsUac — the step goes
/// through the elevated helper, a UAC prompt is possible; AuthUrl — the tailnet authentication
/// URL of the interactive node login (the GUI opens it in the browser, the CLI prints it).
/// </summary>
public sealed record ChainStep(
    string Component,
    ChainStepStatus Status,
    string Detail,
    bool NeedsUac = false,
    string? AuthUrl = null);

/// <summary>
/// Snapshot of all chain links (read-only). In the external-upstream modes (socks5, http) the
/// daemon/keeper/node fields stay
/// neutral and UpstreamReachable carries the egress state; null — the tailscale mode, where the
/// link trio speaks through those fields. ProxyRunning is null when there is no local proxy in
/// this shape at all (socks5 + forwardProxy.enabled=false, or the http mode): the applications
/// point at the external endpoint and "is our proxy running" is not a meaningful question.
/// </summary>
public sealed record ChainState(
    bool DaemonHttpListening,
    bool DaemonProcessAlive,
    bool KeeperRunning,
    string? BackendState,
    bool? ProxyRunning,
    bool ProxyHealthy,
    bool? UpstreamReachable = null)
{
    public bool IsFullyUp =>
        ProxyRunning != false
        && ProxyHealthy
        && (UpstreamReachable.HasValue
            ? UpstreamReachable.Value
            : DaemonHttpListening && DaemonProcessAlive && KeeperRunning && BackendState == "Running");

    /// <summary>
    /// No link of ours is up — the chain's normal resting state, not a partial one. The external
    /// upstream is somebody else's: it stays reachable over a stopped chain. Only in the shapes
    /// without a local proxy, where the upstream is all there is, does it decide.
    /// </summary>
    public bool IsStopped =>
        ProxyRunning != true
        && !DaemonProcessAlive
        && !DaemonHttpListening
        && !KeeperRunning
        && BackendState != "Running"
        && (ProxyRunning.HasValue || UpstreamReachable != true);
}

/// <summary>
/// The links one bring-up started itself, recorded by the orchestrator as it starts them (under
/// its operation lock, so a concurrent bring-up of another caller is never attributed here). A
/// link is recorded before its start is attempted: a start cancelled or failed half-way may
/// still have left a process behind, and a stale daemon that was killed and started anew counts
/// as started. The rollback of a cancelled launch stops exactly these links.
/// </summary>
public sealed class ChainRaisedLinks
{
    private volatile bool _started;
    private volatile bool _daemon;
    private volatile bool _keeper;
    private volatile bool _node;
    private volatile bool _proxy;

    /// <summary>
    /// The bring-up got its turn — both operation locks are taken — and began its steps. A bring-up
    /// cancelled before that (while another process's operation held the lock) touched nothing:
    /// whatever chain exists then is not its own to extinguish.
    /// </summary>
    public bool Started => _started;

    public bool Daemon => _daemon;

    public bool Keeper => _keeper;

    /// <summary>The node was brought up (`tailscale up`, possibly after a login) — its rollback is `tailscale down`.</summary>
    public bool Node => _node;

    public bool Proxy => _proxy;

    public bool Any => Daemon || Keeper || Node || Proxy;

    /// <summary>
    /// The bring-up finished and the chain answered. Set by callers whose operation goes on after
    /// it (the updaters): a cancel from then on leaves the chain alone.
    /// </summary>
    public bool BroughtUp { get; private set; }

    internal void MarkBroughtUp() => BroughtUp = true;

    internal void MarkStarted() => _started = true;

    internal void MarkDaemon() => _daemon = true;

    internal void MarkKeeper() => _keeper = true;

    internal void MarkNode() => _node = true;

    internal void MarkProxy() => _proxy = true;

    internal void Add(ChainRaisedLinks other)
    {
        _started |= other._started;
        _daemon |= other._daemon;
        _keeper |= other._keeper;
        _node |= other._node;
        _proxy |= other._proxy;
    }
}

/// <summary>Proxy control on the orchestrator side (implementation — ForwardProxyService).</summary>
public interface IProxyControl
{
    bool IsRunning { get; }

    /// <summary>
    /// Whether the listener belongs to this profile: its own in-process listener or its own worker
    /// (a foreign listener on the same port is not its chain); the default profile also counts a
    /// holder that cannot be identified.
    /// </summary>
    bool IsOwned { get; }

    /// <summary>
    /// Refuses a port held by another process; a free port and this profile's own
    /// listener pass. Called before a bring-up skips a running proxy.
    /// </summary>
    void EnsureOwnedOrFree();

    Task StartAsync(CancellationToken ct);

    Task StopAsync();
}

/// <summary>Chain control (implementation — ChainSupervisor; interface for the launcher and tests).</summary>
public interface IChainSupervisor
{
    Task<ChainState> GetStateAsync(CancellationToken ct);

    /// <summary>
    /// Idempotent bring-up. Honours <paramref name="ct"/>: a cancellation surfaces as
    /// OperationCanceledException (never wrapped in ChainException), so the caller can tell
    /// "the stop button cancelled the bring-up" from a link failure.
    /// </summary>
    Task EnsureRunningAsync(IProgress<ChainStep>? progress, CancellationToken ct);

    /// <summary>
    /// The bring-up that records into <paramref name="raised"/> every link it starts itself (null —
    /// nothing is recorded). The default forwards to the plain bring-up.
    /// </summary>
    Task EnsureRunningAsync(IProgress<ChainStep>? progress, ChainRaisedLinks? raised, CancellationToken ct) =>
        EnsureRunningAsync(progress, ct);

    Task StopAsync(IProgress<ChainStep>? progress, CancellationToken ct);

    /// <summary>
    /// Stops the chain only when the idle verdict is still valid and no other chain operation is
    /// in flight: one non-waiting attempt to take both operation locks, then <paramref name="stillIdle"/>
    /// is re-checked under them. Returns false when the verdict is stale or another operation runs;
    /// false is a skipped idle stop, not an error.
    /// </summary>
    Task<bool> TryStopIdleAsync(Func<bool> stillIdle, IProgress<ChainStep>? progress, CancellationToken ct);

    /// <summary>
    /// Stops only the links recorded in <paramref name="raised"/> by a bring-up — a cancelled
    /// launch extinguishes what it raised itself and leaves the links that already existed alone.
    /// The default is the full stop.
    /// </summary>
    Task StopRaisedAsync(ChainRaisedLinks raised, IProgress<ChainStep>? progress, CancellationToken ct) =>
        StopAsync(progress, ct);
}

/// <summary>
/// Chain orchestrator: idempotent bring-up and full shutdown. The mode picks the first stages:
/// tailscale — daemon → keeper → node (liveness: daemon HTTP listener, watch-ipn process,
/// BackendState=Running), socks5/http — a single check of the provided external upstream. Both
/// continue proxy → health (proxy listener, live CONNECT-roundtrip) — except the shapes with the
/// local proxy skipped (socks5 + forwardProxy.enabled=false, and the http mode always), where
/// there is no proxy link and health probes the external endpoint straight away. The tailscale
/// mode with the proxy disabled is a config error: the proxy is load-bearing there (DoH
/// resolution, dialing by IP), the bring-up refuses with an explicit message. A successful
/// bring-up ends with the chainRaised hook — the idle stopper re-arms itself through it
/// (watchdog.autoStart); a completed stop ends with the chainStopped hook — the idle stopper is
/// taken down through it (a stopped chain has nothing left to stop).
/// </summary>
public sealed class ChainSupervisor(
    ChainConfig config,
    IProxyControl proxy,
    ISidecarDaemon daemon,
    ISidecarKeeper keeper,
    ISidecarCli cli,
    FileLog log,
    Func<CancellationToken, Task<bool>> healthCheck,
    Action? chainRaised = null,
    Func<CancellationToken, Task>? chainStopped = null,
    Func<CancellationToken, Task<bool>>? upstreamCheck = null,
    Func<CancellationToken, Task<string?>>? systemControlUrl = null,
    bool proxyDisabled = false) : IChainSupervisor
{
    /// <summary>The external-upstream modes (socks5, http): no daemon/keeper/node links exist there.</summary>
    private readonly bool _external = config.EffectiveMode is ChainMode.Socks5 or ChainMode.Http;

    /// <summary>No local proxy in this shape: bring-up stops after the egress check, health probes the external endpoint.
    /// The http mode never runs the local proxy; in the socks5 mode the skip follows forwardProxy.enabled=false.</summary>
    private readonly bool _skipProxy =
        config.EffectiveMode == ChainMode.Http || (proxyDisabled && config.EffectiveMode == ChainMode.Socks5);

    /// <summary>The tailscale mode cannot work without the local proxy — the bring-up refuses.</summary>
    private readonly bool _proxyDisabledInTailscale = proxyDisabled && config.EffectiveMode == ChainMode.Tailscale;

    // the external modes need the check; without it everything honestly reports "not reachable"
    private readonly Func<CancellationToken, Task<bool>> _upstreamCheck =
        upstreamCheck ?? (_ => Task.FromResult(false));

    // the first node login picks the control server from it (the machine's own tailnet); without
    // a finder (tests) the login goes to the default control server
    private readonly Func<CancellationToken, Task<string?>> _systemControlUrl =
        systemControlUrl ?? (_ => Task.FromResult<string?>(null));

    /// <summary>
    /// The state snapshot runs on the thread pool: it connects to the daemon pipe (a blocking
    /// connect that spins for ~500 ms when the daemon is down), reads the WMI process list and
    /// spawns the CLI - none of it may run on a caller's UI thread, and the awaits inside must
    /// not capture its context.
    /// </summary>
    public Task<ChainState> GetStateAsync(CancellationToken ct) => Task.Run(() => GetStateCoreAsync(ct));

    private async Task<ChainState> GetStateCoreAsync(CancellationToken ct)
    {
        if (_external)
        {
            if (_skipProxy)
            {
                var reachable = await _upstreamCheck(ct);
                var healthy = reachable && await healthCheck(ct);
                return new ChainState(
                    DaemonHttpListening: false,
                    DaemonProcessAlive: false,
                    KeeperRunning: false,
                    BackendState: null,
                    ProxyRunning: null,
                    ProxyHealthy: healthy,
                    UpstreamReachable: reachable);
            }

            // both probes wait for the target's own answer: side by side, a dead exit costs one
            // timeout and not two
            var socksProxyRunning = proxy.IsOwned;
            var upstreamProbe = _upstreamCheck(ct);
            var healthProbe = socksProxyRunning ? healthCheck(ct) : Task.FromResult(false);
            await Task.WhenAll(upstreamProbe, healthProbe);
            return new ChainState(
                DaemonHttpListening: false,
                DaemonProcessAlive: false,
                KeeperRunning: false,
                BackendState: null,
                ProxyRunning: socksProxyRunning,
                ProxyHealthy: await healthProbe,
                UpstreamReachable: await upstreamProbe);
        }

        var backendState = await cli.GetBackendStateAsync(ct);
        var proxyRunning = proxy.IsOwned;
        var proxyHealthy = proxyRunning && await healthCheck(ct);
        return new ChainState(
            daemon.IsHttpListening,
            daemon.IsProcessAlive,
            keeper.IsRunning,
            backendState,
            proxyRunning,
            proxyHealthy);
    }

    /// <summary>
    /// One chain operation at a time per process: a bring-up and a stop (or two bring-ups, from the
    /// card, a launch and an update window) must not interleave - a second bring-up would see the
    /// first one's daemon "alive without listener" and kill it, and a stop during a pending UAC
    /// prompt would find nothing to stop. A waiter simply runs its own idempotent pass afterwards.
    /// </summary>
    private readonly SemaphoreSlim _operation = new(1, 1);

    /// <summary>Every link the bring-ups of this process started, failed and cancelled ones included.</summary>
    public ChainRaisedLinks RaisedByThisProcess { get; } = new();

    /// <summary>
    /// Bring-up and stop hop to the thread pool before touching anything: the synchronous prefix
    /// (elevation probe, pipe connect, WMI) must not run on a UI thread, and the awaits inside
    /// must not capture its context (a blocking wait on that thread would deadlock them).
    /// </summary>
    public Task EnsureRunningAsync(IProgress<ChainStep>? progress, CancellationToken ct) =>
        EnsureRunningAsync(progress, null, ct);

    public Task EnsureRunningAsync(IProgress<ChainStep>? progress, ChainRaisedLinks? raised, CancellationToken ct) =>
        Task.Run(() => EnsureRunningSerializedAsync(progress, raised, ct));

    private async Task EnsureRunningSerializedAsync(IProgress<ChainStep>? progress, ChainRaisedLinks? raised, CancellationToken ct)
    {
        await _operation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var crossProcess = await AcquireOperationLockAsync(progress, ct).ConfigureAwait(false);
            var links = raised ?? new ChainRaisedLinks();
            links.MarkStarted();
            try
            {
                await EnsureRunningCoreAsync(progress, links, ct).ConfigureAwait(false);
            }
            finally
            {
                RaisedByThisProcess.Add(links);
            }
        }
        finally
        {
            _operation.Release();
        }
    }

    public Task StopAsync(IProgress<ChainStep>? progress, CancellationToken ct) =>
        Task.Run(() => StopSerializedAsync(progress, ct));

    public Task StopRaisedAsync(ChainRaisedLinks raised, IProgress<ChainStep>? progress, CancellationToken ct) =>
        Task.Run(() => StopSerializedAsync(progress, ct, raised));

    public Task<bool> TryStopIdleAsync(Func<bool> stillIdle, IProgress<ChainStep>? progress, CancellationToken ct) =>
        Task.Run(() => TryStopIdleSerializedAsync(stillIdle, progress, ct));

    private async Task<bool> TryStopIdleSerializedAsync(Func<bool> stillIdle, IProgress<ChainStep>? progress, CancellationToken ct)
    {
        // the idle verdict was taken before the locks: an operation in flight means another
        // caller is raising or stopping the chain, so this verdict is stale — never wait for it
        if (!await _operation.WaitAsync(0, ct).ConfigureAwait(false))
        {
            log.Debug("chain: idle stop skipped, another operation is in flight");
            return false;
        }

        try
        {
            using var crossProcess = TryAcquireOperationLockOnce();
            if (crossProcess is null)
            {
                log.Debug("chain: idle stop skipped, another process's operation is in flight");
                return false;
            }

            if (!stillIdle())
            {
                log.Debug("chain: idle stop skipped, the chain is in use again");
                return false;
            }

            await StopCoreAsync(progress, ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _operation.Release();
        }
    }

    private async Task StopSerializedAsync(IProgress<ChainStep>? progress, CancellationToken ct, ChainRaisedLinks? raised = null)
    {
        // a stop is never abandoned while it waits for this process's turn (the bring-up in flight
        // is cancelled by its own owner and lets go); another process's operation may hold the
        // cross-process lock for minutes (a login), so that wait honours the caller's token. Once
        // the lock is taken the steps run to the end even on a cancelled token
        await _operation.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            using var crossProcess = await AcquireOperationLockAsync(progress, ct).ConfigureAwait(false);
            await StopCoreAsync(progress, ct, raised).ConfigureAwait(false);
        }
        finally
        {
            _operation.Release();
        }
    }

    /// <summary>
    /// Hands the in-process proxy over to a detached worker (<paramref name="detach"/>) under the
    /// chain operation lock, so a stop of another process (the idle stopper, `pnr chain down`)
    /// never interleaves with it: otherwise its stop request finds the listener mid-handover and
    /// the fresh worker outlives the stopped chain. The handover is part of an exit (the tray
    /// "Exit", a CLI command leaving its client behind), so the wait is bounded by
    /// <paramref name="lockWait"/>: an operation that holds the lock longer (a bring-up waiting for
    /// a login) does not keep the exit hanging — the proxy is then handed over without the lock,
    /// with a warning, as before the lock existed.
    /// </summary>
    public Task HandOverProxyAsync(Func<CancellationToken, Task> detach, TimeSpan lockWait, CancellationToken ct) =>
        Task.Run(() => HandOverSerializedAsync(detach, lockWait, ct));

    private async Task HandOverSerializedAsync(Func<CancellationToken, Task> detach, TimeSpan lockWait, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(lockWait);
        var inProcess = false;
        IDisposable crossProcess = NoOperationLock.Instance;
        try
        {
            try
            {
                await _operation.WaitAsync(wait.Token).ConfigureAwait(false);
                inProcess = true;
                crossProcess = await AcquireOperationLockAsync(null, wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                log.Warn($"chain: another chain operation still runs after {lockWait.TotalSeconds:0}s, handing the proxy over without waiting for it");
            }

            await detach(ct).ConfigureAwait(false);
        }
        finally
        {
            crossProcess.Dispose();
            if (inProcess)
            {
                _operation.Release();
            }
        }
    }

    /// <summary>The progress component of the wait for another process's operation (not a chain link).</summary>
    public const string LockComponent = "Lock";

    private string OperationLockPath => Path.Combine(
        Path.GetDirectoryName(log.FilePath) ?? AppContext.BaseDirectory,
        "chain-operation.lock");

    /// <summary>
    /// The cross-process half of the operation exclusion (the GUI and `pnr chain up` have separate
    /// semaphores): a lock file next to the chain log — a directory both share — is held for the
    /// whole operation. A bring-up legitimately holds it through a UAC prompt and a tailscale login
    /// wait (minutes), so a waiter waits as long as the holder runs — without a deadline, but on
    /// the caller's token (the card's Stop, Ctrl+C), with a "Lock" step on the progress while it
    /// waits. The OS closes a dead holder's handle, so the lock never outlives its process. Only a
    /// sharing violation means "held": a lock file that cannot be opened at all (an ACL, a
    /// read-only folder) is logged and the operation runs without it at once — the operations are
    /// idempotent, and a broken lock must never keep the chain card from acting.
    /// </summary>
    private async Task<IDisposable> AcquireOperationLockAsync(IProgress<ChainStep>? progress, CancellationToken waitToken)
    {
        var path = OperationLockPath;
        var waiting = false;
        while (true)
        {
            try
            {
                if (ExclusiveFile.TryOpen(path, options: FileOptions.DeleteOnClose) is { } stream)
                {
                    if (waiting)
                    {
                        log.Info("chain: the other process's chain operation is over, proceeding");
                        Report(progress, LockComponent, ChainStepStatus.Done, "the other operation is over");
                    }

                    return stream;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Warn($"chain: the operation lock {path} cannot be opened, running without it: {ex.Message}");
                return NoOperationLock.Instance;
            }

            if (!waiting)
            {
                waiting = true;
                log.Info($"chain: another process runs a chain operation ({path} is held), waiting for it");
                Report(progress, LockComponent, ChainStepStatus.Active, "waiting for another process's chain operation");
            }

            await Task.Delay(50, waitToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One non-waiting attempt at the cross-process lock: null — held by another process (the
    /// caller skips its idle stop instead of waiting for that operation); an unopenable lock
    /// still fails open like the waiting path.
    /// </summary>
    private IDisposable? TryAcquireOperationLockOnce()
    {
        var path = OperationLockPath;
        try
        {
            return ExclusiveFile.TryOpen(path, options: FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warn($"chain: the operation lock {path} cannot be opened, running without it: {ex.Message}");
            return NoOperationLock.Instance;
        }
    }

    private sealed class NoOperationLock : IDisposable
    {
        public static readonly NoOperationLock Instance = new();

        public void Dispose()
        {
        }
    }

    private async Task EnsureRunningCoreAsync(IProgress<ChainStep>? progress, ChainRaisedLinks? raised, CancellationToken ct)
    {
        if (_proxyDisabledInTailscale)
        {
            Report(progress, "Proxy", ChainStepStatus.Failed,
                "the local proxy is disabled (forwardProxy.enabled=false) but required in the tailscale mode");
            throw new ChainException("proxy", new IOException(
                "the local proxy is disabled (forwardProxy.enabled=false) but required in the tailscale mode: it does the DoH resolution and the dialing by IP"));
        }

        if (_external)
        {
            await EnsureEgressAsync(progress, ct);
        }
        else
        {
            // 1. daemon (UAC only in the elevated mode: chain.tailscale.elevation=always
            // or an old tailscale under auto)
            if (daemon.IsHttpListening && daemon.IsProcessAlive)
            {
                Report(progress, "Daemon", ChainStepStatus.Skipped, "already listening");
            }
            else
            {
                var needsUac = daemon.StartNeedsUac();
                Report(progress, "Daemon", ChainStepStatus.Active, needsUac ? "starting (confirm UAC)" : "starting", needsUac);
                raised?.MarkDaemon(); // a stale daemon killed and started anew is ours to roll back too
                try
                {
                    await daemon.EnsureStartedAsync(new Progress<string>(detail =>
                        Report(progress, "Daemon", ChainStepStatus.Active, detail)), ct);
                    Report(progress, "Daemon", ChainStepStatus.Done, "listener is up");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Report(progress, "Daemon", ChainStepStatus.Failed, ex.Message);
                    throw new ChainException("daemon", ex);
                }
            }

            // 2. watch-ipn keeper
            if (keeper.IsRunning)
            {
                Report(progress, "Keeper", ChainStepStatus.Skipped, "already running");
            }
            else
            {
                Report(progress, "Keeper", ChainStepStatus.Active, "starting watch-ipn");
                raised?.MarkKeeper();
                try
                {
                    await keeper.EnsureStartedAsync(ct);
                    Report(progress, "Keeper", ChainStepStatus.Done, "running");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Report(progress, "Keeper", ChainStepStatus.Failed, ex.Message);
                    throw new ChainException("keeper", ex);
                }
            }

            // 3. node (silent when the statedir holds a logged-in key; a node without one goes
            // through the interactive login first — the auth URL rides the progress, the GUI
            // opens it in the browser, the CLI prints it)
            var state = await cli.GetBackendStateAsync(ct);
            if (state == "Running")
            {
                Report(progress, "Node", ChainStepStatus.Skipped, "already Running");
            }
            else
            {
                Report(progress, "Node", ChainStepStatus.Active, "tailscale up");
                raised?.MarkNode();
                try
                {
                    if (state == "NoState")
                    {
                        state = await WaitForNodeStateAsync(progress, ct);
                    }

                    if (state == "NeedsLogin")
                    {
                        await LoginNodeAsync(progress, ct);
                    }

                    // a node that connected on its own during the wait is up already
                    if (state != "Running")
                    {
                        var up = await cli.UpAsync(await ResolveUpControlUrlAsync(ct), ct);
                        state = await cli.GetBackendStateAsync(ct);
                        if (state != "Running")
                        {
                            throw new IOException($"up did not reach Running (now {state ?? "no response"}): {up.Output}");
                        }
                    }

                    Report(progress, "Node", ChainStepStatus.Done, "Running");
                }
                catch (Exception ex) when (ex is not ChainException and not OperationCanceledException)
                {
                    Report(progress, "Node", ChainStepStatus.Failed, ex.Message);
                    throw new ChainException("node", ex);
                }
            }
        }

        // forward proxy — unless the skipped shape (socks5 + forwardProxy.enabled=false, or the
        // http mode): the applications point at the external endpoint and there is no local
        // listener to start (the rail has no Proxy stage either)
        if (!_skipProxy)
        {
            try
            {
                proxy.EnsureOwnedOrFree();
            }
            catch (Exception ex) when (ex is not ChainException and not OperationCanceledException)
            {
                Report(progress, "Proxy", ChainStepStatus.Failed, ex.Message);
                throw new ChainException("proxy", ex);
            }

            if (proxy.IsRunning)
            {
                Report(progress, "Proxy", ChainStepStatus.Skipped, "already running");
            }
            else
            {
                Report(progress, "Proxy", ChainStepStatus.Active, "starting listener");
                raised?.MarkProxy();
                try
                {
                    await proxy.StartAsync(ct);
                    Report(progress, "Proxy", ChainStepStatus.Done, "listening");
                }
                catch (Exception ex) when (ex is not ChainException and not OperationCanceledException)
                {
                    Report(progress, "Proxy", ChainStepStatus.Failed, ex.Message);
                    throw new ChainException("proxy", ex);
                }
            }
        }

        // health: CONNECT-roundtrip through the whole path; every attempt is capped by the
        // remaining budget, so the phase ends at the deadline instead of a probe-timeout past it
        Report(progress, "Health", ChainStepStatus.Active, "CONNECT-roundtrip");
        if (await PollUntilAsync(
                healthCheck, ct, "chain: CONNECT-roundtrip not passing yet, retrying in 1 s"))
        {
            Report(progress, "Health", ChainStepStatus.Done, "chain is alive");
            log.Info("chain: fully up");
            chainRaised?.Invoke();
            return;
        }

        Report(progress, "Health", ChainStepStatus.Failed, "CONNECT failed");
        throw new ChainException("health", new IOException("chain is up but CONNECT-roundtrip failed"));
    }

    /// <summary>
    /// External-upstream egress (socks5/http): the provided upstream must carry a live CONNECT
    /// before anything else comes up. Polls like the health phase, so a slow upstream ends at
    /// the deadline.
    /// </summary>
    private async Task EnsureEgressAsync(IProgress<ChainStep>? progress, CancellationToken ct)
    {
        Report(progress, "Egress", ChainStepStatus.Active, "checking egress");
        if (await PollUntilAsync(
                _upstreamCheck, ct, "chain: egress check not passing yet, retrying in 1 s"))
        {
            Report(progress, "Egress", ChainStepStatus.Done, "egress is alive");
            return;
        }

        Report(progress, "Egress", ChainStepStatus.Failed, "egress check failed");
        var kind = config.EffectiveMode == ChainMode.Http ? "HTTP" : "SOCKS5";
        throw new ChainException("egress", new IOException($"the provided {kind} upstream does not pass the CONNECT check"));
    }

    /// <summary>
    /// Polls a probe until it succeeds or the health budget runs out. Each attempt is capped by the
    /// remaining budget; the delay between attempts never runs past the deadline and the last
    /// failed attempt returns at once instead of waiting an extra interval.
    /// </summary>
    private async Task<bool> PollUntilAsync(
        Func<CancellationToken, Task<bool>> attempt,
        CancellationToken ct,
        string retryLogMessage)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(config.HealthWaitSeconds);
        while (true)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return false;
            }

            bool alive;
            using (var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                attemptCts.CancelAfter(remaining);
                try
                {
                    alive = await attempt(attemptCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // the attempt's own deadline (or the check's internal one) fired while the
                    // caller still waits: "not reachable yet", never the caller's cancellation
                    alive = false;
                }
            }

            if (alive)
            {
                return true;
            }

            remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return false;
            }

            log.Debug(retryLogMessage);
            await Task.Delay(remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1), ct);
        }
    }

    /// <summary>
    /// raised - the links the bring-up being rolled back started itself: only those are stopped
    /// (null - every link). The chain-stopped hook runs only when nothing of ours is left running
    /// afterwards, because the idle stopper belongs to a chain that is still partly up.
    /// </summary>
    private async Task StopCoreAsync(IProgress<ChainStep>? progress, CancellationToken ct, ChainRaisedLinks? raised = null)
    {
        var stopProxy = raised is null || raised.Proxy;
        var stopNode = raised is null || raised.Node;
        var stopDaemon = raised is null || raised.Daemon;
        var stopKeeper = raised is null || raised.Keeper;

        // every step runs even when an earlier one failed: a daemon that refuses to die must not
        // leave the keeper (and a still-listening proxy) behind; the failures are raised at the end.
        // The stop links run with no token on purpose: a stop runs to the end even on a cancelled
        // token (a cancelled stop must still leave no daemon and no idle stoppers), so the links
        // must not observe the caller's cancellation — only the wait for the semaphore above does.
        var failures = new List<(string Component, Exception Error)>();

        // the skipped shape has no local proxy to stop; the external upstream is not ours
        if (!_skipProxy && stopProxy)
        {
            Report(progress, "Proxy", ChainStepStatus.Active, "stopping");
            try
            {
                await proxy.StopAsync();
                Report(progress, "Proxy", ChainStepStatus.Done, "stopped");
            }
            catch (Exception ex)
            {
                Report(progress, "Proxy", ChainStepStatus.Failed, ex.Message);
                failures.Add(("proxy", ex));
            }
        }

        // external-upstream egress: the external upstream is not ours — nothing to bring down past the proxy
        if (!_external)
        {
            if (stopNode)
            {
                // liveness is the daemon's pipe: a down against a dead daemon exits non-zero and
                // would turn an already-stopped chain into a failure
                if (!daemon.IsProcessAlive)
                {
                    Report(progress, "Node", ChainStepStatus.Skipped, "the daemon is not running");
                }
                else
                {
                    Report(progress, "Node", ChainStepStatus.Active, "tailscale down");
                    try
                    {
                        var down = await cli.DownAsync(CancellationToken.None);
                        if (down.Ok)
                        {
                            Report(progress, "Node", ChainStepStatus.Done, "down");
                        }
                        else if (!daemon.IsProcessAlive)
                        {
                            // the daemon went away while the down ran: nothing is left to down
                            Report(progress, "Node", ChainStepStatus.Skipped, "the daemon is gone");
                            log.Info($"chain: down reported exit {down.ExitCode}, the daemon is gone - nothing to down");
                        }
                        else
                        {
                            // a failed down is a stop failure like a failed kill: the node is not down
                            // while the caller is told it went down; the daemon kill still runs
                            Report(progress, "Node", ChainStepStatus.Failed, $"exit {down.ExitCode}");
                            log.Warn($"chain: down failed (exit {down.ExitCode}): {down.Output}");
                            failures.Add(("node", new IOException($"tailscale down failed (exit {down.ExitCode}): {down.Output}")));
                        }
                    }
                    catch (Exception ex)
                    {
                        Report(progress, "Node", ChainStepStatus.Failed, ex.Message);
                        log.Warn($"chain: down failed: {ex.Message}");
                        failures.Add(("node", ex));
                    }
                }
            }

            if (stopDaemon)
            {
                Report(progress, "Daemon", ChainStepStatus.Active, "stopping");
                try
                {
                    await daemon.KillAsync(CancellationToken.None);
                    Report(progress, "Daemon", ChainStepStatus.Done, "stopped");
                }
                catch (Exception ex)
                {
                    Report(progress, "Daemon", ChainStepStatus.Failed, ex.Message);
                    failures.Add(("daemon", ex));
                }
            }

            if (stopKeeper)
            {
                Report(progress, "Keeper", ChainStepStatus.Active, "stopping");
                try
                {
                    await keeper.KillAsync(CancellationToken.None);
                    Report(progress, "Keeper", ChainStepStatus.Done, "stopped");
                }
                catch (Exception ex)
                {
                    Report(progress, "Keeper", ChainStepStatus.Failed, ex.Message);
                    failures.Add(("keeper", ex));
                }
            }
        }

        // a full stop whose every step succeeded ends the whole chain even when the proxy port is
        // still held — the proxy step already decided that holder is not ours (a foreign process,
        // an elevated owner, a worker that would not die) and warned about it. A rollback leaves
        // the links that were up before the bring-up; it, and a stop with a failed step, end the
        // whole chain only when nothing of ours is running any more
        var wholeChain = (raised is null && failures.Count == 0) || NothingOfOursRunning();
        log.Info(failures.Count == 0
            ? wholeChain
                ? "chain: stopped"
                : "chain: stopped the links this operation raised, the links that were up before are left running"
            : "chain: stop finished with failures");

        // the idle stopper exists only over a live chain: the stop is its end too. Its own token
        // is not trusted here — a cancelled chain stop must still take the stoppers down. The hook
        // follows the end state, not the absence of step failures: a failed step that left nothing
        // of ours running must not leave a stopper over a chain that is down.
        if (wholeChain && chainStopped is not null)
        {
            try
            {
                await chainStopped(CancellationToken.None);
            }
            catch (Exception ex) when (failures.Count > 0)
            {
                // the step failure is what the caller acts on (the stopper's failure count, the
                // card's message); a failing hook must not replace it
                log.Warn($"chain: stop: the chain-stopped hook failed too: {ex.Message}");
            }
        }

        if (failures.Count > 0)
        {
            foreach (var (component, error) in failures.Skip(1))
            {
                log.Warn($"chain: stop: {component} failed too: {error.Message}");
            }

            throw new ChainException(failures[0].Component, failures[0].Error);
        }
    }

    /// <summary>
    /// The local links of this shape are all down (the external upstream is not ours). The
    /// daemon's liveness is its pipe: a foreign process on the daemon port is not ours either.
    /// </summary>
    private bool NothingOfOursRunning() =>
        (_skipProxy || !proxy.IsOwned)
        && (_external || (!keeper.IsRunning && !daemon.IsProcessAlive));

    /// <summary>
    /// NoState is "not known yet", not "no login": a daemon killed without a `down` connects by
    /// itself on the next start and stays there until the control server sends the network map,
    /// which may take tens of seconds. A login started meanwhile would throw away a valid key.
    /// Returns the first state that says something.
    /// </summary>
    private async Task<string> WaitForNodeStateAsync(IProgress<ChainStep>? progress, CancellationToken ct)
    {
        Report(progress, "Node", ChainStepStatus.Active, "connecting — waiting for the tailnet control server");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(config.Tailscale.UpTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(NodeStatePoll, ct);
            if (await cli.GetBackendStateAsync(ct) is { } state and not "NoState")
            {
                return state;
            }
        }

        throw new IOException(
            $"the tailnet control server did not answer within {config.Tailscale.UpTimeoutSeconds} s — try again later");
    }

    private static readonly TimeSpan NodeStatePoll = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// The interactive login of a node that has none: `tailscale login` waits while the user
    /// finishes the authentication in the browser; the auth URL rides the progress as soon as it
    /// appears. The control server: chain.tailscale.loginServer, or — when empty — the one the
    /// machine's system-wide tailscale uses (read from its prefs; a silent system daemon leaves
    /// the default). The node key lands in the statedir — the login is one-time.
    /// </summary>
    private async Task LoginNodeAsync(IProgress<ChainStep>? progress, CancellationToken ct)
    {
        var loginServer = !string.IsNullOrWhiteSpace(config.Tailscale.LoginServer)
            ? config.Tailscale.LoginServer
            : await _systemControlUrl(ct);

        Report(progress, "Node", ChainStepStatus.Active, "node is not logged in — waiting for authentication");
        var login = await cli.LoginAsync(loginServer, url => Report(
            progress, "Node", ChainStepStatus.Active,
            $"open this address to authenticate: {url}",
            authUrl: url), ct);
        if (!login.Ok)
        {
            throw new IOException($"login failed: {login.Output}");
        }

        var state = await cli.GetBackendStateAsync(ct);
        if (state == "NeedsMachineAuth")
        {
            Report(progress, "Node", ChainStepStatus.Active,
                "authenticated — waiting for the tailnet's device approval");
        }
    }

    /// <summary>
    /// The control server `up` has to mention: tailscale rejects an up that leaves out a
    /// non-default control server the node is bound to ("requires mentioning all non-default
    /// flags"). chain.tailscale.loginServer when set; otherwise the node's own current ControlURL
    /// (the login may have picked the system tailscale's one), and — when the node does not say —
    /// the system tailscale's control server, the same guess the login makes.
    /// </summary>
    private async Task<string?> ResolveUpControlUrlAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(config.Tailscale.LoginServer))
        {
            return config.Tailscale.LoginServer;
        }

        return await cli.GetControlUrlAsync(ct) ?? await _systemControlUrl(ct);
    }

    /// <summary>A step into the UI/CLI progress; also a Debug line to the log (the full bring-up picture).</summary>
    private void Report(IProgress<ChainStep>? progress, string component, ChainStepStatus status, string detail, bool needsUac = false, string? authUrl = null)
    {
        // the one-time login URL carries a short-lived token: the progress keeps it for the UI/CLI,
        // the log gets only the redacted line
        var logged = authUrl is null ? detail : "open this address to authenticate: <redacted>";
        log.Debug($"chain: {component}: {status.ToString().ToLowerInvariant()}: {logged}");
        progress?.Report(new ChainStep(component, status, detail, needsUac, authUrl));
    }
}

/// <summary>Error of a specific chain link (for clear UI/CLI messages).</summary>
public sealed class ChainException(string component, Exception inner) : Exception($"chain: {component}: {inner.Message}", inner)
{
    /// <summary>The link that failed ("egress", "daemon", "proxy", "health", ...): the UI names the frequent causes by it.</summary>
    public string Component => component;
}
