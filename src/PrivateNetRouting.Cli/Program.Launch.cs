using PrivateNetRouting.Core;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Guard;
using PrivateNetRouting.Core.Launcher;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Cli;

internal static partial class Program
{
    /// <summary>
    /// The restart offer of the CLI: an application started outside the launcher keeps its own
    /// flags (it is single-instance — a second start only activates its window). true — close it
    /// and start again through the proxy, false — launch without a restart, null — the owner
    /// declined, the launch is cancelled. --restart answers "yes" without asking; a redirected
    /// stdin never asks and continues without a restart, so scripts keep working.
    /// </summary>
    private static bool? ConfirmRestart(RunningAppInfo running, string appName, bool forceRestart)
    {
        if (running.State != RunningAppState.WithoutProxy)
        {
            return false;
        }

        Console.WriteLine(running.ForeignProxyUrl is null
            ? $"{appName} is already running ({running.ProcessCount} processes) without our proxy — a new start would only activate its window"
            : $"{appName} is already running ({running.ProcessCount} processes) with a different proxy [{running.ForeignProxyUrl}] — a new start would only activate its window");

        if (forceRestart)
        {
            Console.WriteLine($"{appName} is closed and started again through the proxy (--restart)");
            return true;
        }

        if (Console.IsInputRedirected)
        {
            Console.Error.WriteLine($"not restarting {appName}: no interactive input (pass --restart to close it and start again through the proxy)");
            return false;
        }

        Console.Write($"close {appName} and start it again through the proxy? [y/N]: ");
        return ReadAnswer() is "y" or "yes" ? true : null;
    }

    private static async Task<int> RunLaunchAsync(List<string> rest)
    {
        var checkOnly = false;
        var forceRestart = false;
        foreach (var argument in rest)
        {
            switch (argument)
            {
                case "--check-only":
                    checkOnly = true;
                    break;
                case "--no-splash":
                    break; // the bring-up is drawn by the GUI window; accepted for shortcut compatibility
                case "--restart":
                    forceRestart = true;
                    break;
                default:
                    Console.Error.WriteLine($"unknown option: {argument} (--check-only | --no-splash | --restart)");
                    return 1;
            }
        }

        var config = LoadConfig();
        if (!config.Claude.Enabled)
        {
            Console.Error.WriteLine("Claude is disabled in config (claude.enabled=false)");
            return 1;
        }

        await using var runtime = ProxyRuntime.FromConfig(config, profile: _profile);
        var progress = ChainStepProgress();

        var restart = false;
        var keptWithoutProxy = false;
        if (!checkOnly)
        {
            var running = runtime.Launcher.InspectRunning();
            var answer = ConfirmRestart(running, "Claude", forceRestart);
            if (answer is null)
            {
                runtime.Launcher.NoteRestartDeclined();
                Console.WriteLine("launch cancelled: the running copy works without the proxy");
                return 0;
            }

            restart = answer.Value;
            // nobody to ask: the start only activates the copy that runs without the proxy
            keptWithoutProxy = !restart && running.State == RunningAppState.WithoutProxy;
        }

        var result = await HandOverOnFailureAsync(
            runtime,
            () => runtime.Launcher.LaunchAsync(new LauncherOptions(checkOnly, restart), progress, Interrupt.Token));
        await runtime.WatchdogControl.LastAutoStart; // the re-arm spawn must survive this process
        var handedOver = await HandOverProxyAsync(runtime);
        if (result.Outcome == LaunchOutcome.CheckOnly)
        {
            return ReportCheckOnly(result.ProxyResponding, runtime.Launcher.ProxyUrl);
        }

        if (keptWithoutProxy)
        {
            Console.WriteLine("claude is still the running copy without the proxy (nothing restarted); pass --restart");
            return handedOver ? 0 : 1;
        }

        Console.WriteLine(result.RestartedExisting
            ? $"claude restarted through the proxy (proxy {runtime.Launcher.ProxyUrl}, chain raised: {result.ChainRaised})"
            : $"claude launched (proxy {runtime.Launcher.ProxyUrl}, chain raised: {result.ChainRaised})");
        return handedOver ? 0 : 1;
    }

