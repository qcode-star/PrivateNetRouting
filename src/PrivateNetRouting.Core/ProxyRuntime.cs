using PrivateNetRouting.Core.AppUpdate;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Diagnostics;
using PrivateNetRouting.Core.Guard;
using PrivateNetRouting.Core.Launcher;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.Net.Dns;
using PrivateNetRouting.Core.Net.Proxy;
using PrivateNetRouting.Core.Net.Socks;
using PrivateNetRouting.Core.Runtime;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Updater;
using PrivateNetRouting.Core.Watchdog;
using System.Net;
using System.Reflection;
using System.Text.Json;

namespace PrivateNetRouting.Core;

/// <summary>
/// Composition of the forward proxy and the chain from the config — the single assembly point for the
/// WPF application and the CLI. Owns the log, the DoH pool and the proxy itself; Dispose stops everything.
/// </summary>
public sealed class ProxyRuntime : IAsyncDisposable
{
    public AppConfig Config { get; }

    /// <summary>
    /// The profile this runtime runs: its identity scopes the OS-level names (the worker
    /// command lines, the watchdog stopper search) and its config path goes to the elevated
    /// helper and to the settings writes (Reload, the browser profile).
    /// </summary>
    public ProfileContext Profile { get; }

    /// <summary>
    /// The proxy server itself (in-process); the console mode and the worker start it directly.
    /// Null in the skipped shapes (the http mode, or socks5 with forwardProxy.enabled=false):
    /// there is no local proxy.
    /// </summary>
    public ForwardProxyService? ProxyService { get; }

    /// <summary>Port listener management: in-process or a detached worker (forwardProxy.detached).</summary>
    public ForwardProxySupervisor ProxyControl { get; }

    public FileLog Log { get; }

    /// <summary>The DoH pool — the resolver set of the tailscale mode; null in the external-upstream modes.</summary>
    public DohEndpointPool? DohPool { get; }

    public ChainSupervisor Chain { get; }

    public ClaudeLauncher Launcher { get; }

    /// <summary>Codex desktop app launcher (Microsoft Store MSIX, package-context launch).</summary>
    public CodexLauncher CodexLauncher { get; }

    /// <summary>
    /// The owner's manual stop of one desktop app: the launcher's running-copy close on Windows
    /// and the idle stopper's WSL pass for that app — the buttons behind it are the window's,
    /// the chain is not involved.
    /// </summary>
    public AppStopper AppStopper { get; }

    public BrowserLauncher Browser { get; }

    /// <summary>Creation of the browser profile (the "?" help menu dialog): the profile files, the desktop shortcut and the write-back into the user config.</summary>
    public BrowserProfileService BrowserProfile { get; }

    public WatchdogService Watchdog { get; }

    /// <summary>Idle stopper lifecycle from the outside: the detached worker start/stop, liveness by command lines.</summary>
    public WatchdogSupervisor WatchdogControl { get; }

    public ClaudeUpdater Updater { get; }

    /// <summary>Codex desktop app update through the Microsoft Store.</summary>
    public CodexUpdater CodexUpdater { get; }

    /// <summary>The Codex Linux CLI inside the WSL distros: checked at startup and kept in step
    /// with the Windows CLI after a Store update.</summary>
    public CodexWslUpdater CodexWsl { get; }

    public GuardService Guard { get; }

    public DiagnosticsService Diagnostics { get; }

    public LogStore Logs { get; }

    /// <summary>App self-update: the running version against the repository's GitHub releases
    /// (the help-menu item and the one-time start check).</summary>
    public AppUpdateChecker AppUpdate { get; }

    private readonly HttpClient _updaterHttp;

    private readonly IReadOnlyList<FileLog> _allLogs;

    /// <summary>The composition-time values a reload compares against (taken once, before any reload copies fresh values into Config).</summary>
    private readonly object _capturedAtComposition;

