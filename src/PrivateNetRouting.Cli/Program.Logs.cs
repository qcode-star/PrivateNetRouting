using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Cli;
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
                if (!CliOptions.TryParseShowLog(args, out showName, out showTail, out var error))
                {
                    Console.Error.WriteLine(error);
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
