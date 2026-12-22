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

    /// <summary>A chain snapshot was painted; the argument — the chain is fully up.</summary>
    public event Action<bool>? ChainStateSeen;

    /// <summary>Whether the Claude update window is open: it owns the version state while it is.</summary>
    public bool IsClaudeUpdateOpen => _updateWindow is not null;

    /// <summary>The update window that is installing right now; the exit is refused over it.</summary>
    public Window? InstallingUpdateWindow =>
        _updateWindow is { IsInstalling: true } ? _updateWindow
        : _codexUpdateWindow is { IsInstalling: true } ? _codexUpdateWindow
        : null;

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
