using System.IO.Pipes;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.Net.Socks;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Core.Chain;

public interface ISidecarDaemon
{
    bool IsHttpListening { get; }

    bool IsProcessAlive { get; }

    /// <summary>Idempotent start: already alive — skip; stale — kill; start and wait for the listener.</summary>
    Task EnsureStartedAsync(IProgress<string>? progress, CancellationToken ct);

    /// <summary>Kills the daemon processes (elevated or direct, by chain.tailscale.elevation).</summary>
    Task KillAsync(CancellationToken ct);

    /// <summary>Whether starting the daemon now goes through the elevated helper (a UAC prompt is possible).</summary>
    bool StartNeedsUac();
}

/// <summary>
/// Userspace-tailscaled (a second daemon next to the system service): no TUN, no routes
/// or DNS in the OS. On tailscale 1.104.1+ the daemon pipe no longer names Administrators as
/// its owner, so a non-elevated start works with --windows-mode=dev (the pipe is owned by the
/// current user); older builds cannot create the pipe and are started through the elevated
/// runas copy. chain.tailscale.elevation picks: auto (by the daemon version) / never / always;
/// the modes are version-locked — a 1.104.1+ daemon refuses a custom socket without the dev
/// flag even elevated, and an older daemon refuses to listen without elevation.
/// </summary>
public sealed class SidecarDaemon(
    ChainTailscaleConfig config,
    IPortProbe ports,
    IProcessFinder processes,
    FileLog log,
    ElevatedRunner elevated,
    ITailscaleVersionProbe versionProbe) : ISidecarDaemon
{
    /// <summary>The first tailscale whose daemon pipe a non-elevated process can create (the SDDL owner fix).</summary>
    internal static readonly Version MinNonElevatedVersion = new(1, 104, 1);

    private int HttpPort => Socks5Client.ParseEndPoint(config.HttpListen).Port;

    public bool IsHttpListening => ports.IsListening(HttpPort);

    /// <summary>
    /// Daemon liveness = responsiveness of its named pipe. For an elevated daemon
    /// (chain.tailscale.elevation=always, or an old tailscale in auto) the command line is not visible
    /// to a non-elevated WMI reader (Windows 11 24H2+ returns an empty CommandLine), so identifying
    /// "our" processes by statedir in the cmdline does not work for status; the pipe with our name,
    /// though, can only be held by a daemon started with our --socket (the Tailscale system
    /// service has its own). A stop in the elevated mode still kills processes by searching the
    /// cmdline — from an elevated context command lines are visible.
    /// </summary>
    public bool IsProcessAlive => ProbePipe(config.Socket, TimeSpan.FromMilliseconds(500));

    internal static bool ProbePipe(string socketPath, TimeSpan timeout)
    {
        const string prefix = @"\\.\pipe\";
        if (!socketPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            using var client = new NamedPipeClientStream(".", socketPath[prefix.Length..], PipeDirection.Out);
            client.Connect((int)timeout.TotalMilliseconds);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true; // the pipe is there, this user just may not open it
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ArgumentException)
        {
            return false;
        }
    }

    public async Task EnsureStartedAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var viaHelper = NeedsElevation();
        if (IsHttpListening && IsProcessAlive)
        {
            log.Debug("daemon: already listening, skipping");
            return;
        }

        if (IsProcessAlive && !IsHttpListening)
        {
            progress?.Report("daemon: stale process without listener, killing it");
            await KillAsync(ct);
        }

        // a daemon that is alive but lost its pipe is recognized by its command line only: kill our
        // processes for this state/socket before judging the port or starting a second one (an
        // elevated one hides its command line from here - the elevated start clears it itself)
        var killed = KillOurProcesses(config, processes, log);
        if (killed > 0)
        {
            progress?.Report($"daemon: killed {killed} stale process(es) without a live pipe");
            var releaseDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (DateTime.UtcNow < releaseDeadline && IsHttpListening)
            {
                await Task.Delay(200, ct);
            }
        }

        if (IsHttpListening && !IsProcessAlive)
        {
            // a foreign listener on our port: we must not start
            throw new IOException(
                $"port {HttpPort} is already held by a foreign process (chain daemon not found) — see chain.tailscale.httpListen");
        }

        progress?.Report(viaHelper ? "daemon: starting tailscaled (confirm UAC)" : "daemon: starting tailscaled");
        if (viaHelper)
        {
            var result = await elevated.RunAsync(ElevatedChainCommands.StartDaemon, ct);
            if (!result.Ok)
            {
                throw new IOException($"daemon failed to start: {result.Detail}");
            }
        }
        else
        {
            StartProcess(devMode: true);
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(config.DaemonWaitSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (IsHttpListening)
            {
                log.Info("daemon: listener is up");
                return;
            }

            await Task.Delay(500, ct);
        }

        throw new IOException(
            $"daemon listener did not come up within {config.DaemonWaitSeconds}s; log: {Path.Combine(config.StateDir, "daemon.err.log")}"
            + " (a non-elevated start needs tailscale 1.104.1+ — see chain.tailscale.elevation)");
    }

    /// <summary>
    /// Direct launch of the daemon process (the context already has the rights it needs).
    /// devMode adds --windows-mode=dev — the non-elevated listen of tailscale 1.104.1+; older
    /// builds do not know the flag, their elevated start goes without it.
    /// </summary>
    public void StartProcess(bool devMode)
    {
        var commandLine = BuildStartCommandLine(config, devMode);
        Directory.CreateDirectory(config.StateDir);
        using var started = ProcessOps.StartViaCmd(
            commandLine,
            stdoutPath: Path.Combine(config.StateDir, "daemon.out.log"),
            stderrPath: Path.Combine(config.StateDir, "daemon.err.log"));
        log.Info($"daemon: started via cmd, pid={started?.Id}");
    }

    /// <summary>
    /// The cmd.exe line of the direct daemon start. Every config value entering it is re-checked:
    /// cmd interprets the line itself and the user config is writable — AppConfigValidator reports
    /// these shapes up front, this guard holds even for a section built in memory.
    /// </summary>
    internal static string BuildStartCommandLine(ChainTailscaleConfig config, bool devMode)
    {
        var tailscaled = CommandLineSafety.RequireInert("chain.tailscale.tailscaledPath", config.TailscaledPath);
        CommandLineSafety.RequireInert("chain.tailscale.stateDir", config.StateDir);
        CommandLineSafety.RequireInert("chain.tailscale.socksListen", config.SocksListen);
        CommandLineSafety.RequireInert("chain.tailscale.httpListen", config.HttpListen);
        var socket = CommandLineSafety.RequirePipePath("chain.tailscale.socket", config.Socket);

        var arguments = new List<string> { "--tun=userspace-networking" };
        if (devMode)
        {
            arguments.Add("--windows-mode=dev");
        }

        arguments.Add(ProcessOps.Quote($"--statedir={StateDirArgument(config)}"));
        arguments.Add(ProcessOps.Quote($"--socket={socket}"));
        arguments.Add("--port=0");
        arguments.Add($"--socks5-server={config.SocksListen}");
        arguments.Add($"--outbound-http-proxy-listen={config.HttpListen}");
        return $"{ProcessOps.Quote(tailscaled)} {string.Join(' ', arguments)}";
    }

    public async Task KillAsync(CancellationToken ct)
    {
        if (NeedsElevation())
        {
            // liveness is the pipe (an elevated daemon hides its command line from this reader):
            // with no daemon answering there is nothing to stop, and a UAC prompt for an already
            // stopped chain — declinable into a "failed" stop — helps nobody. A hung daemon that
            // lost its pipe is left to the stale kill of the next start
            if (!IsProcessAlive)
            {
                log.Info("daemon: the pipe does not answer - nothing to stop, the elevated stop is skipped");
                return;
            }

            var result = await elevated.RunAsync(ElevatedChainCommands.StopChain, ct);
            if (!result.Ok)
            {
                throw new IOException($"failed to stop daemon: {result.Detail}");
            }

            var verifyDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (DateTime.UtcNow < verifyDeadline && IsProcessAlive)
            {
                await Task.Delay(200, ct);
            }

            if (IsProcessAlive)
            {
                throw new IOException("daemon is still alive after the elevated stop (the pipe still answers)");
            }

            return;
        }

        KillDaemonProcesses(config, processes, log);
        // liveness by the daemon's own pipe only: a foreign process holding our port is a bare
        // probe result, not a sign of a surviving daemon, and must not fail the stop
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (DateTime.UtcNow < deadline && IsProcessAlive)
        {
            await Task.Delay(200, ct);
        }

        if (IsProcessAlive)
        {
            throw new IOException(
                "daemon is still alive after a direct kill — it is probably elevated (left from a previous elevated run); stop it once from an elevated context (e.g. \"pnr chain down\" in an admin console)");
        }

        if (IsHttpListening)
        {
            log.Warn($"daemon: port {HttpPort} is still held by a foreign process; not ours — see chain.tailscale.httpListen");
        }
    }

    /// <summary>
    /// The start goes through the runas helper (a UAC prompt) — the same decision
    /// EnsureStartedAsync makes; the version probe caches its answer.
    /// </summary>
    public bool StartNeedsUac() => NeedsElevation();

    /// <summary>The effective decision: start/stop through the elevated runas helper?</summary>
    private bool NeedsElevation() => config.EffectiveElevation switch
    {
        DaemonElevationMode.Never => false,
        DaemonElevationMode.Always => true,
        _ => VersionNeedsElevation(versionProbe.GetVersion()),
    };

    /// <summary>The auto rule: an unknown or older-than-1.104.1 daemon goes through elevation.</summary>
    internal static bool VersionNeedsElevation(Version? version) =>
        version is null || version < MinNonElevatedVersion;

    /// <summary>
    /// The statedir as the daemon's command line carries it. A trailing backslash would escape the
    /// closing quote, so it is trimmed - and every search for our daemon by its command line must
    /// use the same spelling, or it would never find the daemon it started.
    /// </summary>
    internal static string StateDirArgument(ChainTailscaleConfig config) =>
        Path.TrimEndingDirectorySeparator(config.StateDir);

    /// <summary>
    /// Kills every process of this sidecar: tailscaled carrying our statedir and tailscale
    /// carrying our socket (the keeper). Shared by the elevated stop and the stale-process cleanup
    /// of a start. Returns how many processes were killed.
    /// </summary>
    internal static int KillOurProcesses(ChainTailscaleConfig config, IProcessFinder finder, FileLog log) =>
        KillDaemonProcesses(config, finder, log) + KillCarrying(finder, "tailscale.exe", config.Socket, log);

    /// <summary>The daemon alone (the keeper is a link of its own with its own stop).</summary>
    private static int KillDaemonProcesses(ChainTailscaleConfig config, IProcessFinder finder, FileLog log) =>
        KillCarrying(finder, "tailscaled.exe", StateDirArgument(config), log);

    private static int KillCarrying(IProcessFinder finder, string name, string value, FileLog log)
    {
        var killed = 0;
        foreach (var found in finder.FindByArgument(name, value))
        {
            try
            {
                if (!finder.KillIfStillCarries(found, value))
                {
                    log.Debug($"sidecar: {name} pid={found.Id} is gone or no longer ours, not killed");
                    continue;
                }

                log.Info($"sidecar: killed {name} pid={found.Id}");
                killed++;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                log.Warn($"sidecar: failed to kill {name} pid={found.Id}: {ex.Message}");
            }
        }

        return killed;
    }
}
