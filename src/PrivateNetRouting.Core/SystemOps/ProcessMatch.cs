using System.Diagnostics;

namespace PrivateNetRouting.Core.SystemOps;

/// <summary>
/// Identification of "our" processes by a statedir / pipe path in the command line. A plain
/// substring is not enough: a statedir that is a prefix of another one (`…\sidecar` and
/// `…\sidecar-old`) would claim a foreign daemon — the value has to stand alone as an argument
/// value, and a process found by a scan is re-checked right before it is killed (a PID is reused).
/// </summary>
public static class ProcessMatch
{
    /// <summary>
    /// True when <paramref name="value"/> occurs in the command line as a whole argument value:
    /// preceded by the start, whitespace, a quote or '=' and followed by the end, whitespace or a
    /// quote (a path separator after it would make it a parent of some other directory).
    /// </summary>
    public static bool ContainsArgumentValue(string commandLine, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return true;
        }

        var from = 0;
        while (from <= commandLine.Length - value.Length)
        {
            var index = commandLine.IndexOf(value, from, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return false;
            }

            var end = index + value.Length;
            var startsClean = index == 0 || IsBoundaryBefore(commandLine[index - 1]);
            var endsClean = end == commandLine.Length || IsBoundaryAfter(commandLine[end]);
            if (startsClean && endsClean)
            {
                return true;
            }

            from = index + 1;
        }

        return false;
    }

    private static bool IsBoundaryBefore(char c) => char.IsWhiteSpace(c) || c is '"' or '\'' or '=';

    private static bool IsBoundaryAfter(char c) => char.IsWhiteSpace(c) || c is '"' or '\'';

    /// <summary>
    /// Splits a Windows command line the way the C runtime does (CommandLineToArgvW): the program
    /// name ends at the first unquoted space and takes no escapes; in the arguments 2n backslashes
    /// before a quote are n backslashes and a quote toggle, 2n+1 — n backslashes and a literal quote.
    /// </summary>
    public static IReadOnlyList<string> SplitArguments(string commandLine)
    {
        var result = new List<string>();
        var i = 0;
        var text = commandLine;

        // the program name
        var name = new System.Text.StringBuilder();
        var quoted = false;
        while (i < text.Length && (quoted || !char.IsWhiteSpace(text[i])))
        {
            if (text[i] == '"')
            {
                quoted = !quoted;
            }
            else
            {
                name.Append(text[i]);
            }

            i++;
        }

        if (name.Length > 0)
        {
            result.Add(name.ToString());
        }

        while (true)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i >= text.Length)
            {
                return result;
            }

            var argument = new System.Text.StringBuilder();
            quoted = false;
            while (i < text.Length && (quoted || !char.IsWhiteSpace(text[i])))
            {
                var backslashes = 0;
                while (i < text.Length && text[i] == '\\')
                {
                    backslashes++;
                    i++;
                }

                if (i < text.Length && text[i] == '"')
                {
                    argument.Append('\\', backslashes / 2);
                    if (backslashes % 2 == 1)
                    {
                        argument.Append('"');
                    }
                    else
                    {
                        quoted = !quoted;
                    }

                    i++;
                }
                else
                {
                    argument.Append('\\', backslashes);
                    if (i < text.Length && (quoted || !char.IsWhiteSpace(text[i])))
                    {
                        argument.Append(text[i]);
                        i++;
                    }
                }
            }

            result.Add(argument.ToString());
        }
    }

    /// <summary>Processes of the given image name whose command line carries <paramref name="value"/> as an argument value.</summary>
    public static IReadOnlyList<FoundProcess> FindByArgument(this IProcessFinder finder, string processName, string value) =>
        finder.Find(processName, value)
            .Where(p => ContainsArgumentValue(p.CommandLine, value))
            .ToList();

    /// <summary>
    /// The process with this PID still carries the value: the check right before a kill, since the
    /// PID may have been reused between the scan and now. A process that is gone needs no kill.
    /// </summary>
    public static bool StillCarriesArgument(this IProcessFinder finder, FoundProcess found, string value) =>
        finder.FindById(found.Id) is { } current && ContainsArgumentValue(current.CommandLine, value);

    /// <summary>
    /// Kills a process of a scan if it is still ours: the process is opened once and its handle
    /// pinned first, the identity re-check runs while that handle holds the PID, and the kill goes
    /// to the same object — no second open by PID in between. False — gone, or no longer ours.
    /// Throws Win32Exception when the process cannot be opened or killed (access denied).
    /// </summary>
    public static bool KillIfStillCarries(this IProcessFinder finder, FoundProcess found, string value)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(found.Id);
        }
        catch (ArgumentException)
        {
            return false; // gone already
        }

        using (process)
        {
            try
            {
                ProcessOps.PinHandle(process);
            }
            catch (InvalidOperationException)
            {
                return false; // exited between the lookup and the open
            }

            if (process.HasExited || !finder.StillCarriesArgument(found, value))
            {
                return false;
            }

            process.Kill();
            return true;
        }
    }
}
