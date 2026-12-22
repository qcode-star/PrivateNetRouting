using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PrivateNetRouting.App.Localization;
using PrivateNetRouting.Core;
using PrivateNetRouting.Core.AppUpdate;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Guard;
using PrivateNetRouting.Core.Launcher;
using PrivateNetRouting.Core.Net.Socks;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Updater;
using PrivateNetRouting.Core.Watchdog;

namespace PrivateNetRouting.App;

/// <summary>
/// Main window: chain status and control, the UI language selector (drawn flag + short code),
/// the help menu of the "?" button (diagnostics, the logs folder, about).
/// The chain is the single lifecycle object of the window: the chain buttons bring it up
/// (idempotently — a partially up chain gets its missing links) and stop it. Chain state is polled
/// less often than the status rows: each poll is a CLI call and a CONNECT roundtrip. All strings
/// come from the Localization/Strings.*.xaml dictionaries: XAML takes them via DynamicResource,
/// code via Loc.S/Loc.F; a language change rebinds the dictionary on the fly (Loc.LanguageChanged),
/// the view model redraws its strings.
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>The chain stages in bring-up order — the order the rail draws them in; the mode picks the list.</summary>
    private static readonly string[] TailscaleComponents = ["Daemon", "Keeper", "Node", "Proxy", "Health"];

    /// <summary>The external-upstream modes (socks5, http): the links before the proxy collapse into one egress check.</summary>
    private static readonly string[] ExternalComponents = ["Egress", "Proxy", "Health"];

    /// <summary>The skipped shape (the http mode, or socks5 + forwardProxy.enabled=false): no local proxy stage at all.</summary>
    private static readonly string[] ExternalSkippedComponents = ["Egress", "Health"];

    private static readonly string[] TailscaleRailKeys =
        ["Main.Rail.Daemon", "Main.Rail.Keeper", "Main.Rail.Node", "Main.Rail.Proxy", "Main.Rail.Health"];
    private static readonly string[] ExternalRailKeys = ["Main.Rail.Egress", "Main.Rail.Proxy", "Main.Rail.Health"];
    private static readonly string[] ExternalSkippedRailKeys = ["Main.Rail.Egress", "Main.Rail.Health"];

    private readonly ProxyRuntime _runtime;
    private readonly MainViewModel _viewModel;
    private readonly ChainRail _rail;
    private readonly bool _externalUpstream;
    private readonly bool _skipProxy;
    private readonly string[] _chainComponents;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _chainTimer;
    private readonly DispatcherTimer _guardTimer;
    private readonly DispatcherTimer _busyClock;
    private readonly Stopwatch _busyWatch = new();
    private ChainState? _lastChainState;
    private GuardSnapshot? _lastGuards;
    private bool _guardBusy;
    private bool _guardPolling; // a guard poll is in flight — the next one is dropped
    private bool _refreshPolling; // a status snapshot is being collected off the UI thread
    private bool _configReloading;
    private bool _closed;
    private int _chainEpoch; // bumped when an operation begins and ends: a snapshot taken across a bump is stale
    private int _chainRefreshSeq; // issue order of the chain snapshots
    private int _chainAppliedSeq; // the newest snapshot already painted — an older one finishing late is dropped
    private bool _chainPolling; // a timer poll is in flight — the next tick waits for it
    private int _guardEpoch;
    private int _guardRefreshSeq;
    private int _guardAppliedSeq;
    private bool _chainBusy;
    private bool _chainBusyCancellable; // the running chain operation is a bring-up — Stop cancels it
    private bool _chainBusyBringingUp; // the busy operation raises the chain — the rail speaks "starting", a stop speaks "stopping"
    private readonly ChainUserSteps _userSteps;
    private string? _chainHintKey; // the current hint's localization key, re-applied on a language change
    private bool _exiting; // the application exit is under way: no new operation may start
    private bool _launchBusy;
    private bool _stopBusy; // the owner's manual app stop runs — a launch must not race it
    private CancellationTokenSource? _operationCts; // cancels the running chain/launch operation
    private TaskCompletionSource? _operationEnded; // completes when that operation (and its rollback) is over
    private bool _fillingLanguages;
    private UpdateWindow? _updateWindow;
    private CodexUpdateWindow? _codexUpdateWindow;
    private DiagnosticsWindow? _diagnosticsWindow;
    private AboutWindow? _aboutWindow;
    private ContextMenu? _helpMenu;
    private bool _appUpdateChecking;
    private bool _idleStopBusy;
    private bool _autoStartSyncing;
    private bool _chainCardExpanded;
    private bool _guardsCardExpanded;
    private TrayIcon? _tray;

    /// <summary>The collapsed card was expanded by a chain operation, not by the user — it goes back on success.</summary>
    private bool _chainCardAutoExpanded;

    public MainWindow(ProxyRuntime runtime, string configPath, string languagePreference)
    {
        InitializeComponent();
        Icon = AppIcons.WindowIcon;
        WindowTheme.UseDarkTitleBar(this);
        MaxHeight = SystemParameters.WorkArea.Height; // past the cap the body scrolls instead of growing
        _runtime = runtime;
        _userSteps = new ChainUserSteps(
            runtime.Log, "Main.Chain.Hint.Uac", "Main.Chain.Hint.Login", ShowChainHint, HideChainHint);
        _viewModel = new MainViewModel(runtime) { ConfigPath = configPath };
        // the profile's display name distinguishes two windows of the same product
        if (runtime.Profile.DisplayName(runtime.Config) is { } profileName)
        {
            Title = $"{Title} — {profileName}";
        }

        DataContext = _viewModel;
        _externalUpstream = runtime.Config.Chain.EffectiveMode != ChainMode.Tailscale;
        _skipProxy = AppProxyEndpoint.IsSkipped(runtime.Config);
        _chainComponents = _externalUpstream
            ? (_skipProxy ? ExternalSkippedComponents : ExternalComponents)
            : TailscaleComponents;
        _rail = new ChainRail(
            RailHost,
            _externalUpstream
                ? (_skipProxy ? ExternalSkippedRailKeys : ExternalRailKeys)
                : TailscaleRailKeys);
        UpstreamListenersLabel.Text = Loc.S(_externalUpstream ? "Main.EgressListeners" : "Main.TailscaleListeners");
        _rail.Reset(RailStage.Unknown);
        SyncIdleStopBox();
        _chainCardExpanded = _runtime.Config.Ui.ChainCardExpanded;
        _guardsCardExpanded = _runtime.Config.Ui.GuardsCardExpanded;
        ApplyCardLayout();
        ApplyAppAvailability();
        FillLanguages(languagePreference);

        _busyClock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.5) };
        _busyClock.Tick += (_, _) => BusyElapsed.Text = FormatElapsed(_busyWatch.Elapsed);

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _refreshTimer.Tick += async (_, _) => await RefreshStatusAsync();
        _refreshTimer.Start();

        _chainTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _chainTimer.Tick += async (_, _) =>
        {
            if (_chainPolling)
            {
                return; // the CLI timeout (20 s) outlives the tick (10 s) — do not stack polls
            }

            _chainPolling = true;
            try
            {
                await RefreshChainAsync();
                await RefreshIdleStopAsync();
            }
            finally
            {
                _chainPolling = false;
            }
        };
        _chainTimer.Start();
        _ = RefreshChainAsync();
        _ = RefreshIdleStopAsync();

        // guard statuses — read-only (registry/hosts/NRPT/firewall/WSL), but NRPT and firewall
        // are read by PowerShell cmdlets — polled less often than chain state
        _guardTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _guardTimer.Tick += async (_, _) => await PollGuardsAsync();
        _guardTimer.Start();
        IsVisibleChanged += (_, _) => UpdatePollingTimers();
        Loc.LanguageChanged += OnLanguageChanged;
        _ = RefreshStatusAsync();
        _ = PollGuardsAsync();
    }

    /// <summary>
    /// The polling timers run only while the window is visible: hidden in the tray there is
    /// nobody to read the rows, and each tick costs a TCP table / WMI / PowerShell probe.
    /// </summary>
    private void UpdatePollingTimers()
    {
        if (_closed)
        {
            return;
        }

        if (!IsVisible)
        {
            _refreshTimer.Stop();
            _chainTimer.Stop();
            _guardTimer.Stop();
            return;
        }

        if (_refreshTimer.IsEnabled)
        {
            return;
        }

        _refreshTimer.Start();
        _chainTimer.Start();
        _guardTimer.Start();
        _ = RefreshStatusAsync();
        _ = RefreshChainAsync();
        _ = RefreshIdleStopAsync();
        _ = PollGuardsAsync();
    }

    /// <summary>Counter snapshot off the UI thread: the TCP table and process lookups are not free.</summary>
    private async Task RefreshStatusAsync()
    {
        if (_refreshPolling || _closed)
        {
            return;
        }

        _refreshPolling = true;
        try
        {
            var snapshot = await Task.Run(() => _viewModel.CaptureRefresh());
            if (!_closed)
            {
                _viewModel.ApplyRefresh(snapshot);
            }
        }
        catch (Exception)
        {
            // the next tick retries; a failed counter read must not take the window down
        }
        finally
        {
            _refreshPolling = false;
        }
    }

    /// <summary>
    /// Minimizing hides to the tray (the app keeps running) — same as closing the window. Without a
    /// tray icon nothing could bring a hidden window back, so it stays an ordinary minimize.
    /// </summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized)
        {
            if (_tray is not null)
            {
                Hide();
            }

            return;
        }

        if (WindowState == WindowState.Normal)
        {
            // A maximize/restore cycle breaks SizeToContent: WPF keeps the content height measured
            // under the maximized bounds and afterwards ignores content changes (collapsing a card
            // no longer shrinks the window). Re-arming it re-measures against the restored size;
            // posted so the Win32 restore finishes before the window is resized.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ReArmSizeToContent);
        }
    }

    private void ReArmSizeToContent()
    {
        if (WindowState != WindowState.Normal)
        {
            return; // the state changed again while the callback waited — leave the new state alone
        }

        SizeToContent = SizeToContent.Manual;
        SizeToContent = SizeToContent.Height;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _refreshTimer.Stop();
        _chainTimer.Stop();
        _guardTimer.Stop();
        _busyClock.Stop();
        if (_tray is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _tray = null;
        }

        Loc.LanguageChanged -= OnLanguageChanged;
        _viewModel.Dispose();
        base.OnClosed(e);
    }

    /// <summary>
    /// The tray's action items mirror the card's buttons: this window owns the operations and
    /// pushes its Can* flags into the tray on every change; the tray's chain and launch requests
    /// come back as the public ChainUpAsync/ChainDownAsync/LaunchClaudeAsync.
    /// </summary>
    internal void AttachTray(TrayIcon tray)
    {
        _tray = tray;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        PushTrayActions();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.CanChainUp)
            or nameof(MainViewModel.CanChainDown)
            or nameof(MainViewModel.CanLaunch))
        {
            PushTrayActions();
        }
    }

    private void PushTrayActions() =>
        _tray?.UpdateActions(_viewModel.CanChainUp, _viewModel.CanChainDown, _viewModel.CanLaunch);

    /// <summary>A language change redraws everything the window has already painted by hand.</summary>
    private void OnLanguageChanged()
    {
        RenderGuards();
        ApplyCardLayout(); // the toggle tooltips and the guard-all word follow the language
        UpstreamListenersLabel.Text = Loc.S(_externalUpstream ? "Main.EgressListeners" : "Main.TailscaleListeners");
        _rail.Relabel();
        if (_chainHintKey is not null)
        {
            ChainHint.Text = Loc.S(_chainHintKey);
        }

        if (_lastChainState is not null && !_chainBusy && !_launchBusy) // a live operation owns the rail
        {
            RenderRail(_lastChainState);
        }
    }

    private static RailStage LocalizedStage(string key, Brush brush, RailMark mark = RailMark.None) =>
        new(Loc.S(key), brush, mark, key);

    private void ShowChainHint(string key)
    {
        _chainHintKey = key;
        ChainHint.Text = Loc.S(key);
        ChainHint.Visibility = Visibility.Visible;
    }

    private void HideChainHint()
    {
        _chainHintKey = null;
        ChainHint.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ card collapse

    /// <summary>
    /// Applies the collapsed/expanded state of both cards: the chevron hides its card's detail
    /// (rail and status rows for the chain, note and layers for the guards) and leaves the
    /// compact row — title, overall status dot, the main control. The choice comes from the
    /// user config and goes back into it only on an explicit toggle.
    /// </summary>
    private void ApplyCardLayout()
    {
        ChainDetails.Visibility = _chainCardExpanded ? Visibility.Visible : Visibility.Collapsed;
        ChainDot.Visibility = _chainCardExpanded ? Visibility.Collapsed : Visibility.Visible;
        ApplyToggleChrome(ChainCardToggle, ChainCardChevron, _chainCardExpanded);

        GuardDetails.Visibility = _guardsCardExpanded ? Visibility.Visible : Visibility.Collapsed;
        GuardDot.Visibility = _guardsCardExpanded ? Visibility.Collapsed : Visibility.Visible;
        GuardSummary.Visibility = _guardsCardExpanded ? Visibility.Collapsed : Visibility.Visible;
        GuardAllButton.Visibility = _guardsCardExpanded ? Visibility.Collapsed : Visibility.Visible;
        GuardRefreshButton.Visibility = _guardsCardExpanded ? Visibility.Visible : Visibility.Collapsed;
        ApplyToggleChrome(GuardCardToggle, GuardCardChevron, _guardsCardExpanded);
    }

    /// <summary>The chevron points where the card goes; the word sits in the tooltip and the name.</summary>
    private void ApplyToggleChrome(System.Windows.Controls.Button toggle, System.Windows.Shapes.Path chevron, bool expanded)
    {
        chevron.Data = (Geometry)FindResource(expanded ? "Mark.Chevron.Up" : "Mark.Chevron.Down");
        var label = Loc.S(expanded ? "Main.Card.Collapse" : "Main.Card.Expand");
        toggle.ToolTip = label;
        AutomationProperties.SetName(toggle, label);
    }

    private void OnToggleChainCard(object sender, RoutedEventArgs e) => SetChainCardExpanded(!_chainCardExpanded, persist: true);

    /// <summary>
    /// <summary>
    /// The launch/update/stop buttons of an application turned off in the config (claude.enabled /
    /// codex.enabled) leave the row: the owner sees only what they use. The shared browser button
    /// stays and leans to the freed side: without Codex it takes the right edge, without Claude the
    /// left one, with both on or both off it keeps the centre.
    /// With both apps on, the two stop buttons take a row of their own under the launch pairs
    /// (each under its app's group); with one app on, its stop button sits in the launch row next
    /// to its pair, where the missing group left room. Follows a config reload.
    /// </summary>
    private void ApplyAppAvailability()
    {
        var claudeOn = _runtime.Config.Claude.Enabled;
        var codexOn = _runtime.Config.Codex.Enabled;
        var claude = claudeOn ? Visibility.Visible : Visibility.Collapsed;
        var codex = codexOn ? Visibility.Visible : Visibility.Collapsed;
        BtnLaunchClaude.Visibility = claude;
        BtnUpdateClaude.Visibility = claude;
        BtnStopClaude.Visibility = claude;
        BtnUpdateCodex.Visibility = codex;
        BtnLaunchCodex.Visibility = codex;
        BtnStopCodex.Visibility = codex;

        // both on: the stop buttons take the row's outer edges, under the two launch buttons
        // (Stop Claude left, Stop Codex right); one on: the button sits next to its pair in the
        // launch row itself
        var both = claudeOn && codexOn;
        var stopRow = both ? 1 : 0;
        Grid.SetRow(BtnStopClaude, stopRow);
        Grid.SetRow(BtnStopCodex, stopRow);
        Grid.SetColumn(BtnStopClaude, both ? 0 : 2);
        Grid.SetColumn(BtnStopCodex, both ? 8 : 6);
        BtnStopClaude.Margin = both ? new Thickness(0, 8, 0, 0) : new Thickness(8, 0, 0, 0);
        BtnStopCodex.Margin = both ? new Thickness(0, 8, 0, 0) : new Thickness(0, 0, 8, 0);

        Grid.SetColumn(BtnLaunchBrowser, (claudeOn, codexOn) switch
        {
            (true, false) => 8,
            (false, true) => 0,
            _ => 4,
        });
    }

    private async void OnToggleGuardsCard(object sender, RoutedEventArgs e)
    {
        _guardsCardExpanded = !_guardsCardExpanded;
        ApplyCardLayout();
        try
        {
            await AppConfigStore.UpdateAsync(config => config.Ui.GuardsCardExpanded = _guardsCardExpanded, _viewModel.ConfigPath, createMissing: _runtime.Profile.IsDefault);
        }
        catch (Exception ex)
        {
            _viewModel.SetCheckResult("Main.ErrorFmt", ex.Message);
        }
    }

    private void SetChainCardExpanded(bool expanded, bool persist)
    {
        _chainCardExpanded = expanded;
        _chainCardAutoExpanded = false; // a manual toggle owns the state from here on
        ApplyCardLayout();
        if (!persist)
        {
            return;
        }

        _ = PersistChainCardExpandedAsync(expanded);
    }

    /// <summary>The persisted write goes to a worker thread: the read retries never block the UI.</summary>
    private async Task PersistChainCardExpandedAsync(bool expanded)
    {
        try
        {
            await AppConfigStore.UpdateAsync(config => config.Ui.ChainCardExpanded = expanded, _viewModel.ConfigPath, createMissing: _runtime.Profile.IsDefault);
        }
        catch (Exception ex)
        {
            _viewModel.SetCheckResult("Main.ErrorFmt", ex.Message);
        }
    }

    /// <summary>
    /// A chain operation needs the rail visible: a collapsed card expands for it (without
    /// touching the stored choice) and, on success, collapses back; on failure it stays
    /// expanded so the failing stage remains on screen.
    /// </summary>
    private void ExpandChainCardForOperation()
    {
        if (_chainCardExpanded)
        {
            return;
        }

        _chainCardExpanded = true;
        _chainCardAutoExpanded = true;
        ApplyCardLayout();
    }

    private void SettleChainCardAfterOperation(bool success)
    {
        if (!_chainCardAutoExpanded)
        {
            return;
        }

        _chainCardAutoExpanded = false;
        if (success)
        {
            SetChainCardExpanded(false, persist: false);
        }
    }

    /// <summary>A chain snapshot was painted; the argument — the chain is fully up.</summary>
    public event Action<bool>? ChainStateSeen;

    /// <summary>Whether the Claude update window is open: it owns the version state while it is.</summary>
    public bool IsClaudeUpdateOpen => _updateWindow is not null;

    private async Task RefreshChainAsync()
    {
        if (_chainBusy || _launchBusy)
        {
            return; // an operation in flight owns the rail — a poll must not overwrite its progress
        }

        var epoch = _chainEpoch;
        var seq = ++_chainRefreshSeq;
        try
        {
            var state = await _runtime.Chain.GetStateAsync(CancellationToken.None);
            if (_chainBusy || _launchBusy || epoch != _chainEpoch || seq < _chainAppliedSeq)
            {
                // an operation started (or started and finished) while the snapshot was in flight,
                // or a newer snapshot is already painted — this one is stale
                return;
            }

            _chainAppliedSeq = seq;
            _lastChainState = state;
            _viewModel.UpdateChain(state);
            RenderRail(state);
            ChainStateSeen?.Invoke(state.IsFullyUp);
        }
        catch (Exception ex)
        {
            if (_chainBusy || _launchBusy || epoch != _chainEpoch || seq < _chainAppliedSeq)
            {
                return;
            }

            // the last snapshot no longer says anything: the rail must not stay drawn green
            _lastChainState = null;
            _rail.Reset(RailStage.Unknown);
            _viewModel.SetChainStateError(ex.Message);
        }
    }

    /// <summary>
    /// The chain rail from a snapshot. The colours stay calm on purpose: a chain that is down is the
    /// normal resting state of this application, so it is neutral — amber means "present but not
    /// usable", red is reserved for a real fault.
    /// </summary>
    private void RenderRail(ChainState state)
    {
        int proxyStage, healthStage;
        if (_externalUpstream)
        {
            _rail.SetStage(0, state.UpstreamReachable switch
            {
                true => LocalizedStage("Main.Chain.Egress.Reachable", Theme.Ok),
                false => LocalizedStage("Main.Chain.Egress.NoRoute", Theme.Bad),
                _ => LocalizedStage("Main.State.Unknown", Theme.Idle),
            });

            if (_skipProxy)
            {
                // the skipped shape: the health stage follows the egress — no local proxy stage exists
                _rail.SetStage(1, state.UpstreamReachable == true
                    ? LocalizedStage(
                        state.ProxyHealthy ? "Main.Chain.Health.Ok" : "Main.Chain.Health.Fail",
                        state.ProxyHealthy ? Theme.Ok : Theme.Bad)
                    : LocalizedStage("Main.Chain.Health.Idle", Theme.Idle));
                return;
            }

            proxyStage = 1;
            healthStage = 2;
        }
        else
        {
            _rail.SetStage(0, state.DaemonProcessAlive
                ? LocalizedStage(
                    state.DaemonHttpListening ? "Main.Chain.Daemon.Listening" : "Main.Chain.Daemon.NoListener",
                    state.DaemonHttpListening ? Theme.Ok : Theme.Warn)
                : LocalizedStage("Main.Chain.Daemon.Down", Theme.Idle));

            _rail.SetStage(1, LocalizedStage(
                state.KeeperRunning ? "Main.Chain.Keeper.Running" : "Main.Chain.Keeper.Down",
                state.KeeperRunning ? Theme.Ok : Theme.Idle));

            _rail.SetStage(2, state.BackendState is null
                ? LocalizedStage("Main.Chain.Node.NoResponse", Theme.Idle)
                : BackendStateKey(state.BackendState) is { } nodeKey
                    ? LocalizedStage(nodeKey, state.BackendState == "Running" ? Theme.Ok : Theme.Warn)
                    : new RailStage(state.BackendState, state.BackendState == "Running" ? Theme.Ok : Theme.Warn));

            // the two closing stages are the same in both modes, only the indexes differ
            proxyStage = 3;
            healthStage = 4;
        }

        _rail.SetStage(proxyStage, LocalizedStage(
            state.ProxyRunning == true ? "Main.Chain.Proxy.Running" : "Main.Chain.Proxy.Stopped",
            state.ProxyRunning == true ? Theme.Ok : Theme.Idle));

        _rail.SetStage(healthStage, state.ProxyRunning != true
            ? LocalizedStage("Main.Chain.Health.Idle", Theme.Idle)
            : LocalizedStage(
                state.ProxyHealthy ? "Main.Chain.Health.Ok" : "Main.Chain.Health.Fail",
                state.ProxyHealthy ? Theme.Ok : Theme.Bad));
    }

    /// <summary>
    /// A step from the orchestrator — a bring-up (the card's or a launch's) or the card's stop:
    /// the rail runs live instead of waiting for the next poll, the current step's detail sits
    /// under it, and the UAC hint appears with the daemon only when the start actually goes
    /// through elevation (chain.tailscale.elevation). A stop speaks its own vocabulary and paints its
    /// finished stages neutral: a grey "stopped" must not read as the green of a running stage.
    /// </summary>
    private void OnChainStep(ChainStep step)
    {
        var bringingUp = !_chainBusy || _chainBusyBringingUp; // a launch draws while the card is idle — it only ever brings up
        var stage = step.Status switch
        {
            ChainStepStatus.Active => LocalizedStage(bringingUp ? "Main.Rail.Starting" : "Main.Rail.Stopping", Theme.Accent),
            ChainStepStatus.Done => bringingUp
                ? LocalizedStage("Main.Rail.Ready", Theme.Ok, RailMark.Check)
                : LocalizedStage("Main.Rail.Stopped", Theme.Idle, RailMark.Check),
            ChainStepStatus.Skipped => LocalizedStage("Main.Chain.Skipped", Theme.Ok, RailMark.Check),
            ChainStepStatus.Failed => LocalizedStage("Main.Rail.Failed", Theme.Bad, RailMark.Cross),
            _ => LocalizedStage("Main.Rail.Waiting", Theme.Idle),
        };
        _rail.SetStage(Array.IndexOf(_chainComponents, step.Component), stage);

        // not a link: another process (`pnr chain up`, the idle stopper) runs a chain operation
        // and this one waits for it — without a deadline, Stop cancels the wait
        if (step.Component == ChainSupervisor.LockComponent)
        {
            if (step.Status == ChainStepStatus.Active)
            {
                ShowChainHint("Main.Chain.Hint.Lock");
            }
            else
            {
                HideChainHint();
            }
        }

        _userSteps.Apply(step);

        if (!string.IsNullOrEmpty(step.Detail))
        {
            ChainDetail.Text = step.Detail;
        }
    }

    /// <summary>The card shows a live operation: spinner, elapsed time and a line for the steps.</summary>
    private void BeginOperation()
    {
        _chainEpoch++;
        ExpandChainCardForOperation();
        _busyWatch.Restart();
        BusyElapsed.Text = FormatElapsed(TimeSpan.Zero);
        BusySpinner.Visibility = Visibility.Visible;
        BusyElapsed.Visibility = Visibility.Visible;
        ChainDetail.Text = "";
        ChainDetail.Visibility = Visibility.Visible;
        HideChainHint();
        _rail.Reset(LocalizedStage("Main.Rail.Waiting", Theme.Idle));
        SpinnerArc.RenderTransform.BeginAnimation(
            RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.05)) { RepeatBehavior = RepeatBehavior.Forever });
        _busyClock.Start();
    }

    private void EndOperation()
    {
        _chainEpoch++;
        _busyClock.Stop();
        BusySpinner.Visibility = Visibility.Collapsed;
        BusyElapsed.Visibility = Visibility.Collapsed;
        ChainDetail.Visibility = Visibility.Collapsed;
        HideChainHint();
        SpinnerArc.RenderTransform.BeginAnimation(RotateTransform.AngleProperty, null);
    }

    private static string FormatElapsed(TimeSpan elapsed) => $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";

    /// <summary>
    /// The auto-start of the last chain raise runs off the raise path; the card waits for it a
    /// bounded moment so the next poll redraws the row instead of letting the operation linger.
    /// </summary>
    private async Task WaitForIdleStopAutoStartAsync()
    {
        try
        {
            await _runtime.WatchdogControl.LastAutoStart.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            _runtime.Log.Warn("watchdog: the auto start of the last raise is still pending — the next poll will show the stopper");
        }
    }

    /// <summary>
    /// The timer, the button and showing the window ask for the same read: one in flight is enough.
    /// (After an operation or a config reload the status is re-read regardless.)
    /// </summary>
    private async Task PollGuardsAsync()
    {
        if (_guardPolling)
        {
            return;
        }

        _guardPolling = true;
        try
        {
            await RefreshGuardsAsync();
        }
        finally
        {
            _guardPolling = false;
        }
    }

    /// <summary>
    /// Direct-access guards: statuses are read in full (registry, hosts, NRPT/firewall,
    /// settings.json, WSL) and color the card; "Refresh" and the timer — the same path.
    /// </summary>
    private async Task RefreshGuardsAsync()
    {
        if (_guardBusy)
        {
            return;
        }

        var epoch = _guardEpoch;
        var seq = ++_guardRefreshSeq;
        try
        {
            // the files, the registry and the process starts behind it are synchronous work
            var snapshot = await Task.Run(() => _runtime.Guard.GetStatusAsync(CancellationToken.None));
            if (_guardBusy || epoch != _guardEpoch || seq < _guardAppliedSeq)
            {
                return; // a guard operation ran meanwhile, or a newer status is already painted
            }

            _guardAppliedSeq = seq;
            _lastGuards = snapshot;
            _viewModel.SetGuardsKnown(true);
            RenderGuards();
        }
        catch (Exception ex)
        {
            if (_guardBusy || epoch != _guardEpoch || seq < _guardAppliedSeq)
            {
                return; // stale — the failure belongs to a status nobody paints any more
            }

            _lastGuards = null;
            _viewModel.SetGuardsKnown(false);
            BanDetail.Text = PolicyDetail.Text = SettingsDetail.Text = WslDetail.Text = ex.Message;
            SetGuardDots(GuardState.Unknown, GuardState.Unknown, GuardState.Unknown, GuardState.Unknown);
            RenderGuardSummary();
            UpdateGuardAllButton();
        }
    }

    private void RenderGuards()
    {
        RenderGuardSummary();
        UpdateGuardAllButton();
        var snapshot = _lastGuards;
        if (snapshot is null)
        {
            return;
        }

        SetGuardDots(
            snapshot.Ban.State,
            snapshot.Policy.State,
            GuardAggregate.SettingsLayer(snapshot) ?? GuardState.Off, // both applications off in the config
            snapshot.Wsl.State);

        // a ban layer that lags behind the configured lists carries a visible note at the end of the
        // line (the CLI spells the same marker); it is coloured as a warning and the tooltip says
        // what to do about it
        var staleHosts = snapshot.Ban.Stale;
        var banDetail = snapshot.Ban.Detail ?? (snapshot.Ban.State switch
        {
            GuardState.Off => Loc.S(snapshot.Ban.ListsEmpty ? "Main.Guard.Ban.ListsEmpty" : "Main.Guard.Ban.Off"),
            GuardState.Unknown => Loc.S("Main.Guard.Unknown"),
            _ => Loc.F("Main.Guard.Ban.DetailFmt", snapshot.Ban.HostsEntries, snapshot.Ban.NrptNamespaces.Count, snapshot.Ban.FirewallRules),
        });
        BanDetail.Inlines.Clear();
        BanDetail.Inlines.Add(new Run(banDetail));
        if (staleHosts)
        {
            BanDetail.Inlines.Add(new Run(" " + Loc.S("Main.Guard.Ban.StaleMark")) { Foreground = Theme.Bad });
        }

        var banHints = staleHosts ? new List<string> { Loc.S("Main.Guard.Ban.Stale") } : [];
        if (snapshot.Ban.FirewallInactiveRules > 0)
        {
            BanDetail.Inlines.Add(new Run(" " + Loc.F("Main.Guard.Ban.InactiveMarkFmt", snapshot.Ban.FirewallInactiveRules)) { Foreground = Theme.Bad });
            banHints.Add(Loc.S("Main.Guard.Ban.Inactive"));
        }

        if (snapshot.Ban.FirewallProfilesOff.Count > 0)
        {
            var profiles = string.Join(", ", snapshot.Ban.FirewallProfilesOff);
            BanDetail.Inlines.Add(new Run(" " + Loc.F("Main.Guard.Ban.ProfileOffMarkFmt", profiles)) { Foreground = Theme.Bad });
            banHints.Add(Loc.S("Main.Guard.Ban.ProfileOff"));
        }

        BanDetail.ToolTip = banHints.Count > 0 ? string.Join("\n", banHints) : null;

        var policyStale = snapshot.Policy.State != GuardState.On
            && !snapshot.Policy.CodexRequirementsOn
            && snapshot.Policy.CurrentUrl == snapshot.Policy.ExpectedUrl;
        PolicyDetail.Text = !snapshot.Policy.Managed
            ? Loc.S("Main.Guard.Policy.NotManaged")
            : snapshot.Policy.State switch
            {
                GuardState.On => Loc.F("Main.Guard.Policy.DetailFmt", snapshot.Policy.CurrentUrl),
                GuardState.Off => Loc.S("Main.Guard.Policy.Off"),
                GuardState.Partial => policyStale
                    ? Loc.S("Main.Guard.Policy.CodexRequirementsStale")
                    : Loc.F("Main.Guard.Policy.OtherFmt", snapshot.Policy.CurrentUrl, snapshot.Policy.ExpectedUrl),
                _ => snapshot.Policy.Detail ?? Loc.S("Main.Guard.Unknown"),
            };
        _viewModel.SetPolicyManaged(snapshot.Policy.Managed);

        // one row, both applications: Claude Code env and the Codex layer (config.toml flag + .env)
        // an application off in the config is named as such, not judged by its files
        var claude = !snapshot.ClaudeEnabled ? Loc.S("Main.Guard.Settings.ClaudeOffInConfig") : snapshot.Settings.State switch
        {
            GuardState.On => Loc.F("Main.Guard.Settings.OkFmt", snapshot.Settings.ExpectedProxy),
            GuardState.Off => Loc.S("Main.Guard.Settings.NoFile"),
            GuardState.Partial => string.Join(" ", new[]
            {
                snapshot.Settings.CurrentProxy == snapshot.Settings.ExpectedProxy
                    && snapshot.Settings.CurrentNoProxy == snapshot.Settings.ExpectedNoProxy
                    ? null
                    : Loc.F(
                        "Main.Guard.Settings.MismatchFmt",
                        snapshot.Settings.CurrentProxy ?? "—",
                        snapshot.Settings.CurrentNoProxy ?? "—"),
                snapshot.Settings.Drift is { Count: > 0 } drift
                    ? Loc.F("Main.Guard.Settings.KeysNotSetFmt", string.Join(", ", drift))
                    : null,
            }.Where(part => part is not null)),
            _ => snapshot.Settings.Detail ?? Loc.S("Main.Guard.Unknown"),
        };
        var codex = !snapshot.CodexEnabled ? Loc.S("Main.Guard.Settings.CodexOffInConfig") : snapshot.CodexSettings.State switch
        {
            GuardState.On => Loc.S("Main.Guard.Settings.Codex.Ok"),
            GuardState.Off => Loc.S("Main.Guard.Settings.Codex.NoFile"),
            GuardState.Partial => string.Join("; ", new[]
            {
                snapshot.CodexSettings.Enabled is false
                    ? null
                    : Loc.F(
                        "Main.Guard.Settings.Codex.FlagFmt",
                        snapshot.CodexSettings.Enabled is { } enabled ? enabled.ToString().ToLowerInvariant() : Loc.S("Main.Guard.Settings.Codex.Unset")),
                snapshot.CodexSettings.SystemProxyFallback is false
                    ? null
                    : Loc.F(
                        "Main.Guard.Settings.Codex.FallbackFmt",
                        snapshot.CodexSettings.SystemProxyFallback is { } fallback ? fallback.ToString().ToLowerInvariant() : Loc.S("Main.Guard.Settings.Codex.Unset")),
                snapshot.CodexSettings.PrivacyUpToDate ? null : Loc.S("Main.Guard.Settings.Codex.PrivacyStale"),
                snapshot.CodexSettings.EnvUpToDate ? null : Loc.S("Main.Guard.Settings.Codex.EnvStale"),
            }.Where(part => part is not null)),
            _ => snapshot.CodexSettings.Detail ?? Loc.S("Main.Guard.Unknown"),
        };
        SettingsDetail.Text = $"{claude}; {codex}";

        var wslText = snapshot.Wsl.Distros.Count == 0
            ? LocalizeWslReason(snapshot.Wsl.Reason)
            : string.Join("; ", snapshot.Wsl.Distros.Select(LocalizeDistroStatus));
        if (snapshot.Wsl.Warning is not null)
        {
            // a read-only environment note (e.g. a loopback-only applications proxy endpoint)
            wslText += wslText.Length > 0 ? "; " + Loc.S("Main.Guard.Wsl.Loopback") : Loc.S("Main.Guard.Wsl.Loopback");
        }

        WslDetail.Text = wslText;
        WslDetail.ToolTip = snapshot.Wsl.Distros.Count == 0
            ? null
            : string.Join("\n", snapshot.Wsl.Distros.Select(d => $"{d.Distro}: {d.Reason}"));
    }

    /// <summary>
    /// The collapsed card's one status line: the five layer states folded into one. Unknown
    /// dominates (nobody knows), any mix folds to partial; only all-on is good, all-off is the
    /// only bad one.
    /// </summary>
    private void RenderGuardSummary()
    {
        var state = _lastGuards is null ? GuardState.Unknown : GuardAggregate.Summary(_lastGuards);

        var (word, brush) = state switch
        {
            GuardState.On => (Loc.S("Main.Guard.Summary.AllOn"), Theme.Ok),
            GuardState.Off => (Loc.S("Main.Guard.Summary.AllOff"), Theme.Bad),
            GuardState.Partial => (Loc.S("Main.Guard.Summary.Mixed"), Theme.Warn),
            _ => (Loc.S("Main.Guard.Unknown"), Theme.TextMuted),
        };
        GuardDot.Fill = brush;
        GuardSummary.Text = word;

        // the same readability rule as the rows: an unknown state keeps the muted text colour
        GuardSummary.Foreground = state == GuardState.Unknown ? Theme.TextMuted : brush;
    }

    /// <summary>
    /// The collapsed card's single action follows the state: everything on — "Disable all"
    /// (ban and policy; the sync layers have no "off"), anything less — "Enable all".
    /// </summary>
    private void UpdateGuardAllButton()
    {
        var allOn = _lastGuards is { } snapshot && GuardAggregate.AllOn(snapshot);
        GuardAllButton.Content = Loc.S(allOn ? "Main.Guard.Button.DisableAll" : "Main.Guard.Button.EnableAll");
    }

    /// <summary>
    /// The combined guard action of the collapsed card, one UAC prompt: ban and policy go as a
    /// single elevated command; when enabling, the no-elevation syncs (settings.json, WSL)
    /// follow in-process.
    /// </summary>
    private async void OnGuardAll(object sender, RoutedEventArgs e)
    {
        if (_lastGuards is null)
        {
            return; // the state is not read yet: the direction of the action is unknown
        }

        var disable = _lastGuards is { } snapshot && GuardAggregate.AllOn(snapshot);
        await RunGuardAsync(async () =>
        {
            if (disable)
            {
                var off = await _runtime.Guard.AllAsync(enable: false, CancellationToken.None);
                _viewModel.SetCheckResult(
                    "Main.Guard.All.DisabledFmt", LiveWordArgument(off.Live.DnsBlocked), LiveWordArgument(off.Live.DirectBlocked));
                return;
            }

            // best-effort: every step runs, and the line always carries the live ban verdict
            var all = await _runtime.Guard.EnableAllAsync(CancellationToken.None);
            var dns = LiveWordArgument(all.Live.DnsBlocked);
            var direct = LiveWordArgument(all.Live.DirectBlocked);
            var failedDistros = all.Wsl?.Distros.Where(d => d.Failed).ToList() ?? [];
            var wslFailed = all.WslError is not null || failedDistros.Count > 0;
            Func<string> wslFailures = () => all.WslError ?? string.Join("; ", failedDistros.Select(LocalizeDistroFailure));
            if (all.ElevatedError is not null || all.SettingsErrors.Count > 0)
            {
                Func<string> failures = () =>
                {
                    var parts = new List<string>();
                    if (all.ElevatedError is not null)
                    {
                        parts.Add(Loc.F("Main.Guard.All.Part.BanPolicyFmt", all.ElevatedError));
                    }

                    if (all.SettingsErrors.Count > 0)
                    {
                        parts.Add(Loc.F("Main.Guard.All.Part.SettingsFmt", string.Join("; ", all.SettingsErrors)));
                    }

                    if (wslFailed)
                    {
                        parts.Add(Loc.F("Main.Guard.All.Part.WslFmt", wslFailures()));
                    }

                    return string.Join(" | ", parts);
                };

                _viewModel.SetCheckResult("Main.Guard.All.EnabledFailedFmt", dns, direct, failures);
            }
            else if (wslFailed)
            {
                // a distro that failed its sync is not "synced": the result line names it
                _viewModel.SetCheckResult("Main.Guard.All.EnabledWslFailedFmt", dns, direct, wslFailures);
            }
            else if (all.Wsl is { LayerDisabled: true } wsl)
            {
                Func<string> reason = () => LocalizeWslReason(wsl.Reason ?? "");
                _viewModel.SetCheckResult("Main.Guard.All.EnabledNoWslFmt", dns, direct, reason);
            }
            else
            {
                _viewModel.SetCheckResult("Main.Guard.All.EnabledFmt", dns, direct);
            }
        });
    }

    /// <summary>Line of a single distro: name + localized state (details are in the tooltip).</summary>
    private static string LocalizeDistroStatus(WslDistroStatus distro) => distro.State switch
    {
        GuardState.On => Loc.F("Main.Guard.Wsl.DistroOnFmt", distro.Distro, distro.ScriptPort, LocalizeCodexEnv(distro)),
        GuardState.Off => $"{distro.Distro}: {Loc.S("Main.Guard.State.Off")}",
        GuardState.Partial => Loc.F("Main.Guard.Wsl.DistroPartialFmt", distro.Distro, LocalizeCodexEnv(distro)),
        _ => $"{distro.Distro}: {LocalizeWslReason(distro.Reason)}",
    };

    /// <summary>The Codex proxy env layer of a distro in one word (the file carries the proxy port).</summary>
    private static string LocalizeCodexEnv(WslDistroStatus distro) => distro.ProxyEnvPresent
        ? Loc.F("Main.Guard.Wsl.CodexEnvOnFmt", distro.ProxyEnvPort ?? 0)
        : Loc.S("Main.Guard.Wsl.CodexEnvMissing");

    /// <summary>The node's tailscale backend state as a word of the UI language; an unknown state stays verbatim.</summary>
    private static string? BackendStateKey(string backendState) => backendState switch
    {
        "Running" or "Stopped" or "Starting" or "NeedsLogin" or "NeedsMachineAuth" or "NoState" =>
            $"Main.Chain.Node.{backendState}",
        _ => null,
    };

    private static string LocalizeWslReason(string reason)
    {
        if (reason.Contains("mode=off", StringComparison.Ordinal))
        {
            return Loc.S("Main.Guard.Wsl.Off.Mode");
        }

        if (reason.Contains("no distros configured", StringComparison.Ordinal))
        {
            return Loc.S("Main.Guard.Wsl.NotConfigured");
        }

        if (reason.Contains("nothing to sync", StringComparison.Ordinal))
        {
            return Loc.S("Main.Guard.Wsl.NoSync");
        }

        // the auto mode's "WSL is not available (<error>)" reason carries the error and stays verbatim
        if (reason.Contains("none of the configured distros", StringComparison.Ordinal))
        {
            return Loc.S("Main.Guard.Wsl.AutoNone");
        }

        if (reason.Contains("not running", StringComparison.Ordinal))
        {
            return Loc.S("Main.Guard.Wsl.NotRunning");
        }

        if (reason.Contains("not installed", StringComparison.Ordinal))
        {
            return Loc.S("Main.Guard.Wsl.NotInstalled");
        }

        if (reason.Contains("startup script not found", StringComparison.Ordinal))
        {
            return Loc.S("Main.Guard.Wsl.NoScript");
        }

        return reason;
    }

    /// <summary>Marker, state word and detail of the four guard layers; the word repeats what the colour shows.</summary>
    private void SetGuardDots(GuardState ban, GuardState policy, GuardState settings, GuardState wsl)
    {
        RenderGuardRow(BanDot, BanState, ban);
        RenderGuardRow(PolicyDot, PolicyState, policy);
        RenderGuardRow(SettingsDot, SettingsState, settings);
        RenderGuardRow(WslDot, WslState, wsl);

        static void RenderGuardRow(System.Windows.Shapes.Ellipse dot, TextBlock stateText, GuardState state)
        {
            var brush = Theme.GuardBrush(state);
            dot.Fill = brush;
            stateText.Text = Theme.GuardWord(state);

            // the neutral grey of the marker is below AA as text, so an unknown state stays readable
            stateText.Foreground = state == GuardState.Unknown ? Theme.TextMuted : brush;
        }
    }

    /// <summary>A localized word as a result-line argument: looked up again on a language change.</summary>
    private static Func<string> Word(string key) => () => Loc.S(key);

    private static Func<string> LiveWordArgument(bool? blocked) => () => LiveWord(blocked);

    /// <summary>A live ban verdict as a word: blocked / OPEN / not checked (no verdict).</summary>
    private static string LiveWord(bool? blocked) => Loc.S(blocked switch
    {
        true => "Main.Guard.Live.Blocked",
        false => "Main.Guard.Live.Open",
        null => "Main.Guard.Live.NotChecked",
    });

    /// <summary>Ban and policy go through the elevated helper (UAC); live checks — right after.</summary>
    private async void OnGuardBanOn(object sender, RoutedEventArgs e) => await RunGuardAsync(async () =>
    {
        var result = await _runtime.Guard.BanAsync(enable: true, CancellationToken.None);
        _viewModel.SetCheckResult(
            "Main.Guard.Ban.LiveFmt",
            LiveWordArgument(result.Live.DnsBlocked),
            LiveWordArgument(result.Live.DirectBlocked));
    });

    private async void OnGuardBanOff(object sender, RoutedEventArgs e) => await RunGuardAsync(async () =>
    {
        var result = await _runtime.Guard.BanAsync(enable: false, CancellationToken.None);
        _viewModel.SetCheckResult(
            "Main.Guard.Ban.LiveFmt",
            LiveWordArgument(result.Live.DnsBlocked),
            LiveWordArgument(result.Live.DirectBlocked));
    });

    private async void OnGuardPolicyOn(object sender, RoutedEventArgs e) => await RunGuardAsync(async () =>
    {
        await _runtime.Guard.PolicyAsync(enable: true, CancellationToken.None);
        _viewModel.SetCheckResult("Main.Guard.Policy.OnDone");
    });

    private async void OnGuardPolicyOff(object sender, RoutedEventArgs e) => await RunGuardAsync(async () =>
    {
        await _runtime.Guard.PolicyAsync(enable: false, CancellationToken.None);
        _viewModel.SetCheckResult("Main.Guard.Policy.OffDone");
    });

    /// <summary>
    /// One sync for both applications: env into Claude Code settings.json, the system-proxy flag
    /// into Codex config.toml; a backup of either file is named in the result.
    /// </summary>
    private async void OnGuardSettingsSync(object sender, RoutedEventArgs e) => await RunGuardAsync(async () =>
    {
        var result = await _runtime.Guard.SyncSettingsAsync(CancellationToken.None);
        var errors = new[] { result.ClaudeError, result.CodexError }
            .Where(error => error is not null)
            .Cast<string>()
            .ToList();
        if (errors.Count > 0)
        {
            // one application failing does not hide the other's write, but the line names the failure
            _viewModel.SetCheckResult("Main.Guard.Settings.FailedFmt", string.Join("; ", errors));
            return;
        }

        var backups = new[] { result.BackupPath, result.CodexBackupPath }
            .Where(path => path is not null)
            .ToList();
        object backupText = backups.Count == 0 ? Word("Main.Guard.Backup.None") : string.Join("; ", backups);
        if (result.Written || result.CodexWritten)
        {
            _viewModel.SetCheckResult("Main.Guard.Settings.DoneFmt", result.ProxyUrl, backupText);
        }
        else
        {
            _viewModel.SetCheckResult("Main.Guard.Settings.UpToDateFmt", result.ProxyUrl);
        }
    });

    /// <summary>Updating the WSL startup script and distro settings.json (does not start them).</summary>
    private async void OnGuardWslSync(object sender, RoutedEventArgs e) => await RunGuardAsync(async () =>
    {
        var result = await _runtime.Guard.SyncWslAsync(CancellationToken.None);
        if (result.LayerDisabled)
        {
            Func<string> reason = () => LocalizeWslReason(result.Reason ?? "");
            _viewModel.SetCheckResult("Main.Guard.Wsl.SkippedFmt", reason);
            return;
        }

        // a failed distro carries Skipped as well: the failure is checked first and named as such
        var lines = result.Distros.Select(d => d.Failed
            ? LocalizeDistroFailure(d)
            : d.Skipped
            ? Loc.F("Main.Guard.Wsl.DistroSkippedFmt", d.Distro, LocalizeWslReason(d.Reason ?? ""))
            : d.SettingsWritten || d.ScriptWritten || d.ProxyEnvWritten || d.CodexConfigWritten
                || d.BootRunnerWritten || d.UserCommandWritten || d.WslConfWritten
                ? Loc.F("Main.Guard.Wsl.DistroDoneFmt", d.Distro, d.ProxyUrl ?? "", LocalizeCodexWritten(d.ProxyEnvWritten, d.CodexConfigWritten))
                : Loc.F("Main.Guard.Wsl.DistroUnchangedFmt", d.Distro, d.ProxyUrl ?? "", LocalizeCodexWritten(d.ProxyEnvWritten, d.CodexConfigWritten)));
        _viewModel.SetCheckText(() => string.Join("; ", lines)); // deferred: localized on every read
    });

    /// <summary>A distro whose sync failed: its name and the error (the core's "sync failed:" prefix is the word of the line).</summary>
    private static string LocalizeDistroFailure(WslDistroSyncResult distro)
    {
        const string prefix = "sync failed: ";
        var reason = distro.Reason ?? "";
        var detail = reason.StartsWith(prefix, StringComparison.Ordinal) ? reason[prefix.Length..] : reason;
        return Loc.F("Main.Guard.Wsl.DistroFailedFmt", distro.Distro, detail);
    }

    /// <summary>The Codex part of a sync result line: the proxy env and the config.toml block.</summary>
    private static string LocalizeCodexWritten(bool envWritten, bool configWritten) => (envWritten, configWritten) switch
    {
        (true, true) => Loc.S("Main.Guard.Wsl.CodexLayerWritten"),
        (true, false) => Loc.S("Main.Guard.Wsl.CodexEnvWritten"),
        (false, true) => Loc.S("Main.Guard.Wsl.CodexConfigWritten"),
        _ => Loc.S("Main.Guard.Wsl.CodexEnvUnchanged"),
    };

    private async void OnRefreshGuards(object sender, RoutedEventArgs e) => await PollGuardsAsync();

    private async Task RunGuardAsync(Func<Task> action)
    {
        if (_exiting || _guardBusy)
        {
            return;
        }

        _guardBusy = true;
        _guardEpoch++;
        _viewModel.SetGuardBusy(true);
        _viewModel.SetCheckResult("Main.Guard.Busy");
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            _viewModel.SetCheckResult("Main.ErrorFmt", ex.Message);
        }
        finally
        {
            _guardBusy = false;
            _guardEpoch++;
            _viewModel.SetGuardBusy(false);
            await RefreshGuardsAsync();
        }
    }

    private async void OnChainUp(object sender, RoutedEventArgs e) => await ChainUpAsync();

    private async void OnChainDown(object sender, RoutedEventArgs e) => await ChainDownAsync();

    /// <summary>
    /// Chain bring-up, shared by the card button and the tray item: the card draws the steps
    /// (the window may be hidden), the tray enablement follows the same Can* flags. The card's
    /// Stop stays enabled meanwhile and cancels the bring-up (RunChainBusy rolls back only the
    /// links the bring-up raised before the cancellation; a bring-up cancelled while it still
    /// waited for another process's chain operation raised nothing and stops nothing).
    /// </summary>
    public async Task ChainUpAsync()
    {
        if (_chainBusy || _launchBusy || _stopBusy)
        {
            if (_stopBusy)
            {
                _viewModel.SetCheckResult("Main.Launch.BusyRetry");
            }

            return;
        }

        var raised = new ChainRaisedLinks();
        if (await RunChainBusy(
            bringUp: true,
            ct => _runtime.Chain.EnsureRunningAsync(new Progress<ChainStep>(OnChainStep), raised, ct),
            raised))
        {
            _viewModel.SetCheckResult("Main.Chain.UpDone");
        }

        // a cancelled or failed operation leaves the rail mid-picture — redraw from the real state
        await RefreshChainAsync();
    }

    /// <summary>
    /// Chain shutdown, shared by the card button and the tray item. While a bring-up or a launch
    /// is running the same button is the cancel: it aborts the operation; what happens to the
    /// half-raised chain is the running operation's business (a bring-up extinguishes itself, a
    /// launch extinguishes only the chain it raised itself).
    /// </summary>
    public async Task ChainDownAsync()
    {
        if (_chainBusy)
        {
            if (_chainBusyCancellable)
            {
                _operationCts?.Cancel();
            }

            return;
        }

        if (_launchBusy)
        {
            _operationCts?.Cancel();
            return;
        }

        if (_stopBusy)
        {
            _viewModel.SetCheckResult("Main.Launch.BusyRetry");
            return;
        }

        if (await RunChainBusy(bringUp: false, ct => _runtime.Chain.StopAsync(new Progress<ChainStep>(OnChainStep), ct)))
        {
            ReportChainStopped();
        }

        // a cancelled or failed operation leaves the rail mid-picture — redraw from the real state
        await RefreshChainAsync();
    }

    /// <summary>
    /// The result of a manual stop. With the system proxy left on the stopped chain it is a warning
    /// with the way out, repeated as a tray notice when the stop came from the tray of a hidden window.
    /// </summary>
    private void ReportChainStopped()
    {
        if (_runtime.SystemProxyLeftOnCommand() is not { } command)
        {
            _viewModel.SetCheckResult("Main.Chain.DownDone");
            return;
        }

        _viewModel.SetCheckResult("Main.Chain.SystemProxyLeftFmt", command);
        if (!IsVisible)
        {
            _tray?.ShowNotice(Loc.F("Main.Chain.SystemProxyLeftFmt", command));
        }
    }

    /// <summary>
    /// Cancels a running bring-up or launch — the same cancel the card's Stop applies while one
    /// is running (a running stop is not cancellable and is left to finish). The tray's "Exit with
    /// full chain stop" calls it first: its own stop waits for the chain operation lock, and a
    /// bring-up left running would hold that lock through a login or a UAC wait.
    /// </summary>
    public void CancelChainOperation()
    {
        if ((_chainBusy && _chainBusyCancellable) || _launchBusy)
        {
            _operationCts?.Cancel();
        }
    }

    /// <summary>
    /// Cancels a running bring-up or launch like <see cref="CancelChainOperation"/> and completes
    /// once that operation — its rollback included — is over (a running stop is waited for). The
    /// tray exits wait on it: a bring-up left running in the pool would start the detached links
    /// after the in-process listener is gone, or hold the lock the exit's own stop needs.
    /// </summary>
    public Task CancelChainOperationAsync()
    {
        CancelChainOperation();
        return _operationEnded?.Task ?? Task.CompletedTask;
    }

    /// <summary>The update window that is installing right now; the exit is refused over it.</summary>
    public Window? InstallingUpdateWindow =>
        _updateWindow is { IsInstalling: true } ? _updateWindow
        : _codexUpdateWindow is { IsInstalling: true } ? _codexUpdateWindow
        : null;

    /// <summary>
    /// The application is exiting: hides the window, refuses new operations and completes once the
    /// bring-up, the launch and the update windows' runs are cancelled and over.
    /// </summary>
    public Task CancelForExitAsync()
    {
        _exiting = true;
        Hide();
        return Task.WhenAll(
            CancelChainOperationAsync(),
            _updateWindow?.CancelAndWaitAsync() ?? Task.CompletedTask,
            _codexUpdateWindow?.CancelAndWaitAsync() ?? Task.CompletedTask);
    }

    /// <summary>
    /// The launch button of an update window: the same interlock as the main window's own launch.
    /// Null — a chain operation, a launch or a manual stop is running (or the application exits).
    /// </summary>
    private LaunchSlot? TryStartWindowLaunch()
    {
        if (_exiting || _chainBusy || _launchBusy || _stopBusy)
        {
            return null;
        }

        _launchBusy = true;
        _viewModel.SetLaunchBusy(true);
        var cts = StartOperationSlot();
        return new LaunchSlot(cts.Token, async () =>
        {
            EndOperationSlot();
            cts.Dispose();
            _launchBusy = false;
            _viewModel.SetLaunchBusy(false);
            EndOperation();
            await WaitForIdleStopAutoStartAsync(); // the raise re-arms the stopper — show it right away
            await RefreshChainAsync();
            await RefreshIdleStopAsync();
        });
    }

    private CancellationTokenSource StartOperationSlot()
    {
        var cts = new CancellationTokenSource();
        _operationCts = cts;
        _operationEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return cts;
    }

    private void EndOperationSlot()
    {
        _operationCts = null;
        _operationEnded?.TrySetResult();
        _operationEnded = null;
    }

    private async Task<bool> RunChainBusy(bool bringUp, Func<CancellationToken, Task> action, ChainRaisedLinks? raised = null)
    {
        if (_exiting || _chainBusy || _stopBusy)
        {
            return false;
        }

        _chainBusy = true;
        _chainBusyCancellable = bringUp;
        _chainBusyBringingUp = bringUp;
        _viewModel.SetChainBusy(true, bringUp);
        BeginOperation();
        var success = false;
        var cts = StartOperationSlot();
        try
        {
            await action(cts.Token);
            success = true;
            return true;
        }
        catch (OperationCanceledException) when (bringUp)
        {
            // Stop during a bring-up: cancel, then roll back only the links this bring-up raised
            // (in the external-upstream modes that is normally nothing — the egress check runs
            // first); links that were already up before the bring-up keep working.
            // The quiet stop draws no rail steps; the next state poll redraws the card.
            _chainBusyCancellable = false;
            _viewModel.SetChainBusy(true, cancellable: false);
            _viewModel.SetCheckResult("Main.Chain.Cancelled");
            if (raised is { Started: false })
            {
                // cancelled while another process's operation held the lock: this bring-up
                // touched nothing, and the chain that operation raised is not ours to bring down
                return false;
            }

            try
            {
                if (raised is not null)
                {
                    await RollBackRaisedChainAsync(raised);
                }
                else
                {
                    await _runtime.Chain.StopAsync(null, CancellationToken.None);
                }
            }
            catch (Exception stopEx)
            {
                _viewModel.SetCheckResult("Main.ErrorFmt", stopEx.Message);
            }

            return false;
        }
        catch (Exception ex)
        {
            _viewModel.SetCheckResult("Main.ErrorFmt", ex.Message);
            return false;
        }
        finally
        {
            EndOperationSlot();
            cts.Dispose();
            _chainBusy = false;
            _chainBusyCancellable = false;
            _chainBusyBringingUp = false;
            _viewModel.SetChainBusy(false);
            EndOperation();
            SettleChainCardAfterOperation(success);
            // a raise re-arms the stopper in the background (watchdog.autoStart) — wait for the
            // spawn so the row shows it immediately; a stop takes the stopper down with the
            // chain — the row must not wait for the next poll either
            await WaitForIdleStopAutoStartAsync();
            await RefreshIdleStopAsync();
        }
    }

    /// <summary>
    /// The idle stopper's single control (watchdog.autoStart): checked — the stopper runs now (over
    /// a live chain) and is re-armed by the orchestrator after every successful raise; unchecked —
    /// it is stopped. Start spawns the detached worker (it outlives the application and switches
    /// itself off after the idle stop — rule #4: the background process exists only after this
    /// explicit action), Stop kills the identified stoppers. The row status is read back from the
    /// process list, not from our intention.
    /// </summary>
    private async void OnIdleStopEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (_autoStartSyncing || _idleStopBusy)
        {
            return;
        }

        _idleStopBusy = true;
        _viewModel.SetIdleStopBusy(true);
        var previous = _runtime.Config.Watchdog.AutoStart;
        var enabled = IdleStopBox.IsChecked == true;
        var saved = false;
        try
        {
            // the file is the source of truth: persist first, then let the live config and the
            // control follow — a failed write leaves the checkbox and memory on the old value
            await AppConfigStore.UpdateAsync(config => config.Watchdog.AutoStart = enabled, _viewModel.ConfigPath, createMissing: _runtime.Profile.IsDefault);
            saved = true;
            _runtime.Config.Watchdog.AutoStart = enabled;
            if (!enabled)
            {
                await _runtime.WatchdogControl.StopAsync(CancellationToken.None);
                _viewModel.SetCheckResult("Main.IdleStop.StoppedManual");
            }
            else if (_viewModel.IdleStopRunning)
            {
                _viewModel.SetCheckResult("Main.IdleStop.StartedFmt", _runtime.Config.Watchdog.CheckSeconds);
            }
            else if (_lastChainState?.IsFullyUp == true)
            {
                await _runtime.WatchdogControl.StartAsync(CancellationToken.None);
                _viewModel.SetCheckResult("Main.IdleStop.StartedFmt", _runtime.Config.Watchdog.CheckSeconds);
            }
            else
            {
                // a chain that is down cannot host a stopper: the choice stands, the next raise arms it
                _viewModel.SetCheckResult("Main.IdleStop.Armed");
            }
        }
        catch (Exception ex)
        {
            if (saved)
            {
                // the persisted preference succeeded but the action failed: roll the choice back
                try
                {
                    await AppConfigStore.UpdateAsync(config => config.Watchdog.AutoStart = previous, _viewModel.ConfigPath, createMissing: _runtime.Profile.IsDefault);
                }
                catch (Exception rollbackEx)
                {
                    _runtime.Log.Warn($"idle stop: cannot roll the preference back to {previous}: {rollbackEx.Message}");
                }

                _runtime.Config.Watchdog.AutoStart = previous;
            }

            _viewModel.SetCheckResult("Main.ErrorFmt", ex.Message);
        }
        finally
        {
            _idleStopBusy = false;
            _viewModel.SetIdleStopBusy(false);
            SyncIdleStopBox();
            await RefreshIdleStopAsync();
        }
    }

    /// <summary>Liveness of the idle stopper: a process list search by the command line (worker marker / CLI form).</summary>
    private async Task RefreshIdleStopAsync()
    {
        if (_idleStopBusy)
        {
            return;
        }

        // with auto-start off and the chain known to be down there is nothing that could have spawned
        // a stopper: skip the WMI scan until one of the two changes (a partly raised or unknown
        // chain may still have one)
        if (!_runtime.Config.Watchdog.AutoStart && _lastChainState?.IsStopped == true)
        {
            _viewModel.UpdateIdleStop(running: false, enabled: false);
            return;
        }

        try
        {
            var running = await Task.Run(() => _runtime.WatchdogControl.IsRunning(), CancellationToken.None);
            if (_idleStopBusy)
            {
                return; // a toggle started while the search ran: the row is its to paint
            }

            _viewModel.UpdateIdleStop(running, _runtime.Config.Watchdog.AutoStart);
        }
        catch (Exception)
        {
            _viewModel.SetIdleStopUnknown(); // a failed search is not worth the result line, the next poll retries
        }
    }

    /// <summary>The checkbox follows the config: on window construction and after a config reload.</summary>
    private void SyncIdleStopBox()
    {
        _autoStartSyncing = true;
        IdleStopBox.IsChecked = _runtime.Config.Watchdog.AutoStart;
        _autoStartSyncing = false;
    }

    /// <summary>Opens the config folder in Explorer with the file selected — the user edits it in their own editor.</summary>
    private void OnConfigOpen(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_viewModel.ConfigPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _viewModel.SetCheckResult("Main.ErrorFmt", ex.Message);
        }
    }

    /// <summary>
    /// Re-reads the edited config: the sections are swapped in the shared object, so the
    /// launchers, guards, updater and the next idle stopper start see the fresh values; the
    /// UI language re-applies immediately. The forwardProxy and chain sections stay as the
    /// process was built with — when the file holds different values, the result line says so
    /// and the application restart applies them.
    /// </summary>
    private async void OnConfigReload(object sender, RoutedEventArgs e)
    {
        if (_configReloading)
        {
            return;
        }

        _configReloading = true;
        try
        {
            // file I/O with retries, validation and the shortcut COM/files stay off the UI thread
            var iconVariant = await Task.Run(() =>
            {
                _runtime.ReloadConfig();
                var variant = AppIconVariants.Resolve(_runtime.Config);
                AppIcons.RefreshShortcuts(variant, _runtime.Profile, _runtime.Log);
                return variant;
            });
            SyncIdleStopBox();
            _chainCardExpanded = _runtime.Config.Ui.ChainCardExpanded;
            _guardsCardExpanded = _runtime.Config.Ui.GuardsCardExpanded;
            ApplyCardLayout();
            ApplyAppAvailability();
            _tray?.ShowLaunchClaude(_runtime.Config.Claude.Enabled);
            // the icon identity follows the reloaded apps as well: claude.enabled / codex.enabled
            // decide whether the profile wears a brand icon
            AppIcons.Select(iconVariant);
            _tray?.SetIcon(AppIcons.TrayIcon);
            var preference = _runtime.Config.Ui.Language;
            Loc.Apply(AppLanguage.Resolve(preference, CultureInfo.CurrentUICulture));
            FillLanguages(preference);
            _viewModel.SetCheckResult(_runtime.ConfigNeedsRestart
                ? "Main.Config.Reloaded.RestartHint"
                : "Main.Config.Reloaded");
            _ = RefreshGuardsAsync(); // the guards card reads the reloaded config
        }
        catch (Exception ex)
        {
            _viewModel.SetCheckResult("Main.ErrorFmt", ex.Message);
        }
        finally
        {
            _configReloading = false;
        }
    }

    /// <summary>
    /// Launching Claude: first a live CONNECT roundtrip; if the chain
    /// responds — Claude starts immediately, without any wait. Otherwise the chain card takes over:
    /// the rail runs the bring-up steps live, with the spinner, the elapsed time and — in the
    /// elevated mode — the UAC hint, and a failure is reported in the result line.
    /// </summary>
    private async void OnLaunchClaude(object sender, RoutedEventArgs e) => await RunLaunchAsync();

    private async void OnStopClaude(object sender, RoutedEventArgs e) => await RunStopAppAsync(AppStopTarget.Claude);

    private async void OnStopCodex(object sender, RoutedEventArgs e) => await RunStopAppAsync(AppStopTarget.Codex);

    /// <summary>
    /// The owner's manual stop of one app: its Windows processes and its hosts in the running
    /// configured WSL distros, one after the other. Not a chain operation — no operation slot, no rail,
    /// no cancel: the two stop buttons gray out until Core returns, the launch waits for it, and
    /// the result line reports what was found and what survived. The chain is not touched.
    /// </summary>
    private async Task RunStopAppAsync(AppStopTarget target)
    {
        if (_exiting || _chainBusy || _launchBusy || _stopBusy)
        {
            return;
        }

        var appNameKey = target == AppStopTarget.Claude ? "App.Name.Claude" : "App.Name.Codex";
        _stopBusy = true;
        _viewModel.SetStopBusy(true);
        _viewModel.SetCheckResult("Main.Stop.BusyFmt", Word(appNameKey));
        try
        {
            // WMI scans, window messages and process handles must not run on the UI thread; a
            // stop that has started is left to finish — the same policy as the chain stop
            var result = await Task.Run(() => _runtime.AppStopper.StopAsync(target, CancellationToken.None));
            ReportAppStop(result, appNameKey);
        }
        catch (Exception ex)
        {
            _viewModel.SetCheckResult("Main.ErrorFmt", ex.Message);
        }
        finally
        {
            _stopBusy = false;
            _viewModel.SetStopBusy(false);
        }
    }

    /// <summary>The result line of a manual stop: nothing / done / not everything stopped.</summary>
    private void ReportAppStop(AppStopResult result, string appNameKey)
    {
        Func<string> wsl = () => result.Wsl switch
        {
            null => Loc.S("Main.Stop.Wsl.NoDistros"),
            { State: WslHostState.Stopped } => Loc.S("Main.Stop.Wsl.Stopped"),
            { State: WslHostState.Stuck } => Loc.S("Main.Stop.Wsl.Stuck"),
            { State: WslHostState.Failed } failed => Loc.F("Main.Stop.Wsl.FailedFmt", failed.Detail),
            _ => Loc.S("Main.Stop.Wsl.None"),
        };
        if (result.Windows.ScanFailed)
        {
            _viewModel.SetCheckResult("Main.Stop.ScanFailedFmt", Word(appNameKey), wsl);
        }
        else if (result.SomethingSurvived)
        {
            _viewModel.SetCheckResult(
                "Main.Stop.PartialFmt", Word(appNameKey), result.Windows.Survived.Count, wsl);
        }
        else if (result.AnythingStopped)
        {
            _viewModel.SetCheckResult(
                "Main.Stop.DoneFmt", Word(appNameKey), result.Windows.Closed, wsl);
        }
        else if (result.Wsl is { State: WslHostState.Failed })
        {
            _viewModel.SetCheckResult("Main.Stop.WindowsNothingFmt", Word(appNameKey), wsl);
        }
        else
        {
            _viewModel.SetCheckResult("Main.Stop.NothingFmt", Word(appNameKey));
        }
    }

    /// <summary>
    /// Shortcut mode (App --launch instead of the Claude shortcut): Claude is already running — just
    /// show the window, without a second instance; not running — a normal launch whose bring-up is
    /// drawn in the chain card (tunnel start, checks, then Claude with proxy flags). Claude turned
    /// off in the config (claude.enabled=false) — the window only, like an already running Claude.
    /// </summary>
    public async void LaunchFromShortcut()
    {
        if (!_runtime.Config.Claude.Enabled)
        {
            _viewModel.SetCheckResult("Main.Launch.ClaudeDisabled");
            return;
        }

        if (_chainBusy || _launchBusy || _stopBusy)
        {
            // the same interlock the tray path applies: a launch must not race a chain operation;
            // the shortcut click is not dropped silently — the result line says why
            _viewModel.SetCheckResult("Main.Launch.BusyRetry");
            return;
        }

        bool claudeRunning;
        try
        {
            claudeRunning = await Task.Run(() => _runtime.Updater.IsClaudeRunning());
        }
        catch (Exception ex)
        {
            _viewModel.SetCheckResult("Main.ErrorFmt", ex.Message);
            return;
        }

        if (claudeRunning)
        {
            _viewModel.SetCheckResult("Main.Launch.AlreadyRunning");
            return;
        }

        await RunLaunchAsync();
    }

    /// <summary>Launching Claude from the tray: the same path as the window's launch button.</summary>
    public async Task LaunchClaudeAsync()
    {
        if (!_runtime.Config.Claude.Enabled)
        {
            _viewModel.SetCheckResult("Main.Launch.ClaudeDisabled");
            return;
        }

        if (_chainBusy || _launchBusy || _stopBusy)
        {
            _viewModel.SetCheckResult("Main.Launch.BusyRetry");
            return;
        }

        await RunLaunchAsync();
    }

    /// <summary>
    /// The offer before a launch: a copy started outside the application is single-instance, so a
    /// new start only activates its window and the proxy flags never reach the processes that are
    /// already running. Yes closes that copy and starts it again through the proxy, No cancels
    /// the launch (nothing is closed, nothing is raised) — the log keeps the reason.
    /// </summary>
    private bool ConfirmRestartOfRunningApp(RunningAppInfo running, string appNameKey) =>
        LaunchPrompts.ConfirmRestart(this, running, appNameKey);

    /// <summary>
    /// A cancelled launch extinguishes only what it raised itself: the orchestrator recorded the
    /// links the launch's bring-up started (under its operation lock), exactly those are stopped
    /// and the links that were already up keep working.
    /// </summary>
    private async Task RollBackRaisedChainAsync(ChainRaisedLinks raised)
    {
        if (raised.Any)
        {
            await _runtime.Chain.StopRaisedAsync(raised, null, CancellationToken.None);
        }
    }

    private sealed record AppLaunchOutcome(bool RestartedExisting, TimeSpan Elapsed);

    /// <summary>
    /// The shared launch flow of Claude and Codex: the single-operation interlock, the running-copy
    /// consent, the cancellable health pre-check, the live chain card, the rollback of only what the
    /// launch raised, and the bounded wait for the auto-started stopper.
    /// </summary>
    private async Task RunAppLaunchAsync(
        string appNameKey,
        string doneKey,
        string restartedKey,
        string cancelledKey,
        Func<RunningAppInfo> inspectRunning,
        Action noteRestartDeclined,
        Func<RunningAppInfo, ChainRaisedLinks, IProgress<ChainStep>?, CancellationToken, Task<AppLaunchOutcome>> launch)
    {
        // one chain/launch operation at a time: the launch writes the same _operationCts slot the
        // card's operations use, so a concurrent start would leave Stop cancelling the wrong one.
        // A shortcut launch can arrive here after the exit began (it looks for a running copy first)
        if (_exiting)
        {
            return;
        }

        if (_chainBusy || _launchBusy || _stopBusy)
        {
            _viewModel.SetCheckResult("Main.Launch.BusyRetry");
            return;
        }

        _launchBusy = true;
        _viewModel.SetLaunchBusy(true);
        var success = false;
        var raised = new ChainRaisedLinks(); // what the launch's bring-up starts itself: a cancel stops only that
        var cts = StartOperationSlot();
        try
        {
            var running = await Task.Run(inspectRunning);
            if (running.State == RunningAppState.WithoutProxy && !ConfirmRestartOfRunningApp(running, appNameKey))
            {
                noteRestartDeclined();
                _viewModel.SetCheckResult("Main.Launch.RestartDeclined");
                return;
            }

            // the pre-check is cancellable too (Stop acts during it); the probe swallows a cancel as a
            // failed check, so the token is re-checked: a cancel here raised nothing to roll back
            var healthy = await _runtime.CheckHealthAsync(TimeSpan.FromSeconds(15), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (!healthy)
            {
                BeginOperation();
            }

            var progress = healthy ? null : new Progress<ChainStep>(OnChainStep);
            var outcome = await launch(running, raised, progress, cts.Token);
            _viewModel.SetCheckResult(
                outcome.RestartedExisting ? restartedKey : doneKey,
                Math.Round(outcome.Elapsed.TotalSeconds, 1));
            success = true;
        }
        catch (OperationCanceledException)
        {
            // Stop during the launch: the launch aborts; a chain the launch raised itself is
            // brought down, one that was already up keeps working. The word is set first, so that a
            // failed rollback's error is what stays on screen.
            _viewModel.SetCheckResult(cancelledKey);
            try
            {
                await RollBackRaisedChainAsync(raised);
            }
            catch (Exception stopEx)
            {
                _viewModel.SetCheckResult("Main.ErrorFmt", stopEx.Message);
            }
        }
        catch (Exception ex)
        {
            _viewModel.SetCheckResult("Main.ErrorFmt", ex.Message);
        }
        finally
        {
            EndOperationSlot();
            cts.Dispose();
            _launchBusy = false;
            _viewModel.SetLaunchBusy(false);
            EndOperation();
            SettleChainCardAfterOperation(success);
            await WaitForIdleStopAutoStartAsync(); // the raise re-arms the stopper — show it right away
            await RefreshChainAsync();
            await RefreshIdleStopAsync();
        }
    }

    private Task RunLaunchAsync() =>
        RunAppLaunchAsync(
            "App.Name.Claude",
            "Main.Launch.DoneFmt",
            "Main.Launch.RestartedFmt",
            "Main.Launch.Cancelled",
            () => _runtime.Launcher.InspectRunning(),
            () => _runtime.Launcher.NoteRestartDeclined(),
            async (running, raised, progress, ct) =>
            {
                // off the UI thread: the launcher scans processes and reads the registry in between
                var options = LaunchPrompts.OptionsFor(running) with { RaisedLinks = raised };
                var result = await Task.Run(() => _runtime.Launcher.LaunchAsync(options, progress, ct));
                return new AppLaunchOutcome(result.RestartedExisting, result.Elapsed);
            });

    /// <summary>
    /// Browser launch: the profile created once by the "?" menu goes straight to the chain's own
    /// egress, so the application brings nothing into its path — the profile only has to exist and
    /// the egress has to answer (a dead one in the tailscale mode is offered a chain bring-up, the
    /// chain card draws it). An already running instance of ours is not duplicated (a second
    /// Firefox on the same profile hits the profile lock) — a note in the result line.
    /// </summary>
    private async void OnLaunchBrowser(object sender, RoutedEventArgs e) => await RunBrowserLaunchAsync();

    /// <summary>
    /// Shortcut mode (App --launch-browser instead of the "Claude (browser)" shortcut): a browser
    /// with our profile is already running — just the application window; not running — a normal launch.
    /// </summary>
    public async void LaunchBrowserFromShortcut()
    {
        if (_chainBusy || _launchBusy || _stopBusy)
        {
            // a shortcut click during a chain operation is not dropped silently
            _viewModel.SetCheckResult("Main.Launch.BusyRetry");
            return;
        }

        await RunBrowserLaunchAsync();
    }

    private async Task RunBrowserLaunchAsync()
    {
        // one chain/launch operation at a time, and the flag goes up before the first await: two
        // quick signals must not both pass the guard while the first scan is in flight
        if (_exiting)
        {
            return;
        }

        if (_chainBusy || _launchBusy || _stopBusy)
        {
            if (_stopBusy)
            {
                _viewModel.SetCheckResult("Main.Launch.BusyRetry");
            }

            return;
        }

        _launchBusy = true;
        _viewModel.SetLaunchBusy(true);
        var success = false;
        try
        {
            success = await RunBrowserLaunchCoreAsync();
        }
        finally
        {
            // the flag goes down first: the chain refresh below returns early while a launch is busy
            _launchBusy = false;
            _viewModel.SetLaunchBusy(false);
            EndOperation();
            SettleChainCardAfterOperation(success);
            await WaitForIdleStopAutoStartAsync(); // the raise re-arms the stopper — show it right away
            await RefreshChainAsync();
            await RefreshIdleStopAsync();
        }
    }

    /// <summary>The browser launch itself; true — the browser was started. The caller settles the card and refreshes it.</summary>
    private async Task<bool> RunBrowserLaunchCoreAsync()
    {
        var success = false;
        var raised = new ChainRaisedLinks(); // what the launch's bring-up starts itself: a cancel stops only that
        var cts = StartOperationSlot();
        try
        {
            if (!_runtime.Browser.IsConfigured)
            {
                // The first click without a profile: a warning with an offer to create one right here.
                if (!OfferBrowserProfileCreation())
                {
                    _viewModel.SetCheckResult("Main.Browser.NotConfigured");
                    return false;
                }

                if (!_runtime.Browser.IsConfigured)
                {
                    return false; // the dialog was closed without creating anything
                }
            }

            bool browserRunning;
            try
            {
                browserRunning = await Task.Run(() => _runtime.Browser.IsOurBrowserRunning());
            }
            catch (Exception ex)
            {
                _viewModel.SetCheckResult("Main.ErrorFmt", ex.Message);
                return false;
            }

            if (browserRunning)
            {
                _viewModel.SetCheckResult("Main.Browser.AlreadyRunning");
                return false;
            }

            // The question about an egress that did not answer, asked by the launcher before the
            // launch. When the egress is ours to raise (the forward proxy while the chain runs
            // it, the sidecar's listener in the tailscale mode), yes makes the launcher raise the
            // chain right after this answer (drawn in the card, exactly like a manual bring-up —
            // the card is prepared here, the bring-up itself runs in the launcher only) and the
            // launch goes on. Over an external upstream there is nothing to raise — the question
            // is only whether to start with an upstream that is down. The launcher's callback runs
            // off the UI thread, so the question is marshalled back here.
            var confirmDeadEgress = (CancellationToken _) => Dispatcher.InvokeAsync(async () =>
            {
                var egress = _runtime.Browser.EgressUrl;
                if (!_runtime.Browser.ChainOwnsEgress)
                {
                    return MessageBox.Show(
                        this,
                        Loc.F("Main.Browser.EgressDownProceedFmt", egress),
                        Loc.S("Main.Browser.EgressDownTitle"),
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning) == MessageBoxResult.Yes;
                }

                if (MessageBox.Show(
                        this,
                        Loc.F("Main.Browser.EgressDownRaiseFmt", egress),
                        Loc.S("Main.Browser.EgressDownTitle"),
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    return false;
                }

                BeginOperation();
                return true;
            }).Task.Unwrap();

            var options = BrowserLauncherOptions.Default with
            {
                ConfirmDeadEgress = confirmDeadEgress,
                RaisedLinks = raised,
            };
            var result = await _runtime.Browser.LaunchAsync(options, new Progress<ChainStep>(OnChainStep), cts.Token);
            if (result.Outcome == BrowserLaunchOutcome.AlreadyRunning)
            {
                _viewModel.SetCheckResult("Main.Browser.AlreadyRunning");
            }
            else if (result.Outcome == BrowserLaunchOutcome.Cancelled)
            {
                _viewModel.SetCheckResult("Main.Browser.EgressDownDeclined");
            }
            else
            {
                _viewModel.SetCheckResult(
                    result.EgressResponded ? "Main.Browser.Done" : "Main.Browser.DoneOverDeadEgress");
                success = true;
            }
        }
        catch (OperationCanceledException)
        {
            // Same contract as the Claude launch: abort, extinguish only a chain the launch
            // raised itself.
            _viewModel.SetCheckResult("Main.Browser.Cancelled");
            try
            {
                await RollBackRaisedChainAsync(raised);
            }
            catch (Exception stopEx)
            {
                _viewModel.SetCheckResult("Main.ErrorFmt", stopEx.Message);
            }
        }
        catch (Exception ex)
        {
            _viewModel.SetCheckResult("Main.ErrorFmt", ex.Message);
        }
        finally
        {
            EndOperationSlot();
            cts.Dispose();
        }

        return success;
    }

    /// <summary>
    /// The first click on "Browser" without a profile: a warning with an offer to create one, then
    /// the dialog itself. True — the profile exists after the dialog.
    /// </summary>
    private bool OfferBrowserProfileCreation()
    {
        var answer = MessageBox.Show(
            this,
            Loc.S("Main.Browser.CreateOfferFmt"),
            Loc.S("Main.Browser.CreateOfferTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        return answer == MessageBoxResult.Yes && ShowBrowserProfileDialog();
    }

    /// <summary>The creation dialog (modal, the same from the help menu and from the first click); true — the profile exists after it.</summary>
    private bool ShowBrowserProfileDialog()
    {
        var dialog = new BrowserProfileWindow(_runtime.Config, _runtime.BrowserProfile, _runtime.Browser.Log, _runtime.Profile)
        {
            Owner = this,
        };
        var created = dialog.ShowDialog() == true;
        if (created && dialog.Result is { } result)
        {
            _viewModel.SetCheckResult(
                "Main.Browser.ProfileCreatedFmt",
                result.ProfileDir + (result.ShortcutPath.Length > 0 ? $" (+ {Path.GetFileName(result.ShortcutPath)})" : ""));
        }

        return created;
    }

    /// <summary>
    /// Codex launch: the same contract as the Claude launch — a live CONNECT, an idempotent
    /// chain bring-up drawn in the chain card, then the app with the proxy flags and env
    /// (the package-context launch). A copy started outside the launcher keeps its own flags
    /// until it is closed, so the owner is offered a restart first.
    /// </summary>
    private async void OnLaunchCodex(object sender, RoutedEventArgs e) => await RunCodexLaunchAsync();

    private Task RunCodexLaunchAsync() =>
        RunAppLaunchAsync(
            "App.Name.Codex",
            "Main.Codex.DoneFmt",
            "Main.Codex.RestartedFmt",
            "Main.Codex.Cancelled",
            () => _runtime.CodexLauncher.InspectRunning(),
            () => _runtime.CodexLauncher.NoteRestartDeclined(),
            async (running, raised, progress, ct) =>
            {
                // off the UI thread: the launcher scans processes and reads the registry in between
                var options = LaunchPrompts.OptionsFor(running) with { RaisedLinks = raised };
                var result = await Task.Run(() => _runtime.CodexLauncher.LaunchAsync(options, progress, ct));
                return new AppLaunchOutcome(result.RestartedExisting, result.Elapsed);
            });

    /// <summary>
    /// Signal about a Claude update found at startup: the badge dot on the update button.
    /// Returns the localized text — App uses it for the tray balloon as well.
    /// </summary>
    public string SetUpdateNotice(string installedVersion, string? offeredVersion)
    {
        _viewModel.SetUpdateNotice(installedVersion, offeredVersion);
        return offeredVersion is null
            ? Loc.S("Main.Update.Available")
            : Loc.F("Main.Update.AvailableFmt", installedVersion, offeredVersion);
    }

#if DEBUG
    /// <summary>Visual check of the update badge: fake versions, no feed touched (the --force-update-badge debug run).</summary>
    public void DebugShowUpdateBadge() => _viewModel.SetUpdateNotice("0.5.0", "0.6.0");
#endif

    /// <summary>
    /// Claude Desktop update window (MSIX via the proxy chain): one per application,
    /// a repeated click activates the open one.
    /// </summary>
    private void OnUpdateClaude(object sender, RoutedEventArgs e)
    {
        if (_updateWindow is not null)
        {
            _updateWindow.Activate();
            return;
        }

        _updateWindow = new UpdateWindow(_runtime, TryStartWindowLaunch) { Owner = this };
        _updateWindow.VersionStateResolved += OnVersionStateResolved;
        _updateWindow.Closed += (_, _) =>
        {
            _updateWindow = null;
            // the chain the window raised went up under its own progress — the card must not
            // wait for the next poll to see it
            _ = RefreshChainAsync();
        };
        _updateWindow.Show();
    }

    /// <summary>
    /// The update window has resolved the version state (its own check, or a finished
    /// installation): the update button's badge follows it — a stale one is dropped,
    /// a still-valid one is reused.
    /// </summary>
    private void OnVersionStateResolved(UpdateCheckResult check)
    {
        if (check.Installed is null || check.UpToDate)
        {
            _viewModel.ClearUpdateNotice();
            return;
        }

        if (check.OfferedVersion is not null)
        {
            SetUpdateNotice(check.Installed.Version, check.OfferedVersion);
        }
    }

    /// <summary>
    /// Codex update window (Microsoft Store): one per application, a repeated click activates
    /// the open one.
    /// </summary>
    private void OnUpdateCodex(object sender, RoutedEventArgs e)
    {
        if (_codexUpdateWindow is not null)
        {
            _codexUpdateWindow.Activate();
            return;
        }

        _codexUpdateWindow = new CodexUpdateWindow(_runtime, TryStartWindowLaunch) { Owner = this };
        _codexUpdateWindow.VersionStateResolved += OnCodexVersionStateResolved;
        _codexUpdateWindow.WslCurrent += ClearCodexWslNotice;
        _codexUpdateWindow.Closed += (_, _) =>
        {
            _codexUpdateWindow = null;
            // the WSL update or the launch may have raised the chain under the window
            _ = RefreshChainAsync();
        };
        _codexUpdateWindow.Show();
    }

    /// <summary>
    /// The Codex update window has resolved the version state: the Codex update button's badge
    /// follows it — a stale dot is dropped (the version is current or the Store is unreachable).
    /// </summary>
    private void OnCodexVersionStateResolved(CodexUpdateCheck check)
    {
        if (!check.UpdateAvailable)
        {
            _viewModel.ClearCodexUpdateNotice();
            return;
        }

        SetCodexUpdateNotice(check.Installed.Version, check.OfferedVersion);
    }

    /// <summary>
    /// Signal about a Codex update found at startup: the badge dot on the Codex update button.
    /// Returns the localized text — App uses it for the tray balloon as well. The offered version
    /// comes from OpenAI's manifest when it answered (it rides the live proxy only).
    /// </summary>
    public string SetCodexUpdateNotice(string installedVersion, string? offeredVersion)
    {
        _viewModel.SetCodexUpdateNotice(installedVersion, offeredVersion);
        return offeredVersion is null
            ? Loc.F("Main.CodexUpdate.AvailableFmt", installedVersion)
            : Loc.F("Main.CodexUpdate.AvailableVersionFmt", installedVersion, offeredVersion);
    }

    private void ClearCodexUpdateNotice() => _viewModel.ClearCodexUpdateNotice();

    /// <summary>
    /// Signal about a stale Codex WSL runtime found at startup: the same badge dot, the tooltip
    /// names the WSL versions. The update itself runs from the Codex window's WSL step.
    /// </summary>
    public string SetCodexWslNotice(string? runtimeVersion, string windowsVersion)
    {
        _viewModel.SetCodexWslNotice(runtimeVersion, windowsVersion);
        return Loc.F("Main.CodexUpdate.WslFmt", runtimeVersion ?? "—", windowsVersion);
    }

    private void ClearCodexWslNotice() => _viewModel.ClearCodexWslNotice();

    /// <summary>
    /// The help menu of the header "?" button: diagnostics, the logs folder, about. One
    /// ContextMenu instance is reused; its items are rebuilt on every open, so the words follow
    /// the current language and a running update check is reflected. The menu hangs on the
    /// button's ContextMenu property — a menu held only by a local variable does not survive
    /// while open.
    /// </summary>
    private void OnHelp(object sender, RoutedEventArgs e)
    {
        _helpMenu ??= new ContextMenu { PlacementTarget = HelpButton, Placement = PlacementMode.Bottom };
        HelpButton.ContextMenu = _helpMenu;
        _helpMenu.Items.Clear();
        _helpMenu.Items.Add(MakeHelpItem("Main.Help.Diagnostics", OnDiagnostics));
        _helpMenu.Items.Add(MakeHelpItem("Main.Help.OpenLogs", OnOpenLogs));
        _helpMenu.Items.Add(MakeHelpItem("Main.Help.CreateBrowserProfile", OnCreateBrowserProfile));
        var checkUpdates = MakeHelpItem("Main.Help.CheckUpdates", OnCheckAppUpdates);
        checkUpdates.IsEnabled = !_appUpdateChecking; // the menu is rebuilt on every open, a running check must show
        _helpMenu.Items.Add(checkUpdates);
        _helpMenu.Items.Add(new Separator());
        _helpMenu.Items.Add(MakeHelpItem("Main.Help.About", OnAbout));
        _helpMenu.IsOpen = true;
    }

    /// <summary>
    /// Creation (or re-creation) of the browser profile from the help menu: the same dialog the
    /// first click on "Browser" offers. The dialog is modal — the profile is either written or not.
    /// </summary>
    private void OnCreateBrowserProfile(object sender, RoutedEventArgs e) => ShowBrowserProfileDialog();

    private static MenuItem MakeHelpItem(string key, RoutedEventHandler onClick)
    {
        var item = new MenuItem { Header = Loc.S(key) };
        item.Click += onClick;
        return item;
    }

    /// <summary>Opens the logs folder in Explorer; failures land in the result line.</summary>
    private void OnOpenLogs(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", ProcessOps.ExplorerFolderArgument(_runtime.Logs.Directory)) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _viewModel.SetCheckResult("Main.ErrorFmt", ex.Message);
        }
    }

    /// <summary>The About window: modeless (it holds no state worth blocking the window for),
    /// one per application — a repeated click activates it.</summary>
    private void OnAbout(object sender, RoutedEventArgs e)
    {
        if (_aboutWindow is not null)
        {
            _aboutWindow.Activate();
            return;
        }

        _aboutWindow = new AboutWindow { Owner = this };
        _aboutWindow.Closed += (_, _) => _aboutWindow = null;
        _aboutWindow.Show();
    }

    /// <summary>
    /// Diagnostics window, read-only: the live state summary; one per application,
    /// a repeated click activates the open one.
    /// </summary>
    private void OnDiagnostics(object sender, RoutedEventArgs e)
    {
        if (_diagnosticsWindow is not null)
        {
            _diagnosticsWindow.Activate();
            return;
        }

        _diagnosticsWindow = new DiagnosticsWindow(_runtime) { Owner = this };
        _diagnosticsWindow.Closed += (_, _) => _diagnosticsWindow = null;
        _diagnosticsWindow.Show();
    }

    /// <summary>
    /// App self-update check from the help menu: the repository's GitHub releases against the
    /// running version — no chain and no proxy needed. A newer release — an offer to open the
    /// releases page; up to date or failed — a message box. The item is disabled while checking.
    /// </summary>
    private async void OnCheckAppUpdates(object sender, RoutedEventArgs e)
    {
        if (_appUpdateChecking)
        {
            return;
        }

        _appUpdateChecking = true;
        var menuItem = sender as MenuItem;
        if (menuItem is not null)
        {
            menuItem.IsEnabled = false;
        }

        try
        {
            var check = await _runtime.AppUpdate.CheckAsync(CancellationToken.None);
            if (check.HasUpdate)
            {
                if (AskOpenReleases(check))
                {
                    OpenReleasesPage();
                }
            }
            else
            {
                MessageBox.Show(
                    this,
                    Loc.F("SelfUpdate.UpToDateFmt", check.Current),
                    Loc.S("SelfUpdate.Title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            _runtime.AppUpdate.Log?.Warn($"self-update check failed: {ex.Message}");
            MessageBox.Show(
                this,
                Loc.F("SelfUpdate.FailedFmt", ex.Message),
                Loc.S("SelfUpdate.Title"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            _appUpdateChecking = false;
            if (menuItem is not null)
            {
                menuItem.IsEnabled = true;
            }
        }
    }

    /// <summary>
    /// The startup offer: a newer release — a question dialog, "yes" opens the releases page in
    /// the browser. Quiet when up to date; a failure is logged (nothing bothers the user on start).
    /// </summary>
    public async Task OfferAppUpdateAsync()
    {
        AppUpdateCheck check;
        try
        {
            check = await _runtime.AppUpdate.CheckAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _runtime.AppUpdate.Log?.Warn($"self-update check failed: {ex.Message}");
            return;
        }

        if (check.HasUpdate && AskOpenReleases(check))
        {
            OpenReleasesPage();
        }
    }

    private bool AskOpenReleases(AppUpdateCheck check)
    {
        var answer = MessageBox.Show(
            this,
            Loc.F("SelfUpdate.AvailableFmt", check.Latest, check.Current),
            Loc.S("SelfUpdate.Title"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        return answer == MessageBoxResult.Yes;
    }

    private static void OpenReleasesPage() =>
        Process.Start(new ProcessStartInfo(AppUpdateChecker.ReleasesPageUrl) { UseShellExecute = true });

    /// <summary>
    /// Fills the language selector: a drawn flag + the short code per supported language — the
    /// config's "auto" is not an option, the language it resolves to is shown instead. Selection —
    /// by the resolved value, tooltips carry the full names. The items are plain data rendered
    /// by the item template.
    /// </summary>
    private void FillLanguages(string preference)
    {
        _fillingLanguages = true;
        var current = AppLanguage.Resolve(preference, CultureInfo.CurrentUICulture);
        var options = AppLanguage.Supported
            .Select(code => new LanguageOption(code, code, LanguageDisplayName(code)))
            .ToList();
        LanguageBox.ItemsSource = options;
        LanguageBox.SelectedItem = options.FirstOrDefault(option => option.Code == current);
        _fillingLanguages = false;
    }

    private static string LanguageDisplayName(string code)
    {
        var culture = CultureInfo.GetCultureInfo(code);
        return culture.TextInfo.ToTitleCase(culture.NativeName);
    }

    /// <summary>The number of the latest language pick: only its completion refills the selector.</summary>
    private int _languageRequest;

    private async void OnLanguageSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingLanguages || LanguageBox.SelectedItem is not LanguageOption selected)
        {
            return;
        }

        // the options are the supported codes only, so a manual choice is always concrete:
        // the config stops saying "auto" from the moment the user picks a language
        var preference = selected.Code;
        var request = ++_languageRequest;
        try
        {
            Loc.Apply(preference);
            await AppConfigStore.UpdateAsync(config => config.Ui.Language = preference, _viewModel.ConfigPath, createMissing: _runtime.Profile.IsDefault);
        }
        catch (Exception ex)
        {
            _viewModel.SetCheckResult("Main.ErrorFmt", ex.Message);
            return;
        }

        if (request != _languageRequest)
        {
            return; // a later pick is applied already: its own completion refills the list
        }

        FillLanguages(preference);
        _viewModel.SetCheckResult("Main.LanguageSavedFmt", preference);
    }
}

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
    /// ports, in the external-upstream modes the external proxy's address (the socks5 one with its
    /// user, never the password).</summary>
    public string UpstreamListeners
    {
        get => _upstreamListeners;
        private set => SetField(ref _upstreamListeners, value);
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

            return _lastChainState is null || HasAnythingUp(_lastChainState);
        }
    }

    private static bool HasAnythingUp(ChainState state) =>
        state.UpstreamReachable is true
        || state.DaemonProcessAlive
        || state.DaemonHttpListening
        || state.KeeperRunning
        || state.BackendState == "Running"
        || state.ProxyRunning == true;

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
        RestoreChainSummary();

        OnPropertyChanged(nameof(CanChainUp));
        OnPropertyChanged(nameof(CanChainDown));
        OnPropertyChanged(nameof(CanStopApps));
        OnPropertyChanged(nameof(CanLaunch));
    }

    /// <summary>Paints the summary word and dot for the current operation/state instead of leaving a stale busy word.</summary>
    private void RestoreChainSummary()
    {
        if (_chainOperationRunning)
        {
            ChainSummary = Loc.S("Main.Chain.Busy");
            ChainStateBrush = Theme.Accent;
            return;
        }

        if (_launchRunning)
        {
            ChainSummary = Loc.S("Main.Launch.Busy");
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
            ChainSummary = state.IsFullyUp
                ? Loc.S("Main.Chain.FullUp")
                : state.IsStopped ? Loc.S("Main.Chain.Stopped") : Loc.S("Main.Chain.Partial");
            ChainStateBrush = state.IsFullyUp ? Theme.Ok : HasAnythingUp(state) ? Theme.Warn : Theme.Idle;
        }
        else
        {
            ChainSummary = "…";
            ChainStateBrush = Theme.TextMuted;
        }
    }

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
            UpstreamListeners = snapshot.HttpMode
                ? snapshot.HttpUpstream
                : WithUser(snapshot.SocksUpstream, snapshot.SocksUser);
            RefreshEgressState();
        }
        else
        {
            UpstreamListeners = $"{snapshot.TailscaleHttpListen}, {snapshot.TailscaleSocksListen}";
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
        ChainSummary = state.IsFullyUp
            ? Loc.S("Main.Chain.FullUp")
            : state.IsStopped ? Loc.S("Main.Chain.Stopped") : Loc.S("Main.Chain.Partial");
        ChainStateBrush = state.IsFullyUp ? Theme.Ok : HasAnythingUp(state) ? Theme.Warn : Theme.Idle;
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
