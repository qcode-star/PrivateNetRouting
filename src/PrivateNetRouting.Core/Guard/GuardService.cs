using System.Net;
using System.Net.Sockets;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;

namespace PrivateNetRouting.Core.Guard;

/// <summary>
/// Live ban checks: read-only, requires no rights. A verdict is true (blocked), false (open) or
/// null - not established: no probe names configured, the network could not be judged (the DNS
/// server itself was unreachable), or the direct probe never got past the name (a name the ban
/// already blocks says nothing about the firewall layer).
/// </summary>
public sealed record BanLiveChecks(
    bool? DnsBlocked,
    string DnsDetail,
    bool? DirectBlocked,
    string DirectDetail,
    bool? ProxiedAlive,
    string ProxiedDetail);

public sealed record BanApplyResult(string Detail, BanLiveChecks Live);

public sealed record SettingsSyncResult(
    bool Written,
    string? BackupPath,
    string ProxyUrl,
    string NoProxy,
    bool CodexWritten,
    string? CodexBackupPath,
    string CodexPath,
    bool CodexEnvWritten,
    string? CodexEnvBackupPath,
    string CodexEnvPath,
    string? ClaudeError = null,
    string? CodexError = null)
{
    /// <summary>claude.enabled=false: Claude Code settings.json was not touched.</summary>
    public bool ClaudeSkipped { get; init; }

    /// <summary>codex.enabled=false: config.toml and .env of Codex were not touched (nor created).</summary>
    public bool CodexSkipped { get; init; }
}

/// <summary>
/// The outcome of "enable all": every step ran, each one's failure is its own field (null — the
/// step did not throw), and the live ban checks are always there.
/// </summary>
public sealed record GuardEnableAllResult(
    string? ElevatedDetail,
    string? ElevatedError,
    SettingsSyncResult? Settings,
    string? SettingsError,
    WslSyncResult? Wsl,
    string? WslError,
    BanLiveChecks Live)
{
    /// <summary>The settings failures of both applications and of the step itself.</summary>
    public IReadOnlyList<string> SettingsErrors =>
        new[] { SettingsError, Settings?.ClaudeError, Settings?.CodexError }.OfType<string>().ToList();

    /// <summary>The WSL step failed as a whole or for at least one distro.</summary>
    public bool WslFailed => WslError is not null || Wsl?.Distros.Any(d => d.Failed) == true;
}

public sealed record GuardSnapshot(
    LocalBanStatus Ban,
    EgressPolicyStatus Policy,
    ClaudeSettingsStatus Settings,
    CodexSettingsStatus CodexSettings,
    WslConfigStatus Wsl,
    SystemProxyStatus SystemProxy,
    IReadOnlyList<GuardItemStatus> Items)
{
    public GuardItemStatus this[GuardKind kind] => Items.First(item => item.Kind == kind);

    /// <summary>claude.enabled: false — the Claude half of the settings layer is not judged.</summary>
    public bool ClaudeEnabled { get; init; } = true;

    /// <summary>codex.enabled: false — the Codex half of the settings layer is not judged.</summary>
    public bool CodexEnabled { get; init; } = true;
}