    private ProxyRuntime(RuntimeParts parts)
    {
        Profile = parts.Profile;
        Config = parts.Config;
        _capturedAtComposition = AppConfigStore.CapturedAtComposition(Config);
        Log = parts.Log;
        DohPool = parts.DohPool;
        ProxyService = parts.ProxyService;
        ProxyControl = parts.ProxyControl;
        Chain = parts.Chain;
        Launcher = parts.Launcher;
        CodexLauncher = parts.CodexLauncher;
        AppStopper = parts.AppStopper;
        Browser = parts.Browser;
        BrowserProfile = parts.BrowserProfile;
        Watchdog = parts.Watchdog;
        WatchdogControl = parts.WatchdogControl;
        Updater = parts.Updater;
        CodexUpdater = parts.CodexUpdater;
        CodexWsl = parts.CodexWsl;
        Guard = parts.Guard;
        Diagnostics = parts.Diagnostics;
        Logs = parts.Logs;
        AppUpdate = parts.AppUpdate;
        _updaterHttp = parts.UpdaterHttp;
        _allLogs = parts.AllLogs;
    }

    public static ProxyRuntime FromConfig(AppConfig config, string logFileName = "forward-proxy.log", ProfileContext? profile = null) =>
        new RuntimeBuilder(config, profile ?? ProfileContext.Default, logFileName).Build();

    /// <summary>The composed object graph of <see cref="ProxyRuntime"/>, one cohesive boundary per subsystem.</summary>
    private sealed class RuntimeParts
    {
        public required ProfileContext Profile { get; init; }

        public required AppConfig Config { get; init; }

        public required FileLog Log { get; init; }

        public required IReadOnlyList<FileLog> AllLogs { get; init; }

        public required HttpClient UpdaterHttp { get; init; }

        public DohEndpointPool? DohPool { get; init; }

        public ForwardProxyService? ProxyService { get; init; }

        public required ForwardProxySupervisor ProxyControl { get; init; }

        public required ChainSupervisor Chain { get; init; }

        public required ClaudeLauncher Launcher { get; init; }

        public required CodexLauncher CodexLauncher { get; init; }

        public required AppStopper AppStopper { get; init; }

        public required BrowserLauncher Browser { get; init; }

        public required BrowserProfileService BrowserProfile { get; init; }

        public required WatchdogService Watchdog { get; init; }

        public required WatchdogSupervisor WatchdogControl { get; init; }

        public required ClaudeUpdater Updater { get; init; }

        public required CodexUpdater CodexUpdater { get; init; }

        public required CodexWslUpdater CodexWsl { get; init; }

        public required GuardService Guard { get; init; }

        public required DiagnosticsService Diagnostics { get; init; }

        public required LogStore Logs { get; init; }

        public required AppUpdateChecker AppUpdate { get; init; }
    }

    /// <summary>
    /// Builds the object graph subsystem by subsystem from the config. The mode-specific pieces
    /// (the SOCKS5 dialer, the DoH pool and the forward proxy) are decided in one place each;
    /// the shared OS adapters and log set are created once and handed to the factories.
    /// </summary>
    private sealed class RuntimeBuilder
    {
        private readonly AppConfig _config;
        private readonly ProfileContext _profile;
        private readonly string _logFileName;
        private readonly ChainMode _mode;
        private readonly bool _external;
        private readonly bool _skipProxy;
        private readonly TcpPortProbe _ports = new();
        private readonly WmiProcessFinder _processes = new();
        private readonly TcpConnectionTable _tcpTable = new();
        private readonly WslProcessRunner _wsl = new();
        private readonly List<FileLog> _allLogs = [];

        public RuntimeBuilder(AppConfig config, ProfileContext profile, string logFileName)
        {
            _config = config;
            _profile = profile;
            _logFileName = logFileName;
            _mode = config.Chain.EffectiveMode;
            // the external-upstream modes (socks5, http): the trusted upstream resolves the names
            // carried by the CONNECT — nothing in this process resolves anything
            _external = _mode is ChainMode.Socks5 or ChainMode.Http;
            // the skipped shapes (the http mode, or socks5 with forwardProxy.enabled=false): no local
            // proxy at all — the applications point at the external upstream itself, the supervisor is
            // a no-op
            _skipProxy = AppProxyEndpoint.IsSkipped(config);
        }