    /// <summary>The verdict of `launch --check-only`: nothing was raised, a dead proxy is exit 1.</summary>
    private static int ReportCheckOnly(bool responding, string proxyUrl)
    {
        if (responding)
        {
            Console.WriteLine("OK: chain healthy");
            return 0;
        }

        Console.Error.WriteLine($"the chain is not responding (proxy {proxyUrl}); raise it with \"{PnrCommand("chain up")}\"");
        return 1;
    }

    private static async Task<int> RunBrowserAsync(List<string> rest)
    {
        var options = BrowserLauncherOptions.Default;
        string? url = null;
        var assumeYes = false;
        for (var i = 0; i < rest.Count; i++)
        {
            switch (rest[i])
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
                    if (i + 1 >= rest.Count || rest[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        Console.Error.WriteLine("--url requires a value");
                        return 1;
                    }

                    url = rest[++i];
                    break;
                default:
                    Console.Error.WriteLine($"unknown option: {rest[i]} (--check-only | --private | --yes | --url <url>)");
                    return 1;
            }
        }

        if (url is not null)
        {
            options = options with { Url = url };
        }

        var config = LoadConfig();
        await using var runtime = ProxyRuntime.FromConfig(config, profile: _profile);
        if (!runtime.Browser.IsConfigured)
        {
            Console.Error.WriteLine(
                "the browser profile is not created yet — create it in the application (\"?\" → \"Create browser profile…\")");
            return 1;
        }

        if (options.CheckOnly)
        {
            // read-only: the chain is not touched, use `pnr chain up` for that
            var reachable = await runtime.Browser.IsEgressReachableAsync(Interrupt.Token);
            Console.WriteLine(reachable
                ? $"OK: the egress {runtime.Browser.EgressUrl} responds"
                : $"the egress {runtime.Browser.EgressUrl} is not responding");
            return reachable ? 0 : 1;
        }

        if (runtime.Browser.IsOurBrowserRunning())
        {
            Console.WriteLine("the browser is already running with our profile — bringing it up is up to the taskbar");
            return 0;
        }

        // A dead egress: when the egress is ours to raise (ChainOwnsEgress — the forward proxy in
        // the default shape, the sidecar's listener in the tailscale mode) a confirmed answer raises the
        // chain (the launcher does that); over an external endpoint (the upstream of the socks5 or http mode) there is
        // nothing to raise — the question is only whether to start anyway.
        var askedWithoutInput = false;
        Task<bool> ConfirmDeadEgress(CancellationToken ct)
        {
            var egress = runtime.Browser.EgressUrl;
            if (assumeYes)
            {
                return Task.FromResult(true);
            }

            if (Console.IsInputRedirected)
            {
                // the question could never be answered: a piped line would be taken as the answer
                Console.Error.WriteLine(runtime.Browser.ChainOwnsEgress
                    ? $"the browser egress {egress} is not responding; no interactive input — pass --yes to raise the chain and start the browser"
                    : $"the upstream {egress} is not responding; no interactive input — pass --yes to start the browser anyway");
                askedWithoutInput = true;
                return Task.FromResult(false);
            }

            Console.Write(runtime.Browser.ChainOwnsEgress
                ? $"the browser egress {egress} is not responding. Raise the chain and start the browser? [y/N]: "
                : $"the upstream {egress} is not responding. Start the browser anyway? [y/N]: ");
            return Task.FromResult(ReadAnswer() is "y" or "yes");
        }

        var progress = ChainStepProgress();
        var result = await HandOverOnFailureAsync(
            runtime,
            () => runtime.Browser.LaunchAsync(options with { ConfirmDeadEgress = ConfirmDeadEgress }, progress, Interrupt.Token));
        await runtime.WatchdogControl.LastAutoStart; // the re-arm spawn must survive this process
        var handedOver = await HandOverProxyAsync(runtime);
        if (result.Outcome == BrowserLaunchOutcome.Cancelled)
        {
            Console.WriteLine("launch cancelled: the egress is not responding");
            return askedWithoutInput ? 1 : 0;
        }

        if (result.Outcome == BrowserLaunchOutcome.AlreadyRunning)
        {
            Console.WriteLine("the browser is already running with our profile — bringing it up is up to the taskbar");
            return 0;
        }

        Console.WriteLine(result.EgressResponded
            ? $"browser launched over the ready egress {runtime.Browser.EgressUrl}"
            : $"browser launched over the egress {runtime.Browser.EgressUrl} that had not answered");
        return handedOver ? 0 : 1;
    }