/// <summary>
/// Orchestration of direct-access guards: status is read-only (registry, hosts, NRPT/firewall
/// via cmdlets, settings.json, config.toml of Codex, WSL), enabling the ban/policy goes through
/// the elevated helper, the settings/WSL/system proxy need no elevation. One settings sync covers
/// both applications at once (Claude Code env and the Codex system-proxy flag). After applying the
/// ban, live checks run (rule #6 of AGENTS.md: not "it should work", but a check on live traffic).
/// </summary>
public sealed class GuardService(
    AppConfig config,
    IEgressPolicyStore policy,
    IBanSystemOps banOps,
    ClaudeSettingsGuard settings,
    CodexSettingsGuard codexSettings,
    ICodexRequirementsStore codexRequirements,
    WslConfigGuard wsl,
    ISystemProxyStore systemProxy,
    IElevatedCommandRunner elevated,
    FileLog log,
    Func<CancellationToken, Task<bool>> chainHealth)
{
    public async Task<GuardSnapshot> GetStatusAsync(CancellationToken ct)
    {
        // the distros take seconds (wsl.exe): they are read alongside the other layers
        var wslRead = ReadWslStatusAsync(ct);
        var (ban, policyStatus) = await GetCoreStatusAsync(ct);

        // one failing layer must not take the whole snapshot down (the WSL sync isolates per distro
        // the same way): a throwing layer is reported as Unknown with the reason — a malformed
        // settings file is surfaced (Q-02) and left alone
        var expectedProxy = ClaudeEnvValues.WindowsProxyUrl(config);
        var expectedNoProxy = ClaudeEnvValues.BuildNoProxy(config.BypassDomains);

        // an application off in the config is neither synced nor judged: its half of the layer is
        // reported as such instead of the state of files nobody maintains
        ClaudeSettingsStatus settingsStatus;
        try
        {
            settingsStatus = config.Claude.Enabled
                ? settings.Read()
                : new ClaudeSettingsStatus(GuardState.Off, null, null, expectedProxy, expectedNoProxy, FileMissing: false)
                {
                    Detail = DisabledDetail("claude"),
                };
        }
        catch (Exception ex)
        {
            settingsStatus = new ClaudeSettingsStatus(GuardState.Unknown, null, null, expectedProxy, expectedNoProxy, FileMissing: false)
            {
                Detail = ex.Message,
            };
        }

        CodexSettingsStatus codexStatus;
        try
        {
            codexStatus = config.Codex.Enabled
                ? codexSettings.Read()
                : new CodexSettingsStatus(GuardState.Off, null, FileMissing: false, EnvUpToDate: false) { Detail = DisabledDetail("codex") };
        }
        catch (Exception ex)
        {
            codexStatus = new CodexSettingsStatus(GuardState.Unknown, null, FileMissing: false, EnvUpToDate: false) { Detail = ex.Message };
        }

        var wslStatus = await wslRead;

        SystemProxyStatus sysProxyStatus;
        try
        {
            sysProxyStatus = systemProxy.Read();
            if (!sysProxyStatus.Ours && !sysProxyStatus.HasRecord
                && string.Equals(sysProxyStatus.Server, SystemProxyServer(config), StringComparison.OrdinalIgnoreCase))
            {
                // our own address without the ownership record (a build that predates it): the
                // off of this installation clears it, so it is ours, not "left alone"
                sysProxyStatus = sysProxyStatus with { Ours = true };
            }

            if (!config.Guard.ManageSystemProxy)
            {
                // one user, one switch: another profile owns it, this one only reports it
                sysProxyStatus = sysProxyStatus with
                {
                    Managed = false,
                    Detail = GuardText.NotManagedDetail(GuardText.SystemProxyKey),
                };
            }
        }
        catch (Exception ex)
        {
            sysProxyStatus = new SystemProxyStatus(false, null, null) { Detail = ex.Message };
        }

        return new GuardSnapshot(
            ban,
            policyStatus,
            settingsStatus,
            codexStatus,
            wslStatus,
            sysProxyStatus,
            BuildItems(ban, policyStatus, settingsStatus, codexStatus, wslStatus, sysProxyStatus))
        {
            ClaudeEnabled = config.Claude.Enabled,
            CodexEnabled = config.Codex.Enabled,
        };
    }

    private async Task<WslConfigStatus> ReadWslStatusAsync(CancellationToken ct)
    {
        try
        {
            return await wsl.ReadAsync(ct);
        }
        catch (Exception ex)
        {
            return new WslConfigStatus(GuardState.Unknown, [], 0, null, $"failed to read: {ex.Message}");
        }
    }

    private static string DisabledDetail(string app) => $"{app}.enabled=false - not synced";

    /// <summary>
    /// Ban and policy only (registry, hosts, NRPT/firewall) — the fast core for the diagnostics
    /// summary; settings.json and WSL are not read (wsl.exe takes seconds).
    /// </summary>
    public async Task<(LocalBanStatus Ban, EgressPolicyStatus Policy)> GetCoreStatusAsync(CancellationToken ct)
    {
        var guard = config.Guard;

        LocalBanStatus ban;
        try
        {
            var hosts = HostsFileBlock.Read(guard.HostsFile, guard.HostsBeginMarker, guard.HostsEndMarker, guard.HostsComment, config.BanHosts);
            var layers = await banOps.GetLayersStateAsync(ct);
            var hostsLayerOn = hosts.Present;

            // a layer that is there but lags behind the config (a domain or a subnet added since)
            // is not "on": the card then offers "enable all", which re-applies it
            var nrptCurrent = layers.NrptRules == 0 || BanLayersMatch.SameNamespaces(layers.NrptNamespaces, config.BanTrees);
            var firewallCurrent = layers.FirewallRules == 0 || BanLayersMatch.SameSubnets(layers.FirewallSubnets, config.FirewallSubnets);
            // a layer with an empty list is not wanted: it is not required, and what is left of it
            // makes the ban partial until "enable" removes it
            (bool Wanted, bool Present)[] shape =
            [
                (config.BanHosts.Count > 0, hostsLayerOn),
                (config.BanTrees.Count > 0, layers.NrptRules > 0),
                (config.FirewallSubnets.Count > 0, layers.FirewallRules > 0),
            ];
            var nothingWanted = !shape.Any(layer => layer.Wanted);
            var asWanted = !nothingWanted && shape.All(layer => layer.Wanted == layer.Present);
            var hostsCurrent = !shape[0].Wanted || hosts.Current;
            var firewallInactive = Math.Max(0, layers.FirewallRules - layers.FirewallActiveRules);
            var state = !shape.Any(layer => layer.Present) ? GuardState.Off
                : asWanted && hostsCurrent && nrptCurrent && firewallCurrent && firewallInactive == 0 ? GuardState.On
                : GuardState.Partial;
            ban = new LocalBanStatus(
                state,
                hosts.EntryCount,
                hosts.Current,
                layers.NrptRules,
                layers.NrptNamespaces,
                layers.FirewallRules,
                layers.FirewallSubnets)
            {
                NrptCurrent = nrptCurrent,
                FirewallCurrent = firewallCurrent,
                FirewallInactiveRules = firewallInactive,
                FirewallProfilesOff = layers.FirewallProfilesOff,
                ListsEmpty = nothingWanted && state == GuardState.Off,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // whatever the reason (an unreadable hosts file, PowerShell that did not start, an
            // unexpected cmdlet answer), the ban alone is unknown: the other layers are still read
            ban = UnknownBan(ex);
        }

        EgressPolicyStatus policyStatus;
        try
        {
            var expected = ClaudeEnvValues.WindowsProxyUrl(config);
            var values = policy.Read();
            CodexRequirementsValues? requirements = null;
            string? requirementsError = null;
            if (config.Codex.Enabled)
            {
                try
                {
                    requirements = codexRequirements.Read();
                }
                catch (Exception ex)
                {
                    requirements = CodexRequirementsValues.Missing;
                    requirementsError = ex.Message;
                }
            }

            var requirementsOn = requirementsError is null && (requirements is null || requirements.UpToDate);
            var claudeEnabled = config.Claude.Enabled;
            var codexEnabled = config.Codex.Enabled;
            var claudeOk = values.EgressProxyUrl == expected && values.DisableWslSessions == 0 && values.DisableAutoUpdates == 1;
            // judge the two halves independently: Off only when neither application carries any
            // policy, Partial when only one half is in place (an active requirements file must not
            // disappear behind "policy is not set" when the Claude registry value is absent)
            var claudeState = !claudeEnabled ? GuardState.Off
                : values is { EgressProxyUrl: null, DisableWslSessions: null, DisableAutoUpdates: null } ? GuardState.Off
                : claudeOk ? GuardState.On
                : GuardState.Partial;
            var codexState = !codexEnabled ? GuardState.Off
                : requirementsError is not null ? GuardState.Partial
                : requirementsOn ? GuardState.On
                : requirements is { FileExists: true } ? GuardState.Partial
                : GuardState.Off;
            var policyState = !claudeEnabled && !codexEnabled ? GuardState.Off
                : !claudeEnabled ? codexState
                : !codexEnabled ? claudeState
                : claudeState == GuardState.On && codexState == GuardState.On ? GuardState.On
                : claudeState == GuardState.Off && codexState == GuardState.Off ? GuardState.Off
                : GuardState.Partial;

            policyStatus = new EgressPolicyStatus(
                policyState, values.EgressProxyUrl, expected, values.DisableWslSessions, values.DisableAutoUpdates)
            {
                CodexRequirements = requirements,
                CodexRequirementsError = requirementsError,
                ClaudeEnabled = claudeEnabled,
                CodexEnabled = codexEnabled,
            };
            if (!config.Guard.ManagePolicy)
            {
                // read for display only: another profile owns the one machine-wide value
                policyStatus = policyStatus with
                {
                    Managed = false,
                    Detail = GuardText.NotManagedDetail(GuardText.PolicyKey),
                };
            }
        }
        catch (Exception ex)
        {
            policyStatus = UnknownPolicy(ex);
        }

        return (ban, policyStatus);
    }

    private static LocalBanStatus UnknownBan(Exception ex) =>
        new LocalBanStatus(GuardState.Unknown, 0, false, 0, [], 0, []) { Detail = ex.Message };

    private static EgressPolicyStatus UnknownPolicy(Exception ex) =>
        new(GuardState.Unknown, null, "", null, null) { Detail = ex.Message };

    /// <summary>The egress-policy line: Claude registry policy and the machine-wide Codex requirements.</summary>
    internal static string PolicyDetailText(EgressPolicyStatus policy)
    {
        if (policy.Detail is not null)
        {
            return policy.Detail;
        }

        var requirements = policy.CodexRequirements is { } req ? req.Describe() : null;
        if (policy.CodexRequirementsError is { } error)
        {
            requirements = $"Codex requirements unreadable: {error}";
        }

        if (policy.State == GuardState.On)
        {
            var claudePart = policy.ClaudeEnabled
                ? $"egressProxyUrl={policy.CurrentUrl}, disableWslSessions={policy.DisableWslSessions}, disableAutoUpdates={policy.DisableAutoUpdates}"
                : "claude policy skipped (claude.enabled=false)";
            return claudePart + (requirements is null ? "" : $", {requirements}");
        }

        if (policy.State == GuardState.Off)
        {
            if (!policy.ClaudeEnabled && !policy.CodexEnabled)
            {
                return "claude.enabled=false and codex.enabled=false - policy not judged";
            }

            return "policy is not set";
        }

        var parts = new List<string>();
        if (policy.ClaudeEnabled)
        {
            if (policy.CurrentUrl != policy.ExpectedUrl)
            {
                parts.Add($"egressProxyUrl={policy.CurrentUrl ?? "<none>"} (expected {policy.ExpectedUrl})");
            }

            if (policy.DisableWslSessions != 0)
            {
                parts.Add($"disableWslSessions={policy.DisableWslSessions?.ToString() ?? "<none>"} (expected 0)");
            }

            if (policy.DisableAutoUpdates != 1)
            {
                parts.Add($"disableAutoUpdates={policy.DisableAutoUpdates?.ToString() ?? "<none>"} (expected 1)");
            }
        }

        if (requirements is not null)
        {
            parts.Add(requirements);
        }
        else if (!policy.CodexEnabled)
        {
            parts.Add("codex requirements skipped (codex.enabled=false)");
        }

        return parts.Count > 0 ? string.Join("; ", parts) : "policy is incomplete";
    }

    /// <summary>Ready-made English status strings for the CLI; the GUI formats from the typed fields.</summary>
    internal static IReadOnlyList<GuardItemStatus> BuildItems(
        LocalBanStatus ban,
        EgressPolicyStatus policy,
        ClaudeSettingsStatus settings,
        CodexSettingsStatus codex,
        WslConfigStatus wsl,
        SystemProxyStatus sysProxy)
    {
        return
        [
            new(GuardKind.LocalBan, ban.State, ban.Detail ?? (ban.ListsEmpty ? "the ban lists are empty" : null) ?? $"hosts: {ban.HostsEntries} names{(ban.HostsCurrent || ban.HostsEntries == 0 ? "" : " (stale list)")}; NRPT: {ban.NrptRules} rule(s) on {ban.NrptNamespaces.Count} namespaces{(ban.NrptCurrent ? "" : " (stale list)")}; firewall: {ban.FirewallRules} rule(s) on {ban.FirewallSubnets.Count} subnets{(ban.FirewallCurrent ? "" : " (stale list)")}{ban.FirewallNote}"),
            new(GuardKind.EgressPolicy, policy.Managed ? policy.State : GuardState.Off, PolicyDetailText(policy)),
            new(GuardKind.ClaudeSettings, settings.State, ClaudeSettingsGuard.DescribeStatus(settings)),
            new(GuardKind.CodexSettings, codex.State, CodexSettingsGuard.DescribeStatus(codex)),
            new(GuardKind.WslConfig, wsl.State, wsl.Describe()),
            new(GuardKind.SystemProxy,
                !sysProxy.Managed
                    ? GuardState.Off
                    : sysProxy.Detail is not null
                        ? GuardState.Unknown
                        : !sysProxy.Enabled
                            ? GuardState.Off
                            : sysProxy.Ours && sysProxy.Overridden is null ? GuardState.On : GuardState.Partial,
                sysProxy.Detail ?? (!sysProxy.Enabled
                    ? "disabled"
                    : sysProxy.Ours
                        ? sysProxy.Overridden is { } overridden
                            ? $"enabled: {sysProxy.Server}, but {overridden} takes priority over it - {OverrideHint}"
                            : $"enabled: {sysProxy.Server}"
                        : $"enabled by the owner or another tool: {sysProxy.Server} - not this application's proxy, off leaves it alone")),
        ];
    }

    /// <summary>What the owner does about a PAC script or automatic detection (the app never touches them).</summary>
    internal const string OverrideHint = "WinINET applications follow that instead; turn it off in the Windows proxy settings to route them through this proxy";

    /// <summary>Enabling/disabling the three ban layers (UAC) with live checks after applying.</summary>
    public async Task<BanApplyResult> BanAsync(bool enable, CancellationToken ct)
    {
        var command = enable ? GuardElevatedCommands.BanOn : GuardElevatedCommands.BanOff;
        var result = await elevated.RunAsync(command, ct);
        if (!result.Ok)
        {
            log.Error($"guard ban {(enable ? "on" : "off")}: {result.Detail}");
            throw new IOException(result.Detail);
        }

        log.Info($"guard ban {(enable ? "on" : "off")}: {result.Detail}");
        var live = await LiveChecksAsync(ct);
        return new BanApplyResult(result.Detail, live);
    }

    /// <summary>Enabling/disabling the managed policy (UAC); a control read follows.</summary>
    public async Task<string> PolicyAsync(bool enable, CancellationToken ct)
    {
        if (!config.Guard.ManagePolicy)
        {
            throw new InvalidOperationException(
                GuardText.PolicyNotManagedError);
        }

        var command = enable ? GuardElevatedCommands.PolicyOn : GuardElevatedCommands.PolicyOff;
        var result = await elevated.RunAsync(command, ct);
        if (!result.Ok)
        {
            log.Error($"guard policy {(enable ? "on" : "off")}: {result.Detail}");
            throw new IOException(result.Detail);
        }

        log.Info($"guard policy {(enable ? "on" : "off")}: {result.Detail}");
        return result.Detail;
    }

    /// <summary>
    /// Ban and policy in one elevation (the combined action of the collapsed card); live checks
    /// follow, as after a plain ban. settings.json and WSL stay with the caller — they need no
    /// elevation.
    /// </summary>
    public async Task<BanApplyResult> AllAsync(bool enable, CancellationToken ct)
    {
        var command = enable ? GuardElevatedCommands.AllOn : GuardElevatedCommands.AllOff;
        var result = await elevated.RunAsync(command, ct);
        if (!result.Ok)
        {
            log.Error($"guard all {(enable ? "on" : "off")}: {result.Detail}");
            throw new IOException(result.Detail);
        }

        log.Info($"guard all {(enable ? "on" : "off")}: {result.Detail}");
        var live = await LiveChecksAsync(ct);
        return new BanApplyResult(result.Detail, live);
    }

    /// <summary>
    /// "Enable all", best-effort: ban and policy in one elevation, then the settings sync, then the
    /// WSL sync — a failing step does not keep the next ones from running, and its error travels in
    /// the result. The live ban checks run last whatever failed: the verdict on the direct path is
    /// the one thing a failure elsewhere must not hide.
    /// </summary>
    public async Task<GuardEnableAllResult> EnableAllAsync(CancellationToken ct)
    {
        string? elevatedDetail = null;
        string? elevatedError = null;
        try
        {
            var result = await elevated.RunAsync(GuardElevatedCommands.AllOn, ct);
            if (result.Ok)
            {
                elevatedDetail = result.Detail;
                log.Info($"guard all on: {result.Detail}");
            }
            else
            {
                elevatedError = result.Detail;
                log.Error($"guard all on: {result.Detail}");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            elevatedError = ex.Message;
            log.Error($"guard all on: {ex.Message}");
        }

        SettingsSyncResult? settingsResult = null;
        string? settingsError = null;
        try
        {
            settingsResult = await SyncSettingsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            settingsError = ex.Message;
            log.Warn($"guard all on: settings sync failed: {ex.Message}");
        }

        WslSyncResult? wslResult = null;
        string? wslError = null;
        try
        {
            wslResult = await SyncWslAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            wslError = ex.Message;
            log.Warn($"guard all on: WSL sync failed: {ex.Message}");
        }

        var live = await LiveChecksAsync(ct);
        return new GuardEnableAllResult(elevatedDetail, elevatedError, settingsResult, settingsError, wslResult, wslError, live);
    }

    /// <summary>
    /// Both applications at once: env in Claude Code settings.json and the Codex layer — the
    /// system-proxy flag, the privacy switches and the managed-proxy block in config.toml plus the
    /// proxy env in .env (the guard card's single sync action). Each file is written only on an
    /// actual change; the log carries one line per file.
    /// One failing application does not prevent the other's write: each sync is isolated and its
    /// failure travels in the result (the WSL sync reports per distro the same way).
    /// </summary>
    public Task<SettingsSyncResult> SyncSettingsAsync(CancellationToken ct) =>
        Task.Run(() =>
        {
            string? claudeError = null;
            string? codexError = null;
            var sync = new ClaudeSettingsGuard.ClaudeSettingsSyncResult(false, null);
            var codexSync = new CodexSettingsGuard.CodexSettingsSyncResult(false, null, false, null);
            try
            {
                if (config.Claude.Enabled)
                {
                    sync = settings.Sync();
                }
            }
            catch (Exception ex)
            {
                claudeError = ex.Message;
                log.Warn($"guard settings sync: Claude settings.json failed: {ex.Message}");
            }

            try
            {
                // an application off in the config gets no files of its own: a Codex that is not
                // even installed must not find a fresh config.toml and .env created for it
                if (config.Codex.Enabled)
                {
                    codexSync = codexSettings.Sync();
                }
            }
            catch (Exception ex)
            {
                codexError = ex.Message;
                log.Warn($"guard settings sync: the Codex layer failed: {ex.Message}");
            }

            var outcome = new SettingsSyncResult(
                sync.Written,
                sync.BackupPath,
                ClaudeEnvValues.WindowsProxyUrl(config),
                ClaudeEnvValues.BuildNoProxy(config.BypassDomains),
                codexSync.Written,
                codexSync.BackupPath,
                config.Codex.SettingsPath,
                codexSync.EnvWritten,
                codexSync.EnvBackupPath,
                config.Codex.EnvPath,
                claudeError,
                codexError)
            {
                ClaudeSkipped = !config.Claude.Enabled,
                CodexSkipped = !config.Codex.Enabled,
            };
            if (outcome.ClaudeSkipped)
            {
                log.Info("guard settings sync: Claude settings.json skipped (claude.enabled=false)");
            }
            else if (claudeError is null)
            {
                log.Info(outcome.Written
                    ? $"guard settings sync: Claude settings.json written — proxy {outcome.ProxyUrl}, NO_PROXY, privacy and attribution keys (backup: {outcome.BackupPath ?? "none"})"
                    : $"guard settings sync: Claude settings.json already up to date (proxy {outcome.ProxyUrl})");
            }

            if (outcome.CodexSkipped)
            {
                log.Info("guard settings sync: the Codex layer skipped (codex.enabled=false)");
            }
            else if (codexError is null)
            {
                log.Info(outcome.CodexWritten
                    ? $"guard settings sync: config.toml updated (respect_system_proxy = false + network_proxy block + privacy switches; backup: {outcome.CodexBackupPath ?? "none"})"
                    : "guard settings sync: config.toml already up to date");
                log.Info(outcome.CodexEnvWritten
                    ? $"guard settings sync: proxy env written to .env (backup: {outcome.CodexEnvBackupPath ?? "none"}) — the file the embedded CLI core loads itself"
                    : "guard settings sync: .env proxy env already in place");
            }

            return outcome;
        }, ct);

    /// <summary>
    /// `guard settings off`: the proxy entries pointing at this application leave the files the
    /// settings sync writes; the privacy and attribution keys stay. Isolated per application,
    /// like the sync.
    /// </summary>
    public Task<SettingsSyncResult> RemoveSettingsAsync(CancellationToken ct) =>
        Task.Run(() =>
        {
            string? claudeError = null;
            string? codexError = null;
            var claude = new ClaudeSettingsGuard.ClaudeSettingsSyncResult(false, null);
            var codex = new CodexSettingsGuard.CodexSettingsSyncResult(false, null, false, null);
            try
            {
                if (config.Claude.Enabled)
                {
                    claude = settings.Remove();
                }
            }
            catch (Exception ex)
            {
                claudeError = ex.Message;
                log.Warn($"guard settings off: Claude settings.json failed: {ex.Message}");
            }

            try
            {
                if (config.Codex.Enabled)
                {
                    codex = codexSettings.Remove();
                }
            }
            catch (Exception ex)
            {
                codexError = ex.Message;
                log.Warn($"guard settings off: the Codex layer failed: {ex.Message}");
            }

            log.Info($"guard settings off: settings.json {(claude.Written ? "cleared" : "unchanged")}, "
                + $"config.toml {(codex.Written ? "cleared" : "unchanged")}, .env {(codex.EnvWritten ? "cleared" : "unchanged")}");
            return new SettingsSyncResult(
                claude.Written,
                claude.BackupPath,
                ClaudeEnvValues.WindowsProxyUrl(config),
                ClaudeEnvValues.BuildNoProxy(config.BypassDomains),
                codex.Written,
                codex.BackupPath,
                config.Codex.SettingsPath,
                codex.EnvWritten,
                codex.EnvBackupPath,
                config.Codex.EnvPath,
                claudeError,
                codexError)
            {
                ClaudeSkipped = !config.Claude.Enabled,
                CodexSkipped = !config.Codex.Enabled,
            };
        }, ct);

    /// <summary>`guard wsl off`: see <see cref="WslConfigGuard.RemoveAsync"/>.</summary>
    public async Task<WslRemoveResult> RemoveWslAsync(CancellationToken ct)
    {
        var result = await wsl.RemoveAsync(ct);
        if (result.SkippedReason is not null)
        {
            log.Warn($"guard wsl off skipped: {result.SkippedReason}");
        }

        foreach (var distro in result.Distros)
        {
            if (distro.Failed)
            {
                log.Warn($"guard wsl off: {distro.Distro} {distro.Reason}");
            }
            else
            {
                log.Info($"guard wsl off: {distro.Distro} {(distro.Skipped ? $"skipped ({distro.Reason})" : "removed: " + (distro.Removed.Count > 0 ? string.Join(", ", distro.Removed) : "nothing"))}");
            }
        }

        return result;
    }

    public async Task<WslSyncResult> SyncWslAsync(CancellationToken ct)
    {
        var result = await wsl.SyncAsync(ct);
        if (result.LayerDisabled)
        {
            log.Warn($"guard wsl sync skipped: {result.Reason}");
        }
        else
        {
            foreach (var distro in result.Distros)
            {
                if (distro.Failed)
                {
                    log.Warn($"guard wsl sync: {distro.Distro} {distro.Reason}");
                    continue;
                }

                if (distro.Skipped)
                {
                    log.Info($"guard wsl sync: {distro.Distro} skipped ({distro.Reason})");
                    continue;
                }

                var what = (distro.SettingsWritten, distro.ScriptWritten) switch
                {
                    (true, true) => "settings+script written",
                    (true, false) => "settings written, script already up to date",
                    (false, true) => "settings already up to date, script written",
                    _ => "settings+script already up to date",
                };
                var boot = new List<string>();
                if (distro.BootRunnerWritten)
                {
                    boot.Add("boot runner");
                }

                if (distro.UserCommandWritten)
                {
                    boot.Add("user boot command");
                }

                if (distro.WslConfWritten)
                {
                    boot.Add("wsl.conf entry");
                }

                if (boot.Count > 0)
                {
                    what += $", boot layer: {string.Join(" + ", boot)} written";
                }

                if (distro.ClaudeDirChowned)
                {
                    what += ", ~/.claude handed back from root to the user";
                }

                if (distro.CodexConfigWritten)
                {
                    what += ", codex config.toml network_proxy block and privacy switches written";
                }

                var backups = new[] { distro.SettingsBackup, distro.ScriptBackup, distro.CodexConfigBackup }
                    .Concat(distro.BootBackups ?? [])
                    .Where(b => b is not null)
                    .ToList();
                log.Info($"guard wsl sync: {distro.Distro} proxy {distro.ProxyUrl}, {what}" +
                         (backups.Count > 0 ? $" (backup: {string.Join(", ", backups)})" : ""));
            }
        }

        return result;
    }

    /// <summary>
    /// WinINET system proxy (requires no rights); disabling restores direct access. Points at the
    /// applications proxy endpoint. The result is a ready English line for the CLI: what was done,
    /// with a warning when a PAC script or automatic detection overrides the manual proxy.
    /// </summary>
    public Task<string> SetSystemProxyAsync(bool enable, CancellationToken ct) =>
        Task.Run(() =>
        {
            if (!config.Guard.ManageSystemProxy)
            {
                throw new InvalidOperationException(
                    GuardText.SystemProxyNotManagedError);
            }

            if (enable)
            {
                var server = SystemProxyServer(config);
                var bypass = SystemProxyBypass.Build(config.BypassDomains, config.DirectTlds);
                systemProxy.Enable(server, bypass);
                log.Info($"guard sysproxy on: {server} (bypass {config.BypassDomains.Count} domains + {config.DirectTlds.Count} TLDs)");
                var message = $"system proxy enabled: {server} (bypass: corp domains + local ranges)";
                if (systemProxy.Read().Overridden is { } overridden)
                {
                    // WinINET prefers these to the manual proxy: "enabled" alone would be a lie
                    var warning = $"{overridden} is set and takes priority - {OverrideHint}";
                    log.Warn($"guard sysproxy on: {warning}");
                    message += $"\nwarning: {warning}";
                }

                return message;
            }
            else
            {
                // the address this installation writes while on: the store uses it to tell its own
                // leftover values from the user's (a build that predates the ownership record)
                var before = systemProxy.Read();
                var message = systemProxy.Disable(SystemProxyServer(config)) switch
                {
                    SystemProxyDisableOutcome.Cleared => "system proxy disabled (direct access restored)",
                    SystemProxyDisableOutcome.Restored => systemProxy.Read() is { } after
                        ? after.Enabled
                            ? $"system proxy: the previous settings are back - {after.Server ?? "<no server>"}, enabled"
                            : "system proxy: the previous settings are back - disabled (direct access restored)"
                        : "system proxy: the previous settings are back",
                    SystemProxyDisableOutcome.LeftForeign =>
                        $"system proxy: {before.Server} is not this application's proxy - left as it is",
                    _ => "system proxy: nothing of this application's was on - nothing to turn off",
                };
                log.Info($"guard sysproxy off: {message}");
                return message;
            }
        }, ct);

    /// <summary>
    /// The ProxyServer value of the applications proxy endpoint: host:port, an IPv6 host in
    /// brackets (a bare "::1:18081" is not an address WinINET can split).
    /// </summary>
    internal static string SystemProxyServer(AppConfig config) => AppProxyEndpoint.EndPoint(config).ToString();

    /// <summary>
    /// Live checks: every probe name (guard.banProbes) must not resolve and must not answer a
    /// direct connection; the proxied path is checked with a CONNECT roundtrip
    /// (chain not up — the check is skipped).
    /// </summary>
    public async Task<BanLiveChecks> LiveChecksAsync(CancellationToken ct)
    {
        var probes = config.Guard.BanProbes;
        var dnsDetails = new List<string>();
        var directDetails = new List<string>();
        var dnsVerdicts = new List<bool?>();
        var directVerdicts = new List<bool?>();
        foreach (var probe in probes)
        {
            var (dns, dnsDetail) = await ProbeDnsAsync(probe, ct);
            var (direct, directDetail) = await ProbeDirectAsync(probe, dns, ct);
            dnsVerdicts.Add(dns);
            directVerdicts.Add(direct);
            dnsDetails.Add(dnsDetail);
            directDetails.Add(directDetail);
        }

        if (probes.Count == 0)
        {
            // an empty list used to read as a vacuous "blocked"
            dnsDetails.Add("DNS: no probe names configured (guard.banProbes) - not checked");
            directDetails.Add("direct: no probe names configured (guard.banProbes) - not checked");
        }

        bool? proxiedAlive = null;
        var proxiedDetail = "chain is not responding — proxied check skipped";
        try
        {
            if (await chainHealth(ct))
            {
                proxiedAlive = true;
                proxiedDetail = "proxied path is alive (CONNECT roundtrip)";
            }
        }
        // the check's own timeout is a result, the caller's cancellation is not
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is IOException or SocketException or HttpRequestException or TaskCanceledException)
        {
            proxiedDetail = $"proxied check failed: {ex.Message}";
        }

        return new BanLiveChecks(
            CombineVerdicts(dnsVerdicts), string.Join(" | ", dnsDetails),
            CombineVerdicts(directVerdicts), string.Join(" | ", directDetails),
            proxiedAlive, proxiedDetail);
    }

    /// <summary>
    /// One verdict over the probes: any open probe makes it open, otherwise any undecided one
    /// leaves it undecided, and only a list of blocked probes is blocked. No probes - no verdict.
    /// </summary>
    internal static bool? CombineVerdicts(IReadOnlyList<bool?> verdicts)
    {
        if (verdicts.Count == 0)
        {
            return null;
        }

        if (verdicts.Any(v => v == false))
        {
            return false;
        }

        return verdicts.Any(v => v is null) ? null : true;
    }

    /// <summary>
    /// The name is blocked only when the resolver answers "no such host / no data"; a resolver
    /// that cannot be reached (offline, DNS down) proves nothing about the ban.
    /// </summary>
    private static async Task<(bool? Blocked, string Detail)> ProbeDnsAsync(string probe, CancellationToken ct)
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(probe, ct);
            return (false, $"DNS {probe}: resolves to {string.Join(",", addresses.Select(a => a.ToString()))}");
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        {
            return (true, $"DNS {probe}: does not resolve");
        }
        catch (SocketException ex)
        {
            return (null, $"DNS {probe}: inconclusive - the resolver failed ({ex.SocketErrorCode}), not a block");
        }
        catch (ArgumentException ex)
        {
            return (null, $"DNS {probe}: invalid probe name ({ex.Message})");
        }
    }

    /// <summary>
    /// Direct connection to the probe, no proxy. Blocked means the TCP connection itself failed
    /// or timed out; an answer, or a TLS error after connecting, means the path is open. When the
    /// name does not even resolve, the firewall layer was never exercised - no verdict.
    /// </summary>
    private static async Task<(bool? Blocked, string Detail)> ProbeDirectAsync(string probe, bool? dnsBlocked, CancellationToken ct)
    {
        if (dnsBlocked != false)
        {
            return (null, $"direct https://{probe}: not exercised - the name does not resolve here, so the firewall layer was not reached");
        }

        // without the system proxy: SocketsHttpHandler reads WinINET by default - disable that
        using var http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(6),
        })
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
        try
        {
            using var response = await http.GetAsync($"https://{probe}/", ct);
            return (false, $"direct https://{probe}: HTTP {(int)response.StatusCode} - direct access is OPEN");
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConnectionError)
        {
            return (true, $"direct https://{probe}: blocked ({ex.InnerException?.Message ?? ex.Message})");
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.NameResolutionError)
        {
            return (null, $"direct https://{probe}: not exercised - name resolution failed ({ex.InnerException?.Message ?? ex.Message})");
        }
        catch (HttpRequestException ex)
        {
            // the TCP connection was made (TLS, protocol, a reset after connect): the path is open
            return (false, $"direct https://{probe}: connected, then {ex.HttpRequestError} - direct access is OPEN");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (true, $"direct https://{probe}: blocked (no connection within the timeout)");
        }
    }
}
