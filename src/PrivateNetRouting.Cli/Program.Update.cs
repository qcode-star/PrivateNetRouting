using PrivateNetRouting.Core;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Updater;
using PrivateNetRouting.Core.Watchdog;

namespace PrivateNetRouting.Cli;

internal static partial class Program
{
    private static async Task<int> RunCodexUpdateAsync(List<string> rest)
    {
        var checkOnly = false;
        foreach (var argument in rest)
        {
            switch (argument)
            {
                case "--check":
                    checkOnly = true;
                    break;
                default:
                    Console.Error.WriteLine($"unknown option: {argument} (--check)");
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
        var check = await runtime.CodexUpdater.CheckAsync(Interrupt.Token);
        Console.WriteLine($"installed: {check.Installed.Version} (package {check.Installed.Name})");
        if (check.StoreUnavailable)
        {
            Console.WriteLine("the Store did not answer the update search");
            return 1;
        }

        if (!check.UpdateAvailable)
        {
            Console.WriteLine("up to date — the Store has nothing newer");
            return 0;
        }

        Console.WriteLine(check.OfferedVersion is null
            ? "update available (the Store did not name the version)"
            : $"update available: {check.OfferedVersion}");
        if (checkOnly)
        {
            return 0;
        }

        var progress = new SyncProgress<UpdateProgress>(p =>
            Console.WriteLine($"[{p.Phase}] {p.Message}"));
        var update = await runtime.CodexUpdater.UpdateAsync(progress, Interrupt.Token);
        if (!update.VersionChanged)
        {
            // a Store item that completed without registering a new version is not "updated"
            Console.Error.WriteLine(
                $"codex: {update.Package.Version} — the version did not change after the Store update");
            return 1;
        }

        Console.WriteLine($"codex updated: {check.Installed.Version} -> {update.Package.Version}");
        return 0;
    }

    private static async Task<int> RunCodexWslAsync(List<string> rest)
    {
        var action = rest.FirstOrDefault() ?? "status";
        var options = rest.Skip(1).ToList();
        switch (action)
        {
            case "status":
                return await RunCodexWslStatusAsync(options);
            case "update":
                return await RunCodexWslUpdateAsync(options);
            default:
                var usage = action == "help" ? Console.Out : Console.Error;
                usage.WriteLine("""
                    usage: pnr codex wsl status
                           pnr codex wsl update [--distro <name>]

                    status  the Windows CLI version and every configured distro's runtime version
                    update  bring the running distros' runtimes to the Windows CLI version; the
                            Linux package is downloaded from the release CDN through the proxy
                            chain (the host is under the direct-access ban)
                    """);
                return action == "help" ? 0 : 1;
        }
    }

    private static async Task<int> RunCodexWslStatusAsync(List<string> rest)
    {
        if (rest.Count > 0)
        {
            Console.Error.WriteLine($"unknown option: {rest[0]}");
            return 1;
        }

        var config = LoadConfig();
        if (!config.Codex.Enabled)
        {
            Console.Error.WriteLine("Codex is disabled in config (codex.enabled=false)");
            return 1;
        }

        await using var runtime = ProxyRuntime.FromConfig(config, profile: _profile);
        if (!runtime.CodexWsl.IsConfigured)
        {
            Console.WriteLine("the Codex WSL runtime is not configured (codex.wsl.enabled / wsl.distros)");
            return 0;
        }

        var status = await runtime.CodexWsl.CheckAsync(Interrupt.Token);
        if (status.WindowsVersion is null)
        {
            Console.Error.WriteLine(status.Detail ?? "cannot read the Windows Codex CLI version");
            return 1;
        }

        Console.WriteLine($"windows CLI: {status.WindowsVersion}");
        foreach (var distro in status.Distros)
        {
            if (!distro.Running)
            {
                Console.WriteLine($"  {distro.Distro}: not running");
                continue;
            }

            if (distro.Unreadable)
            {
                Console.WriteLine($"  {distro.Distro}: version unreadable ({distro.Detail})");
                continue;
            }

            var version = distro.Version ?? "not provisioned";
            Console.WriteLine(distro.Matches(status.WindowsVersion)
                ? $"  {distro.Distro}: {version} (up to date)"
                : $"  {distro.Distro}: {version} (update needed)");
        }

        return 0;
    }

    private static async Task<int> RunCodexWslUpdateAsync(List<string> rest)
    {
        string? onlyDistro = null;
        for (var i = 0; i < rest.Count; i++)
        {
            switch (rest[i])
            {
                case "--distro":
                    if (i + 1 >= rest.Count || rest[i + 1].StartsWith("-", StringComparison.Ordinal))
                    {
                        Console.Error.WriteLine("option --distro requires a value");
                        return 1;
                    }

                    if (onlyDistro is not null)
                    {
                        Console.Error.WriteLine("option --distro specified more than once");
                        return 1;
                    }

                    onlyDistro = rest[++i];
                    break;
                default:
                    Console.Error.WriteLine($"unknown option: {rest[i]} (--distro <name>)");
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
        if (!runtime.CodexWsl.IsConfigured)
        {
            Console.Error.WriteLine("the Codex WSL runtime is not configured (codex.wsl.enabled / wsl.distros)");
            return 1;
        }

        var progress = new SyncProgress<UpdateProgress>(p => Console.WriteLine($"[{p.Phase}] {p.Message}"));
        var chainProgress = ChainStepProgress();
        CodexWslUpdateResult result;
        try
        {
            result = await HandOverOnFailureAsync(
                runtime,
                () => runtime.CodexWsl.UpdateAsync(progress, chainProgress, Interrupt.Token, onlyDistro));
        }
        catch (OperationCanceledException) when (Interrupt.IsCancellationRequested)
        {
            throw; // Main reports the cancel (exit 130)
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"codex WSL runtime: {ex.Message}");
            return 1;
        }

        await runtime.WatchdogControl.LastAutoStart; // a raise re-arms the stopper — the spawn must survive this process
        var handedOver = await HandOverProxyAsync(runtime, ChainLeftUpMessage);
        foreach (var after in result.After)
        {
            var before = result.Before.FirstOrDefault(b =>
                string.Equals(b.Distro, after.Distro, StringComparison.OrdinalIgnoreCase));
            if (before is null)
            {
                continue;
            }

            if (!after.Running)
            {
                Console.WriteLine($"  {after.Distro}: not running (skipped)");
                continue;
            }

            if (after.Unreadable)
            {
                Console.WriteLine($"  {after.Distro}: version unreadable ({after.Detail})");
                continue;
            }

            Console.WriteLine(before.Version == after.Version
                ? $"  {after.Distro}: {after.Version ?? "not provisioned"} (unchanged)"
                : $"  {after.Distro}: {before.Version ?? "not provisioned"} -> {after.Version ?? "?"}");
        }

        Console.WriteLine($"codex WSL runtime: {result.WindowsVersion}");
        return handedOver ? 0 : 1;
    }

    /// <summary>The apps whose processes keep this profile's chain alive (the same gate as the probe).</summary>
    private static string UsageScope(AppConfig config) => (config.Claude.Enabled, config.Codex.Enabled) switch
    {
        (true, true) => "Claude and Codex usage",
        (true, false) => "Claude usage",
        (false, true) => "Codex usage",
        _ => "no app usage (both apps are disabled)",
    };

    private static async Task<int> RunWatchdogAsync(List<string> rest)
    {
        if (RejectExtraArguments("pnr watchdog", rest, 0))
        {
            return 1;
        }

        var config = LoadConfig();
        await using var runtime = ProxyRuntime.FromConfig(config, profile: _profile);

        // the stopper exists to stop a live chain: over a down one it would only wait forever
        // (the usage probe sees the running Claude and never reports idle)
        var state = await runtime.Chain.GetStateAsync(Interrupt.Token);
        if (!state.IsFullyUp)
        {
            Console.WriteLine("watchdog: the chain is not up — nothing to stop; raise the chain first (pnr chain up)");
            return 1;
        }

        // one stopper is enough: the foreground form refuses beside any running stopper
        var refusal = WatchdogWorker.RefusalReason(
            runtime.WatchdogControl.FindStoppers(), Environment.ProcessId, selfForeground: true, state);
        if (refusal is not null)
        {
            Console.WriteLine($"watchdog: {refusal}");
            return 1;
        }

        Console.WriteLine($"watchdog: checking {UsageScope(config)} every {config.Watchdog.CheckSeconds}s; Ctrl+C to stop");
        if (config.Wsl.Distros.Count == 0)
        {
            Console.WriteLine("watchdog: no distros configured (wsl.distros), the WSL step will be skipped on idle");
        }

        var progress = ChainStepProgress();
        try
        {
            await runtime.Watchdog.RunAsync(progress, Interrupt.Token);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("watchdog: cancelled");
            return 0;
        }

        Console.WriteLine("watchdog: idle stop complete");
        return 0;
    }

    /// <summary>
    /// Manual update of Claude Desktop (MSIX) through the proxy chain. Versions are checked
    /// before bringing up the chain — "nothing to install"
    /// brings up nothing and asks for no UAC.
    /// </summary>
    private static async Task<int> RunUpdateAsync(List<string> rest)
    {
        var options = UpdateOptions.Default;
        var checkOnly = false;
        string? installFrom = null;
        for (var i = 0; i < rest.Count; i++)
        {
            switch (rest[i])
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
                    if (i + 1 >= rest.Count || rest[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        Console.Error.WriteLine("--url requires a value");
                        return 1;
                    }

                    options = options with { ManualUrl = rest[++i] };
                    break;
                case "--install-from":
                    if (i + 1 >= rest.Count || rest[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        Console.Error.WriteLine("--install-from requires a value");
                        return 1;
                    }

                    installFrom = rest[++i];
                    break;
                default:
                    Console.Error.WriteLine($"unknown option: {rest[i]} (--check | --download-only | --force | --keep-file | --keep-running | --url <url> | --install-from <path>)");
                    return 1;
            }
        }

        // a flag the chosen mode would silently ignore is an error: --check is read-only and must
        // never turn into an installation, --install-from installs a given file and never downloads
        if (options.ConflictWith(checkOnly, installFrom is not null) is { } conflict)
        {
            Console.Error.WriteLine(conflict);
            return 1;
        }

        var config = LoadConfig();
        if (!config.Claude.Enabled)
        {
            Console.Error.WriteLine("Claude is disabled in config (claude.enabled=false)");
            return 1;
        }

        await using var runtime = ProxyRuntime.FromConfig(config, profile: _profile);
        var progress = new SyncProgress<UpdateProgress>(p =>
            Console.WriteLine(p.TotalBytes > 0 && p.Phase == UpdatePhase.Download
                ? $"  download {ByteSize.Format(p.DoneBytes)} of {ByteSize.Format(p.TotalBytes)}"
                : $"[{p.Phase.ToString().ToLowerInvariant()}] {p.Message}"));
        var chainProgress = ChainStepProgress("  ");

        if (installFrom is not null)
        {
            var install = await runtime.Updater.InstallAsync(installFrom, options, progress, Interrupt.Token);
            if (install.AlreadyInstalled)
            {
                Console.WriteLine($"up to date: the package is the installed version {install.Package.Version} — nothing to install (pass --force to reinstall it)");
                return 0;
            }

            if (!install.VersionChanged)
            {
                // --force accepts the reinstall it asked for, never an update that did not land
                (install.Reinstall ? Console.Out : Console.Error).WriteLine(install.Reinstall
                    ? $"reinstalled: {install.Package.Version} — the same version, as asked by --force"
                    : $"not installed: {install.Package.Version} — the installed version did not reach the package's after the install");
                return install.Reinstall ? 0 : 1;
            }

            Console.WriteLine($"installed: {install.Package.Version}");
            return 0;
        }

        if (checkOnly)
        {
            var check = await runtime.Updater.CheckAsync(options, Interrupt.Token);
            if (check.Installed is null)
            {
                Console.WriteLine("Claude Desktop is not installed as an MSIX package");
                return 1;
            }

            Console.WriteLine($"installed: {check.Installed.Version}");
            Console.WriteLine(check.PackageUrl is null
                ? "offered:    no package URL from the update feed or the AppX journal (raise the chain or pass --url)"
                : $"offered:    {check.OfferedVersion}  ({check.PackageUrl})");
            // no address known is not "an update exists" — the same rule as the GUI startup check
            Console.WriteLine(check.UpToDate ? "up to date — nothing to do"
                : check.OfferedVersion is null ? "update state unknown — no address to compare against"
                : "update available");
            return 0;
        }

        // the chain may have been raised before a failure — never leave it without its proxy
        var result = await HandOverOnFailureAsync(
            runtime,
            () => runtime.Updater.RunAsync(options, progress, chainProgress, Interrupt.Token));

        await runtime.WatchdogControl.LastAutoStart; // a raise re-arms the stopper — the spawn must survive this process
        // the update raises the chain on its own way to the package: this process holds the
        // in-process listener, and it would die with the command (the daemon and the keeper stay)
        var handedOver = await HandOverProxyAsync(runtime, ChainLeftUpMessage);
        switch (result.Outcome)
        {
            case UpdateOutcome.UpToDate:
                // the feed may have been asked over a chain this run raised: a failed handover
                // leaves it without a proxy — the same failure as after a download
                Console.WriteLine($"up to date: {result.Installed?.Version}");
                return handedOver ? 0 : 1;
            case UpdateOutcome.Downloaded:
                Console.WriteLine($"package ready: {result.PackageFile}");
                Console.WriteLine("install: pnr update --install-from <file>");
                return handedOver ? 0 : 1;
            case UpdateOutcome.Installed:
                Console.WriteLine($"done: {result.Installed?.Version} -> {result.InstalledAfter?.Version}");
                return handedOver ? 0 : 1;
            case UpdateOutcome.NoChange:
                // the run completed but the observation says the version is the same: a failure
                // unless the owner asked for a reinstall on purpose (--force accepts the reinstall
                // it asked for, never an update that did not land)
                (result.Reinstall ? Console.Out : Console.Error).WriteLine(result.Reinstall
                    ? $"reinstalled: {result.InstalledAfter?.Version} — the same version, as asked by --force"
                    : $"no change: {result.InstalledAfter?.Version} — the installed version did not reach the package's after the install");
                return handedOver && result.Reinstall ? 0 : 1;
            default:
                return 1;
        }
    }
}