        public ProxyRuntime Build()
        {
            var config = _config;
            var log = NewLog(_logFileName);
            var socks = BuildSocksClient();
            var (pool, resolver) = BuildDoh(log, socks);
            var marker = new ActivityMarker(
                config.ForwardProxy.ActivityMarkerPath,
                TimeSpan.FromSeconds(config.ForwardProxy.ActivityTouchIntervalSeconds));
            var proxy = BuildProxy(log, socks, resolver, marker);
            var proxyControl = BuildProxyControl(log, proxy);

            var watchdogLog = NewLog("watchdog.log");
            var watchdogControl = new WatchdogSupervisor(config.Watchdog, _processes, watchdogLog, profile: _profile);
            var chain = BuildChain(NewLog("chain.log"), socks, proxyControl, watchdogControl, marker);

            var powershell = new PowerShellRunner(config.PowerShellPath);
            var (launcher, codexLauncher, appStopper) = BuildLaunchers(chain, powershell);
            var (browser, browserProfile) = BuildBrowser(chain);
            var watchdog = BuildWatchdog(chain, watchdogLog);

            var updaterHttp = CreateUpdaterHttp(config);
            var (updater, codexUpdater, codexWsl) = BuildUpdaters(chain, marker, updaterHttp, powershell);
            var guard = BuildGuard(chain, powershell);
            var (appUpdate, diagnostics, logs) = BuildHostServices(chain, proxyControl, guard);

            return new ProxyRuntime(new RuntimeParts
            {
                Profile = _profile,
                Config = config,
                Log = log,
                AllLogs = _allLogs,
                UpdaterHttp = updaterHttp,
                DohPool = pool,
                ProxyService = proxy,
                ProxyControl = proxyControl,
                Chain = chain,
                Launcher = launcher,
                CodexLauncher = codexLauncher,
                AppStopper = appStopper,
                Browser = browser,
                BrowserProfile = browserProfile,
                Watchdog = watchdog,
                WatchdogControl = watchdogControl,
                Updater = updater,
                CodexUpdater = codexUpdater,
                CodexWsl = codexWsl,
                Guard = guard,
                Diagnostics = diagnostics,
                Logs = logs,
                AppUpdate = appUpdate,
            });
        }

        private FileLog NewLog(string fileName)
        {
            var log = new FileLog(
                Path.Combine(_config.Logging.Directory, fileName),
                _config.Logging.EffectiveLevel,
                _config.Logging.MaxBytes,
                _config.Logging.Keep);
            _allLogs.Add(log);
            return log;
        }

        private Socks5Client? BuildSocksClient()
        {
            var (upstream, upstreamUser, upstreamPassword) = ResolveUpstream(_config);
            // the http mode has no SOCKS5 dialer at all: the provided HTTP upstream is the clients'
            // endpoint and nothing in this process dials through it — the tailscale section may stay
            // empty there, so building a client from its empty listener would fail the composition
            return _mode == ChainMode.Http
                ? null
                : new Socks5Client(upstream, upstreamUser, upstreamPassword);
        }

