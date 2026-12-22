namespace PrivateNetRouting.Core.SystemOps;

/// <summary>
/// The one attempt every lock file of the application is made of: an open with FileShare.None.
/// Only a sharing violation means "held"; anything else (a missing folder, an ACL, a folder under
/// the file name) is a real error the caller gets as it is.
/// </summary>
public static class ExclusiveFile
{
    /// <summary>The open, exclusive file (created when absent); null — another handle holds it.</summary>
    public static FileStream? TryOpen(string path, FileAccess access = FileAccess.ReadWrite, FileOptions options = FileOptions.None)
    {
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, access, FileShare.None, 1, options);
        }
        catch (IOException ex) when (IsSharingViolation(ex))
        {
            return null;
        }
    }

    /// <summary>ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION: another handle holds the file.</summary>
    internal static bool IsSharingViolation(Exception ex) => ex is IOException && (ex.HResult & 0xFFFF) is 32 or 33;
}
