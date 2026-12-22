using PrivateNetRouting.Core.Logging;

namespace PrivateNetRouting.Core.Updater;

/// <summary>
/// The shared close contract of the updaters: a polite window close (WM_CLOSE to every top-level
/// window of the process, hidden ones included), a wait of <c>closeWaitSeconds</c>, a tree kill
/// of the remnants, a settle pause. Every handle handed out by the process source is disposed
/// after use — the source opens real OS process handles.
/// </summary>
internal static class ProcessCloser
{
    public static async Task CloseAsync(
        string appName,
        string logPrefix,
        IClaudeProcessSource source,
        string processName,
        UpdatePhase progressPhase,
        string closeMessage,
        IProgress<UpdateProgress>? progress,
        int closeWaitSeconds,
        int killSettleSeconds,
        FileLog log,
        CancellationToken ct)
    {
        var processes = source.Find(processName);
        if (processes.Count == 0)
        {
            log.Info($"{logPrefix}: {appName} is not running");
            return;
        }

        try
        {
            progress?.Report(new UpdateProgress(progressPhase, 0, 0, closeMessage));
            log.Info($"{logPrefix}: closing {appName} ({processes.Count} processes)");
            foreach (var process in processes)
            {
                process.CloseMainWindow();
            }
        }
        finally
        {
            DisposeAll(processes);
        }

        var waits = Math.Max(1, closeWaitSeconds);
        for (var i = 0; i < waits; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            var current = source.Find(processName);
            var remaining = current.Count;
            DisposeAll(current);
            if (remaining == 0)
            {
                return;
            }
        }

        log.Warn($"{logPrefix}: {appName} did not close on its own — killing the process");
        var rest = source.Find(processName);
        try
        {
            foreach (var process in rest)
            {
                try
                {
                    process.Kill();
                }
                catch (Exception ex) when (ex is InvalidOperationException or AggregateException)
                {
                    // the process exited between the find and the kill — that was the goal anyway
                    log.Debug($"{logPrefix}: a {appName} process was already gone when the kill ran: {ex.Message}");
                }
            }
        }
        finally
        {
            DisposeAll(rest);
        }

        await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, killSettleSeconds)), ct).ConfigureAwait(false);
    }

    private static void DisposeAll(IReadOnlyList<IClaudeProcessHandle> handles)
    {
        foreach (var handle in handles)
        {
            handle.Dispose();
        }
    }
}
