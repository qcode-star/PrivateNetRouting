using System.Diagnostics;

namespace PrivateNetRouting.Core.SystemOps;

/// <summary>
/// Launching Windows PowerShell without a window (updater: Get-AppxPackage/Add-AppxPackage/Get-WinEvent;
/// guard: Get-DnsClientNrptRule/NetFirewall). PowerShell 5.1 is an OS component,
/// the path is taken from the config (updater.powerShellPath). The awaits do not capture the
/// context: the elevated guard helper blocks a thread on this method — a captured dispatcher
/// context would deadlock it (the AGENTS.md rule for Core paths).
/// </summary>
public interface IPowerShellExecutor
{
    Task<(int Code, string Output)> RunScriptAsync(string script, CancellationToken ct);
}

public sealed class PowerShellRunner(string powerShellPath) : IPowerShellExecutor
{
    public async Task<(int Code, string Output)> RunScriptAsync(string script, CancellationToken ct)
    {
        var info = new ProcessStartInfo(powerShellPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-ExecutionPolicy");
        info.ArgumentList.Add("Bypass");
        info.ArgumentList.Add("-Command");
        info.ArgumentList.Add(script);
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(info)
            ?? throw new IOException($"failed to start {powerShellPath}");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            // an application the script started may hold the pipes open long after PowerShell is gone
            var output = (await stdoutTask.WaitAsync(ct).ConfigureAwait(false)
                + await stderrTask.WaitAsync(ct).ConfigureAwait(false)).Trim();
            return (process.ExitCode, output);
        }
        catch (OperationCanceledException)
        {
            // only a PowerShell that is still running is killed, with its tree: one that has
            // exited leaves what it started alone
            if (!process.HasExited)
            {
                ProcessOps.KillTree(process);
            }

            await ObserveQuietlyAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Drains the reader tasks for a short while after a kill so no fault is left unobserved.</summary>
    private static async Task ObserveQuietlyAsync(params Task<string>[] reads)
    {
        var all = Task.WhenAll(reads);
        _ = all.ContinueWith(
            task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
    }
}
