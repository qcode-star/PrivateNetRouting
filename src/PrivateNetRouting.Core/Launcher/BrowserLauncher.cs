using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Core.Launcher;

/// <summary>
/// Proxy bypass lists for the browser profile. Zone domains are shared with the Claude launcher
/// (launcher.bypassDomains); separately, top-level domains that go around the
/// egress (*.ru and neighbors: local sites must not go out through the foreign exit).
/// </summary>
public static class BrowserBypassList
{
    /// <summary>
    /// Chromium-compatible list (--proxy-bypass-list, separator ";", CIDR supported):
    /// the base Claude list (localhost/private ranges/tailnet subnet) + domains in both
    /// forms + *.tld.
    /// </summary>
    public static string BuildChromium(IEnumerable<string> domains, IEnumerable<string> tlds)
    {
        var parts = new List<string> { ClaudeBypassList.Build(domains) };
        parts.AddRange(TrimTlds(tlds).Select(tld => "*." + tld));
        return string.Join(";", parts);
    }

    /// <summary>
    /// Firefox network.proxy.no_proxies_on (separator ",", CIDR NOT supported — names
    /// only): each zone domain in two forms — bare and with a leading dot (subdomains) + *.tld.
    /// </summary>
    public static string BuildFirefoxNoProxies(IEnumerable<string> domains, IEnumerable<string> tlds)
    {
        var parts = new List<string> { "localhost", "127.0.0.1", "::1", "*.local" };
        foreach (var zone in BypassZone.NormalizeAll(domains))
        {
            parts.Add(zone);
            parts.Add("." + zone);
        }

        parts.AddRange(TrimTlds(tlds).Select(tld => "*." + tld));
        return string.Join(", ", parts);
    }

    private static IEnumerable<string> TrimTlds(IEnumerable<string> tlds) => BypassZone.NormalizeAll(tlds);
}

/// <summary>
/// Launch modes: normal, and "report the egress state only". A private window and a URL come only
/// from the caller (the CLI flags): the profile itself opens as it is — the tabs of the last
/// session are restored by the profile, there is no URL configured for it.
/// </summary>
public sealed record BrowserLauncherOptions(
    bool CheckOnly = false,
    bool Private = false,
    string? Url = null,

    /// <summary>
    /// Asked before a launch when the egress does not answer; true — the launch goes ahead.
    /// The wording and the offer belong to the caller's UI; in the tailscale mode the launcher
    /// raises the chain itself right after a confirmed answer (the egress is our chain's listener
    /// there). Null — a dead egress fails the launch without asking.
    /// </summary>
    Func<CancellationToken, Task<bool>>? ConfirmDeadEgress = null,

    /// <summary>Records the chain links the launch's bring-up starts itself (the GUI rolls exactly those back on a cancel); null — not recorded.</summary>
    ChainRaisedLinks? RaisedLinks = null)
{
    public static BrowserLauncherOptions Default { get; } = new();
}

public enum BrowserLaunchOutcome
{
    /// <summary>The browser is started with the profile.</summary>
    Launched,

    /// <summary>--check-only mode: the egress state is reported, the browser was not started.</summary>
    CheckOnly,

    /// <summary>The owner refused the question about a dead egress: nothing was started.</summary>
    Cancelled,

    /// <summary>Our browser instance is already running on the profile: no second instance was started.</summary>
    AlreadyRunning,
}

public sealed record BrowserLaunchResult(BrowserLaunchOutcome Outcome, bool EgressResponded, TimeSpan Elapsed);

