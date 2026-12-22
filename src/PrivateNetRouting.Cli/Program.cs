using PrivateNetRouting.Core;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Guard;
using PrivateNetRouting.Core.Net.Proxy;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Updater;
using PrivateNetRouting.Core.Watchdog;

namespace PrivateNetRouting.Cli;

/// <summary>
/// Headless mode: proxy — runs the forward proxy in the console
/// (or brings up a detached worker), chain — chain control (status/up/down), check —
/// CONNECT roundtrip, status — diagnostics summary, logs —
/// viewing/rotation of logs, config — path/initialization. Elevated commands (--elevated-*)
/// are executed by the internal helper and it exits; --proxy-worker and --watchdog-worker — the bodies
/// of the detached proxy and idle-stop workers.
/// </summary>
internal static partial class Program
{
    /// <summary>Cancelled by the first Ctrl+C; the long-running commands take their token from here.</summary>
    private static readonly CancellationTokenSource Interrupt = new();

    /// <summary>The profile this command runs (--profile &lt;name&gt;; the default config without it).</summary>
    private static ProfileContext _profile = ProfileContext.Default;

    private static async Task<int> Main(string[] args)
    {
        string? profileName;
        try
        {
            profileName = AppProfile.ParseName(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }

        _profile = AppProfile.Resolve(profileName);
        // the dispatchers below see the arguments without the global option
        var rest = AppProfile.WithoutOption(args).ToArray();
        var first = rest.FirstOrDefault() ?? "help";
        if (first == ForwardProxySupervisor.WorkerMarker)
        {
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                stop.Cancel();
            };
            return await ProxyWorker.RunAsync(stop.Token, args);
        }

        // the detached idle-stop worker: a chain raise from a CLI process spawns this exe with
        // the marker (WatchdogSupervisor.WorkerHostNames), so the CLI hosts the worker too
        if (first == WatchdogSupervisor.WorkerMarker)
        {
            return await Task.Run(() => WatchdogWorker.RunAsync(args, CancellationToken.None));
        }

        if (ElevatedHelperArguments.IsHelperCommand(first))
        {
            var resultFile = ElevatedHelperArguments.ParseOption(rest, ElevatedHelperArguments.ResultFileOption);
            if (resultFile is null)
            {
                Console.Error.WriteLine($"error: {first} is an internal helper command and requires {ElevatedHelperArguments.ResultFileOption}");
                return 2;
            }

            // the config of the user who asked: this process may run as another account (over-the-shoulder UAC)
            var configPath = ElevatedHelperArguments.ParseOption(rest, ElevatedHelperArguments.ConfigOption);
            var profileEnvironment = ElevatedHelperArguments.ParseOptions(rest, ElevatedHelperArguments.EnvOption);
            return GuardElevatedCommands.IsCommand(first)
                ? GuardElevatedCommands.Execute(first, resultFile, configPath, profileEnvironment)
                : ElevatedChainCommands.Execute(first, resultFile, configPath, profileEnvironment);
        }

        // the text carries em dashes, arrows and ellipses: an OEM code page would mangle them
        try
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        }
        catch (IOException)
        {
            // no console attached: the redirected streams keep their default encoding
        }

        // one Ctrl+C handler for every command: the first press cancels the running operation through
        // Interrupt, a second one (the operation did not stop) falls through to the default hard kill
        Console.CancelKeyPress += (_, e) =>
        {
            if (!Interrupt.IsCancellationRequested)
            {
                e.Cancel = true;
                Interrupt.Cancel();
            }
        };

