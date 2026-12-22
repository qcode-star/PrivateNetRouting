namespace PrivateNetRouting.Core.SystemOps;

/// <summary>
/// Per-file lock serialising processes that write the same cache target (the GUI and a CLI
/// command): a lock file next to the target, opened with FileShare.None. A lock file has no
/// thread affinity (unlike a named mutex); a dead holder's handle is closed by the OS.
/// </summary>
public static class FileLock
{
    public static async Task<FileStream> AcquireAsync(string targetFile, TimeSpan wait, CancellationToken ct)
    {
        var path = targetFile + ".lock";
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                return File.Open(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
            catch (IOException)
            {
                throw new IOException(
                    $"another process is holding the lock on {targetFile} (waited {wait.TotalSeconds}s)");
            }
        }
    }

    public static void DeleteQuietly(string targetFile)
    {
        try
        {
            File.Delete(targetFile + ".lock");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the next acquirer has the lock open already — the stale name is harmless
        }
    }
}
