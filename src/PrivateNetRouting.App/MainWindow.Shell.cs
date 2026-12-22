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

public partial class MainWindow
{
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
}
