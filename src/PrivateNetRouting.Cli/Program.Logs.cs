using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Diagnostics;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Updater;

namespace PrivateNetRouting.Cli;

internal static partial class Program
{
    /// <summary>
    /// Viewing and rotation of logs in the logging.directory directory (read-only plus file
    /// shifting; nothing is started). The config is read with LoadOrCreate, so a missing one is created
    /// from the defaults. A file held by another process (the application's live log) is reported as
    /// locked.
    /// </summary>
    private static int RunLogsCommand(List<string> rest)
    {
        var action = rest.FirstOrDefault() ?? "list";
        var args = rest.Skip(1).ToList();
        string? showName = null;
        var showTail = 50;
        switch (action)
        {
            case "list":
                if (RejectExtraArguments("pnr logs list", args, 0))
                {
                    return 1;
                }

                break;
            case "show":
                if (!TryParseShowLogArguments(args, out showName, out showTail))
                {
                    return 1;
                }

                break;
            case "rotate":
                // a mistyped option is not a log name, and it must fail before the config is created
                if (args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal)) is { } option)
                {
                    Console.Error.WriteLine($"unknown option: {option} (pnr logs rotate [<name>...])");
                    return 1;
                }

                break;
            default:
                Console.Error.WriteLine($"unknown action: {action} (list | show <name> [--tail N] | rotate [<name>...])");
                return 1;
        }

        var config = LoadConfig();
        var store = new LogStore(config.Logging.Directory);
        if (action == "list")
        {
            var files = store.List();
            if (files.Count == 0)
            {
                Console.WriteLine($"no log files in {store.Directory}");
                return 0;
            }

            foreach (var file in files)
            {
                Console.WriteLine($"{file.Name,-24} {ByteSize.Format(file.Bytes),10}  {file.LastWriteTime:yyyy-MM-dd HH:mm}");
            }

            return 0;
        }

        return action == "show"
            ? ShowLogTail(store, showName!, showTail)
            : RotateLogs(store, config, args);
    }

    /// <summary>Parses `pnr logs show [--tail N] &lt;name&gt;` (the option before or after the name).</summary>
    private static bool TryParseShowLogArguments(List<string> rest, out string? name, out int tail)
    {
        name = null;
        tail = 50;
        for (var i = 0; i < rest.Count; i++)
        {
            var argument = rest[i];
            if (argument == "--tail")
            {
                if (i + 1 >= rest.Count)
                {
                    Console.Error.WriteLine("option --tail requires a value (a positive number of lines)");
                    return false;
                }

                var raw = rest[++i];
                if (raw.Length == 0 || !raw.All(char.IsAsciiDigit) || !int.TryParse(raw, out tail) || tail <= 0)
                {
                    Console.Error.WriteLine($"option --tail expects a positive integer, got '{raw}'");
                    return false;
                }

                continue;
            }

            if (argument.StartsWith("--", StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"unknown option: {argument} (--tail N)");
                return false;
            }

            if (name is not null)
            {
                Console.Error.WriteLine($"unexpected argument: {argument} (pnr logs show <name> [--tail N])");
                return false;
            }

            name = argument;
        }

        if (name is null)
        {
            Console.Error.WriteLine("usage: pnr logs show <name> [--tail N]");
            return false;
        }

        return true;
    }

    private static int ShowLogTail(LogStore store, string name, int tail)
    {
        var log = store.ReadTail(name, tail);
        if (log is null)
        {
            Console.Error.WriteLine($"no log file named {name} in {store.Directory} (see pnr logs list)");
            return 1;
        }

        foreach (var line in log.Lines)
        {
            Console.WriteLine(line);
        }

        return 0;
    }

    private static int RotateLogs(LogStore store, AppConfig config, List<string> names)
    {
        // without a name — all current logs (*.log); rotated copies (.N) are left alone
        var targets = names.Count > 0
            ? names
            : store.List().Where(f => f.Name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)).Select(f => f.Name).ToList();
        if (targets.Count == 0)
        {
            Console.WriteLine($"no log files in {store.Directory}");
            return 0;
        }

        var failed = false;
        var locked = false;
        foreach (var name in targets)
        {
            var result = store.Rotate(name, config.Logging.Keep);
            Console.WriteLine($"{name,-24} {result.Detail}");
            failed |= !result.Ok;
            locked |= !result.Ok && result.Detail.StartsWith("locked", StringComparison.Ordinal);
        }

        if (locked)
        {
            Console.WriteLine("a locked log is kept open by a running process — retry after it stops");
        }

        return failed ? 1 : 0;
    }
}
