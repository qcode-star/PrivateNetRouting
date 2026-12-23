using System.IO;
using System.Windows;
using System.Windows.Threading;
using PrivateNetRouting.App.Localization;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Launcher;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Watchdog;

namespace PrivateNetRouting.App;

public partial class MainWindow
{
    /// <summary>How long the application's window is waited for after a launch; a cold start after an update is slow.</summary>
    private static readonly TimeSpan AppWindowWait = TimeSpan.FromSeconds(60);

    private readonly LaunchedAppWindow _launchedApp = new(new DesktopWindows());
    private CancellationTokenSource? _stepAside; // the wait for the launched application's window

    /// <summary>
    /// The launch button of an update window: the launch itself runs here, where the chain card
    /// shows the bring-up and the result line its errors. False — a chain operation, a launch or a
    /// manual stop is running (or the application exits): nothing was started.
    /// </summary>
    private bool TryLaunchFromUpdateWindow(Func<Task> launch)
    {
        if (_exiting || _chainBusy || _launchBusy || _stopBusy)
        {
            return false;
        }

        Show(); // the update window outlives a main window hidden in the tray
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        _ = launch();
        return true;
    }

    /// <summary>
    /// After a successful launch the launched application takes the screen: once its window is
    /// there, it gets the focus and this window goes to the tray (without a tray icon — an ordinary
    /// minimize). No window within the limit — this one stays, the launch may have failed after
    /// the start. A click or a key press here meanwhile means the owner still needs the window.
    /// </summary>
    private async Task StepAsideAsync(Func<RunningAppInfo> inspectRunning, string appNameKey)
    {
        KeepWindowOpen();
        if (!IsVisible)
        {
            return; // launched from the tray: there is nothing to hide
        }

        using var cts = new CancellationTokenSource();
        _stepAside = cts;
        try
        {
            var window = await Task.Run(() => _launchedApp.WaitAsync(inspectRunning, AppWindowWait, cts.Token));
            if (window is null)
            {
                _runtime.Log.Info($"launch: no {Loc.S(appNameKey)} window in {AppWindowWait.TotalSeconds:0} s, the main window stays open");
                return;
            }

            await _launchedApp.PassFocusAsync(window, Environment.ProcessId, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (_exiting || _closed)
            {
                return;
            }

            if (_tray is null)
            {
                WindowState = WindowState.Minimized;
            }
            else
            {
                Hide();
            }
        }
        catch (OperationCanceledException)
        {
            // the window is in use again
        }
        catch (Exception ex)
        {
            _runtime.Log.Warn($"launch: the main window was not hidden: {ex.Message}");
        }
        finally
        {
            if (_stepAside == cts)
            {
                _stepAside = null;
            }
        }
    }

    /// <summary>The window is needed: a hiding that waits for the launched application is off.</summary>
    internal void KeepWindowOpen() => _stepAside?.Cancel();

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

    /// <summary>A failure for the result line, worded again on a language change.</summary>
    private Func<string> ErrorArgument(Exception error) => () => ErrorText.For(error, _runtime.Config);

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
            cts.Token.ThrowIfCancellationRequested(); // a Stop during the scan: no question after it
            if (running.State == RunningAppState.WithoutProxy && !ConfirmRestartOfRunningApp(running, appNameKey))
            {
                noteRestartDeclined();
                _viewModel.SetCheckResult("Main.Launch.RestartDeclined");
                return;
            }

            // the pre-check is cancellable too (Stop acts during it); the probe swallows a cancel as a
            // failed check, so the token is re-checked: a cancel here raised nothing to roll back
            var healthy = await _runtime.CheckHealthAsync(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (!healthy)
            {
                BeginOperation();
            }

            var progress = healthy ? null : new Progress<ChainStep>(OnChainStep);
            var outcome = await launch(running, raised, progress, cts.Token);
            if (running.State == RunningAppState.Proxied)
            {
                // a single-instance app: the start only brought the running copy's window up
                _viewModel.SetCheckResult("Main.Launch.ActivatedFmt", Word(appNameKey));
            }
            else
            {
                _viewModel.SetCheckResult(
                    outcome.RestartedExisting ? restartedKey : doneKey,
                    Math.Round(outcome.Elapsed.TotalSeconds, 1));
            }

            success = true;
            _ = StepAsideAsync(inspectRunning, appNameKey);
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
            _viewModel.SetCheckResult("Main.ErrorFmt", ErrorArgument(ex));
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
                _viewModel.SetCheckResult("Main.ErrorFmt", ErrorArgument(ex));
                return false;
            }

            cts.Token.ThrowIfCancellationRequested(); // a Stop during the scan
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
            var confirmDeadEgress = (CancellationToken ct) => Dispatcher.InvokeAsync(async () =>
            {
                ct.ThrowIfCancellationRequested(); // a Stop before the question: do not ask it
                var egress = _runtime.Browser.EgressUrl;
                if (!_runtime.Browser.ChainOwnsEgress)
                {
                    return MessageDialog.Show(
                        this,
                        Loc.F("Main.Browser.EgressDownProceedFmt", egress),
                        Loc.S("Main.Browser.EgressDownTitle"),
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning) == MessageBoxResult.Yes;
                }

                if (MessageDialog.Show(
                        this,
                        Loc.F("Main.Browser.EgressDownRaiseFmt", egress),
                        Loc.S("Main.Browser.EgressDownTitle"),
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    return false;
                }

                ct.ThrowIfCancellationRequested(); // a Stop while the question was open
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
            _viewModel.SetCheckResult("Main.ErrorFmt", ErrorArgument(ex));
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
        var answer = MessageDialog.Show(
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
}
