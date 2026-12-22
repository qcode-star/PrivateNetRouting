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
    /// <summary>Whether the Claude update window is open: it owns the version state while it is.</summary>
    public bool IsClaudeUpdateOpen => _updateWindow is not null;

    /// <summary>The update window that is installing right now; the exit is refused over it.</summary>
    public Window? InstallingUpdateWindow =>
        _updateWindow is { IsInstalling: true } ? _updateWindow
        : _codexUpdateWindow is { IsInstalling: true } ? _codexUpdateWindow
        : null;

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
}