/// <summary>
/// Browser launcher for the profile created once (BrowserProfileService). There is no chain of its
/// own in the browser's path: the profile goes through the browser egress chosen by browser.egress
/// (BrowserEgress) — the application's forward proxy by default, the chain's final egress as the
/// self-sufficient alternative. Before a launch the egress is checked with a TCP probe; the only
/// case the launcher touches the chain is a confirmed answer about a dead egress when the egress
/// is ours to raise (the forward proxy while the chain runs it, the sidecar's listener in the
/// tailscale mode — never an external upstream).
/// Firefox gets its user.js rewritten on every launch through the application — the egress address
/// and the bypass list stay fresh, and the desktop shortcut reads the same file;
/// Chromium takes everything from the command line and keeps no proxy in the profile, so an
/// application launch brings the proxy switches of the profile's desktop shortcut up to date.
/// </summary>
public sealed class BrowserLauncher(
    AppConfig config,
    IChainSupervisor chain,
    FileLog log,
    IProcessFinder processFinder,
    Func<ProcessStartInfo, Process?>? startProcess = null,
    Func<string, bool>? fileExists = null,
    IReadOnlyList<string>? everydayRoots = null,
    IShortcutStore? shortcuts = null)
{
    private readonly Func<ProcessStartInfo, Process?> _startProcess = startProcess ?? (psi => Process.Start(psi));
    private readonly Func<string, bool> _fileExists = fileExists ?? File.Exists;

    /// <summary>Serialises launches in this process; the WMI visibility grace covers the next caller.</summary>
    private readonly SemaphoreSlim _launchGate = new(1, 1);
    private DateTime _lastLaunchUtc = DateTime.MinValue;
    private static readonly TimeSpan LaunchVisibilityGrace = TimeSpan.FromSeconds(5);

    /// <summary>Browser launcher log.</summary>
    public FileLog Log => log;

    /// <summary>The profile is created: the family and the profile directory are set.</summary>
    public bool IsConfigured => config.Browser.IsConfigured;

    /// <summary>The egress the profile goes through (host:port).</summary>
    public string EgressEndpoint => BrowserEgress.Resolve(config);

    /// <summary>The egress as a proxy URL ("scheme://host:port") for command lines and logs.</summary>
    public string EgressUrl => BrowserEgress.ProxyUrl(config);

    /// <summary>
    /// True — a dead egress is fixed by raising the chain: the forward proxy is part of the chain
    /// bring-up in both modes, and the chain egress is ours in the tailscale mode only — the
    /// external upstreams of the socks5/http modes are not. With the local proxy skipped (the
    /// http mode, or socks5 + forwardProxy.enabled=false) the "forward-proxy" egress is that same
    /// external endpoint — not ours to raise either.
    /// </summary>
    public bool ChainOwnsEgress =>
        config.Browser.EgressMode == BrowserEgressMode.Chain
            ? config.Chain.EffectiveMode == ChainMode.Tailscale
            : !AppProxyEndpoint.IsSkipped(config);

    public string BuildChromiumBypassList() =>
        BrowserBypassList.BuildChromium(config.BypassDomains, config.DirectTlds);

    public string BuildFirefoxNoProxies() =>
        BrowserBypassList.BuildFirefoxNoProxies(config.BypassDomains, config.DirectTlds);

    /// <summary>
    /// Readiness of the egress: a plain TCP connect (a SOCKS5 handshake would add nothing to the
    /// verdict). The caller's cancellation propagates as OperationCanceledException; a timeout or a
    /// refused connection is a warning in the log and false.
    /// </summary>
    public async Task<bool> IsEgressReachableAsync(CancellationToken ct)
    {
        IPEndPoint endpoint;
        try
        {
            endpoint = BrowserEgress.ResolveEndpoint(config);
        }
        catch (FormatException ex)
        {
            log.Warn($"browser: the egress address is not usable: {ex.Message}");
            return false;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, config.Browser.ProbeTimeoutSeconds)));
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(endpoint.Address, endpoint.Port, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.Warn($"browser: egress {endpoint} is not responding ({ex.Message})");
            return false;
        }
    }

    /// <param name="progress">The chain bring-up steps — only the confirmed dead-egress path raises the chain.</param>
    public async Task<BrowserLaunchResult> LaunchAsync(
        BrowserLauncherOptions options,
        IProgress<ChainStep>? progress,
        CancellationToken ct)
    {
        if (!IsConfigured)
        {
            throw new InvalidOperationException("the browser profile is not created yet");
        }

        await _launchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await LaunchLockedAsync(options, progress, ct).ConfigureAwait(false);
        }
        finally
        {
            _launchGate.Release();
        }
    }

    private async Task<BrowserLaunchResult> LaunchLockedAsync(
        BrowserLauncherOptions options,
        IProgress<ChainStep>? progress,
        CancellationToken ct)
    {
        EnsureProfileFolderIsOurs();
        var watch = Stopwatch.StartNew();
        WarnAboutChainEgressResolution();
        var reachable = await IsEgressReachableAsync(ct).ConfigureAwait(false);
        if (reachable)
        {
            log.Info($"browser: egress {EgressUrl} responds");
        }

        if (options.CheckOnly)
        {
            log.Info("browser: check-only, browser is not started");
            return new BrowserLaunchResult(BrowserLaunchOutcome.CheckOnly, reachable, watch.Elapsed);
        }

        if (IsOurBrowserRunning() || DateTime.UtcNow - _lastLaunchUtc < LaunchVisibilityGrace)
        {
            log.Info("browser: already running with our profile — not starting a second instance");
            return new BrowserLaunchResult(BrowserLaunchOutcome.AlreadyRunning, reachable, watch.Elapsed);
        }

        if (!reachable)
        {
            if (options.ConfirmDeadEgress is null)
            {
                throw new IOException($"the browser egress {EgressEndpoint} is not responding");
            }

            if (!await options.ConfirmDeadEgress(ct).ConfigureAwait(false))
            {
                log.Info("browser: the dead egress was not confirmed — launch cancelled");
                return new BrowserLaunchResult(BrowserLaunchOutcome.Cancelled, false, watch.Elapsed);
            }

            if (ChainOwnsEgress)
            {
                log.Info("browser: raising the chain (confirmed by the owner)");
                await chain.EnsureRunningAsync(progress, options.RaisedLinks, ct).ConfigureAwait(false);

                // the answer is taken before the raise: report what the egress does now, not what it did
                reachable = await IsEgressReachableAsync(ct).ConfigureAwait(false);
                log.Info(reachable
                    ? $"browser: egress {EgressUrl} responds after the raise"
                    : $"browser: egress {EgressUrl} still does not respond after the raise");
            }
            else
            {
                log.Info("browser: launching over the upstream that did not answer (confirmed by the owner)");
            }
        }

        LaunchBrowser(options);
        _lastLaunchUtc = DateTime.UtcNow;
        return new BrowserLaunchResult(BrowserLaunchOutcome.Launched, reachable, watch.Elapsed);
    }

    /// <summary>
    /// Whether our browser instance is already running (a process with our profile in the command line).
    /// Launching Firefox again on the same profile hits the profile lock — instead, the application
    /// window is shown (like the Claude shortcut mode).
    /// </summary>
    public bool IsOurBrowserRunning()
    {
        if (config.Browser.Kind is not { } kind || !IsConfigured)
        {
            return false;
        }

        // the executable the launch would start; a configured one that is gone and has no
        // substitute still names the process
        var exeName = Path.GetFileNameWithoutExtension(FindExecutable(kind) ?? config.Browser.ExecutablePath);
        if (string.IsNullOrEmpty(exeName))
        {
            return false;
        }
        // the profile has to stand alone as an argument value — `…\profile` is not `…\profile2` —
        // and without a trailing separator: the command line builder trims it from the launch
        var profileDir = Path.TrimEndingDirectorySeparator(config.Browser.ProfileDir);
        try
        {
            return processFinder
                .FindByNameContains(exeName)
                .Any(p => ProcessMatch.ContainsArgumentValue(p.CommandLine, profileDir));
        }
        catch (Exception ex)
        {
            log.Warn($"browser: process scan failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// The chain's own SOCKS5 in the tailscale mode is the sidecar's listener: it resolves names
    /// with the system resolver (tsdial never consults the netstack DNS), and the direct-access ban
    /// blackholes exactly the AI names there — through this egress they do not open. The http
    /// mode's chain egress is an HTTP proxy: the name rides the CONNECT and is resolved on the
    /// upstream side — no warning applies there.
    /// </summary>
    private void WarnAboutChainEgressResolution()
    {
        if (config.Browser.EgressMode == BrowserEgressMode.Chain && config.Chain.EffectiveMode == ChainMode.Tailscale)
        {
            log.Warn(
                "browser: the egress is the chain's own SOCKS5 — it resolves names via the system resolver, " +
                "so names blocked from direct access will not open through it (browser.egress=forward-proxy avoids that)");
        }
    }

    /// <summary>
    /// A Firefox launch rewrites user.js (and plants the marker), so the configured folder passes
    /// the creation dialog's rule first: only an absent/empty folder or one this application wrote
    /// is written into. A hand-edited config (or an older build's record) pointing at an everyday
    /// profile, or at any other folder, is refused before the egress probe or a chain raise.
    /// Chromium carries everything on the command line, but over the everyday data a running
    /// browser would swallow the launch and open a window without the proxy, so that folder is
    /// refused too. Only a fresh (absent/empty) folder gets the WebRTC policy seed at launch, a
    /// non-empty folder is left untouched.
    /// </summary>
    private void EnsureProfileFolderIsOurs()
    {
        // Chromium: the configured path is passed so that a profile from before the marker, which
        // carries browser data of its own, stays trusted outside the everyday locations
        var firefox = config.Browser.Kind == BrowserKind.Firefox;
        var folder = BrowserProfileFiles.ClassifyFolder(
            config.Browser.ProfileDir, firefox ? null : config.Browser.ProfileDir, everydayRoots);
        if (folder == BrowserProfileFolderKind.BrowserUserData
            || (firefox && folder == BrowserProfileFolderKind.Foreign))
        {
            log.Warn($"browser: {config.Browser.ProfileDir} is not a profile this application created ({folder}) - launch refused, nothing written");
            throw new InvalidOperationException(
                $"the browser profile folder {config.Browser.ProfileDir} is not one this application created; " +
                "create the profile again from the dialog (a new or empty folder)");
        }
    }

    /// <summary>
    /// The configured shortcut, when it exists and starts our profile: only its two proxy switches
    /// are rewritten, whatever else the owner put there stays. A deleted shortcut is not re-created,
    /// and a failure never blocks the launch.
    /// </summary>
    private void RefreshShortcut(string profileDir)
    {
        var path = config.Browser.ShortcutPath;
        if (shortcuts is null || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (shortcuts.ReadShortcut(path) is not { } shortcut
                || !ProcessMatch.ContainsArgumentValue(shortcut.Arguments, Path.TrimEndingDirectorySeparator(profileDir)))
            {
                return;
            }

            var updated = WithSwitch(shortcut.Arguments, "--proxy-server", EgressUrl);
            updated = WithSwitch(updated, "--proxy-bypass-list", BuildChromiumBypassList());
            if (updated != shortcut.Arguments)
            {
                shortcuts.SetShortcutArguments(path, updated);
                log.Info($"browser: desktop shortcut updated (egress {EgressUrl})");
            }
        }
        catch (Exception ex)
        {
            log.Warn($"browser: cannot update the desktop shortcut {path}: {ex.Message}");
        }
    }

    /// <summary>The command line with the switch set to the value: replaced in place, or put first.</summary>
    private static string WithSwitch(string commandLine, string name, string value)
    {
        var token = BrowserProfileCommandLine.ToCommandLine([$"{name}={value}"]);
        // the whole argument, quoted as one or with a quoted value
        var pattern = new Regex($@"(?<!\S)(""{name}=[^""]*""|{name}=(""[^""]*""|[^\s""])*)");
        return pattern.IsMatch(commandLine)
            ? pattern.Replace(commandLine, _ => token, 1)
            : $"{token} {commandLine}";
    }

    private void LaunchBrowser(BrowserLauncherOptions options)
    {
        var kind = config.Browser.Kind ?? throw new InvalidOperationException("the browser profile is not created yet");
        var profileDir = config.Browser.ProfileDir;
        var executable = ResolveExecutable(kind);
        if (kind == BrowserKind.Firefox)
        {
            // user.js is ours; refreshing it on every application launch keeps the egress address
            // and the bypass list of the file fresh for the button and the desktop shortcut alike
            var endpoint = BrowserEgress.ResolveEndpoint(config);
            BrowserProfileFiles.Create(
                kind,
                profileDir,
                BrowserEgress.Scheme(config),
                endpoint.Address.ToString(),
                endpoint.Port,
                BuildFirefoxNoProxies());
            log.Info($"browser: user.js refreshed (egress {EgressUrl}, bypass list rewritten)");
        }
        else if (BrowserProfileFiles.ClassifyFolder(profileDir) == BrowserProfileFolderKind.Fresh)
        {
            // a browser-created fresh profile would have no WebRTC policy and could leak the real
            // address: seed it the same way the creation dialog does; a non-empty folder is the
            // owner's data and is never written into
            var endpoint = BrowserEgress.ResolveEndpoint(config);
            BrowserProfileFiles.Create(
                kind,
                profileDir,
                BrowserEgress.Scheme(config),
                endpoint.Address.ToString(),
                endpoint.Port,
                BuildFirefoxNoProxies());
            log.Info($"browser: WebRTC policy seeded in the fresh Chromium profile {profileDir}");
        }

        if (kind != BrowserKind.Firefox)
        {
            RefreshShortcut(profileDir);
        }

        var args = BrowserProfileCommandLine.Build(
            kind,
            profileDir,
            EgressUrl,
            BuildChromiumBypassList(),
            options.Private,
            options.Url);
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = true,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        Start(info, executable);
        log.Info(kind == BrowserKind.Firefox
            ? $"browser: firefox started with the profile {profileDir}"
            : $"browser: chrome started (--proxy-server={EgressUrl})");
    }

    /// <summary>The configured executable when it exists, otherwise the first standard place; null — neither.</summary>
    private string? FindExecutable(BrowserKind kind) =>
        _fileExists(config.Browser.ExecutablePath)
            ? config.Browser.ExecutablePath
            : BrowserExecutableLocator.Find(kind, _fileExists);

    private string ResolveExecutable(BrowserKind kind)
    {
        var configured = config.Browser.ExecutablePath;
        if (FindExecutable(kind) is { } found)
        {
            if (configured.Length > 0 && found != configured)
            {
                log.Info($"browser: the configured executable is not available, using {found}");
            }

            return found;
        }

        var tried = configured.Length > 0 ? configured + "; " : "";
        throw new IOException(
            $"browser executable not found ({tried}looked in: {string.Join(", ", BrowserExecutableLocator.Candidates(kind))})");
    }

    private void Start(ProcessStartInfo info, string exe)
    {
        try
        {
            using var started = _startProcess(info);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            throw new IOException($"failed to start the browser ({exe}): {ex.Message}", ex);
        }
    }
}
