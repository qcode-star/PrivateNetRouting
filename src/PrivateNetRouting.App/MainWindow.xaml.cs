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

    /// <summary>A chain snapshot was painted; the argument — the chain is fully up.</summary>
    public event Action<bool>? ChainStateSeen;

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