        /// <summary>
        /// The DoH machinery is a tailscale-mode tool: the sidecar's own resolution is poisoned by
        /// the bans, so names resolve through the tailnet DoH (discovered from the netmap or taken
        /// from the seed set). In the external-upstream modes the trusted upstream resolves the
        /// name carried by the CONNECT — no pool is built and no probes run.
        /// </summary>
        private (DohEndpointPool? Pool, CachingDnsResolver? Resolver) BuildDoh(FileLog log, Socks5Client? socks)
        {
            if (_external)
            {
                log.Info(_mode == ChainMode.Http
                    ? "doh: not used in the http mode: names go to the HTTP upstream with the CONNECT"
                    : "doh: not used in the socks5 mode: names go to the upstream with the CONNECT");
                return (null, null);
            }

            var fp = _config.ForwardProxy;
            var seed = fp.DohSeed
                .Select(s => DohEndpoint.TryParse(s, out var ep) && ep is not null ? ep : null)
                .OfType<DohEndpoint>()
                .ToList();
            var rejected = fp.DohSeed.Count - seed.Count;
            if (rejected > 0)
            {
                log.Warn($"doh: skipped malformed seed endpoints: {rejected}");
            }

            // netmap discovery reads the tailnet config through the sidecar pipe; disabled — the
            // pool lives on the seed set alone
            IDohEndpointSource? source = fp.DohDiscovery.Enabled
                ? new TailscaleNetmapDohSource(_config.Chain.Tailscale, log)
                : null;
            if (source is null && seed.Count == 0)
            {
                log.Warn("doh: discovery is off and the seed set is empty — name resolution will not work");
            }

            var pool = new DohEndpointPool(
                socks!,
                seed,
                log,
                TimeSpan.FromSeconds(fp.DohRefreshSeconds),
                TimeSpan.FromSeconds(fp.DohProbeTimeoutSeconds),
                TimeSpan.FromSeconds(fp.DohDeadCooldownSeconds),
                fp.DohProbeName,
                source);
            var resolver = new CachingDnsResolver(
                new DohResolver(socks!, pool, TimeSpan.FromSeconds(fp.DohTimeoutSeconds)),
                TimeSpan.FromSeconds(fp.CacheTtlMinSeconds),
                TimeSpan.FromSeconds(fp.CacheTtlMaxSeconds));
            return (pool, resolver);
        }

        private ForwardProxyService? BuildProxy(FileLog log, Socks5Client? socks, CachingDnsResolver? resolver, ActivityMarker marker)
        {
            if (_skipProxy)
            {
                log.Info(_mode == ChainMode.Http
                    ? $"forward-proxy: the http mode runs no local proxy — the applications point at {_config.Chain.Http.Upstream}"
                    : $"forward-proxy: skipped in the socks5 mode (forwardProxy.enabled=false) — the applications point at {_config.Chain.Socks5.Upstream}");
                if (_mode == ChainMode.Http && _config.ForwardProxy.Enabled)
                {
                    log.Warn("forward-proxy: forwardProxy.enabled=true is ignored in the http mode — the provided HTTP upstream is the applications endpoint");
                }

                return null;
            }

            return new ForwardProxyService(
                _config.ForwardProxy, resolver, socks!, marker, log,
                passHostNameToUpstream: _mode == ChainMode.Socks5,
                // the bypass zones leave this machine directly, whichever chain mode is running;
                // the providers read the live config so a reload updates the route without a restart
                direct: new DirectRoute(
                    () => _config.BypassDomains,
                    () => _config.AllBanNames,
                    new SystemDnsResolver(),
                    new TcpDirectDialer()));
        }

        private ForwardProxySupervisor BuildProxyControl(FileLog log, ForwardProxyService? proxy) =>
            new(_config.ForwardProxy, proxy, _ports, _tcpTable, _processes, log,
                skipped: _skipProxy,
                skippedAppsEndpoint: _skipProxy ? AppProxyEndpoint.Address(_config) : null,
                skippedReason: _skipProxy ? SkipReason(_config) : null,
                stopChannel: new NamedEventProxyStopChannel(),
                profile: _profile);

