using System.Diagnostics.CodeAnalysis;
using PrivateNetRouting.Core.Launcher;
using PrivateNetRouting.Core.Updater;

namespace PrivateNetRouting.Core.Cli;

/// <summary>Options of the two app launches.</summary>
public sealed record LaunchArguments(bool CheckOnly, bool Restart);

/// <summary>Options of <c>pnr browser</c>; AssumeYes answers the raise/start question.</summary>
public sealed record BrowserArguments(BrowserLauncherOptions Launch, bool AssumeYes);

/// <summary>Options of <c>pnr update</c>; InstallFrom — a package file to install instead of downloading.</summary>
public sealed record UpdateArguments(UpdateOptions Options, bool CheckOnly, string? InstallFrom);

/// <summary>
/// The option parsers of the <c>pnr</c> verbs, here so they are testable. All of them run before
/// the config is read; on false the error is the whole line to print.
/// </summary>
public static class CliOptions
{
    private const int DefaultTail = 50;

    public static bool TryParseProxy(IReadOnlyList<string> args, out bool detached, [NotNullWhen(false)] out string? error) =>
        TryParseFlag(args, "--detached", out detached, out error);

    public static bool TryParseCodexUpdate(IReadOnlyList<string> args, out bool checkOnly, [NotNullWhen(false)] out string? error) =>
        TryParseFlag(args, "--check", out checkOnly, out error);

    /// <param name="acceptNoSplash"><c>pnr launch</c> takes <c>--no-splash</c> from older shortcuts and ignores it.</param>
    public static bool TryParseLaunch(
        IReadOnlyList<string> args,
        bool acceptNoSplash,
        [NotNullWhen(true)] out LaunchArguments? parsed,
        [NotNullWhen(false)] out string? error)
    {
        parsed = null;
        var checkOnly = false;
        var restart = false;
        foreach (var argument in args)
        {
            switch (argument)
            {
                case "--check-only":
                    checkOnly = true;
                    break;
                case "--restart":
                    restart = true;
                    break;
                case "--no-splash" when acceptNoSplash:
                    break;
                default:
                    error = $"unknown option: {argument} (--check-only | {(acceptNoSplash ? "--no-splash | " : "")}--restart)";
                    return false;
            }
        }

        parsed = new LaunchArguments(checkOnly, restart);
        error = null;
        return true;
    }

    public static bool TryParseBrowser(
        IReadOnlyList<string> args,
        [NotNullWhen(true)] out BrowserArguments? parsed,
        [NotNullWhen(false)] out string? error)
    {
        parsed = null;
        var options = BrowserLauncherOptions.Default;
        var assumeYes = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--check-only":
                    options = options with { CheckOnly = true };
                    break;
                case "--private":
                    options = options with { Private = true };
                    break;
                case "--yes":
                    assumeYes = true;
                    break;
                case "--url":
                    if (!TryTakeValue(args, ref i, out var url))
                    {
                        error = "--url requires a value";
                        return false;
                    }

                    options = options with { Url = url };
                    break;
                default:
                    error = $"unknown option: {args[i]} (--check-only | --private | --yes | --url <url>)";
                    return false;
            }
        }

        parsed = new BrowserArguments(options, assumeYes);
        error = null;
        return true;
    }

    /// <summary><c>pnr codex wsl update</c>: a null distro means all of them.</summary>
    public static bool TryParseWslUpdate(IReadOnlyList<string> args, out string? distro, [NotNullWhen(false)] out string? error)
    {
        distro = null;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] != "--distro")
            {
                error = $"unknown option: {args[i]} (--distro <name>)";
                return false;
            }

            // a distro name never starts with a dash, so a single one is a flag too
            if (i + 1 >= args.Count || args[i + 1].StartsWith('-'))
            {
                error = "option --distro requires a value";
                return false;
            }

            if (distro is not null)
            {
                error = "option --distro specified more than once";
                return false;
            }

            distro = args[++i];
        }

        error = null;
        return true;
    }

    public static bool TryParseUpdate(
        IReadOnlyList<string> args,
        [NotNullWhen(true)] out UpdateArguments? parsed,
        [NotNullWhen(false)] out string? error)
    {
        parsed = null;
        var options = UpdateOptions.Default;
        var checkOnly = false;
        string? installFrom = null;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--check":
                    checkOnly = true;
                    break;
                case "--download-only":
                    options = options with { DownloadOnly = true };
                    break;
                case "--force":
                    options = options with { Force = true };
                    break;
                case "--keep-file":
                    options = options with { KeepFile = true };
                    break;
                case "--keep-running":
                    options = options with { KeepRunning = true };
                    break;
                case "--url":
                    if (!TryTakeValue(args, ref i, out var url))
                    {
                        error = "--url requires a value";
                        return false;
                    }

                    options = options with { ManualUrl = url };
                    break;
                case "--install-from":
                    if (!TryTakeValue(args, ref i, out installFrom))
                    {
                        error = "--install-from requires a value";
                        return false;
                    }

                    break;
                default:
                    error = $"unknown option: {args[i]} (--check | --download-only | --force | --keep-file | --keep-running | --url <url> | --install-from <path>)";
                    return false;
            }
        }

        // a flag the chosen mode would silently ignore is an error: --check is read-only and must
        // never turn into an installation, --install-from installs a given file and never downloads
        error = options.ConflictWith(checkOnly, installFrom is not null);
        if (error is not null)
        {
            return false;
        }

        parsed = new UpdateArguments(options, checkOnly, installFrom);
        return true;
    }

    /// <summary><c>pnr logs show &lt;name&gt; [--tail N]</c>.</summary>
    public static bool TryParseShowLog(
        IReadOnlyList<string> args,
        [NotNullWhen(true)] out string? name,
        out int tail,
        [NotNullWhen(false)] out string? error)
    {
        name = null;
        tail = DefaultTail;
        string? found = null;
        for (var i = 0; i < args.Count; i++)
        {
            var argument = args[i];
            if (argument == "--tail")
            {
                if (i + 1 >= args.Count)
                {
                    error = "option --tail requires a value (a positive number of lines)";
                    return false;
                }

                var raw = args[++i];
                if (raw.Length == 0 || !raw.All(char.IsAsciiDigit) || !int.TryParse(raw, out tail) || tail <= 0)
                {
                    error = $"option --tail expects a positive integer, got '{raw}'";
                    return false;
                }

                continue;
            }

            if (argument.StartsWith("--", StringComparison.Ordinal))
            {
                error = $"unknown option: {argument} (--tail N)";
                return false;
            }

            if (found is not null)
            {
                error = $"unexpected argument: {argument} (pnr logs show <name> [--tail N])";
                return false;
            }

            found = argument;
        }

        if (found is null)
        {
            error = "usage: pnr logs show <name> [--tail N]";
            return false;
        }

        name = found;
        error = null;
        return true;
    }

    private static bool TryParseFlag(IReadOnlyList<string> args, string flag, out bool set, [NotNullWhen(false)] out string? error)
    {
        set = false;
        foreach (var argument in args)
        {
            if (argument != flag)
            {
                error = $"unknown option: {argument} ({flag})";
                return false;
            }

            set = true;
        }

        error = null;
        return true;
    }

    private static bool TryTakeValue(IReadOnlyList<string> args, ref int index, [NotNullWhen(true)] out string? value)
    {
        if (index + 1 >= args.Count || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            value = null;
            return false;
        }

        value = args[++index];
        return true;
    }
}
