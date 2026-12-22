using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Principal;

namespace PrivateNetRouting.Core.SystemOps;

/// <summary>Check whether a local TCP port is busy (without administrator rights).</summary>
public interface IPortProbe
{
    bool IsListening(int port);
}

public sealed class TcpPortProbe : IPortProbe
{
    public bool IsListening(int port) =>
        IPGlobalProperties.GetIPGlobalProperties()
            .GetActiveTcpListeners()
            .Any(endpoint => endpoint.Port == port);
}

public sealed record FoundProcess(int Id, string CommandLine);

/// <summary>
/// Process search by name and command-line substring (WMI): "our" chain processes are identified
/// by a statedir/pipe pattern in the command line.
/// </summary>
public interface IProcessFinder
{
    IReadOnlyList<FoundProcess> Find(string processName, string commandLineContains);

    /// <summary>Search by a substring in the process name (WQL LIKE); the command line is not filtered.</summary>
    IReadOnlyList<FoundProcess> FindByNameContains(string namePart);

    /// <summary>The processes with any of the exact image names, in one query where the implementation allows it.</summary>
    IReadOnlyList<FoundProcess> FindByNames(IReadOnlyList<string> processNames) =>
        processNames.SelectMany(name => Find(name, "")).DistinctBy(process => process.Id).ToList();

    /// <summary>Process by PID with its command line; null — the process is gone.</summary>
    FoundProcess? FindById(int processId);
}

public sealed class WmiProcessFinder : IProcessFinder
{
    /// <summary>A WMI service that stopped answering must not hang the caller.</summary>
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(15);

    public IReadOnlyList<FoundProcess> Find(string processName, string commandLineContains) =>
        Query($"Name = {Quote(processName)}", (_, commandLine) =>
            commandLineContains.Length == 0 || commandLine.Contains(commandLineContains, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<FoundProcess> FindByNames(IReadOnlyList<string> processNames) =>
        processNames.Count == 0
            ? []
            : Query(string.Join(" OR ", processNames.Select(name => $"Name = {Quote(name)}")), (_, _) => true);

    // WQL LIKE treats %, _ and [ as pattern syntax: the query is only a coarse prefilter,
    // the exact substring match is done on the client
    public IReadOnlyList<FoundProcess> FindByNameContains(string namePart) =>
        Query($"Name LIKE '%{namePart.Replace("'", "''")}%'", (name, _) => name.Contains(namePart, StringComparison.OrdinalIgnoreCase));

    public FoundProcess? FindById(int processId) =>
        Query($"ProcessId = {processId}", (_, _) => true).FirstOrDefault();

    private static string Quote(string value) => $"'{value.Replace("'", "''")}'";

    private static IReadOnlyList<FoundProcess> Query(string condition, Func<string, string, bool> matches)
    {
        using var searcher = new ManagementObjectSearcher(
            new SelectQuery("Win32_Process", condition, ["ProcessId", "Name", "CommandLine"]));
        searcher.Options.Timeout = QueryTimeout;
        using var items = searcher.Get();
        var found = new List<FoundProcess>();
        foreach (var item in items)
        {
            using (item)
            {
                var commandLine = item["CommandLine"] as string ?? string.Empty;
                if (matches(item["Name"] as string ?? string.Empty, commandLine))
                {
                    found.Add(new FoundProcess(Convert.ToInt32(item["ProcessId"]), commandLine));
                }
            }
        }

        return found;
    }
}

/// <summary>Current process rights (whether to elevate the daemon start and the chain shutdown).</summary>
public static class WindowsPrivilege
{
    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}

/// <summary>Utilities for launching console processes without a window.</summary>
public static class ProcessOps
{
    /// <summary>
    /// The explorer.exe argument that opens <paramref name="directory"/>: quoted, without a
    /// trailing separator — a backslash right before the closing quote would escape it, and
    /// explorer would open the default folder instead.
    /// </summary>
    public static string ExplorerFolderArgument(string directory)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(directory);
        // a drive/UNC root keeps its trailing separator (TrimEndingDirectorySeparator never strips
        // a root): escape it for the CRT command-line parser so it does not swallow the closing quote
        if (trimmed.EndsWith('\\'))
        {
            trimmed += "\\";
        }

        return $"\"{trimmed}\"";
    }

    /// <summary>
    /// Kills a process with its children, best effort: a tree kill also throws
    /// AggregateException (a child that could not be killed) besides the exited/access denied
    /// pair, and none of them may escape a cleanup path. A process that already exited is silent;
    /// a survivor is logged when a log is given.
    /// </summary>
    public static void KillTree(Process process, Logging.FileLog? log = null)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // it exited on its own in the meantime
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or AggregateException)
        {
            log?.Warn($"process tree kill failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Opens and keeps the OS handle of <paramref name="process"/>. Process.GetProcessById opens
    /// nothing — a PID alone pins nothing and is handed to another process soon after the original
    /// exits. With the handle held the PID cannot be reused, and every later call on this object
    /// (HasExited, Kill) acts on the original process. Throws Win32Exception when the handle
    /// cannot be opened (access denied) and InvalidOperationException when the process is gone.
    /// </summary>
    public static void PinHandle(Process process) => _ = process.SafeHandle;

    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;
    private const int HandleFlagInherit = 0x1;
    private static bool _stdHandlesGuarded;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr handle, int mask, int flags);

    /// <summary>
    /// Marks this process's std handles non-inheritable (once, idempotent). Without it every
    /// spawned child receives copies of them, and a child that outlives us — the daemon's cmd
    /// wrapper, a detached worker — pins the caller's redirected stdout forever: `pnr chain up`
    /// under PowerShell capture or a pipe never completes even though the command has finished.
    /// </summary>
    public static void KeepStdHandlesFromChildren()
    {
        if (_stdHandlesGuarded)
        {
            return;
        }

        _stdHandlesGuarded = true;
        foreach (var id in new[] { StdInputHandle, StdOutputHandle, StdErrorHandle })
        {
            var handle = GetStdHandle(id);
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
            {
                SetHandleInformation(handle, HandleFlagInherit, 0);
            }
        }
    }

    /// <summary>
    /// Launches a command via cmd with file redirection: the file handles belong to cmd
    /// and survive the exit of our process — logs are written while the child is alive, and the chain does not depend
    /// on the application's lifetime. The cmd process itself gets fresh std handles: with
    /// inherited ones a long-lived cmd (it waits for the child) pins the caller's redirected
    /// stdout forever. Nothing writes to these handles: the inner command redirects its own
    /// output to files/NUL.
    /// </summary>
    public static Process? StartViaCmd(string commandLine, string? stdoutPath, string stderrPath)
    {
        KeepStdHandlesFromChildren();
        return Process.Start(new ProcessStartInfo("cmd.exe", BuildCmdArguments(commandLine, stdoutPath, stderrPath))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
    }

    /// <summary>
    /// The form /c "…1&gt;out 2&gt;err": the outer quote paired with the command's own quote gives
    /// the canonical ""cmd" args" — cmd strips the first and last quotes, the inner ones are preserved.
    /// Double wrapping broke paths with spaces ("""C:\Program …" is not a command).
    /// </summary>
    internal static string BuildCmdArguments(string commandLine, string? stdoutPath, string stderrPath)
    {
        var redirectOut = stdoutPath is null ? "NUL" : Quote(stdoutPath);
        return $"/c \"{commandLine} 1>{redirectOut} 2>{Quote(stderrPath)}\"";
    }

    public static string Quote(string value) => $"\"{value}\"";
}