        private ChainSupervisor BuildChain(
            FileLog chainLog,
            Socks5Client? socks,
            ForwardProxySupervisor proxyControl,
            WatchdogSupervisor watchdogControl,
            ActivityMarker marker)
        {
            var config = _config;
            var elevated = new ElevatedRunner(config.Chain.Tailscale, chainLog, configPath: _profile.ConfigPath);
            return new ChainSupervisor(
                config.Chain,
                proxyControl,
                new SidecarDaemon(config.Chain.Tailscale, _ports, _processes, chainLog, elevated,
                    new TailscaleVersionProbe(config.Chain.Tailscale.TailscaledPath, log: chainLog)),
                new SidecarKeeper(config.Chain.Tailscale, _processes, chainLog),
                new SidecarCli(config.Chain.Tailscale),
                chainLog,
                ct => ChainHealthAsync(config, ct),
                // after every successful raise the idle stopper re-arms itself (watchdog.autoStart);
                // fire and forget: the raise result must not wait for the worker spawn — the pending
                // task is tracked on the supervisor so a CLI process can await it before exiting
                () =>
                {
                    // a raise is activity: a stopper that is already past its idle verdict re-checks
                    // the usage under the operation lock and must not take the fresh chain down. The
                    // skipped shapes do not read the marker (no local proxy touches it)
                    if (!_skipProxy)
                    {
                        marker.Touch();
                    }

                    watchdogControl.TrackAutoStart();
                },
                // a completed stop takes the idle stopper down with the chain (awaited: "chain down"
                // means no stoppers either — the GUI and `pnr chain down` return to a clean state)
                ct => watchdogControl.StopAsync(ct),
                _external
                    ? ct => EgressCheckAsync(config, socks, chainLog, ct)
                    : null,
                // the first node login picks up the control server of the machine's system tailscale
                // when the config names none
                new SystemControlUrlFinder(config.Chain.Tailscale, chainLog).FindAsync,
                proxyDisabled: !config.ForwardProxy.Enabled);
        }

        private (ClaudeLauncher Launcher, CodexLauncher CodexLauncher, AppStopper AppStopper) BuildLaunchers(
            ChainSupervisor chain,
            PowerShellRunner powershell)
        {
            var config = _config;
            var launcher = new ClaudeLauncher(
                config,
                chain,
                ct => ChainHealthAsync(config, ct),
                _processes,
                NewLog("launcher.log"));

            var codexLauncher = new CodexLauncher(
                config,
                chain,
                ct => ChainHealthAsync(config, ct),
                _processes,
                NewLog("codex-launcher.log"),
                powershell);

            // the owner's manual stop: the launchers' running-copy close plus the idle stopper's WSL
            // script for exactly one app (the script is the same; only its pass flags differ)
            var appStopper = new AppStopper(config, launcher, codexLauncher);
            return (launcher, codexLauncher, appStopper);
        }

        private (BrowserLauncher Browser, BrowserProfileService Profile) BuildBrowser(ChainSupervisor chain)
        {
            var config = _config;
            var browserLog = NewLog("browser.log");
            var browser = new BrowserLauncher(config, chain, browserLog, _processes);
            var browserProfile = new BrowserProfileService(
                config,
                new WScriptShortcutFactory(),
                browserLog,
                persist: mutate => AppConfigStore.Update(mutate, _profile.ConfigPath, createMissing: _profile.IsDefault),
                profile: _profile);
            return (browser, browserProfile);
        }

        private WatchdogService BuildWatchdog(ChainSupervisor chain, FileLog watchdogLog)
        {
            var config = _config;
            IWslAppHost? wslHost = config.Wsl.Distros.Count == 0
                ? null
                : new WslAppHostStopper(
                    config.Wsl.Distros,
                    config.Claude.Enabled,
                    config.Codex.Enabled,
                    _wsl);
            // The idle stopper also reads the chain's egress listener: the browser profile goes straight
            // there (mitigating the application proxy), so its live connections are what keeps the chain
            // from being stopped under an open browser. In the external-upstream modes the egress is
            // external — stopping the chain does not cut the browser, and the port means nothing (0).
            // The proxy port is the applications proxy endpoint: the local listener's port in the
            // default shape, the external endpoint's in a skipped one (the clients connect there all
            // the same).
            var egressPort = _mode == ChainMode.Tailscale
                ? Socks5Client.ParseEndPoint(config.Chain.Tailscale.SocksListen).Port
                : 0;
            var usage = new ClaudeUsageProbe(
                _processes,
                new TcpEstablishedConnectionCounter(),
                AppProxyEndpoint.Port(config),
                _skipProxy ? null : config.ForwardProxy.ActivityMarkerPath,
                config.Codex.ProcessName,
                egressPort,
                RunningApp.PackageInstallMarker(config.Codex.PackageName),
                // an external endpoint is told apart by its address too (the port alone would match
                // any connection to the same port number elsewhere); a loopback one is ours by port
                _skipProxy && !IPAddress.IsLoopback(AppProxyEndpoint.EndPoint(config).Address)
                    ? AppProxyEndpoint.EndPoint(config).Address
                    : null,
                // a profile owns one app: the other app's processes belong to the other profile's
                // chain and must not keep this one alive (or vice versa)
                countClaude: config.Claude.Enabled,
                countCodex: config.Codex.Enabled,
                systemProxyUsesUs: () => SystemProxyRoute.UsesLocalProxy(config, new WinInetSystemProxyStore()));
            return new WatchdogService(config.Watchdog, usage, wslHost, chain, watchdogLog);
        }

