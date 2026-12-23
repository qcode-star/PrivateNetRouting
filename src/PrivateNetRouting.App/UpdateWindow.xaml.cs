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
/// Claude Desktop update window: steps "Check versions →
/// Proxy chain → Download → Install", version check before the chain bring-up (without
/// an extra UAC; when no source has a package address, raising the chain is offered once
/// and the check repeats over the live chain), a progress bar with speed/ETA by samples,
/// a pause before installation when
/// Claude is running, deferred installation and "Retry". Installation is not interrupted:
/// "Stop" and closing are unavailable at this step. All core calls are await,
/// the window is not blocked; progress comes via Progress&lt;T&gt; to the UI thread.
/// </summary>
public partial class UpdateWindow : Window
{
    /// <summary>How long the window lives after a successful installation.</summary>
    private const int AutoCloseSeconds = 30;

    private static readonly string[] StepOrder = ["Check", "Chain", "Download", "Install"];

    private readonly ProxyRuntime _runtime;
    private readonly Func<LaunchSlot?> _tryStartLaunch; // the main window's operation interlock
    private readonly string _logPath;
    private readonly StepRailRow[] _rows;
    private readonly ChainStepStatus[] _states;
    private readonly ChainUserSteps _userSteps; // the run: "the update continues"
    private readonly ChainUserSteps _launchSteps; // "Launch Claude": the chain's own wording
    private readonly DispatcherTimer _clock;
    private readonly DetailHintState _text;
    private readonly AutoCloseCountdown _countdown;
    private readonly Stopwatch _watch = new();
    private readonly Queue<(DateTimeOffset At, long Bytes)> _samples = new();
    private readonly object _sampleGate = new();

    private CancellationTokenSource? _cts;
    private Task _run = Task.CompletedTask; // the update run in flight (or the last one)
    private Task _launch = Task.CompletedTask; // the same for the launch button
    private TaskCompletionSource<bool>? _pauseDecision;
    private UpdatePhase _phase = UpdatePhase.Check;
    private string? _packageFile;
    private string? _beforeVersion;
    private bool _terminal;
    private long _doneBytes;
    private long _totalBytes;
    private DateTimeOffset _lastProgressAt = DateTimeOffset.Now;
    private DateTimeOffset _detailRefreshAt;
    private bool _stallWarned;

