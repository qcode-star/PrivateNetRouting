namespace PrivateNetRouting.Core.Runtime;

/// <summary>
/// Proxy activity marker: the file mtime = the time of the last proxied request.
/// Updated no more often than once per interval (the watchdog polls every 10 minutes — more often is not needed);
/// file system errors are silently swallowed: the marker is auxiliary.
/// </summary>
public sealed class ActivityMarker(string path, TimeSpan minInterval, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();

    // the throttle runs on the monotonic clock: a wall-clock step (NTP, resume from sleep) must
    // neither suppress touches nor let a burst through
    private long _lastTouchTimestamp;
    private bool _touched;

    public string Path { get; } = path;

    public void Touch()
    {
        long now;
        lock (_gate)
        {
            now = _time.GetTimestamp();
            if (_touched && _time.GetElapsedTime(_lastTouchTimestamp, now) < minInterval)
            {
                return;
            }
        }

        try
        {
            if (File.Exists(Path))
            {
                File.SetLastWriteTimeUtc(Path, _time.GetUtcNow().UtcDateTime);
            }
            else
            {
                var directory = System.IO.Path.GetDirectoryName(Path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.WriteAllText(Path, string.Empty);
                File.SetLastWriteTimeUtc(Path, _time.GetUtcNow().UtcDateTime);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return; // the marker is auxiliary: a failed attempt never throws and does not consume the interval
        }

        lock (_gate)
        {
            _lastTouchTimestamp = now;
            _touched = true;
        }
    }
}
