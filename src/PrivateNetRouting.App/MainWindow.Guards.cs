using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using PrivateNetRouting.App.Localization;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Guard;

namespace PrivateNetRouting.App;

public partial class MainWindow
{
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
            SettingsDetail.ToolTip = null;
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

        // a layer this profile does not judge is neutral and says why, like in the card's summary; a
        // WSL layer with distros keeps its state: "unknown" there means "start the distro to check"
        SetGuardDots(
            snapshot.Ban.State,
            GuardAggregate.PolicyLayer(snapshot),
            GuardAggregate.SettingsLayer(snapshot),
            snapshot.Wsl.Distros.Count == 0 ? GuardAggregate.WslLayer(snapshot.Wsl) : snapshot.Wsl.State,
            snapshot.Policy.Managed ? "Main.Guard.State.NotUsed" : "Main.Guard.State.NotManaged");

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

        PolicyDetail.Text = !snapshot.Policy.Managed
            ? Loc.S("Main.Guard.Policy.NotManaged")
            : snapshot.Policy.State switch
            {
                GuardState.On => Loc.F("Main.Guard.Policy.DetailFmt", snapshot.Policy.CurrentUrl),
                GuardState.Off => Loc.S("Main.Guard.Policy.Off"),
                GuardState.Partial => snapshot.Policy.RequirementsStale
                    ? Loc.S("Main.Guard.Policy.CodexRequirementsStale")
                    : Loc.F("Main.Guard.Policy.OtherFmt", snapshot.Policy.CurrentUrl, snapshot.Policy.ExpectedUrl),
                _ => snapshot.Policy.Detail ?? Loc.S("Main.Guard.Unknown"),
            };
        _viewModel.SetPolicyManaged(snapshot.Policy.Managed);

