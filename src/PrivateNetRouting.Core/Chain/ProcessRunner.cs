using System.Diagnostics;

namespace PrivateNetRouting.Core.Chain;

/// <summary>
/// The one launch/lifetime helper of the sidecar CLI calls: starts the process, drains both
/// pipes under one linked timeout, kills the tree on every exit path and observes the reader
/// tasks after a kill so no faulted task is left unobserved. A timeout is a
/// <see cref="TimeoutException"/>; the caller's own cancellation propagates as
/// <see cref="OperationCanceledException"/>.
/// </summary>
internal static class ProcessRunner
{
    public static Process Start(ProcessStartInfo info) =>
        Process.Start(info) ?? throw new IOException($"failed to start {info.FileName}");

    public static CancellationTokenSource LinkedTimeout(CancellationToken ct, TimeSpan timeout)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        return cts;
    }

    public static async Task<(int ExitCode, string Stdout, string Stderr)> CaptureAsync(
        ProcessStartInfo info,
        TimeSpan timeout,
        CancellationToken ct,
        string timeoutLabel)
    {
        ct.ThrowIfCancellationRequested();
        using var process = Start(info);
        using var timeoutCts = LinkedTimeout(ct, timeout);
        Task<string>? stdoutTask = null;
        Task<string>? stderrTask = null;
        try
        {
            // both pipes are drained at once: a chatty stderr that fills its pipe stalls the child
            stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return (process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{timeoutLabel} did not exit within {(int)timeout.TotalSeconds} s");
        }
        finally
        {
            KillIfRunning(process);
            await ObserveQuietlyAsync(stdoutTask, stderrTask).ConfigureAwait(false);
        }
    }

    public static void KillIfRunning(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                SystemOps.ProcessOps.KillTree(process);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // HasExited: the process exited or cannot be queried
        }
    }

    public static async Task ObserveQuietlyAsync(params Task?[] tasks)
    {
        foreach (var task in tasks)
        {
            if (task is null)
            {
                continue;
            }

            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // already cancelled/faulted by the kill, or still draining: abandoned on purpose
            }
        }
    }
}
