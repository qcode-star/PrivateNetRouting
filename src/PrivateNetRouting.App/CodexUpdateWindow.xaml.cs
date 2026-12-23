using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using PrivateNetRouting.App.Localization;
using PrivateNetRouting.Core;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Launcher;
using PrivateNetRouting.Core.Updater;

namespace PrivateNetRouting.App;

/// <summary>
/// Codex desktop app update window (Microsoft Store): steps "Check → Download → Install".
/// The check asks the Store catalog (no chain, no UAC); the update hands the package to the
/// Store and follows its progress — the Store downloads over its own CDN and registers the
/// package itself. A running Codex is closed first (with a confirmation). "Stop" cancels the
/// Store update while it is still moving; a finished check and a finished installation keep
/// the main window's update dot in sync through VersionStateResolved.
/// </summary>
public partial class CodexUpdateWindow : Window
{
    /// <summary>How long the window lives after a successful installation.</summary>
    private const int AutoCloseSeconds = 30;

    private static readonly string[] StepOrder = ["Check", "Download", "Install"];

    private readonly ProxyRuntime _runtime;
    private readonly Func<LaunchSlot?> _tryStartLaunch; // the main window's operation interlock
    private readonly ChainUserSteps _userSteps; // the WSL update and "Launch Codex" may raise the chain
    private readonly string _logPath;
    private readonly StepRailRow[] _rows;
    private readonly ChainStepStatus[] _states;
    private readonly DispatcherTimer _clock;
    private readonly DetailHintState _text;
    private readonly AutoCloseCountdown _countdown;
    private readonly Stopwatch _watch = new();

    private CancellationTokenSource? _cts;
    private Task _run = Task.CompletedTask; // the update run in flight (or the last one)
    private Task _launch = Task.CompletedTask; // the same for the launch button
    private CodexWslStatus? _wslBefore;
    private string? _beforeVersion;
    private bool _terminal;
    private bool _installRegistered;
    private bool _installQueued;
    private bool _wslRunning;
    private DateTimeOffset _detailRefreshAt;

