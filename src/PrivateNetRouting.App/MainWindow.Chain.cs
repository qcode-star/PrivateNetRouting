using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PrivateNetRouting.App.Localization;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;

namespace PrivateNetRouting.App;

public partial class MainWindow
{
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

    private void OnToggleChainCard(object sender, RoutedEventArgs e) => SetChainCardExpanded(!_chainCardExpanded, persist: true);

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
        _lastChainState = null; // the snapshot of before the operation says nothing after it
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

    /// <summary>The node's tailscale backend state as a word of the UI language; an unknown state stays verbatim.</summary>
    private static string? BackendStateKey(string backendState) => backendState switch
    {
        "Running" or "Stopped" or "Starting" or "NeedsLogin" or "NeedsMachineAuth" or "NoState" =>
            $"Main.Chain.Node.{backendState}",
        _ => null,
    };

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
            _codexUpdateWindow?.CancelAndWaitAsync() ?? Task.CompletedTask,
            SettleAsync(_closedWindowsWork));
    }

    /// <summary>A closed window's work may have failed with no one left to tell: it must not hold back the exit.</summary>
    private async Task SettleAsync(Task work)
    {
        try
        {
            await work;
        }
        catch (Exception ex)
        {
            _runtime.Log.Warn($"exit: a closed update window's work failed: {ex.Message}");
        }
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
            _viewModel.SetCheckResult("Main.ErrorFmt", ErrorArgument(ex));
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
                // the process search and the kill are synchronous inside: off the UI thread
                await Task.Run(() => _runtime.WatchdogControl.StopAsync(CancellationToken.None));
                _viewModel.SetCheckResult("Main.IdleStop.StoppedManual");
            }
            else if (_viewModel.IdleStopRunning)
            {
                _viewModel.SetCheckResult("Main.IdleStop.StartedFmt", _runtime.Config.Watchdog.CheckSeconds);
            }
            // no poll has answered yet (or the last one failed): ask the chain itself instead of
            // taking "unknown" for "down"; the field stays the poll's to write
            else if ((_lastChainState
                ?? await Task.Run(() => _runtime.Chain.GetStateAsync(CancellationToken.None))).IsFullyUp)
            {
                await Task.Run(() => _runtime.WatchdogControl.StartAsync(CancellationToken.None));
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
}