    private static async Task<int> RunCodexAsync(List<string> rest)
    {
        var action = rest.FirstOrDefault() ?? "help";
        var options = rest.Skip(1).ToList();
        switch (action)
        {
            case "launch":
                return await RunCodexLaunchAsync(options);
            case "update":
                return await RunCodexUpdateAsync(options);
            case "wsl":
                return await RunCodexWslAsync(options);
            default:
                // an unknown action is an error: the usage goes to stderr, only an asked-for help to stdout
                var usage = action == "help" ? Console.Out : Console.Error;
                usage.WriteLine("""
                    usage: pnr codex launch [--check-only] [--restart]
                           pnr codex update [--check]
                           pnr codex wsl status
                           pnr codex wsl update [--distro <name>]

                    launch  start the Codex desktop app with --proxy-server/--proxy-bypass-list
                            and the proxy env (Invoke-CommandInDesktopPackage, codex.* config),
                            bringing the chain up if needed; --restart closes a copy that is
                            already running without our proxy and starts it again
                    update  update the app through the Microsoft Store (versions check first,
                            a running Codex is closed before the Store replaces the package)
                    wsl     the Linux CLI of the WSL projects: status compares the Windows CLI
                            version with every distro's runtime, update brings the running ones
                            in step (the package comes from the release CDN through the proxy)
                    """);
                return action == "help" ? 0 : 1;
        }
    }

    private static async Task<int> RunCodexLaunchAsync(List<string> rest)
    {
        var checkOnly = false;
        var forceRestart = false;
        foreach (var argument in rest)
        {
            switch (argument)
            {
                case "--check-only":
                    checkOnly = true;
                    break;
                case "--restart":
                    forceRestart = true;
                    break;
                default:
                    Console.Error.WriteLine($"unknown option: {argument} (--check-only | --restart)");
                    return 1;
            }
        }

        var config = LoadConfig();
        if (!config.Codex.Enabled)
        {
            Console.Error.WriteLine("Codex is disabled in config (codex.enabled=false)");
            return 1;
        }

        await using var runtime = ProxyRuntime.FromConfig(config, profile: _profile);
        var progress = ChainStepProgress();

        var restart = false;
        var keptWithoutProxy = false;
        if (!checkOnly)
        {
            var running = runtime.CodexLauncher.InspectRunning();
            var answer = ConfirmRestart(running, "Codex", forceRestart);
            if (answer is null)
            {
                runtime.CodexLauncher.NoteRestartDeclined();
                Console.WriteLine("codex launch cancelled: the running copy works without the proxy");
                return 0;
            }

            restart = answer.Value;
            // nobody to ask: the start only activates the copy that runs without the proxy
            keptWithoutProxy = !restart && running.State == RunningAppState.WithoutProxy;
        }

        var result = await HandOverOnFailureAsync(
            runtime,
            () => runtime.CodexLauncher.LaunchAsync(new LauncherOptions(checkOnly, restart), progress, Interrupt.Token));
        await runtime.WatchdogControl.LastAutoStart; // the re-arm spawn must survive this process
        var handedOver = await HandOverProxyAsync(runtime);
        if (result.Outcome == CodexLaunchOutcome.CheckOnly)
        {
            return ReportCheckOnly(result.ProxyResponding, runtime.CodexLauncher.ProxyUrl);
        }

        if (keptWithoutProxy)
        {
            Console.WriteLine("codex is still the running copy without the proxy (nothing restarted); pass --restart");
            return handedOver ? 0 : 1;
        }

        Console.WriteLine(result.RestartedExisting
            ? $"codex restarted through the proxy (proxy {runtime.CodexLauncher.ProxyUrl}, chain raised: {result.ChainRaised})"
            : $"codex launched (proxy {runtime.CodexLauncher.ProxyUrl}, chain raised: {result.ChainRaised})");
        return handedOver ? 0 : 1;
    }
}
