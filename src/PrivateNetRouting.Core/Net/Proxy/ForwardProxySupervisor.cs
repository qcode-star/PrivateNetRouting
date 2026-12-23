using System.Diagnostics;
using System.Management;
using System.Net;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.Net.Socks;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Core.Net.Proxy;

/// <summary>
/// A wrapper over ForwardProxyService that decides where the listener lives: in this process or
/// in a separate detached worker (forwardProxy.detached,
/// the proxy outlives the exit of the command/GUI that started it). The port is a single resource:
/// a busy port is never bound by a second instance (whosever it is), the shutdown kills only a
/// worker identified by its command line, a foreign owner is not touched (warning in the log).
/// Liveness for the chain is the port: whoever asks (GUI, pnr), the answer is the same.
/// In the skipped shapes (the http mode, or socks5 + forwardProxy.enabled=false) there is no
/// local proxy at all: the supervisor becomes an honest no-op — never running, nothing to
/// start/stop/detach.
/// </summary>
public sealed class ForwardProxySupervisor(
    ForwardProxyConfig config,
    IForwardProxyInstance? inner,
    IPortProbe ports,
    ITcpConnectionTable tcpTable,
    IProcessFinder processes,
    FileLog log,
    Func<string, string?, string, int?>? spawnWorker = null,
    Action<int>? killProcess = null,
    Func<string?>? currentExePath = null,
    bool skipped = false,
    string? skippedReason = null,
    IProxyStopChannel? stopChannel = null,
    Func<int, bool>? processAlive = null,
    ProfileContext? profile = null) : IProxyControl, IProxyStatistics
{
    /// <summary>Marker of the detached worker in the command line; the same marker identifies the worker on shutdown.</summary>
    public const string WorkerMarker = "--proxy-worker";

    private readonly ProfileContext _profile = profile ?? ProfileContext.Default;

    private readonly Func<string, string?, string, int?> _spawnWorker =
        spawnWorker ?? SpawnWorkerProcess;

    private readonly Action<int> _killProcess =
        killProcess ?? KillProcessTree;

    /// <summary>The wrapper process is represented by its PID only: the handle is closed right away.</summary>
    private static int? SpawnWorkerProcess(string commandLine, string? stdoutPath, string stderrPath)
    {
        using var started = ProcessOps.StartViaCmd(commandLine, stdoutPath, stderrPath);
        return started?.Id ?? 0;
    }

    private static void KillProcessTree(int pid)
    {
        using var process = Process.GetProcessById(pid);
        process.Kill(entireProcessTree: true);
    }

    /// <summary>Whether the spawned process (the cmd wrapper, which lives as long as the worker does) still runs.</summary>
    private readonly Func<int, bool> _processAlive = processAlive ?? IsProcessAlive;

    private readonly Func<string?> _currentExePath =
        currentExePath ?? (() => Environment.ProcessPath);

    private int Port => Socks5Client.ParseEndPoint(config.Listen).Port;

    public bool IsRunning => !skipped && (inner!.IsRunning || ports.IsListening(Port));

    /// <summary>
    /// Liveness restricted to this profile: an in-process listener of its own (of this process or
    /// of another one, e.g. its GUI seen from `pnr`) or its own detached worker. The default
    /// profile also counts a holder that cannot be identified (see <see cref="IdentifyHolder"/>).
    /// </summary>
    public bool IsOwned =>
        !skipped
        && (inner!.IsRunning || (ports.IsListening(Port) && MayBeAdopted(IdentifyHolder())));

    /// <summary>
    /// Refuses a port held by another process before a bring-up treats it as already running; a
    /// free port and this profile's own listener pass. The same rule guards a direct start.
    /// </summary>
    public void EnsureOwnedOrFree()
    {
        if (skipped || inner!.IsRunning || !ports.IsListening(Port))
        {
            return;
        }

        // another proxy on our port would silently route this profile's clients through the wrong chain
        var holder = IdentifyHolder();
        if (!MayBeAdopted(holder))
        {
            var advice = _profile.IsDefault
                ? "stop that process or set another forwardProxy.listen"
                : $"give profile '{_profile.Name}' its own forwardProxy.listen";
            throw new PortTakenException(
                Port,
                $"port {Port} is already listening and belongs to another process ({DescribeOwners()}); {advice}");
        }

        if (holder == Holder.Unknown)
        {
            log.Warn($"forward-proxy: cannot read the command line of the process holding port {Port} "
                + $"({DescribeOwners()}) — assuming it is this profile's proxy");
        }
    }

    /// <summary>
    /// Only the default profile reuses a holder it cannot identify: it may be its own proxy started
    /// with higher rights. A named profile adopts nothing but a listener proven to be its own.
    /// </summary>
    private bool MayBeAdopted(Holder holder) =>
        holder == Holder.Ours || (holder == Holder.Unknown && _profile.IsDefault);

    /// <summary>The listeners of the port in the address family this proxy listens on.</summary>
    private IReadOnlyList<TcpListenerEntry> Listeners() =>
        tcpTable.GetListeners(Port, Socks5Client.ParseEndPoint(config.Listen).Address.AddressFamily);

    /// <summary>The in-process service only: a listener held by a worker or another process is not this one.</summary>
    public bool IsRunningInThisProcess => !skipped && inner!.IsRunning;

    public IReadOnlyList<string> ListenerEndpoints =>
        skipped
            ? []
            : inner!.IsRunning
                ? inner.ListenerEndpoints
                : Listeners()
                    .Select(entry => new IPEndPoint(entry.Address, entry.Port).ToString())
                    .ToList();

    public bool CountersAreLocal => skipped || inner!.IsRunning || !ports.IsListening(Port);

    public int ActiveConnections => skipped ? 0 : inner!.ActiveConnections;

    public long TotalConnections => skipped ? 0 : inner!.TotalConnections;

    public long FailedConnections => skipped ? 0 : inner!.FailedConnections;

    /// <summary>
    /// Serializes the lifecycle operations of this supervisor — start, detach, stop and a stop
    /// requested by another process through the channel (it arrives on a thread-pool thread at
    /// any moment). None of them calls another while holding it, so it is never re-entered.
    /// </summary>
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    /// <summary>Bumped with every stop-request listener; a request queued for an older listener is stale.</summary>
    private int _listenerGeneration;

    public async Task StartAsync(CancellationToken ct)
    {
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StartLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StartLockedAsync(CancellationToken ct)
    {
        if (skipped)
        {
            log.Info(SkippedMessage);
            return;
        }

        if (inner!.IsRunning)
        {
            return;
        }

        if (ports.IsListening(Port))
        {
            EnsureOwnedOrFree();
            log.Info($"forward-proxy: port {Port} is already listening — reusing the running owner ({DescribeOwners()})");
            return;
        }

        if (config.Detached)
        {
            await StartWorkerAsync(ct).ConfigureAwait(false);
            return;
        }

        await inner.StartAsync(ct).ConfigureAwait(false);
        StartListeningForStopRequests();
    }

    private IDisposable? _stopListener;

    /// <summary>
    /// An in-process listener can be stopped only from inside this process, but the idle stopper
    /// is a separate process: it asks through the stop channel (see StopAsync) and this process
    /// stops its own listener.
    /// </summary>
    private void StartListeningForStopRequests()
    {
        StopListeningForStopRequests();
        var generation = ++_listenerGeneration;
        _stopListener = stopChannel?.Listen(_profile, Port, () => HandleStopRequestAsync(generation));
    }

    private void StopListeningForStopRequests()
    {
        _stopListener?.Dispose();
        _stopListener = null;
    }

    private async Task HandleStopRequestAsync(int generation)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generation != _listenerGeneration || _stopListener is null || !inner!.IsRunning)
            {
                // a stop, a detach or a restart ran first: the request was meant for a listener
                // that is gone, and must not take down the one started after it
                log.Debug("forward-proxy: a stale stop request ignored");
                return;
            }

            log.Info("forward-proxy: another process (the idle stopper) asked this one to stop its listener");
            StopListeningForStopRequests();
            await inner!.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.Warn($"forward-proxy: stopping the listener on request failed: {ex.Message}");
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Bring-up of the detached worker (the same executable with the marker, via cmd with file redirection) and waiting for its listener.</summary>
    private async Task StartWorkerAsync(CancellationToken ct)
    {
        var exe = _currentExePath()
            ?? throw new IOException("cannot resolve the current executable path to spawn the proxy worker");
        var workerErrorLog = Path.Combine(
            Path.GetDirectoryName(log.FilePath) ?? AppContext.BaseDirectory,
            "forward-proxy.err.log");
        // (command line, stdout -> NUL, stderr)
        // the worker listens where this supervisor waits (and where the clients were pointed):
        // its own read of the config on disk may have been edited since this process started
        var listen = Socks5Client.ParseEndPoint(config.Listen);
        var profileArgument = _profile.IsDefault ? "" : $" {AppProfile.Option} {_profile.Name}";
        var pid = _spawnWorker(
            $"{ProcessOps.Quote(exe)} {WorkerMarker} {ProxyWorker.ListenOption} {listen}{profileArgument}",
            null,
            workerErrorLog);
        log.Info($"forward-proxy: worker spawned via cmd, pid={pid}");

        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(config.WorkerStartWaitSeconds);
            while (DateTime.UtcNow < deadline)
            {
                if (ports.IsListening(Port))
                {
                    // another program may have taken the port while the worker was starting; a
                    // holder that cannot be identified is the normal case, not a refusal
                    if (IdentifyHolder() == Holder.Foreign)
                    {
                        throw new IOException($"port {Port} was taken by another program ({DescribeOwners()}) while the proxy worker was starting");
                    }

                    log.Info("forward-proxy: worker is listening");
                    return;
                }

                ct.ThrowIfCancellationRequested();
                if (pid is > 0 && !_processAlive(pid.Value))
                {
                    // a config error or a busy port: waiting out the deadline would only delay the bad news
                    throw new IOException($"proxy worker exited before it started listening; log: {workerErrorLog}");
                }

                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            KillSpawnedWorker(pid, ex is OperationCanceledException ? "the start was cancelled" : "the start failed");
            throw;
        }

        KillSpawnedWorker(pid, $"it did not start listening within {config.WorkerStartWaitSeconds}s");
        throw new IOException($"proxy worker did not start listening within {config.WorkerStartWaitSeconds}s; log: {workerErrorLog}");
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// A worker whose start was abandoned (timeout, cancellation) must not bind the port later,
    /// behind the back of a bring-up that already reported its failure. The spawned process is the
    /// cmd wrapper, so the whole tree goes.
    /// </summary>
    private void KillSpawnedWorker(int? pid, string reason)
    {
        if (pid is not > 0)
        {
            return;
        }

        try
        {
            _killProcess(pid.Value);
            log.Warn($"forward-proxy: killed the spawned worker pid={pid} — {reason}");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or AggregateException)
        {
            // already gone (it exited on its own, e.g. on a busy port or a config error)
            log.Debug($"forward-proxy: spawned worker pid={pid} was not killed: {ex.Message}");
        }
    }

    /// <summary>
    /// Hands the listener over to a detached worker so it survives this process's exit (the tray
    /// "Exit" with the chain kept): the in-process instance is stopped and a worker takes the port,
    /// so clients see only a short gap. A listener already held by our worker — or by anyone else —
    /// is left as it is. In the skipped shape there is nothing of ours on the port — a no-op.
    /// </summary>
    public async Task DetachAsync(CancellationToken ct)
    {
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DetachLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task DetachLockedAsync(CancellationToken ct)
    {
        if (skipped)
        {
            log.Info(SkippedMessage);
            return;
        }

        if (!inner!.IsRunning)
        {
            if (ports.IsListening(Port))
            {
                log.Info($"forward-proxy: detach not needed — the port is held by {DescribeOwners()}");
            }

            return;
        }

        log.Info("forward-proxy: handing the listener over to a detached worker");
        StopListeningForStopRequests();
        await inner.StopAsync().ConfigureAwait(false);
        try
        {
            await StartWorkerAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // the handover failed (spawn error, timeout, cancellation): the process is still alive
            // and must not be left without a proxy — bring the in-process listener back before rethrowing
            log.Warn("forward-proxy: handover to a detached worker failed — restoring the in-process listener");
            try
            {
                await inner.StartAsync(CancellationToken.None).ConfigureAwait(false);
                StartListeningForStopRequests();
                log.Info("forward-proxy: in-process listener restored");
            }
            catch (Exception restoreEx)
            {
                log.Error($"forward-proxy: cannot restore the in-process listener after the failed handover: {restoreEx.Message}");
            }

            throw;
        }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopLockedAsync()
    {
        if (skipped)
        {
            return; // the skipped shape has no local proxy: nothing of ours is on the port
        }

        if (inner!.IsRunning)
        {
            StopListeningForStopRequests();
            await inner.StopAsync().ConfigureAwait(false);
            return;
        }

        var owners = Listeners();
        if (owners.Count == 0)
        {
            return;
        }

        var workerPids = owners.Select(owner => owner.ProcessId).Distinct().Where(IsOurWorker).ToList();
        if (workerPids.Count == 0)
        {
            if (RequestOwnerStop())
            {
                // an in-process owner of ours (the GUI in the tray, a foreground pnr proxy)
                log.Info($"forward-proxy: port {Port} is held by {DescribeOwners(owners)} — asked it to stop its listener");
                await WaitForPortReleaseAsync("in-process owner stopped").ConfigureAwait(false);
                return;
            }

            log.Warn($"forward-proxy: port {Port} is held by {DescribeOwners(owners)} — not our worker, leaving it running");
            return;
        }

        foreach (var pid in workerPids)
        {
            try
            {
                _killProcess(pid);
                log.Info($"forward-proxy: killed worker pid={pid}");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                or System.ComponentModel.Win32Exception or AggregateException)
            {
                log.Warn($"forward-proxy: failed to kill worker pid={pid}: {ex.Message}");
            }
        }

        await WaitForPortReleaseAsync("worker stopped").ConfigureAwait(false);
    }

    /// <summary>
    /// Asks an in-process owner of ours through the channel. An owner this process may not signal
    /// (an elevated one: opening its event is ACCESS_DENIED) is not ours to stop — it is treated
    /// as the foreign owner it looks like from here, and the stop goes on.
    /// </summary>
    private bool RequestOwnerStop()
    {
        if (stopChannel is null)
        {
            return false;
        }

        try
        {
            return stopChannel.Request(_profile, Port);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            log.Debug($"forward-proxy: the stop channel of port {Port} cannot be signalled: {ex.Message}");
            return false;
        }
    }

    private async Task WaitForPortReleaseAsync(string stoppedMessage)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(config.WorkerStopWaitSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (!ports.IsListening(Port))
            {
                log.Info($"forward-proxy: {stoppedMessage}, port released");
                return;
            }

            await Task.Delay(250).ConfigureAwait(false);
        }

        log.Warn($"forward-proxy: port {Port} is still listening {config.WorkerStopWaitSeconds}s after the stop was requested");
    }

    /// <summary>Who holds our port, as far as this process can tell.</summary>
    private enum Holder
    {
        Ours,
        Foreign,
        Unknown,
    }

    /// <summary>
    /// A listener on our port held by THIS profile: an in-process owner in another process (the
    /// profile's GUI, a foreground `pnr proxy`) answers on the profile's stop channel, a detached
    /// worker carries the matching <c>--profile</c> in its command line (the default profile's
    /// worker carries none). Foreign only when a holder's command line was read and is neither.
    /// </summary>
    private Holder IdentifyHolder()
    {
        if (HasInProcessOwner())
        {
            return Holder.Ours;
        }

        var holders = Listeners()
            .Select(entry => entry.ProcessId)
            .Distinct()
            .Select(Identify)
            .ToList();
        return holders.Contains(Holder.Ours) ? Holder.Ours
            : holders.Contains(Holder.Foreign) ? Holder.Foreign
            : Holder.Unknown;
    }

    private bool HasInProcessOwner()
    {
        try
        {
            return stopChannel?.HasOwner(_profile, Port) == true;
        }
        catch (IOException ex)
        {
            log.Debug($"forward-proxy: the stop channel of port {Port} cannot be probed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Our worker: the port owner's command line contains the marker and names this profile. The
    /// CommandLine of an elevated process is not visible to a non-elevated reader (WMI, Win11
    /// 24H2+) — then the worker is not identified and not killed, and the chain shutdown honestly
    /// warns about it in the log.
    /// </summary>
    private bool IsOurWorker(int pid) => Identify(pid) == Holder.Ours;

    private Holder Identify(int pid)
    {
        try
        {
            var commandLine = processes.FindById(pid)?.CommandLine;
            if (string.IsNullOrEmpty(commandLine))
            {
                return Holder.Unknown;
            }

            if (!commandLine.Contains(WorkerMarker, StringComparison.Ordinal))
            {
                return Holder.Foreign;
            }

            var owner = AppProfile.NameFromArguments(ProcessMatch.SplitArguments(commandLine))
                ?? AppProfile.DefaultName;
            return string.Equals(owner, _profile.Name, StringComparison.OrdinalIgnoreCase)
                ? Holder.Ours
                : Holder.Foreign;
        }
        catch (Exception ex) when (ex is ManagementException or IOException or InvalidOperationException)
        {
            return Holder.Unknown;
        }
    }

    private string DescribeOwners() => DescribeOwners(Listeners());

    private string SkippedMessage => skippedReason ?? "forward-proxy: skipped — no local proxy runs in this shape";

    private static string DescribeOwners(IReadOnlyList<TcpListenerEntry> owners) =>
        string.Join(", ", owners
            .GroupBy(owner => owner.ProcessId)
            .Select(group => $"{group.First().ProcessName ?? "unknown"}({group.Key})"));
}