    public UpdateWindow(ProxyRuntime runtime, Func<LaunchSlot?> tryStartLaunch)
    {
        InitializeComponent();
        Icon = AppIcons.WindowIcon;
        WindowTheme.UseDarkTitleBar(this);
        // the height belongs to the content (scenarios differ: progress bar, manual URL,
        // countdown); the cap keeps a short screen from growing the window off the work area
        MaxHeight = SystemParameters.WorkArea.Height;
        _runtime = runtime;
        _tryStartLaunch = tryStartLaunch;
        _logPath = runtime.Updater.Log.FilePath;
        _text = new DetailHintState(DetailText, HintText);
        _userSteps = new ChainUserSteps(
            runtime.Log, "Update.Hint.Uac", "Update.Hint.Login", key => SetHintKey(key), () => SetHintDirect(""));
        _launchSteps = new ChainUserSteps(
            runtime.Log, "Main.Chain.Hint.Uac", "Main.Chain.Hint.Login", key => SetHintKey(key), () => SetHintDirect(""));
        _countdown = new AutoCloseCountdown(CountdownText, AutoCloseSeconds, () => Close());

        _rows = new StepRailRow[StepOrder.Length];
        _states = new ChainStepStatus[StepOrder.Length];
        var body = (Style)FindResource("Text.Body");
        var mono = (Style)FindResource("Text.Mono");
        for (var i = 0; i < StepOrder.Length; i++)
        {
            _states[i] = ChainStepStatus.Pending;
            _rows[i] = new StepRailRow(Loc.S($"Update.Step.{StepOrder[i]}"), body, mono);
            _rows[i].Apply(ChainStepStatus.Pending, "");
            StepsPanel.Children.Add(_rows[i].Element);
        }

        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.5) };
        _clock.Tick += (_, _) => OnClockTick();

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
                _run = StartAsync(null);
                await _run;
            }
        };
    }

    /// <summary>
    /// The version state the window has just resolved — by its own check or by a finished
    /// installation. The caller keeps its "update available" line in sync with it: a check that
    /// finds the version current, or an installation that replaced it, leaves that line stale.
    /// </summary>
    public event Action<UpdateCheckResult>? VersionStateResolved;

    /// <summary>Whether the package is being installed right now — nothing may interrupt it.</summary>
    public bool IsInstalling => !_terminal && _phase == UpdatePhase.Install;

    /// <summary>The run and the launch in flight — what a closed window may still be doing (its rollback).</summary>
    public Task Work => Task.WhenAll(_run, _launch);

    /// <summary>
    /// The application is exiting: cancels the run and the launch and completes once both are
    /// over. The window takes no more input. Not for a run that <see cref="IsInstalling"/>.
    /// </summary>
    public Task CancelAndWaitAsync()
    {
        IsEnabled = false;
        _pauseDecision?.TrySetResult(false);
        _cts?.Cancel();
        return Work;
    }

    /// <summary>Full cycle: check → chain → download → package verification → pause → install.</summary>
    private async Task StartAsync(string? manualUrl)
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _terminal = false;
        _stallWarned = false;
        _doneBytes = 0;
        _totalBytes = 0;
        _samples.Clear();
        _beforeVersion = null;
        _watch.Restart();
        _clock.Start();
        ElapsedText.Text = "0:00";
        ShowProgress(true);
        SetProgressUnknown();
        UrlPanel.Visibility = Visibility.Collapsed;
        BtnStop.Visibility = Visibility.Visible;
        BtnRetry.Visibility = Visibility.Collapsed;
        BtnLaunch.Visibility = Visibility.Collapsed;
        BtnInstallNow.Visibility = Visibility.Collapsed;
        BtnDefer.Visibility = Visibility.Collapsed;
        SetHintDirect("");
        for (var i = 0; i < StepOrder.Length; i++)
        {
            SetStep(i, ChainStepStatus.Pending);
        }

        var raised = new ChainRaisedLinks(); // one per bring-up of this run
        try
        {
            // Version check — before the chain: "nothing to install" brings up nothing and asks no UAC
            SetPhase(UpdatePhase.Check);
            SetDetailKey("Update.Check.Running");

            if (manualUrl is not null && !PackageUrl.IsValidPackageUrl(manualUrl))
            {
                UrlBox.Text = manualUrl;
                UrlPanel.Visibility = Visibility.Visible;
                SetDetailKey("Update.Check.InvalidUrl");
                ShowProgress(false); // nothing runs while the window waits for the user
                _clock.Stop();
                UrlBox.Focus();
                BtnStop.IsEnabled = false; // nothing runs, nothing to stop
                return; // waiting for another address from the user
            }

            UpdateCheckResult check;
            var chainRaised = false;
            while (true)
            {
                SetStep(0, ChainStepStatus.Active);
                check = await _runtime.Updater.CheckAsync(new UpdateOptions { ManualUrl = manualUrl }, ct);
                ct.ThrowIfCancellationRequested(); // a Stop during the check: no question after it
                if (check.Installed is null)
                {
                    SetStep(0, ChainStepStatus.Failed);
                    SetDetailKey("Update.Check.NotInstalled");
                    VersionStateResolved?.Invoke(check);
                    Finish(success: false);
                    return;
                }

                _beforeVersion = check.Installed.Version;
                SetStep(0, ChainStepStatus.Done, check.Installed.Version);
                VersionStateResolved?.Invoke(check);

                if (check.UpToDate)
                {
                    for (var i = 1; i < StepOrder.Length; i++)
                    {
                        SetStep(i, ChainStepStatus.Skipped);
                    }

                    SetDetailKey("Update.Check.UpToDateFmt", check.Installed.Version);
                    Finish(success: true);
                    return;
                }

                if (check.PackageUrl is not null)
                {
                    break;
                }

                // No address from any source: the feed answers only through the chain, the journal
                // may be silent. The bring-up is offered once (it can ask for UAC) — the same pass
                // the CLI run makes without asking; a refusal, like a second empty answer, leaves
                // the manual address entry.
                var raise = !chainRaised && MessageDialog.Show(
                    this,
                    Loc.S("Update.ConfirmRaiseChain"),
                    Loc.S("Update.Title"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question) == MessageBoxResult.Yes;
                ct.ThrowIfCancellationRequested(); // the run may have been cancelled while the question was open
                if (!raise)
                {
                    UrlPanel.Visibility = Visibility.Visible;
                    SetDetailKey("Update.Check.NoUrl");
                    ShowProgress(false);
                    _clock.Stop();
                    UrlBox.Focus();
                    BtnStop.IsEnabled = false; // nothing runs, nothing to stop
                    return; // the address is entered manually
                }

                chainRaised = true;
                SetPhase(UpdatePhase.Chain);
                SetStep(1, ChainStepStatus.Active);
                raised = new ChainRaisedLinks();
                await _runtime.Updater.EnsureChainAsync(new Progress<ChainStep>(OnChainStep), null, ct, raised);
                SetHintDirect("");
                SetPhase(UpdatePhase.Check);
            }

            SetDetailKey("Update.Check.AvailableFmt", check.Installed.Version, check.OfferedVersion ?? "?");

            // Chain: a live CONNECT closes the step immediately, a dead one — bring-up with substeps (UAC possible)
            SetPhase(UpdatePhase.Chain);
            SetStep(1, ChainStepStatus.Active);
            raised = new ChainRaisedLinks();
            await _runtime.Updater.EnsureChainAsync(new Progress<ChainStep>(OnChainStep), null, ct, raised);
            SetStep(1, ChainStepStatus.Done);
            SetHintDirect("");

            // Chunked download: the bar is determinate, speed/ETA — by samples over a ~10 s window
            SetPhase(UpdatePhase.Download);
            SetStep(2, ChainStepStatus.Active);
            var updateProgress = new Progress<UpdateProgress>(OnUpdateProgress);
            _packageFile = await _runtime.Updater.DownloadAsync(check.PackageUrl, updateProgress, ct);
            SetStep(2, ChainStepStatus.Done, ByteSize.Format(_totalBytes));
            SetHintDirect("");

            // Package verification: manifest and Publisher. Its own phase: the download clock must
            // stop repainting the line, the pause message below would be lost under it
            SetPhase(UpdatePhase.Verify);
            var verified = await _runtime.Updater.VerifyWithInstalledAsync(_packageFile, ct);
            var identity = verified.Identity;
            if (ClaudeUpdater.IsInstalledVersion(identity, check.Installed.Version))
            {
                // the address named no version the check could compare: the package itself is the
                // installed release — nothing to close, nothing to install
                _runtime.Updater.DiscardDownloaded(_packageFile);
                SetStep(3, ChainStepStatus.Skipped);
                SetDetailKey("Update.Check.UpToDateFmt", check.Installed.Version);
                VersionStateResolved?.Invoke(new UpdateCheckResult(check.Installed, check.PackageUrl, check.Installed.Version, UpToDate: true));
                Finish(success: true);
                return;
            }

            SetDetailKey("Update.Verify.OkFmt", identity.Version, identity.Publisher);

            // Pause before installation — only if Claude is running (it will be closed)
            var claudeRunning = await Task.Run(() => _runtime.Updater.IsClaudeRunning());
            ct.ThrowIfCancellationRequested(); // "Stop" during the verification
            if (claudeRunning)
            {
                ShowProgress(false);
                SetDetailKey("Update.Pause.Message");
                BtnInstallNow.Visibility = Visibility.Visible;
                BtnDefer.Visibility = Visibility.Visible;
                BtnStop.IsEnabled = true;
                _pauseDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var installNow = await _pauseDecision.Task;
                _pauseDecision = null;
                ct.ThrowIfCancellationRequested();
                BtnInstallNow.Visibility = Visibility.Collapsed;
                BtnDefer.Visibility = Visibility.Collapsed;
                if (!installNow)
                {
                    SetStep(3, ChainStepStatus.Skipped);
                    SetDetailKey("Update.Done.DeferredFmt", _packageFile);
                    Finish(success: true);
                    return;
                }

                ShowProgress(true);
            }

            // Installation: not interrupted — "Stop"/closing are unavailable
            SetPhase(UpdatePhase.Install);
            SetStep(3, ChainStepStatus.Active);
            SetProgressUnknown();
            var install = await _runtime.Updater.InstallAsync(_packageFile, UpdateOptions.Default, updateProgress, ct, verified);
            var after = install.Package;
            if (!install.VersionChanged)
            {
                // the installer reported no error but the version did not advance: not a success,
                // and the update dot must stay as it was
                SetStep(3, ChainStepStatus.Failed, after.Version);
                SetDetailKey("Update.Install.NoChangeFmt", _beforeVersion, after.Version);
                SetHintKey("Update.Install.VersionWarn");
                Finish(success: false);
                return;
            }

            SetStep(3, ChainStepStatus.Done, after.Version);
            SetDetailKey("Update.Done.InstalledFmt", _beforeVersion, after.Version);
            // the URL we downloaded from now offers what is installed — no "update available" is left
            VersionStateResolved?.Invoke(new UpdateCheckResult(after, check.PackageUrl, after.Version, UpToDate: true));

            Finish(success: true, showLaunch: true, progressFull: true);
            StartAutoClose();
        }
        catch (OperationCanceledException)
        {
            MarkActiveStepStopped();
            if (_totalBytes > 0)
            {
                SetDetailKey("Update.Done.StoppedFmt", ByteSize.Format(_doneBytes), ByteSize.Format(_totalBytes));
            }
            else
            {
                SetDetailKey("Update.Done.Stopped");
            }

            // a cancel during the bring-up takes back what it raised; once the chain has answered
            // it stays, as after a finished update
            if (!raised.BroughtUp)
            {
                await RollBackRaisedAsync(raised);
            }

            Finish(success: false);
        }
        catch (Exception ex)
        {
            MarkCurrentStepFailed();
            SetDetailDirect(ErrorText.For(ex, _runtime.Config));
            // a refused manual address: the entry stays open for another one
            if (manualUrl is not null && _phase == UpdatePhase.Check)
            {
                UrlBox.Text = manualUrl;
                UrlPanel.Visibility = Visibility.Visible;
            }

            // a refused package of the cache is removed (the next run downloads it anew): the
            // manual-install hint only makes sense while the file is still there
            if (_phase == UpdatePhase.Install && _packageFile is not null && File.Exists(_packageFile))
            {
                SetHintKey("Update.Install.RightsHintFmt", _packageFile);
            }

            Finish(success: false);
        }
    }

    private void OnChainStep(ChainStep step)
    {
        if (_phase != UpdatePhase.Chain)
        {
            return;
        }

        _rows[1].Detail.Text = $"{step.Component}: {step.Detail}";
        if (step.Status == ChainStepStatus.Active && !string.IsNullOrEmpty(step.Detail))
        {
            SetDetailDirect(step.Detail);
        }

        _userSteps.Apply(step);
    }

    private void OnUpdateProgress(UpdateProgress p)
    {
        if (p.Phase == UpdatePhase.Download && p.TotalBytes > 0)
        {
            _doneBytes = p.DoneBytes;
            _totalBytes = p.TotalBytes;
            _lastProgressAt = DateTimeOffset.Now;
            _stallWarned = false;
            lock (_sampleGate)
            {
                var now = DateTimeOffset.Now;
                _samples.Enqueue((now, p.DoneBytes));
                var cutoff = now - TimeSpan.FromSeconds(12);
                while (_samples.Count > 2 && _samples.Peek().At < cutoff)
                {
                    _samples.Dequeue();
                }
            }

            SetProgress(100.0 * p.DoneBytes / p.TotalBytes);
            UpdateDownloadDetail();
        }
        else if (p.Message.Length > 0)
        {
            SetDetailDirect(p.Message);
        }
    }

    private void UpdateDownloadDetail()
    {
        // the line repaints about once a second: the bar moves as the data arrives, but the
        // numbers (speed, ETA) stay readable instead of flickering at the report rate
        var now = DateTimeOffset.Now;
        if (now - _detailRefreshAt < TimeSpan.FromSeconds(1))
        {
            return;
        }

        _detailRefreshAt = now;
        double rate = 0;
        lock (_sampleGate)
        {
            if (_samples.Count >= 2)
            {
                var oldest = _samples.Peek();
                var newest = _samples.Last();
                var seconds = (newest.At - oldest.At).TotalSeconds;
                if (seconds >= 1)
                {
                    rate = (newest.Bytes - oldest.Bytes) / seconds;
                }
            }
        }

        var eta = rate > 1 && _totalBytes > _doneBytes
            ? TimeSpan.FromSeconds((_totalBytes - _doneBytes) / rate)
            : TimeSpan.Zero;
        SetDetailKey(
            "Update.Download.RunningFmt",
            FormattedRuns.Pad(ByteSize.Format(_doneBytes)),
            FormattedRuns.Pad(ByteSize.Format(_totalBytes)),
            FormattedRuns.Pad(ByteSize.Format((long)Math.Max(rate, 0))),
            FormattedRuns.Pad(FormatEta(eta)));
    }

    private void OnClockTick()
    {
        ElapsedText.Text = $"{(int)_watch.Elapsed.TotalMinutes}:{_watch.Elapsed.Seconds:00}";
        if (!_terminal && _phase == UpdatePhase.Download && _totalBytes > 0)
        {
            UpdateDownloadDetail();
            if (!_stallWarned && DateTimeOffset.Now - _lastProgressAt > TimeSpan.FromMinutes(3))
            {
                _stallWarned = true;
                SetHintKey("Update.Download.StalledFmt", 3);
            }
        }
    }

    private void SetPhase(UpdatePhase phase)
    {
        _phase = phase;
        BtnStop.IsEnabled = phase is UpdatePhase.Check or UpdatePhase.Chain or UpdatePhase.Download or UpdatePhase.Verify;
        BtnClose.IsEnabled = phase != UpdatePhase.Install;
    }

    /// <summary>Progress area: the bar together with the percentage that goes with it.</summary>
    private void ShowProgress(bool visible) => UpdateProgressUi.Show(ProgressArea, visible);

    private void SetProgress(double percent) => UpdateProgressUi.Set(Progress, ProgressText, percent);

    private void SetProgressUnknown() => UpdateProgressUi.SetUnknown(Progress, ProgressText);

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
        var index = _phase switch
        {
            UpdatePhase.Check => 0,
            UpdatePhase.Chain => 1,
            UpdatePhase.Download or UpdatePhase.Verify => 2,
            UpdatePhase.Install => 3,
            _ => -1,
        };
        // a refused package is a failure of the download step even though its bytes all arrived
        var refused = _phase == UpdatePhase.Verify && _states[2] == ChainStepStatus.Done;
        if (index >= 0 && (refused || _states[index] is ChainStepStatus.Pending or ChainStepStatus.Active))
        {
            SetStep(index, ChainStepStatus.Failed);
        }
    }

    /// <summary>Terminal state: the clock freezes, "Stop" disappears, "Retry"/"Launch Claude" appear.</summary>
    private void Finish(bool success, bool showLaunch = false, bool progressFull = false)
    {
        _terminal = true;
        _clock.Stop();
        _pauseDecision?.TrySetResult(false);
        _pauseDecision = null;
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
        BtnInstallNow.Visibility = Visibility.Collapsed;
        BtnDefer.Visibility = Visibility.Collapsed;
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
        if (_pauseDecision is not null)
        {
            // in pause, stop = defer: the package stays in the cache
            _pauseDecision.TrySetResult(false);
            return;
        }

        _cts?.Cancel();
    }

    private void OnInstallNow(object sender, RoutedEventArgs e) => _pauseDecision?.TrySetResult(true);

    private void OnDefer(object sender, RoutedEventArgs e) => _pauseDecision?.TrySetResult(false);

    private void OnRetry(object sender, RoutedEventArgs e) => _run = StartAsync(null);

    private void OnContinueWithUrl(object sender, RoutedEventArgs e)
    {
        var url = UrlBox.Text.Trim();
        if (url.Length == 0)
        {
            return;
        }

        _run = StartAsync(url);
    }

    private void OnLaunchClaude(object sender, RoutedEventArgs e) => _launch = LaunchAsync();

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
            // A copy that survived the update without our proxy would swallow the new start
            // (single instance): the same offer as in the main window.
            var running = await Task.Run(() => _runtime.Launcher.InspectRunning());
            cancel.Token.ThrowIfCancellationRequested(); // cancelled during the scan: no question after it
            var confirmed = LaunchPrompts.ConfirmRestart(this, running, "App.Name.Claude");
            cancel.Token.ThrowIfCancellationRequested(); // cancelled while the question was open
            if (!confirmed)
            {
                _runtime.Launcher.NoteRestartDeclined();
                SetHintKey("Update.Launch.Declined");
                return;
            }

            // the launcher itself will check/bring up the chain and pass the proxy flags;
            // closing the window cancels the bring-up
            // the progress is created here, on the UI thread, and the launch runs off it
            var options = LaunchPrompts.OptionsFor(running) with { RaisedLinks = raised };
            var progress = new Progress<ChainStep>(OnLaunchStep);
            await Task.Run(() => _runtime.Launcher.LaunchAsync(options, progress, cancel.Token));
            if (running.State == RunningAppState.Proxied)
            {
                SetHintKey("Main.Launch.ActivatedFmt", Loc.S("App.Name.Claude"));
            }
            else
            {
                SetHintKey("Update.Launch.Done");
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

    private void OnLaunchStep(ChainStep step)
    {
        _launchSteps.Apply(step);
        if (!string.IsNullOrEmpty(step.AuthUrl))
        {
            SetDetailDirect(step.Detail); // the link stays on screen if the browser did not open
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
            if (_phase == UpdatePhase.Install)
            {
                e.Cancel = true;
                SetHintKey("Update.Install.NoClose");
                return;
            }

            if (_phase is UpdatePhase.Chain or UpdatePhase.Download or UpdatePhase.Verify)
            {
                var answer = MessageDialog.Show(
                    this,
                    Loc.S("Update.ConfirmClose"),
                    Loc.S("Update.Title"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                // the question pumps the dispatcher: the run may have reached the installation meanwhile
                if (answer == MessageBoxResult.No || _phase == UpdatePhase.Install)
                {
                    e.Cancel = true;
                    return;
                }
            }

            _pauseDecision?.TrySetResult(false);
            _cts?.Cancel();
        }

        base.OnClosing(e);
    }

    private void SetDetailKey(string key, params object?[] args) => _text.SetDetailKey(key, args);

    private void SetDetailDirect(string text) => _text.SetDetailDirect(text);

    private void SetHintKey(string key, params object?[] args) => _text.SetHintKey(key, args);

    private void SetHintDirect(string text) => _text.SetHintDirect(text);

    private static string FormatEta(TimeSpan eta) => eta <= TimeSpan.Zero
        ? "—"
        : eta.TotalHours >= 1 ? $"~{(int)eta.TotalHours}h{eta.Minutes:00}m" : $"~{(int)eta.TotalMinutes}:{eta.Seconds:00}";

    private void ApplyStrings()
    {
        Title = Loc.S("Update.Title");
        HeaderText.Text = Loc.S("Update.Header");
        SubHeaderText.Text = Loc.S("Update.SubHeader");
        for (var i = 0; i < StepOrder.Length; i++)
        {
            _rows[i].Label.Text = Loc.S($"Update.Step.{StepOrder[i]}");
            _rows[i].ApplyStrings();
        }

        BtnStop.Content = Loc.S("Update.Button.Stop");
        BtnLog.Content = Loc.S("Update.Button.OpenLog");
        BtnInstallNow.Content = Loc.S("Update.Button.InstallNow");
        BtnDefer.Content = Loc.S("Update.Button.Defer");
        BtnRetry.Content = Loc.S("Update.Button.Retry");
        BtnLaunch.Content = Loc.S("Update.Button.LaunchClaude");
        BtnClose.Content = Loc.S("Update.Button.Close");
        UrlLabel.Text = Loc.S("Update.Url.Label");
        BtnContinueUrl.Content = Loc.S("Update.Button.ContinueWithUrl");
        _text.Refresh();
        _countdown.Refresh();
    }

    private void OnLanguageChanged() => ApplyStrings();
}