        private static HttpClient CreateUpdaterHttp(AppConfig config)
        {
            // the download goes through the applications proxy endpoint (the local CONNECT proxy, or
            // the external mixed inbound in the skipped shape); the global HttpClient timeout is
            // disabled — the limit is set per fragment (chunkTimeoutSeconds)
            return new HttpClient(new SocketsHttpHandler
            {
                Proxy = new WebProxy(AppProxyEndpoint.Url(config)),
                UseProxy = true,
                // a redirect could silently steer the download off the package host; the size query
                // and the range requests fail on a non-2xx/206 answer instead of following it
                AllowAutoRedirect = false,
            })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }

        private (ClaudeUpdater Updater, CodexUpdater CodexUpdater, CodexWslUpdater CodexWsl) BuildUpdaters(
            ChainSupervisor chain,
            ActivityMarker marker,
            HttpClient updaterHttp,
            PowerShellRunner powershell)
        {
            var config = _config;
            var updaterLog = NewLog("updater.log");
            var updater = new ClaudeUpdater(
                config,
                chain,
                ct => ChainHealthAsync(config, ct),
                new PowerShellAppxPackageSource(powershell, updaterLog),
                new PowerShellJournalUrlFinder(config.Claude.Update, powershell, updaterLog),
                new UpdateFeedUrlFinder(updaterHttp, config.Claude.Update, updaterLog),
                new FragmentDownloader(updaterHttp, config.Claude.Update, updaterLog),
                marker,
                // the native Claude Code CLI is a claude.exe too: only the MSIX app's own processes
                // (by the install path) may be closed and killed for the update
                new RunningClaudeProcessSource(RunningApp.PackageInstallMarker(config.Claude.Update.PackageName)),
                updaterLog);

            // the Codex update goes through the Microsoft Store: the check and the install do not
            // touch the proxy chain at all (the Store CDN is not a banned domain); the offered
            // version is named by OpenAI's manifest under a banned host — it is asked only when the
            // chain is already alive, through the same proxied client the Claude feed uses
            var codexUpdaterLog = NewLog("codex-updater.log");
            var codexUpdater = new CodexUpdater(
                config,
                new PowerShellAppxPackageSource(powershell, codexUpdaterLog),
                new StoreUpdateSource(),
                // the OpenAI ChatGPT app shares the executable name: only the Codex package's own
                // processes (by the install path) may be closed and killed for the update
                new RunningClaudeProcessSource(RunningApp.PackageInstallMarker(config.Codex.PackageName)),
                new CodexVersionManifest(updaterHttp, config.Codex.Update, codexUpdaterLog),
                codexUpdaterLog);

            // the WSL Codex runtime: the desktop app provisions it once and never refreshes it; the
            // Linux package comes from OpenAI's release CDN through the same proxied client (the host
            // is under the ban — a direct fetch cannot even resolve)
            var codexWslLog = NewLog("codex-wsl.log");
            var codexWsl = new CodexWslUpdater(
                config,
                new PowerShellAppxPackageSource(powershell, codexWslLog),
                new WindowsCodexCli(config.Codex.Wsl),
                _wsl,
                updaterHttp,
                chain,
                ct => ChainHealthAsync(config, ct),
                codexWslLog);
            return (updater, codexUpdater, codexWsl);
        }