        try
        {
            return first switch
            {
                "--version" or "version" => Version(),
                "help" or "--help" or "-h" or "-?" or "/?" => Help(),
                "proxy" => await RunProxyAsync(rest.Skip(1).ToList()),
                "chain" => await RunChainAsync(rest.Skip(1).ToList()),
                "check" => await RunCheckAsync(rest.Skip(1).ToList()),
                "status" => await RunStatusAsync(rest.Skip(1).ToList()),
                "logs" => RunLogsCommand(rest.Skip(1).ToList()),
                "launch" => await RunLaunchAsync(rest.Skip(1).ToList()),
                "browser" => await RunBrowserAsync(rest.Skip(1).ToList()),
                "codex" => await RunCodexAsync(rest.Skip(1).ToList()),
                "update" => await RunUpdateAsync(rest.Skip(1).ToList()),
                "watchdog" => await RunWatchdogAsync(rest.Skip(1).ToList()),
                "guard" => await RunGuardAsync(rest.Skip(1).ToList()),
                "config" => ConfigCommand(rest.Skip(1).ToList()),
                _ => UnknownCommand(first),
            };
        }
        catch (OperationCanceledException) when (Interrupt.IsCancellationRequested)
        {
            Console.Error.WriteLine("cancelled");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Without flags — expert mode: the proxy runs in this process (Ctrl+C to stop),
    /// regardless of forwardProxy.detached. With --detached — bring up a detached worker
    /// (it survives the command exit) and return.
    /// </summary>
    private static async Task<int> RunProxyAsync(List<string> rest)
    {
        var detached = false;
        foreach (var argument in rest)
        {
            switch (argument)
            {
                case "--detached":
                    detached = true;
                    break;
                default:
                    Console.Error.WriteLine($"unknown option: {argument} (--detached)");
                    return 1;
            }
        }

        var config = LoadConfig();
        if (AppProxyEndpoint.IsSkipped(config))
        {
            Console.WriteLine(AppProxyEndpoint.SkipReason(config));
            return 0;
        }

        if (!config.ForwardProxy.Enabled)
        {
            Console.WriteLine("forward proxy is disabled in config (forwardProxy.enabled=false)");
            return 0;
        }

        if (detached)
        {
            config.ForwardProxy.Detached = true; // the flag overrides the config — for this run only
            await using var runtime = ProxyRuntime.FromConfig(config, profile: _profile);
            await runtime.ProxyControl.StartAsync(CancellationToken.None);
            Console.WriteLine($"forward proxy: listening on {string.Join(", ", runtime.ProxyControl.ListenerEndpoints)} (detached worker)");
            Console.WriteLine($"log: {runtime.Log.FilePath}");
            return 0;
        }

        if (config.ForwardProxy.Detached)
        {
            Console.WriteLine("note: forwardProxy.detached=true — the detached worker may hold the port; stop it first (pnr chain down)");
        }

        config.ForwardProxy.Detached = false; // the foreground mode overrides the config — for this run only
        await using var consoleRuntime = ProxyRuntime.FromConfig(config, profile: _profile);
        try
        {
            // through the supervisor, not the raw service: only that start registers the proxy stop
            // channel, so the detached idle stopper (and `pnr chain down`) can ask this process to
            // stop its own listener instead of leaving a half-stopped chain behind
            await consoleRuntime.ProxyControl.StartAsync(Interrupt.Token);
            if (consoleRuntime.ProxyService is not { } service || !service.IsRunning)
            {
                Console.Error.WriteLine("forward proxy: the port is held by another owner — nothing to run in this process (see the log)");
                return 1;
            }

            Console.WriteLine($"forward proxy: listening on {string.Join(", ", consoleRuntime.ProxyControl.ListenerEndpoints)}");
            Console.WriteLine($"log: {consoleRuntime.Log.FilePath}");
            Console.WriteLine("Ctrl+C to stop");
            while (!Interrupt.Token.IsCancellationRequested && service.IsRunning)
            {
                // a channel-requested stop (the idle stopper) releases the listener without a
                // Ctrl+C — this loop is what ends the command then
                await Task.Delay(500, Interrupt.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C is how this command is meant to end
        }

        Console.WriteLine("forward proxy: stopped");
        return 0;
    }

    private static async Task<int> RunChainAsync(List<string> rest)
    {
        var action = rest.FirstOrDefault() ?? "status";
        if (RejectExtraArguments("pnr chain status|up|down", rest, 1))
        {
            return 1;
        }

        // before the config is loaded: a typo must not create the default config file
        if (action is not ("status" or "up" or "down"))
        {
            Console.Error.WriteLine($"unknown action: {action} (status | up | down)");
            return 1;
        }

        var config = LoadConfig();
        await using var runtime = ProxyRuntime.FromConfig(config, profile: _profile);
        var progress = ChainStepProgress();

        switch (action)
        {
            case "status":
                var state = await runtime.Chain.GetStateAsync(Interrupt.Token);
                var skipProxy = AppProxyEndpoint.IsSkipped(config);
                if (config.Chain.EffectiveMode != ChainMode.Tailscale)
                {
                    var external = config.Chain.EffectiveMode == ChainMode.Http
                        ? config.Chain.Http.Upstream
                        : string.IsNullOrEmpty(config.Chain.Socks5.User)
                            ? config.Chain.Socks5.Upstream
                            : $"{config.Chain.Socks5.User}@{config.Chain.Socks5.Upstream}";
                    Console.WriteLine($"upstream:  {external}, {(state.UpstreamReachable is true ? "reachable" : state.UpstreamReachable is false ? "no route" : "not checked")}");
                }
                else
                {
                    Console.WriteLine($"daemon:    listener {(state.DaemonHttpListening ? "up" : "down")}, process {(state.DaemonProcessAlive ? "alive" : "not found")}");
                    Console.WriteLine($"keeper:    {(state.KeeperRunning ? "running" : "not found")}");
                    Console.WriteLine($"node:      BackendState={state.BackendState ?? "no response"}");
                }

                Console.WriteLine(skipProxy
                    ? $"proxy:     skipped (the applications point at {AppProxyEndpoint.Address(config)}), health {(state.ProxyHealthy ? "alive" : "failed")}"
                    : $"proxy:     {(state.ProxyRunning == true ? $"running ({string.Join(", ", runtime.ProxyControl.ListenerEndpoints)})" : "stopped")}, health {(state.ProxyHealthy ? "alive" : "failed")}");
                Console.WriteLine(state.IsFullyUp ? "chain: fully up" : state.IsStopped ? "chain: stopped" : "chain: partial");
                return 0;

            case "up":
                await HandOverOnFailureAsync(runtime, () => runtime.Chain.EnsureRunningAsync(progress, Interrupt.Token));
                Console.WriteLine("chain is up");
                await runtime.WatchdogControl.LastAutoStart; // the re-arm spawn must survive this process
                return await HandOverProxyAsync(runtime) ? 0 : 1;

            case "down":
                await runtime.Chain.StopAsync(progress, Interrupt.Token);
                Console.WriteLine("chain is stopped");
                if (runtime.SystemProxyLeftOnCommand() is { } off)
                {
                    Console.Error.WriteLine("warning: the Windows system proxy still points at this chain: other programs have "
                        + $"no network until you raise it or run: {off}");
                }

                return 0;

            default:
                throw new InvalidOperationException($"unhandled chain action: {action}");
        }
    }

    /// <summary>
    /// For the commands that leave a client behind (a launched app, a browser, a raised chain):
    /// the in-process forward proxy would die with this process and the client would be left
    /// pointed at a dead port, so the listener goes to a detached worker first — the same
    /// handover as the tray "Exit". A no-op when a worker, the GUI or nobody holds the port, and
    /// in the skipped shapes. False — the worker did not come up; the caller exits non-zero.
    /// </summary>
    private static Task<bool> HandOverProxyAsync(ProxyRuntime runtime) => HandOverProxyAsync(runtime, null);

    /// <summary>The handover failed after a chain was raised by a command that leaves no client of its own.</summary>
    private const string ChainLeftUpMessage =
        "the chain was raised, but nothing will listen on the proxy address once this command exits";

    /// <summary>
    /// Runs a step that may raise the chain (a launch, a browser start, an update, `chain up`): when
    /// it fails after the raise, the in-process listener would die with this command while the
    /// daemon and the keeper stay — so the failure path, too, waits for the stopper's re-arm and
    /// hands the proxy over before the exception is reported.
    /// </summary>
    private static async Task<T> HandOverOnFailureAsync<T>(ProxyRuntime runtime, Func<Task<T>> step)
    {
        try
        {
            return await step();
        }
        catch
        {
            await AwaitAutoStartQuietlyAsync(runtime);
            await HandOverProxyAsync(runtime, ChainLeftUpMessage);
            if (runtime.Chain.RaisedByThisProcess.Any)
            {
                Console.Error.WriteLine($"what this command raised stays up; take it down with \"{PnrCommand("chain down")}\"");
            }

            throw;
        }
    }

    private static Task HandOverOnFailureAsync(ProxyRuntime runtime, Func<Task> step) =>
        HandOverOnFailureAsync(runtime, async () =>
        {
            await step();
            return true;
        });

    /// <summary>The re-arm spawn on a failure path: its own failure must not replace the one being reported.</summary>
    private static async Task AwaitAutoStartQuietlyAsync(ProxyRuntime runtime)
    {
        try
        {
            await runtime.WatchdogControl.LastAutoStart;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"the idle stopper could not be re-armed: {ex.Message}");
        }
    }

    private static async Task<bool> HandOverProxyAsync(ProxyRuntime runtime, string? consequence)
    {
        try
        {
            await runtime.HandOverProxyAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            // a worker that cannot be spawned (Win32Exception) is the same failed handover: on an
            // error path it must not replace the exception being reported
            Console.Error.WriteLine($"the forward proxy could not be handed over to a background worker: {ex.Message}");
            Console.Error.WriteLine(consequence
                ?? "the client was started, but nothing will listen on the proxy address once this command exits");
            return false;
        }
    }

    private static async Task<int> RunCheckAsync(List<string> rest)
    {
        if (RejectExtraArguments("pnr check", rest, 0))
        {
            return 1;
        }

        var config = LoadConfig();
        var fp = config.ForwardProxy;
        var endpoint = AppProxyEndpoint.EndPoint(config);
        Console.WriteLine($"CONNECT-roundtrip {endpoint} -> {fp.HealthCheckHost}:{fp.HealthCheckPort}...");
        await using var runtime = ProxyRuntime.FromConfig(config, profile: _profile);
        var alive = await runtime.CheckHealthAsync(Interrupt.Token);
        Console.WriteLine(alive ? "chain is alive" : "chain is not responding");
        return alive ? 0 : 2;
    }

    /// <summary>
    /// State summary, read-only: chain processes and listener
    /// owners (PID), WSL bind, proxy counters, activity marker age, detailed
    /// CONNECT roundtrip, policy and ban, watchdog liveness. A fully stopped chain —
    /// a short message: this is normal while Claude and Codex are not needed.
    /// </summary>
    private static async Task<int> RunStatusAsync(List<string> rest)
    {
        if (RejectExtraArguments("pnr status", rest, 0))
        {
            return 1;
        }

        var config = LoadConfig();
        await using var runtime = ProxyRuntime.FromConfig(config, profile: _profile);
        var summary = await runtime.Diagnostics.GetSummaryAsync(Interrupt.Token);
        if (summary.ChainStopped)
        {
            var apps = (config.Claude.Enabled, config.Codex.Enabled) switch
            {
                (true, true) => "Claude and Codex are",
                (true, false) => "Claude is",
                (false, true) => "Codex is",
                _ => "no app is",
            };
            Console.WriteLine($"chain ({AppProxyEndpoint.Address(config)}) is stopped — normal while {apps} not needed.");
            Console.WriteLine("Raise it: the window's launch button, pnr launch, pnr codex launch, or pnr chain up.");
            return 0;
        }

        foreach (var section in summary.Sections)
        {
            Console.WriteLine($"{section.Key}:");
            foreach (var line in section.Lines)
            {
                Console.WriteLine($"  {line.Name,-34} {line.Value}");
            }
        }

        return 0;
    }

    /// <summary>
    /// The answer to a [y/N] question, lower-cased. The end of the input is not a "no": Ctrl+C
    /// at the prompt ends the read this way and is a cancel, anything else (Ctrl+Z) leaves the
    /// question unanswered — an error, so nothing is started.
    /// </summary>
    private static string ReadAnswer()
    {
        if (Console.ReadLine() is { } line)
        {
            return line.Trim().ToLowerInvariant();
        }

        Console.WriteLine();
        // the read can return before the Ctrl+C handler has run on its own thread
        if (Interrupt.Token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(500)))
        {
            throw new OperationCanceledException(Interrupt.Token);
        }

        throw new InvalidOperationException("the question was not answered (end of input); nothing was started");
    }

    /// <summary>A command to suggest to the owner, with this run's profile.</summary>
    private static string PnrCommand(string command) =>
        _profile.IsDefault ? $"pnr {command}" : $"pnr {AppProfile.Option} {_profile.Name} {command}";

    private static int ConfigCommand(List<string> rest)
    {
        var action = rest.FirstOrDefault() ?? "path";
        if (RejectExtraArguments("pnr config path|init", rest, 1))
        {
            return 1;
        }

        switch (action)
        {
            case "path":
                Console.WriteLine(_profile.ConfigPath);
                return 0;
            case "init":
                // the one command that creates a named profile: LoadConfig would refuse a missing one
                var config = AppConfigStore.CreateProfile(_profile);
                Console.WriteLine(_profile.ConfigPath);
                Console.WriteLine(config.ForwardProxy.Enabled
                    ? "created (or already present) with default values"
                    : "created (or already present); forward proxy is disabled");
                if (!_profile.IsDefault)
                {
                    Console.Error.WriteLine(
                        $"warning: before running profile '{_profile.Name}' alongside another one, give it its own ports " +
                        $"(forwardProxy.listen {config.ForwardProxy.Listen}, chain.tailscale.socksListen {config.Chain.Tailscale.SocksListen}, " +
                        $"chain.tailscale.httpListen {config.Chain.Tailscale.HttpListen}) and leave guard.managePolicy " +
                        $"({(config.Guard.ManagePolicy ? "true" : "false")}) and guard.manageSystemProxy " +
                        $"({(config.Guard.ManageSystemProxy ? "true" : "false")}) on in one profile only");
                }

                return 0;
            default:
                Console.Error.WriteLine($"unknown action: {action} (path | init)");
                return 1;
        }
    }

    /// <summary>
    /// The config of this command's profile: a named profile must exist (it is created explicitly
    /// by `config init`), so a missing file is a clear error rather than a silent default-ports twin.
    /// </summary>
    private static AppConfig LoadConfig()
    {
        AppProfile.EnsureConfigured(_profile);
        return AppConfigStore.LoadOrCreate(_profile.ConfigPath);
    }

    /// <summary>The one step printer shared by every CLI flow that reports chain progress.</summary>
    private static SyncProgress<ChainStep> ChainStepProgress(string indent = "") =>
        new(step => Console.WriteLine($"{indent}[{step.Status,-7}] {step.Component}: {step.Detail}"));

    /// <summary>Synchronous IProgress: without a synchronization context Progress&lt;T&gt; would print out of order from the thread pool.</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        private readonly object _gate = new();

        public void Report(T value)
        {
            lock (_gate)
            {
                report(value);
            }
        }
    }

    /// <summary>The version of the running build (the part before "+" of the informational version is the release).</summary>
    private static int Version()
    {
        var assembly = typeof(Program).Assembly;
        var version = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>()
            .Select(a => a.InformationalVersion)
            .FirstOrDefault() ?? assembly.GetName().Version?.ToString() ?? "unknown";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        Console.WriteLine($"pnr {(plus > 0 ? version[..plus] : version)}");
        return 0;
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"unknown command: {command} (pnr help lists the commands)");
        return 1;
    }

    /// <summary>
    /// A command that takes at most <paramref name="allowed"/> positional arguments: anything past
    /// them (a misspelled flag included) is an error instead of being silently ignored.
    /// </summary>
    private static bool RejectExtraArguments(string usage, List<string> rest, int allowed)
    {
        if (rest.Count <= allowed)
        {
            return false;
        }

        Console.Error.WriteLine($"unexpected argument: {rest[allowed]} ({usage})");
        return true;
    }
}