        var proxyMatches = snapshot.Settings.CurrentProxy == snapshot.Settings.ExpectedProxy
            && snapshot.Settings.CurrentNoProxy == snapshot.Settings.ExpectedNoProxy;
        // one row, both applications: Claude Code env and the Codex layer (config.toml flag + .env)
        // an application off in the config is named as such, not judged by its files
        var claude = !snapshot.ClaudeEnabled ? Loc.S("Main.Guard.Settings.ClaudeOffInConfig") : snapshot.Settings.State switch
        {
            GuardState.On => Loc.F("Main.Guard.Settings.OkFmt", snapshot.Settings.ExpectedProxy),
            GuardState.Off => Loc.S("Main.Guard.Settings.NoFile"),
            GuardState.Partial => string.Join(" ", new[]
            {
                proxyMatches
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
        // the row names what is wrong in a few words; the values (the whole NO_PROXY list, the key
        // names) are in the tooltip
        var claudeShort = snapshot is { ClaudeEnabled: true, Settings.State: GuardState.Partial }
            ? Loc.F("Main.Guard.Settings.ClaudeShortFmt", string.Join(", ", new[]
            {
                proxyMatches ? null : Loc.S("Main.Guard.Settings.Short.Proxy"),
                snapshot.Settings.Drift is { Count: > 0 } missing
                    ? Loc.F("Main.Guard.Settings.Short.KeysFmt", missing.Count)
                    : null,
            }.Where(part => part is not null)))
            : claude;
        var codexShort = snapshot is { CodexEnabled: true, CodexSettings.State: GuardState.On }
            ? Loc.S("Main.Guard.Settings.Codex.OkShort")
            : codex;
        SettingsDetail.Text = $"{claudeShort}; {codexShort}";
        SettingsDetail.ToolTip = $"{claude}\n\n{codex}";

        var wslText = snapshot.Wsl.Distros.Count == 0
            ? LocalizeWslReason(snapshot.Wsl.Code, snapshot.Wsl.Reason)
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
                Func<string> reason = () => LocalizeWslReason(wsl.Code, wsl.Reason);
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
        _ => $"{distro.Distro}: {LocalizeWslReason(distro.Code, distro.Reason)}",
    };

    /// <summary>The Codex proxy env layer of a distro in one word (the file carries the proxy port).</summary>
    private static string LocalizeCodexEnv(WslDistroStatus distro) => distro.ProxyEnvPresent
        ? Loc.F("Main.Guard.Wsl.CodexEnvOnFmt", distro.ProxyEnvPort ?? 0)
        : Loc.S("Main.Guard.Wsl.CodexEnvMissing");

    /// <summary>A fixed reason in the words of the UI language; any other text stays verbatim.</summary>
    private static string LocalizeWslReason(WslReason code, string? reason) => code switch
    {
        WslReason.LayerModeOff => Loc.S("Main.Guard.Wsl.Off.Mode"),
        WslReason.NothingToSync => Loc.S("Main.Guard.Wsl.NoSync"),
        WslReason.NoDistrosConfigured => Loc.S("Main.Guard.Wsl.NotConfigured"),
        WslReason.AutoNoneInstalled => Loc.S("Main.Guard.Wsl.AutoNone"),
        WslReason.DistroNotInstalled => Loc.S("Main.Guard.Wsl.NotInstalled"),
        WslReason.DistroNotRunning => Loc.S("Main.Guard.Wsl.NotRunning"),
        WslReason.ScriptNotFound => Loc.S("Main.Guard.Wsl.NoScript"),
        WslReason.SettingsNotObject => Loc.S("Main.Guard.Wsl.SettingsNotObject"),
        _ => reason ?? "",
    };

    /// <summary>
    /// Marker, state word and detail of the four guard layers; the word repeats what the colour shows.
    /// Null — the layer is not judged: a neutral marker with a word of its own.
    /// </summary>
    private void SetGuardDots(
        GuardState ban,
        GuardState? policy,
        GuardState? settings,
        GuardState? wsl,
        string policyNotJudgedKey = "Main.Guard.State.NotUsed")
    {
        RenderGuardRow(BanDot, BanState, ban);
        RenderGuardRow(PolicyDot, PolicyState, policy, policyNotJudgedKey);
        RenderGuardRow(SettingsDot, SettingsState, settings);
        RenderGuardRow(WslDot, WslState, wsl);

        static void RenderGuardRow(
            System.Windows.Shapes.Ellipse dot,
            TextBlock stateText,
            GuardState? state,
            string notJudgedKey = "Main.Guard.State.NotUsed")
        {
            var brush = Theme.GuardBrush(state);
            dot.Fill = brush;
            stateText.Text = state is { } judged ? Theme.GuardWord(judged) : Loc.S(notJudgedKey);

            // the neutral grey of the marker is below AA as text, so a neutral state stays readable
            stateText.Foreground = state is null or GuardState.Unknown ? Theme.TextMuted : brush;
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
            Func<string> reason = () => LocalizeWslReason(result.Code, result.Reason);
            _viewModel.SetCheckResult("Main.Guard.Wsl.SkippedFmt", reason);
            return;
        }

        // a failed distro carries Skipped as well: the failure is checked first and named as such
        var lines = result.Distros.Select(d => d.Failed
            ? LocalizeDistroFailure(d)
            : d.Skipped
            ? Loc.F("Main.Guard.Wsl.DistroSkippedFmt", d.Distro, LocalizeWslReason(d.Code, d.Reason))
            : d.SettingsWritten || d.ScriptWritten || d.ProxyEnvWritten || d.CodexConfigWritten
                || d.BootRunnerWritten || d.UserCommandWritten || d.WslConfWritten
                ? Loc.F("Main.Guard.Wsl.DistroDoneFmt", d.Distro, d.ProxyUrl ?? "", LocalizeCodexWritten(d.ProxyEnvWritten, d.CodexConfigWritten))
                : Loc.F("Main.Guard.Wsl.DistroUnchangedFmt", d.Distro, d.ProxyUrl ?? "", LocalizeCodexWritten(d.ProxyEnvWritten, d.CodexConfigWritten)));
        _viewModel.SetCheckText(() => string.Join("; ", lines)); // deferred: localized on every read
    });

    /// <summary>A distro whose sync failed: its name and the error.</summary>
    private static string LocalizeDistroFailure(WslDistroSyncResult distro)
    {
        var detail = distro.Error ?? distro.Reason ?? "";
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
}