    public CodexUpdateWindow(ProxyRuntime runtime, Func<LaunchSlot?> tryStartLaunch)
    {
        InitializeComponent();
        Icon = AppIcons.WindowIcon;
        WindowTheme.UseDarkTitleBar(this);
        // the height belongs to the content; the cap keeps a short screen from growing the window off the work area
        MaxHeight = SystemParameters.WorkArea.Height;
        _runtime = runtime;
        _tryStartLaunch = tryStartLaunch;
        _logPath = runtime.CodexUpdater.Log.FilePath;
        _text = new DetailHintState(DetailText, HintText);
        _userSteps = new ChainUserSteps(
            runtime.Log, "Main.Chain.Hint.Uac", "Main.Chain.Hint.Login", key => SetHintKey(key), () => SetHintDirect(""));
        _countdown = new AutoCloseCountdown(CountdownText, AutoCloseSeconds, () => Close());

        _rows = new StepRailRow[StepOrder.Length];
        _states = new ChainStepStatus[StepOrder.Length];
        var body = (Style)FindResource("Text.Body");
        var mono = (Style)FindResource("Text.Mono");
        for (var i = 0; i < StepOrder.Length; i++)
        {
            _states[i] = ChainStepStatus.Pending;
            _rows[i] = new StepRailRow(Loc.S($"CodexUpdate.Step.{StepOrder[i]}"), body, mono);
            _rows[i].Apply(ChainStepStatus.Pending, "");
            StepsPanel.Children.Add(_rows[i].Element);
        }

        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.5) };
        _clock.Tick += (_, _) => ElapsedText.Text = $"{(int)_watch.Elapsed.TotalMinutes}:{_watch.Elapsed.Seconds:00}";

        // the countdown after a successful installation: any click or key press keeps the window
        // open. A press on a button is exempt from the preview cancel: hiding the countdown line
        // here would shrink the window (SizeToContent=Height) and the button would slip away from
        // under the cursor before the release — the click would miss. Buttons cancel the
        // countdown through their bubbling Click instead, after the click has already landed.
        PreviewMouseDown += (_, e) =>
        {
            if (!IsWithinButton(e.OriginalSource))
            {
                CancelAutoClose();
            }
        };
        AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, _) => CancelAutoClose()));
        PreviewKeyDown += (_, _) => CancelAutoClose();

        Closed += (_, _) =>
        {
            Loc.LanguageChanged -= OnLanguageChanged;
            _clock.Stop();
            _countdown.Stop();
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        };
        Loc.LanguageChanged += OnLanguageChanged;
        ApplyStrings();
        Loaded += async (_, _) =>
        {
            if (_cts is null && !_terminal)
            {
                _run = StartAsync();
                await _run;
            }
        };
    }

    /// <summary>
    /// The version state the window has just resolved — by its own check or by a finished
    /// installation. The caller keeps its "update available" dot in sync with it.
    /// </summary>
    public event Action<CodexUpdateCheck>? VersionStateResolved;

    /// <summary>The WSL runtime was updated or found current: the caller drops the stale-runtime badge.</summary>
    public event Action? WslCurrent;

    /// <summary>
    /// Whether the Store holds the package — the same span in which the window refuses to close.
    /// </summary>
    public bool IsInstalling => !_terminal && (_installQueued || _states[2] == ChainStepStatus.Active);

    /// <summary>The run and the launch in flight — what a closed window may still be doing (its rollback).</summary>
    public Task Work => Task.WhenAll(_run, _launch);

    /// <summary>
    /// The application is exiting: cancels the run and the launch and completes once both are
    /// over. The window takes no more input. Not for a run that <see cref="IsInstalling"/>.
    /// </summary>
    public Task CancelAndWaitAsync()
    {
        IsEnabled = false;
        _cts?.Cancel();
        return Work;
    }

    /// <summary>Full cycle: check → Store download → Store install.</summary>
    private async Task StartAsync()
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _terminal = false;
        _installRegistered = false;
        _installQueued = false;
        _beforeVersion = null;
        BtnClose.IsEnabled = true;
        _watch.Restart();
        _clock.Start();
        ElapsedText.Text = "0:00";
        ShowProgress(true);
        SetProgressUnknown();
        BtnStop.Visibility = Visibility.Visible;
        BtnRetry.Visibility = Visibility.Collapsed;
        BtnLaunch.Visibility = Visibility.Collapsed;
        SetHintDirect("");
        for (var i = 0; i < StepOrder.Length; i++)
        {
            SetStep(i, ChainStepStatus.Pending);
        }

        try
        {
            // The Store catalog check: no chain, no UAC — the Store CDN is not part of the ban
            SetStep(0, ChainStepStatus.Active);
            SetDetailKey("CodexUpdate.Check.Running");
            var check = await _runtime.CodexUpdater.CheckAsync(ct);
            VersionStateResolved?.Invoke(check);
            if (check.StoreUnavailable)
            {
                SetStep(0, ChainStepStatus.Failed);
                SetDetailKey("CodexUpdate.Check.StoreUnavailable");
                Finish(success: false);
                return;
            }

            _beforeVersion = check.Installed.Version;
            SetStep(0, ChainStepStatus.Done, check.Installed.Version);
            if (!check.UpdateAvailable)
            {
                for (var i = 1; i < StepOrder.Length; i++)
                {
                    SetStep(i, ChainStepStatus.Skipped);
                }

                SetDetailKey("CodexUpdate.Check.UpToDateFmt", check.Installed.Version);
                // asked only after the Store answer is on screen: a slow distro must not hide it
                _wslBefore = await CheckWslAsync(ct);
                await OfferWslUpdateAsync(ct);
                Finish(success: true);
                return;
            }

            if (check.OfferedVersion is not null)
            {
                SetDetailKey("CodexUpdate.Check.OfferedFmt", check.Installed.Version, check.OfferedVersion);
            }
            else
            {
                SetDetailKey("CodexUpdate.Check.AvailableFmt", check.Installed.Version);
            }

            // The app holds the old package registration — it must go before the Store can replace it
            if (await Task.Run(() => _runtime.CodexUpdater.IsCodexRunning()))
            {
                var answer = MessageDialog.Show(
                    this,
                    Loc.S("CodexUpdate.ConfirmClose"),
                    Loc.S("CodexUpdate.Title"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                ct.ThrowIfCancellationRequested(); // the run may have been cancelled while the question was open
                if (answer != MessageBoxResult.Yes)
                {
                    SetDetailKey("CodexUpdate.Done.Declined");
                    Finish(success: true);
                    return;
                }
            }

            SetStep(1, ChainStepStatus.Active);
            var update = await _runtime.CodexUpdater.UpdateAsync(
                new Progress<UpdateProgress>(OnUpdateProgress),
                ct,
                OnInstallHandle);
            // the Store item is settled: its close refusal does not reach into the WSL step
            _installQueued = false;
            BtnClose.IsEnabled = true;
            // the poll walk lights Download itself; make sure both are settled
            SetStep(1, ChainStepStatus.Done);
            if (!update.VersionChanged)
            {
                // the Store item completed without registering a new version: not a success, and
                // the update dot must stay as it was
                SetStep(2, ChainStepStatus.Failed, update.Package.Version);
                SetDetailKey("CodexUpdate.Install.NoChangeFmt", _beforeVersion, update.Package.Version);
                SetHintKey("CodexUpdate.Install.VersionWarn");
                Finish(success: false);
                return;
            }

            SetStep(2, ChainStepStatus.Done, update.Package.Version);
            SetDetailKey("CodexUpdate.Done.InstalledFmt", _beforeVersion, update.Package.Version);
            // the update is installed — no "update available" is left
            VersionStateResolved?.Invoke(new CodexUpdateCheck(update.Package, UpdateAvailable: false, StoreUnavailable: false));

            // the Store pass replaced the package: re-read the Windows CLI version and the distro
            // runtimes, or the offer would name the previous version (and update to it)
            _wslBefore = await CheckWslAsync(ct);
            await OfferWslUpdateAsync(ct);
            Finish(success: true, showLaunch: true, progressFull: true);
            StartAutoClose();
        }
        catch (OperationCanceledException)
        {
            MarkActiveStepStopped();
            SetHintDirect(""); // a UAC or login request of the stopped bring-up
            SetDetailKey("Update.Done.Stopped");
            Finish(success: false);
        }
        catch (Exception ex)
        {
            MarkCurrentStepFailed();
            SetDetailDirect(ErrorText.For(ex, _runtime.Config));
            Finish(success: false);
        }
    }

    /// <summary>
    /// The Store accepted the item: from here on the package may already be registered by the
    /// Store in the background, so closing the window must not cancel it until the run settles.
    /// </summary>
    private void OnInstallHandle(IStoreInstallHandle handle)
    {
        // the updater invokes the callback on a thread-pool thread: touch the window only through its dispatcher
        Dispatcher.BeginInvoke(() =>
        {
            if (_terminal)
            {
                return;
            }

            _installQueued = true;
            BtnClose.IsEnabled = false;
        });
    }

    private void OnUpdateProgress(UpdateProgress p)
    {
        if (p.Phase == UpdatePhase.Download && !_installRegistered)
        {
            SetStep(1, ChainStepStatus.Active);
            if (p.TotalBytes > 0)
            {
                SetProgress(100.0 * p.DoneBytes / p.TotalBytes);

                // the line repaints about once a second: the bar moves as the data arrives,
                // but the numbers stay readable instead of flickering at the report rate
                var now = DateTimeOffset.Now;
                if (now - _detailRefreshAt >= TimeSpan.FromSeconds(1))
                {
                    _detailRefreshAt = now;
                    SetDetailKey(
                        "Update.Download.RunningFmt",
                        FormattedRuns.Pad(ByteSize.Format(p.DoneBytes)),
                        FormattedRuns.Pad(ByteSize.Format(p.TotalBytes)),
                        FormattedRuns.Pad("—"),
                        FormattedRuns.Pad("—"));
                }
            }
        }
        else if (p.Phase == UpdatePhase.Install)
        {
            if (!_installRegistered)
            {
                _installRegistered = true;
                SetStep(1, ChainStepStatus.Done);
                SetStep(2, ChainStepStatus.Active);
            }

            SetProgressUnknown();
            SetDetailDirect(p.Message);
        }
        else if (p.Phase is UpdatePhase.Done or UpdatePhase.Check && p.Message.Length > 0)
        {
            SetDetailDirect(p.Message);
        }
    }

    /// <summary>
    /// The WSL runtime state for this run: read-only (no chain, no distro is started). A failure
    /// is logged and leaves the Store half alone — it never fails the window by itself.
    /// </summary>
    private async Task<CodexWslStatus?> CheckWslAsync(CancellationToken ct)
    {
        if (!_runtime.CodexWsl.IsConfigured)
        {
            return null;
        }

        SetHintKey("CodexUpdate.Wsl.Checking"); // the Store result is on screen, the bar still runs
        try
        {
            return await _runtime.CodexWsl.CheckAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _runtime.CodexWsl.Log.Warn($"the WSL runtime check failed: {ex.Message}");
            return null;
        }
        finally
        {
            SetHintDirect("");
        }
    }

    /// <summary>
    /// The WSL half after the Store pass (up to date or installed): a runtime older than the
    /// Windows CLI is offered — the window is the single place for both halves. A refusal or a
    /// failure is a hint, never a failure of the Store result; the chain is raised by the core
    /// when the proxy is down.
    /// </summary>
    private async Task OfferWslUpdateAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); // the window may have been closed meanwhile
        var status = _wslBefore;
        if (status is null || status.WindowsVersion is null)
        {
            return;
        }

        if (!status.NeedsUpdate)
        {
            ShowUnreadableWsl(status.Unreadable);
            if (status.UpToDate)
            {
                WslCurrent?.Invoke();
            }

            return;
        }

        var stale = status.StaleRunning;
        var answer = MessageDialog.Show(
            this,
            Loc.F(
                "CodexUpdate.Wsl.ConfirmFmt",
                string.Join(", ", stale.Select(d => $"{d.Distro}: {d.Version ?? "—"}")),
                status.WindowsVersion),
            Loc.S("CodexUpdate.Title"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        ct.ThrowIfCancellationRequested();
        if (answer != MessageBoxResult.Yes)
        {
            SetHintKey("CodexUpdate.Wsl.Skipped");
            return;
        }

        var raised = new ChainRaisedLinks();
        try
        {
            _wslRunning = true;
            SetProgressUnknown();
            SetDetailKey("CodexUpdate.Wsl.RunningFmt", status.WindowsVersion);
            var result = await _runtime.CodexWsl.UpdateAsync(
                new Progress<UpdateProgress>(OnWslProgress),
                chainProgress: new Progress<ChainStep>(OnChainStep),
                ct,
                raised: raised);
            _wslBefore = null;
            SetHintKey("CodexUpdate.Wsl.DoneFmt", result.WindowsVersion);
            ShowUnreadableWsl(result.After.Where(d => d.Unreadable).ToList());
            WslCurrent?.Invoke();
        }
        catch (OperationCanceledException)
        {
            // a cancel during the bring-up takes back what it raised; once the chain has
            // answered it stays
            if (!raised.BroughtUp)
            {
                await RollBackRaisedAsync(raised);
            }

            throw;
        }
        catch (Exception ex)
        {
            _runtime.CodexWsl.Log.Warn($"the WSL runtime update failed: {ex.Message}");
            SetHintKey("CodexUpdate.Wsl.FailedFmt", ErrorText.For(ex, _runtime.Config));
        }
        finally
        {
            _wslRunning = false;
        }
    }

    /// <summary>Names the distros whose runtime version could not be read, with the reason.</summary>
    private void ShowUnreadableWsl(IReadOnlyList<CodexWslDistroStatus> unreadable)
    {
        if (unreadable.Count > 0)
        {
            SetHintKey(
                "CodexUpdate.Wsl.UnreadableFmt",
                string.Join("; ", unreadable.Select(d => $"{d.Distro}: {d.Detail}")));
        }
    }

    /// <summary>The WSL download drives the same bar; the Store step rail stays as it is.</summary>
    private void OnWslProgress(UpdateProgress p)
    {
        switch (p.Phase)
        {
            case UpdatePhase.Chain:
                SetProgressUnknown();
                SetDetailKey("CodexUpdate.Wsl.Chain");
                break;
            case UpdatePhase.Download when p.TotalBytes > 0:
                SetProgress(100.0 * p.DoneBytes / p.TotalBytes);
                var now = DateTimeOffset.Now;
                if (now - _detailRefreshAt >= TimeSpan.FromSeconds(1))
                {
                    _detailRefreshAt = now;
                    SetDetailKey(
                        "CodexUpdate.Wsl.DownloadFmt",
                        FormattedRuns.Pad(ByteSize.Format(p.DoneBytes)),
                        FormattedRuns.Pad(ByteSize.Format(p.TotalBytes)));
                }

                break;
            case UpdatePhase.Install:
                SetProgressUnknown();
                SetDetailKey("CodexUpdate.Wsl.InstallFmt", _wslBefore?.WindowsVersion ?? "");
                break;
        }
    }

    private void OnChainStep(ChainStep step)
    {
        _userSteps.Apply(step);
        if (!string.IsNullOrEmpty(step.AuthUrl))
        {
            SetDetailDirect(step.Detail); // the link stays on screen if the browser did not open
        }
    }

    private void SetStep(int index, ChainStepStatus status, string detail = "")
    {
        _states[index] = status;
        _rows[index].Apply(status, detail);
        for (var i = 1; i < StepOrder.Length; i++)
        {
            _rows[i].SetLinkFrom(_states[i - 1]);
        }
    }

    /// <summary>A stopped run: the step in progress did not finish, the finished ones keep their marks.</summary>
    private void MarkActiveStepStopped()
    {
        var index = Array.IndexOf(_states, ChainStepStatus.Active);
        if (index >= 0)
        {
            SetStep(index, ChainStepStatus.Failed);
        }
    }

    private void MarkCurrentStepFailed()
    {
        // Check is index 0; the update itself (download or install) fails step 1 while it is the
        // active one — the install step only after the poll handed the work over to it. The check
        // is tested first: on a failure inside CheckAsync it is still the active step.
        var index = _states[0] == ChainStepStatus.Active ? 0
            : _states[2] == ChainStepStatus.Active ? 2
            : _states[1] is ChainStepStatus.Active or ChainStepStatus.Pending ? 1
            : 0;
        if (_states[index] is ChainStepStatus.Pending or ChainStepStatus.Active)
        {
            SetStep(index, ChainStepStatus.Failed);
        }
    }

    /// <summary>Terminal state: the clock freezes, "Stop" disappears, "Retry"/"Launch Codex" appear.</summary>
    private void Finish(bool success, bool showLaunch = false, bool progressFull = false)
    {
        _terminal = true;
        _clock.Stop();
        _installQueued = false;
        if (success && progressFull)
        {
            SetProgress(100);
        }
        else
        {
            ShowProgress(false);
            SetProgressUnknown();
        }

        BtnStop.Visibility = Visibility.Collapsed;
        BtnRetry.Visibility = success ? Visibility.Collapsed : Visibility.Visible;
        BtnLaunch.Visibility = showLaunch ? Visibility.Visible : Visibility.Collapsed;
        BtnClose.IsEnabled = true;
    }

    /// <summary>
    /// After a real installation the window leaves on its own: the countdown is visible from the
    /// first second, and any interaction means the user still wants it — see CancelAutoClose.
    /// </summary>
    private void StartAutoClose() => _countdown.Start();

    private void CancelAutoClose() => _countdown.Cancel();

    /// <summary>Whether the hit-tested element sits on a button — the press belongs to it, not to the window.</summary>
    private static bool IsWithinButton(object? source)
    {
        for (var node = source as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ButtonBase)
            {
                return true;
            }
        }

        return false;
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        // the updater cancels the Store item itself (bounded, off the UI thread)
        _cts?.Cancel();
    }

    private void OnRetry(object sender, RoutedEventArgs e) => _run = StartAsync();

    private void OnLaunchCodex(object sender, RoutedEventArgs e) => _launch = LaunchAsync();

    private async Task LaunchAsync()
    {
        using var slot = _tryStartLaunch();
        if (slot is null)
        {
            SetHintKey("Main.Launch.BusyRetry");
            return;
        }

        // closing the window and the main window's "Stop" both cancel
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(
            _cts?.Token ?? CancellationToken.None, slot.Cancelled);
        BtnLaunch.IsEnabled = false;
        var raised = new ChainRaisedLinks(); // a cancelled launch stops only what it started itself
        try
        {
            // the same contract as the main window's button: a copy that runs without the proxy is
            // offered a restart (its flags never reach a running single-instance app otherwise)
            var running = await Task.Run(() => _runtime.CodexLauncher.InspectRunning());
            cancel.Token.ThrowIfCancellationRequested(); // cancelled during the scan: no question after it
            var confirmed = LaunchPrompts.ConfirmRestart(this, running, "App.Name.Codex");
            cancel.Token.ThrowIfCancellationRequested(); // cancelled while the question was open
            if (!confirmed)
            {
                _runtime.CodexLauncher.NoteRestartDeclined();
                SetHintKey("Main.Launch.RestartDeclined");
                return;
            }

            // the launcher itself will check/bring up the chain and pass the proxy flags and env;
            // closing the window cancels the bring-up
            // the progress is created here, on the UI thread, and the launch runs off it
            var options = LaunchPrompts.OptionsFor(running) with { RaisedLinks = raised };
            var progress = new Progress<ChainStep>(OnChainStep);
            await Task.Run(() => _runtime.CodexLauncher.LaunchAsync(options, progress, cancel.Token));
            if (running.State == RunningAppState.Proxied)
            {
                SetHintKey("Main.Launch.ActivatedFmt", Loc.S("App.Name.Codex"));
            }
            else
            {
                SetHintKey("CodexUpdate.Launch.Done");
            }
        }
        catch (OperationCanceledException)
        {
            await RollBackRaisedAsync(raised);
            SetHintKey("Update.Done.Stopped");
        }
        catch (Exception ex)
        {
            SetHintDirect(ErrorText.For(ex, _runtime.Config));
        }
        finally
        {
            BtnLaunch.IsEnabled = true;
        }
    }

    private async Task RollBackRaisedAsync(ChainRaisedLinks raised)
    {
        if (!raised.Any)
        {
            return;
        }

        try
        {
            await _runtime.Chain.StopRaisedAsync(raised, null, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _runtime.Log.Warn($"cancel: the raised chain links were not stopped: {ex.Message}");
        }
    }

    private void OnOpenLog(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(_logPath))
            {
                Process.Start(new ProcessStartInfo("notepad.exe", $"\"{_logPath}\"")
                {
                    UseShellExecute = true,
                });
                return;
            }

            SetHintKey("Update.Log.Missing");
        }
        catch (Exception ex)
        {
            SetHintDirect(ErrorText.For(ex, _runtime.Config));
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_terminal)
        {
            // the Store item is queued or already registering the new package — closing now would
            // leave the registration half-observed; Stop cancels it while the item is still moving
            if (_installQueued || _states[2] == ChainStepStatus.Active)
            {
                e.Cancel = true;
                SetHintKey("Update.Install.NoClose");
                return;
            }

            if (_states[1] == ChainStepStatus.Active || _wslRunning)
            {
                var answer = MessageDialog.Show(
                    this,
                    Loc.S("Update.ConfirmClose"),
                    Loc.S("CodexUpdate.Title"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (answer == MessageBoxResult.No)
                {
                    e.Cancel = true;
                    return;
                }
            }

            _cts?.Cancel();
        }

        base.OnClosing(e);
    }

    private void ShowProgress(bool visible) => UpdateProgressUi.Show(ProgressArea, visible);

    private void SetProgress(double percent) => UpdateProgressUi.Set(Progress, ProgressText, percent);

    private void SetProgressUnknown() => UpdateProgressUi.SetUnknown(Progress, ProgressText);

    private void SetDetailKey(string key, params object?[] args) => _text.SetDetailKey(key, args);

    private void SetDetailDirect(string text) => _text.SetDetailDirect(text);

    private void SetHintKey(string key, params object?[] args) => _text.SetHintKey(key, args);

    private void SetHintDirect(string text) => _text.SetHintDirect(text);

    private void ApplyStrings()
    {
        Title = Loc.S("CodexUpdate.Title");
        HeaderText.Text = Loc.S("CodexUpdate.Header");
        SubHeaderText.Text = Loc.S("CodexUpdate.SubHeader");
        for (var i = 0; i < StepOrder.Length; i++)
        {
            _rows[i].Label.Text = Loc.S($"CodexUpdate.Step.{StepOrder[i]}");
            _rows[i].ApplyStrings();
        }

        BtnStop.Content = Loc.S("Update.Button.Stop");
        BtnLog.Content = Loc.S("Update.Button.OpenLog");
        BtnRetry.Content = Loc.S("Update.Button.Retry");
        BtnLaunch.Content = Loc.S("CodexUpdate.Button.LaunchCodex");
        BtnClose.Content = Loc.S("Update.Button.Close");
        _text.Refresh();
        _countdown.Refresh();
    }

    private void OnLanguageChanged() => ApplyStrings();
}
