using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using PrivateNetRouting.App.Localization;
using PrivateNetRouting.Core;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Net.Socks;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.App;

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly ProxyRuntime _runtime;
    private readonly ITcpConnectionTable _tcpTable = new TcpConnectionTable();
    private ChainState? _lastChainState;
    private string? _chainStateError;
    private string? _checkResultKey;
    private object?[] _checkResultArgs = [];
    private Func<string>? _checkResultComposed;
    private string _endpoints = "—";
    private string _activeConnections = "0";
    private string _totalConnections = "0";
    private string _failedConnections = "0";
    private Brush _failedBrush = Theme.TextSecondary;
    private string _upstreamListeners = "";
    private string? _upstreamToolTip;
    private string _upstreamState = "";
    private Brush _upstreamBrush = Theme.TextMuted;
    private string _configPath = "";
    private bool _idleStopRunning;
    private bool _idleStopUnknown;
    private bool _idleStopBusy;
    private string _idleStopState = "…";
    private Brush _idleStopBrush = Theme.TextMuted;
    private string _chainSummary = "…";
    private Brush _chainStateBrush = Theme.TextMuted;
    private bool _chainOperationRunning;
    private bool _chainOperationCancellable;
    private bool _launchRunning;
    private bool _stopRunning;
    private string? _updateNoticeKey;
    private object?[] _updateNoticeArgs = [];
    private readonly bool _externalUpstream;
    private readonly bool _skipProxy;

    public MainViewModel(ProxyRuntime runtime)
    {
        _runtime = runtime;
        _externalUpstream = runtime.Config.Chain.EffectiveMode != ChainMode.Tailscale;
        _skipProxy = AppProxyEndpoint.IsSkipped(runtime.Config);
        Loc.LanguageChanged += OnLanguageChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Endpoints
    {
        get => _endpoints;
        private set => SetField(ref _endpoints, value);
    }

    public string ActiveConnections
    {
        get => _activeConnections;
        private set => SetField(ref _activeConnections, value);
    }

    public string TotalConnections
    {
        get => _totalConnections;
        private set => SetField(ref _totalConnections, value);
    }

    public string FailedConnections
    {
        get => _failedConnections;
        private set => SetField(ref _failedConnections, value);
    }

    /// <summary>The error counter only raises its voice when there is something to report.</summary>
    public Brush FailedBrush
    {
        get => _failedBrush;
        private set => SetField(ref _failedBrush, value);
    }

    /// <summary>The upstream's listeners: in the tailscale mode the sidecar daemon's HTTP and SOCKS5
    /// ports, in the external-upstream modes the external proxy's address.</summary>
    public string UpstreamListeners
    {
        get => _upstreamListeners;
        private set => SetField(ref _upstreamListeners, value);
    }

    /// <summary>The whole upstream row, which a narrow window trims; the socks5 upstream is named with
    /// its user here, never with the password.</summary>
    public string? UpstreamToolTip
    {
        get => _upstreamToolTip;
        private set => SetField(ref _upstreamToolTip, value);
    }

    /// <summary>State word of the upstream: tailscale — listener presence, external modes — reachability.</summary>
    public string UpstreamState
    {
        get => _upstreamState;
        private set => SetField(ref _upstreamState, value);
    }

    public Brush UpstreamBrush
    {
        get => _upstreamBrush;
        private set => SetField(ref _upstreamBrush, value);
    }

    public string ConfigPath
    {
        get => _configPath;
        set => SetField(ref _configPath, value);
    }

    /// <summary>The idle stopper is running (a stopper process exists).</summary>
    public bool IdleStopRunning => _idleStopRunning;

    public string IdleStopState
    {
        get => _idleStopState;
        private set => SetField(ref _idleStopState, value);
    }

    public Brush IdleStopBrush
    {
        get => _idleStopBrush;
        private set => SetField(ref _idleStopBrush, value);
    }

    /// <summary>
    /// The one checkbox grays out only while its operation runs: it is the persisted preference
    /// (watchdog.autoStart), and a chain that is down turns the next raise into the start — the
    /// handler starts the stopper only over a live chain and otherwise keeps the choice.
    /// </summary>
    public bool CanIdleStop => !_idleStopBusy;

    /// <summary>
    /// Formatted from key+args on every read — survives a language change. An argument that is a
    /// localized word itself comes as a <c>Func&lt;string&gt;</c> and is resolved here as well.
    /// </summary>
    public string CheckResult => _checkResultKey is null
        ? _checkResultComposed?.Invoke() ?? ""
        : Loc.F(_checkResultKey, _checkResultArgs.Select(a => a is Func<string> word ? word() : a).ToArray());

    /// <summary>An error line is marked as one; every other result stays quiet.</summary>
    public Brush CheckResultBrush => _checkResultKey == "Main.ErrorFmt" ? Theme.Bad : Theme.TextSecondary;

    /// <summary>A line with no key of its own (composite results of guard operations), composed on every read.</summary>
    public void SetCheckText(Func<string> compose)
    {
        _checkResultKey = null;
        _checkResultComposed = compose;
        OnPropertyChanged(nameof(CheckResult));
        OnPropertyChanged(nameof(CheckResultBrush));
    }

    /// <summary>The accent dot on the update button — the only in-window announcement of a found update.</summary>
    public Visibility UpdateBadgeVisibility =>
        _updateNoticeKey is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>The versions sit in the button tooltip while an update is announced; otherwise no tooltip at all.</summary>
    public string? UpdateBadgeToolTip => _updateNoticeKey is null ? null : Loc.F(_updateNoticeKey, _updateNoticeArgs);

    public void SetUpdateNotice(string installedVersion, string? offeredVersion)
    {
        if (offeredVersion is null)
        {
            _updateNoticeKey = "Main.Update.Available";
            _updateNoticeArgs = [];
        }
        else
        {
            _updateNoticeKey = "Main.Update.AvailableFmt";
            _updateNoticeArgs = [installedVersion, offeredVersion];
        }

        OnPropertyChanged(nameof(UpdateBadgeVisibility));
        OnPropertyChanged(nameof(UpdateBadgeToolTip));
    }

    /// <summary>The reported state has stopped being true — the version is current, the dot goes away.</summary>
    public void ClearUpdateNotice()
    {
        _updateNoticeKey = null;
        _updateNoticeArgs = [];
        OnPropertyChanged(nameof(UpdateBadgeVisibility));
        OnPropertyChanged(nameof(UpdateBadgeToolTip));
    }

    // --- Codex update badge: the offered version rides OpenAI's manifest and may be unknown ---

    private string? _codexUpdateInstalledVersion;
    private string? _codexUpdateOfferedVersion;

    private string? _codexWslRuntimeVersion;

    private string? _codexWslWindowsVersion;

    /// <summary>The Codex brand dot on the Codex update button: a Store update or a stale WSL runtime.</summary>
    public Visibility CodexUpdateBadgeVisibility =>
        _codexUpdateInstalledVersion is null && _codexWslRuntimeVersion is null
            ? Visibility.Collapsed
            : Visibility.Visible;

    public string? CodexUpdateBadgeToolTip
    {
        get
        {
            var store = _codexUpdateInstalledVersion is null
                ? null
                : _codexUpdateOfferedVersion is null
                    ? Loc.F("Main.CodexUpdate.AvailableFmt", _codexUpdateInstalledVersion)
                    : Loc.F("Main.CodexUpdate.AvailableVersionFmt", _codexUpdateInstalledVersion, _codexUpdateOfferedVersion);
            var wsl = _codexWslRuntimeVersion is null
                ? null
                : Loc.F("Main.CodexUpdate.WslFmt", _codexWslRuntimeVersion, _codexWslWindowsVersion ?? "");
            return (store, wsl) switch
            {
                (null, null) => null,
                (not null, null) => store,
                (null, not null) => wsl,
                _ => $"{store}\n{wsl}",
            };
        }
    }

    public void SetCodexUpdateNotice(string installedVersion, string? offeredVersion)
    {
        _codexUpdateInstalledVersion = installedVersion;
        _codexUpdateOfferedVersion = offeredVersion;
        OnPropertyChanged(nameof(CodexUpdateBadgeVisibility));
        OnPropertyChanged(nameof(CodexUpdateBadgeToolTip));
    }

    public void ClearCodexUpdateNotice()
    {
        _codexUpdateInstalledVersion = null;
        _codexUpdateOfferedVersion = null;
        OnPropertyChanged(nameof(CodexUpdateBadgeVisibility));
        OnPropertyChanged(nameof(CodexUpdateBadgeToolTip));
    }

    public void SetCodexWslNotice(string? runtimeVersion, string windowsVersion)
    {
        _codexWslRuntimeVersion = runtimeVersion ?? "—";
        _codexWslWindowsVersion = windowsVersion;
        OnPropertyChanged(nameof(CodexUpdateBadgeVisibility));
        OnPropertyChanged(nameof(CodexUpdateBadgeToolTip));
    }

    public void ClearCodexWslNotice()
    {
        _codexWslRuntimeVersion = null;
        _codexWslWindowsVersion = null;
        OnPropertyChanged(nameof(CodexUpdateBadgeVisibility));
        OnPropertyChanged(nameof(CodexUpdateBadgeToolTip));
    }

    /// <summary>Bring-up is offered while something in the chain is not up; state unknown — enabled.</summary>
    public bool CanChainUp =>
        !_chainOperationRunning && !_launchRunning && !_stopRunning
        && (_lastChainState is null || !_lastChainState.IsFullyUp);

    /// <summary>
    /// The stop is offered while any chain component is up (state unknown — enabled), and stays
    /// offered while a bring-up or a launch runs: then it is the cancel of the running operation.
    /// </summary>
    public bool CanChainDown
    {
        get
        {
            if (_chainOperationRunning)
            {
                return _chainOperationCancellable;
            }

            if (_launchRunning)
            {
                return true;
            }

            if (_stopRunning)
            {
                return false;
            }

            return _lastChainState is null || !_lastChainState.IsStopped;
        }
    }

    /// <summary>Summary word of the chain card; the rail itself is drawn by the window.</summary>
    public string ChainSummary
    {
        get => _chainSummary;
        private set => SetField(ref _chainSummary, value);
    }

    /// <summary>
    /// Colour of the collapsed card's one status dot: fully up — good, anything up — warning
    /// (a partial chain is present but not usable), nothing up — the neutral resting state.
    /// </summary>
    public Brush ChainStateBrush
    {
        get => _chainStateBrush;
        private set => SetField(ref _chainStateBrush, value);
    }

    public bool CanLaunch => !_chainOperationRunning && !_launchRunning && !_stopRunning;

    /// <summary>
    /// The manual stop is offered while no chain/launch/stop operation owns the apps: a launch
    /// inspects and may close a running copy, and a stop while it runs would race that. It is
    /// independent of the chain state — stopping the apps never stops the chain.
    /// </summary>
    public bool CanStopApps => !_chainOperationRunning && !_launchRunning && !_stopRunning;

    public bool CanGuard { get; private set; } = true;

    private bool _guardsKnown;

    private bool _policyManaged = true;

    /// <summary>
    /// The policy buttons: off when another profile owns the one machine-wide policy value
    /// (guard.managePolicy=false in this profile's config).
    /// </summary>
    public bool CanPolicy => CanGuard && _policyManaged;

    /// <summary>
    /// The combined guard action follows the state it flips, so it waits for the first status read
    /// (and for a readable one: after a failed read nobody knows whether "enable" or "disable" is meant).
    /// </summary>
    public bool CanGuardAll => CanGuard && _guardsKnown;

    /// <summary>Busy state of guard operations (UAC/write): the card's buttons gray out during the action.</summary>
    public void SetGuardBusy(bool busy)
    {
        CanGuard = !busy;
        OnPropertyChanged(nameof(CanGuard));
        OnPropertyChanged(nameof(CanGuardAll));
        OnPropertyChanged(nameof(CanPolicy));
    }

    public void SetPolicyManaged(bool managed)
    {
        if (_policyManaged == managed)
        {
            return;
        }

        _policyManaged = managed;
        OnPropertyChanged(nameof(CanPolicy));
    }

    public void SetGuardsKnown(bool known)
    {
        _guardsKnown = known;
        OnPropertyChanged(nameof(CanGuardAll));
    }

    public void SetLaunchBusy(bool busy)
    {
        _launchRunning = busy;
        ForgetStateAfter(operationRuns: busy);
        RestoreChainSummary();

        OnPropertyChanged(nameof(CanLaunch));
        OnPropertyChanged(nameof(CanStopApps));
        OnPropertyChanged(nameof(CanChainUp));
        OnPropertyChanged(nameof(CanChainDown));
    }

    /// <summary>
    /// The manual app stop: the buttons gray out while it runs, the launch and chain operations
    /// wait for it, the chain card is not touched (this is not a chain operation and it is not
    /// cancellable).
    /// </summary>
    public void SetStopBusy(bool busy)
    {
        _stopRunning = busy;
        OnPropertyChanged(nameof(CanStopApps));
        OnPropertyChanged(nameof(CanLaunch));
        OnPropertyChanged(nameof(CanChainUp));
        OnPropertyChanged(nameof(CanChainDown));
    }

    public void SetChainBusy(bool busy, bool cancellable = false)
    {
        _chainOperationRunning = busy;
        _chainOperationCancellable = cancellable;
        ForgetStateAfter(operationRuns: busy);
        RestoreChainSummary();

        OnPropertyChanged(nameof(CanChainUp));
        OnPropertyChanged(nameof(CanChainDown));
        OnPropertyChanged(nameof(CanStopApps));
        OnPropertyChanged(nameof(CanLaunch));
    }

    /// <summary>
    /// The snapshot of before an operation says nothing after it. The next probe may wait out a
    /// silent exit, and a stopped chain must not read "fully up" meanwhile: the state is unknown.
    /// </summary>
    private void ForgetStateAfter(bool operationRuns)
    {
        if (!operationRuns)
        {
            _lastChainState = null;
        }
    }

    /// <summary>Paints the summary word and dot for the current operation/state instead of leaving a stale busy word.</summary>
    private void RestoreChainSummary()
    {
        if (_chainOperationRunning)
        {
            ChainSummary = Loc.S(_externalUpstream ? "Main.Chain.Busy" : "Main.Chain.BusyUac");
            ChainStateBrush = Theme.Accent;
            return;
        }

        if (_launchRunning)
        {
            ChainSummary = Loc.S(_externalUpstream ? "Main.Launch.Busy" : "Main.Launch.BusyUac");
            ChainStateBrush = Theme.Accent;
            return;
        }

        if (_chainStateError is not null)
        {
            ChainSummary = Loc.F("Main.Chain.StateUnknownFmt", _chainStateError);
            ChainStateBrush = Theme.TextMuted;
            return;
        }

        if (_lastChainState is { } state)
        {
            PaintChainState(state);
        }
        else
        {
            ChainSummary = "…";
            ChainStateBrush = Theme.TextMuted;
        }
    }

    private void PaintChainState(ChainState state) =>
        (ChainSummary, ChainStateBrush) = state switch
        {
            { IsFullyUp: true } => (Loc.S("Main.Chain.FullUp"), Theme.Ok),
            { IsStopped: true } => (Loc.S("Main.Chain.Stopped"), Theme.Idle),
            _ => (Loc.S("Main.Chain.Partial"), Theme.Warn),
        };

    public void SetCheckResult(string key, params object?[] args)
    {
        _checkResultKey = key;
        _checkResultArgs = args;
        OnPropertyChanged(nameof(CheckResult));
        OnPropertyChanged(nameof(CheckResultBrush));
    }

    public void SetChainStateError(string message)
    {
        _chainStateError = message;
        _lastChainState = null; // the state is unknown — both chain buttons stay available
        ChainSummary = Loc.F("Main.Chain.StateUnknownFmt", message);
        ChainStateBrush = Theme.TextMuted;
        OnPropertyChanged(nameof(CanChainUp));
        OnPropertyChanged(nameof(CanChainDown));
        OnPropertyChanged(nameof(CanIdleStop));
    }

    /// <summary>The raw values of one status snapshot: collected off the UI thread, applied on it.</summary>
    public sealed record RefreshSnapshot(
        bool SkipProxy,
        string SkippedAddress,
        bool ProxyRunning,
        IReadOnlyList<string> ListenerEndpoints,
        bool CountersAreLocal,
        int ActiveConnections,
        long TotalConnections,
        long FailedConnections,
        bool ExternalUpstream,
        bool HttpMode,
        string HttpUpstream,
        string SocksUpstream,
        string SocksUser,
        string TailscaleHttpListen,
        string TailscaleSocksListen,
        bool? TailscaleHttpListening,
        bool? TailscaleSocksListening,
        bool TailscaleListenFailed);

    /// <summary>Collects the counter/listener snapshot without touching WPF objects; safe on a worker thread.</summary>
    public RefreshSnapshot CaptureRefresh()
    {
        var proxy = _runtime.ProxyControl;
        var config = _runtime.Config;
        var chain = config.Chain;
        bool? httpListening = null;
        bool? socksListening = null;
        var listenFailed = false;
        if (!_externalUpstream)
        {
            try
            {
                var http = Socks5Client.ParseEndPoint(chain.Tailscale.HttpListen).Port;
                var socks = Socks5Client.ParseEndPoint(chain.Tailscale.SocksListen).Port;
                httpListening = _tcpTable.GetListeners(http).Count > 0;
                socksListening = _tcpTable.GetListeners(socks).Count > 0;
            }
            catch (Exception)
            {
                listenFailed = true;
            }
        }

        var localCounters = proxy.CountersAreLocal;
        var endpoints = proxy.IsRunning ? proxy.ListenerEndpoints : [];
        return new RefreshSnapshot(
            _skipProxy,
            _skipProxy ? AppProxyEndpoint.Address(config) : "",
            proxy.IsRunning,
            endpoints,
            localCounters,
            localCounters ? proxy.ActiveConnections : 0,
            localCounters ? proxy.TotalConnections : 0,
            localCounters ? proxy.FailedConnections : 0,
            _externalUpstream,
            chain.EffectiveMode == ChainMode.Http,
            chain.Http.Upstream,
            chain.Socks5.Upstream,
            chain.Socks5.User,
            chain.Tailscale.HttpListen,
            chain.Tailscale.SocksListen,
            httpListening,
            socksListening,
            listenFailed);
    }

    /// <summary>Applies a collected snapshot on the UI thread.</summary>
    public void ApplyRefresh(RefreshSnapshot snapshot)
    {
        // the port is the truth: in detached mode the listener is held by the worker, the card shows it
        if (snapshot.SkipProxy)
        {
            // the local proxy does not exist in this shape — the row says what the clients get instead
            Endpoints = Loc.F("Main.Proxy.SkippedFmt", snapshot.SkippedAddress);
        }
        else
        {
            Endpoints = snapshot.ProxyRunning && snapshot.ListenerEndpoints.Count > 0
                ? string.Join(", ", snapshot.ListenerEndpoints)
                : "—";
        }

        // a detached worker holds the listener: its counters live in its own process, ours would read 0
        if (snapshot.CountersAreLocal)
        {
            ActiveConnections = snapshot.ActiveConnections.ToString();
            TotalConnections = snapshot.TotalConnections.ToString();
            FailedConnections = snapshot.FailedConnections.ToString();
            FailedBrush = snapshot.FailedConnections > 0 ? Theme.Bad : Theme.TextSecondary;
        }
        else
        {
            ActiveConnections = TotalConnections = FailedConnections = "—";
            FailedBrush = Theme.TextSecondary;
        }

        if (snapshot.ExternalUpstream)
        {
            UpstreamListeners = snapshot.HttpMode ? snapshot.HttpUpstream : snapshot.SocksUpstream;
            UpstreamToolTip = snapshot.HttpMode
                ? snapshot.HttpUpstream
                : WithUser(snapshot.SocksUpstream, snapshot.SocksUser);
            RefreshEgressState();
        }
        else
        {
            UpstreamListeners = $"{snapshot.TailscaleHttpListen}, {snapshot.TailscaleSocksListen}";
            UpstreamToolTip = UpstreamListeners;
            ApplyTailscaleListeners(snapshot);
        }
    }

    public void Refresh() => ApplyRefresh(CaptureRefresh());

    /// <summary>
    /// The daemon's listeners live in the sidecar process: the row just reports whether anything
    /// listens on its ports (a TCP table read, no connection is made). Silent listeners
    /// are the normal resting state of a stopped chain, so they stay neutral.
    /// </summary>
    private void ApplyTailscaleListeners(RefreshSnapshot snapshot)
    {
        if (snapshot.TailscaleListenFailed || snapshot.TailscaleHttpListening is not { } httpListening
            || snapshot.TailscaleSocksListening is not { } socksListening)
        {
            UpstreamState = Loc.S("Main.State.Unknown");
            UpstreamBrush = Theme.TextMuted;
            return;
        }

        (UpstreamState, UpstreamBrush) = (httpListening, socksListening) switch
        {
            (true, true) => (Loc.S("Main.Chain.Daemon.Listening"), Theme.Ok),
            (false, false) => (Loc.S("Main.Chain.Daemon.NoListener"), Theme.Idle),
            _ => (Loc.S("Main.Listeners.Partial"), Theme.Warn),
        };
    }

    /// <summary>External upstream: the reachability word comes from the last chain snapshot.</summary>
    private void RefreshEgressState()
    {
        var (state, brush) = _lastChainState?.UpstreamReachable switch
        {
            true => (Loc.S("Main.Chain.Egress.Reachable"), Theme.Ok),
            false => (Loc.S("Main.Chain.Egress.NoRoute"), Theme.Bad),
            _ => (Loc.S("Main.State.Unknown"), Theme.TextMuted),
        };
        if (state == _upstreamState && brush == _upstreamBrush)
        {
            return;
        }

        (_upstreamState, _upstreamBrush) = (state, brush);
        OnPropertyChanged(nameof(UpstreamState));
        OnPropertyChanged(nameof(UpstreamBrush));
    }

    private static string WithUser(string upstream, string user) =>
        string.IsNullOrEmpty(user) ? upstream : $"{user}@{upstream}";

    /// <summary>
    /// Liveness word of the idle stopper, from the process list: running — the worker exists;
    /// enabled but not running — the choice stands and the next chain raise arms it; off — not wanted.
    /// </summary>
    public void UpdateIdleStop(bool running, bool enabled)
    {
        _idleStopRunning = running;
        _idleStopUnknown = false;
        IdleStopState = running
            ? Loc.S("Main.IdleStop.Running")
            : enabled ? Loc.S("Main.IdleStop.Armed") : Loc.S("Main.IdleStop.Off");
        IdleStopBrush = running ? Theme.Ok : Theme.TextSecondary;
        OnPropertyChanged(nameof(IdleStopRunning));
        OnPropertyChanged(nameof(CanIdleStop));
    }

    /// <summary>A failed liveness search: the state word goes unknown, the last belief stays.</summary>
    public void SetIdleStopUnknown()
    {
        _idleStopUnknown = true;
        IdleStopState = Loc.S("Main.State.Unknown");
        IdleStopBrush = Theme.TextMuted;
    }

    /// <summary>The toggle grays out while its operation runs (spawn + confirmation, or the kill).</summary>
    public void SetIdleStopBusy(bool busy)
    {
        _idleStopBusy = busy;
        OnPropertyChanged(nameof(CanIdleStop));
    }

    /// <summary>Chain snapshot: the summary word and the last state kept for a language change.</summary>
    public void UpdateChain(ChainState state)
    {
        _lastChainState = state;
        _chainStateError = null;
        PaintChainState(state);
        OnPropertyChanged(nameof(CanChainUp));
        OnPropertyChanged(nameof(CanChainDown));
        OnPropertyChanged(nameof(CanIdleStop));
    }

    private void OnLanguageChanged()
    {
        Refresh();
        OnPropertyChanged(nameof(CheckResult));
        OnPropertyChanged(nameof(UpdateBadgeToolTip));
        OnPropertyChanged(nameof(CodexUpdateBadgeToolTip));
        if (_idleStopUnknown)
        {
            SetIdleStopUnknown();
        }
        else
        {
            UpdateIdleStop(_idleStopRunning, _runtime.Config.Watchdog.AutoStart);
        }

        RestoreChainSummary();
    }

    public void Dispose() => Loc.LanguageChanged -= OnLanguageChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        OnPropertyChanged(name!);
    }

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