        private GuardService BuildGuard(ChainSupervisor chain, PowerShellRunner powershell)
        {
            var config = _config;
            var guardLog = NewLog("guard.log");
            return new GuardService(
                config,
                new RegistryEgressPolicyStore(),
                new PowerShellBanSystemOps(config, powershell),
                new ClaudeSettingsGuard(config),
                new CodexSettingsGuard(config),
                new FileCodexRequirementsStore(config.Codex.RequirementsPath),
                new WslConfigGuard(config, _wsl),
                new WinInetSystemProxyStore(),
                new ElevatedRunner(
                    config.Chain.Tailscale,
                    guardLog,
                    executor: (command, resultFile) => GuardElevatedCommands.Execute(command, resultFile, _profile.ConfigPath),
                    configPath: _profile.ConfigPath),
                guardLog,
                ct => ChainHealthAsync(config, ct));
        }

        private (AppUpdateChecker AppUpdate, DiagnosticsService Diagnostics, LogStore Logs) BuildHostServices(
            ChainSupervisor chain,
            ForwardProxySupervisor proxyControl,
            GuardService guard)
        {
            var config = _config;
            var appUpdate = new AppUpdateChecker(
                Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0),
                new GitHubAppReleaseFeed(),
                NewLog("appupdate.log"));

            var logs = new LogStore(config.Logging.Directory);
            var diagnostics = new DiagnosticsService(
                config,
                chain,
                proxyControl,
                _tcpTable,
                _processes,
                ct => ChainProbeAsync(config, ct),
                guard.GetCoreStatusAsync,
                logs,
                profile: _profile);
            return (appUpdate, diagnostics, logs);
        }
    }

    private static async Task<bool> ChainHealthAsync(AppConfig config, CancellationToken ct) =>
        (await ChainProbeAsync(config, ct)).Ok;

    /// <summary>
    /// The external-upstream egress check (socks5/http): a CONNECT-dial by name straight through
    /// the upstream — the same per-connection shape as the clients' own path (the name rides the
    /// tunnel, the upstream resolves on its side). socks5 speaks the SOCKS5 handshake; the http
    /// upstream answers HTTP CONNECT itself, so the roundtrip goes straight against it.
    /// </summary>
    private static async Task<bool> EgressCheckAsync(
        AppConfig config,
        Socks5Client? socks,
        FileLog log,
        CancellationToken ct)
    {
        try
        {
            var fp = config.ForwardProxy;
            if (config.Chain.EffectiveMode == ChainMode.Http)
            {
                var endpoint = Socks5Client.ParseEndPoint(config.Chain.Http.Upstream);
                return await ProxyHealthCheck.CheckAsync(
                    endpoint.Address.ToString(),
                    endpoint.Port,
                    fp.HealthCheckHost,
                    fp.HealthCheckPort,
                    TimeSpan.FromSeconds(fp.SocksTimeoutSeconds),
                    ct);
            }

            using var connection = await (socks ?? throw new InvalidOperationException("forward-proxy: no SOCKS5 dialer in the http mode")).ConnectAsync(
                fp.HealthCheckHost,
                fp.HealthCheckPort,
                TimeSpan.FromSeconds(fp.SocksTimeoutSeconds),
                ct);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // the check's own deadline (the SOCKS timeout) fired while the caller still waits:
            // "not reachable yet", like every transport error — the poll retries to its deadline.
            // Only the caller's own cancellation surfaces as OperationCanceledException.
            log.Debug("chain: egress check timed out");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Debug($"chain: egress check failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>The skipped-shape log line: which mode skipped the local proxy and what stands in for it.</summary>
    private static string SkipReason(AppConfig config) =>
        config.Chain.EffectiveMode == ChainMode.Http
            ? $"forward-proxy: skipped in the http mode — the applications point at {config.Chain.Http.Upstream}"
            : $"forward-proxy: skipped in the socks5 mode (forwardProxy.enabled=false) — the applications point at {config.Chain.Socks5.Upstream}";

    private static Task<HealthProbeResult> ChainProbeAsync(AppConfig config, CancellationToken ct)
    {
        var endpoint = AppProxyEndpoint.EndPoint(config);
        return ProxyHealthCheck.ProbeAsync(
            endpoint.Address.ToString(),
            endpoint.Port,
            config.ForwardProxy.HealthCheckHost,
            config.ForwardProxy.HealthCheckPort,
            TimeSpan.FromSeconds(15),
            ct);
    }

    public Task StartAsync(CancellationToken ct = default) => ProxyControl.StartAsync(ct);

    public Task StopAsync() => ProxyControl.StopAsync();

    /// <summary>
    /// The in-process proxy handed over to a detached worker (the tray "Exit", the CLI commands
    /// that leave a client behind) under the chain operation lock, bounded by
    /// forwardProxy.handoverLockWaitSeconds.
    /// </summary>
    public Task HandOverProxyAsync(CancellationToken ct) =>
        Chain.HandOverProxyAsync(ProxyControl.DetachAsync, TimeSpan.FromSeconds(Config.ForwardProxy.HandoverLockWaitSeconds), ct);

    /// <summary>
    /// For the warning after a manual stop: the command that switches the system proxy off, when
    /// Windows still points at this chain's local proxy; null — nothing to warn about. A warning
    /// only, so an unreadable registry is logged and says nothing.
    /// </summary>
    public string? SystemProxyLeftOnCommand()
    {
        try
        {
            return SystemProxyRoute.UsesLocalProxy(Config, new WinInetSystemProxyStore())
                ? SystemProxyRoute.OffCommand(Profile)
                : null;
        }
        catch (Exception ex)
        {
            Log.Warn($"chain stop: the system proxy state cannot be read: {ex.Message}");
            return null;
        }
    }

    /// <summary>Re-reads the user config into the shared AppConfig object (the chain card "Reload" button).</summary>
    public void ReloadConfig()
    {
        // a reload must not materialize a named profile's vanished file from the defaults
        AppProfile.EnsureConfigured(Profile);
        ConfigNeedsRestart = AppConfigStore.ReloadInto(Config, Profile.ConfigPath, _capturedAtComposition);
    }

    /// <summary>
    /// Whether the user file holds values this process cannot apply without a restart: the
    /// forwardProxy and chain sections (ReloadConfig keeps them as built — the proxy, the chain
    /// and every derived endpoint stay consistent) or a value the composition handed to its
    /// components as a copy (the logs, the PowerShell path, the application markers, the WSL
    /// distro list). The flag stays true until the file matches the running values again or the
    /// application restarts.
    /// </summary>
    public bool ConfigNeedsRestart { get; private set; }

    /// <summary>The SOCKS5 upstream for the proxy's dials: in the socks5 mode — the external
    /// trusted proxy from chain.socks5 (with its RFC 1929 credentials); in the tailscale
    /// mode — the sidecar's own listener (chain.tailscale.socksListen), which needs no
    /// authentication. Deriving it from the daemon's listener keeps the address in one place:
    /// the proxy cannot drift from the listener it must dial. The http mode never builds the
    /// proxy (there is no dialer for an HTTP upstream and nothing needs one) — the value it
    /// gets here is never used.</summary>
    internal static (string EndPoint, string User, string Password) ResolveUpstream(AppConfig config) =>
        config.Chain.EffectiveMode == ChainMode.Socks5
            ? (config.Chain.Socks5.Upstream,
                config.Chain.Socks5.User,
                config.Chain.Socks5.Password)
            : (config.Chain.Tailscale.SocksListen, "", "");

    public Task<bool> CheckHealthAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var endpoint = AppProxyEndpoint.EndPoint(Config);
        return ProxyHealthCheck.CheckAsync(
            endpoint.Address.ToString(),
            endpoint.Port,
            Config.ForwardProxy.HealthCheckHost,
            Config.ForwardProxy.HealthCheckPort,
            timeout,
            ct);
    }

    public async ValueTask DisposeAsync()
    {
        // ConfigureAwait: Dispose is awaited blocking from the GUI (OnExit) — without it the
        // shutdown chain hits the captured Dispatcher context and deadlocks the process
        if (ProxyService is not null)
        {
            await ProxyService.DisposeAsync().ConfigureAwait(false);
        }

        DohPool?.Dispose();
        foreach (var log in _allLogs)
        {
            log.Dispose();
        }

        _updaterHttp.Dispose();
    }
}
