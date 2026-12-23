using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Core.Launcher;

/// <summary>
/// The hand-over of the screen after a launch: a started process is not yet an application the
/// user can work with, so the launcher's own window may leave only when the application's window
/// is there, and the focus has to be given to it before that — otherwise Windows picks the next
/// window of the desktop.
/// </summary>
public sealed class LaunchedAppWindow(IDesktopWindows windows, TimeSpan? pollInterval = null)
{
    private static readonly TimeSpan FocusWait = TimeSpan.FromSeconds(1);
    private readonly TimeSpan _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Waits until a process of the application has a window on the screen; null — none within the limit.
    /// </summary>
    public async Task<DesktopWindow?> WaitAsync(Func<RunningAppInfo> inspect, TimeSpan limit, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + limit;
        var known = new HashSet<int>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var onScreen = windows.OnScreen();
            // the process scan is a WMI query: it is worth repeating only for a new window owner
            if (onScreen.Any(w => !known.Contains(w.ProcessId)))
            {
                var app = inspect().Processes.Select(p => p.Id).ToHashSet();
                if (onScreen.FirstOrDefault(w => app.Contains(w.ProcessId)) is { } found)
                {
                    return found;
                }

                known = onScreen.Select(w => w.ProcessId).ToHashSet();
            }

            if (DateTime.UtcNow >= deadline)
            {
                return null;
            }

            await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Passes the focus from <paramref name="ownProcessId"/> to the window and waits for it to
    /// leave. When the user is already in another application, nothing is taken from them.
    /// </summary>
    public async Task PassFocusAsync(DesktopWindow window, int ownProcessId, CancellationToken ct)
    {
        if (windows.ForegroundProcessId() != ownProcessId || !windows.Activate(window.Handle))
        {
            return;
        }

        var deadline = DateTime.UtcNow + FocusWait;
        while (windows.ForegroundProcessId() == ownProcessId && DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), ct).ConfigureAwait(false);
        }
    }
}
