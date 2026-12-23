using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace PrivateNetRouting.Tests;

/// <summary>
/// One temporary folder per test process: everything a test puts under <c>%TEMP%</c> (files,
/// backups the code writes next to them, output of child processes) lands inside it and goes away
/// with it, so a test that forgets a file leaves nothing behind on the machine.
/// </summary>
internal static class TestRunTempFolder
{
    private const string Prefix = "pnr-tests-";

    /// <summary>
    /// Runs before any test code, so nobody reads the real temp path first. TMP comes before TEMP
    /// in the Windows lookup; both are set, because child processes and <c>%TEMP%</c> in configs
    /// use either.
    /// </summary>
    [ModuleInitializer]
    internal static void Redirect()
    {
        var root = Path.GetTempPath();
        DeleteLeftovers(root);

        var folder = Path.Combine(root, Prefix + Environment.ProcessId);
        Directory.CreateDirectory(folder);
        Environment.SetEnvironmentVariable("TMP", folder);
        Environment.SetEnvironmentVariable("TEMP", folder);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => TryDelete(folder);
    }

    /// <summary>
    /// The runner may kill the test process before its exit handler is done; the next run removes
    /// what is left. A folder of a live process belongs to a parallel run and stays.
    /// </summary>
    private static void DeleteLeftovers(string root)
    {
        foreach (var folder in Directory.EnumerateDirectories(root, Prefix + "*"))
        {
            if (int.TryParse(Path.GetFileName(folder)[Prefix.Length..], out var pid)
                && (pid == Environment.ProcessId || !IsRunning(pid)))
            {
                TryDelete(folder);
            }
        }
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still held by a child process: the next run removes it.
        }
    }
}
