using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Core.Chain;

public interface ISidecarKeeper
{
    bool IsRunning { get; }

    /// <summary>Start the keeper if it is absent; a process that exits immediately = an error.</summary>
    Task EnsureStartedAsync(CancellationToken ct);

    Task KillAsync(CancellationToken ct);
}

/// <summary>
/// watch-ipn keeper: Windows userspace-tailscaled shuts down the engine when the last
/// local ipn client disconnects and resets WantRunning — so we keep a permanent bus subscriber.
/// stdout (a continuous netmap-JSON stream) goes to NUL, stderr — to watch.err.log.
/// </summary>
public sealed class SidecarKeeper(
    ChainTailscaleConfig config, IProcessFinder processes, FileLog log, TimeSpan? killWait = null) : ISidecarKeeper
{
    public bool IsRunning =>
        processes.FindByArgument("tailscale.exe", config.Socket)
            .Any(p => p.CommandLine.Contains("watch-ipn", StringComparison.OrdinalIgnoreCase));

    public async Task EnsureStartedAsync(CancellationToken ct)
    {
        if (IsRunning)
        {
            log.Debug("keeper: already running, skipping");
            return;
        }

        var commandLine = BuildStartCommandLine(config);
        Directory.CreateDirectory(config.StateDir);
        using var started = ProcessOps.StartViaCmd(
            commandLine,
            stdoutPath: null, // NUL: nobody needs the netmap-JSON
            stderrPath: Path.Combine(config.StateDir, "watch.err.log"));
        log.Info($"keeper: started via cmd, pid={started?.Id}");

        await Task.Delay(TimeSpan.FromSeconds(config.KeeperCheckSeconds), ct);
        if (!IsRunning)
        {
            throw new IOException(
                $"watch-ipn keeper exited immediately; log: {Path.Combine(config.StateDir, "watch.err.log")}");
        }
    }

    /// <summary>
    /// The cmd.exe line of the keeper start; the same guard as the daemon start — every config
    /// value is re-checked right before it is pasted into the line (AppConfigValidator reports the
    /// shapes up front, the config itself is writable).
    /// </summary>
    internal static string BuildStartCommandLine(ChainTailscaleConfig config)
    {
        var cli = CommandLineSafety.RequireInert("chain.tailscale.cliPath", config.CliPath);
        CommandLineSafety.RequireInert("chain.tailscale.stateDir", config.StateDir);
        var socket = CommandLineSafety.RequirePipePath("chain.tailscale.socket", config.Socket);
        return string.Join(' ',
            ProcessOps.Quote(cli),
            ProcessOps.Quote($"--socket={socket}"),
            "debug", "watch-ipn");
    }

    /// <summary>
    /// The stop is only done when the keeper is really gone: kill failures are collected, the
    /// wait is bounded, and a surviving keeper fails the stop instead of a reported success.
    /// </summary>
    public async Task KillAsync(CancellationToken ct)
    {
        Exception? firstFailure = null;
        foreach (var found in processes.FindByArgument("tailscale.exe", config.Socket)
                     .Where(p => p.CommandLine.Contains("watch-ipn", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                if (!processes.KillIfStillCarries(found, config.Socket))
                {
                    log.Debug($"keeper: pid={found.Id} is gone or no longer ours, not killed");
                    continue;
                }

                log.Info($"keeper: killed pid={found.Id}");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                log.Warn($"keeper: failed to kill pid={found.Id}: {ex.Message}");
                firstFailure ??= ex;
            }
        }

        var deadline = DateTime.UtcNow + (killWait ?? TimeSpan.FromSeconds(3));
        while (IsRunning && DateTime.UtcNow < deadline)
        {
            await Task.Delay(200, ct);
        }

        if (IsRunning)
        {
            throw new IOException("keeper: watch-ipn is still running after the kill", firstFailure);
        }

        if (firstFailure is not null)
        {
            throw new IOException($"keeper: the kill failed: {firstFailure.Message}", firstFailure);
        }
    }
}
