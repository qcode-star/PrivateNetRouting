namespace PrivateNetRouting.Core.Guard;

public enum GuardKind
{
    /// <summary>Local direct-access ban: hosts + NRPT + firewall.</summary>
    LocalBan,

    /// <summary>Managed policy: Claude egressProxyUrl + disableWslSessions=0 + disableAutoUpdates=1, and the machine-wide Codex requirements file.</summary>
    EgressPolicy,

    /// <summary>The env proxy keys, NO_PROXY, privacy switches and attribution keys in settings.json of Claude Code, Windows.</summary>
    ClaudeSettings,

    /// <summary>The flags `[features] respect_system_proxy` / `system_proxy_fallback` in config.toml of Codex (desktop and CLI).</summary>
    CodexSettings,

    /// <summary>WSL: startup script with the proxy address + settings.json in the distro.</summary>
    WslConfig,

    /// <summary>WinINET system proxy.</summary>
    SystemProxy,
}

public enum GuardState
{
    On,
    Off,
    Partial,
    Unknown,
}

/// <summary>Shared guard status/error wording for the profile-owned machine-wide switches.</summary>
internal static class GuardText
{
    public const string PolicyKey = "guard.managePolicy";

    public const string SystemProxyKey = "guard.manageSystemProxy";

    public const string PolicyNotManagedError =
        PolicyKey + "=false - this profile does not manage the machine-wide managed policy";

    public const string SystemProxyNotManagedError =
        SystemProxyKey + "=false - this profile does not manage the per-user system proxy";

    public static string NotManagedDetail(string key) => $"{key}=false - not managed by this profile";

    public static string Bool(bool? value) => value switch
    {
        true => "true",
        false => "false",
        _ => "<unset>",
    };

    public static string State(GuardState state) => state switch
    {
        GuardState.On => "on",
        GuardState.Off => "off",
        GuardState.Partial => "partial",
        _ => "unknown",
    };
}

/// <summary>
/// Status of one guard: read-only, no administrator rights. Detail is a ready-made string
/// for the CLI (English); the GUI formats its own strings from the typed statuses below.
/// </summary>
public sealed record GuardItemStatus(GuardKind Kind, GuardState State, string Detail);

public sealed record LocalBanStatus(
    GuardState State,
    int HostsEntries,
    bool HostsCurrent,
    int NrptRules,
    IReadOnlyList<string> NrptNamespaces,
    int FirewallRules,
    IReadOnlyList<string> FirewallSubnets,
    string? Detail = null)
{
    public static readonly LocalBanStatus Off = new(GuardState.Off, 0, false, 0, [], 0, []);

    /// <summary>The NRPT rule covers exactly the configured subtrees (no rule — nothing to be stale).</summary>
    public bool NrptCurrent { get; init; } = true;

    /// <summary>Off because every ban list is empty: there is nothing to apply.</summary>
    public bool ListsEmpty { get; init; }

    /// <summary>The firewall rules block exactly the configured subnets (no rule — nothing to be stale).</summary>
    public bool FirewallCurrent { get; init; } = true;

    /// <summary>Applied firewall rules that do not block (disabled, or not an outbound Block).</summary>
    public int FirewallInactiveRules { get; init; }

    /// <summary>Firewall profiles switched off — a warning, the state does not depend on it.</summary>
    public IReadOnlyList<string> FirewallProfilesOff { get; init; } = [];

    /// <summary>The English note on both, for the status and diagnostics lines; empty when fine.</summary>
    public string FirewallNote =>
        (FirewallInactiveRules > 0 ? $"; {FirewallInactiveRules} firewall rule(s) not blocking (disabled or changed)" : "")
        + (FirewallProfilesOff.Count > 0
            ? $"; WARNING: Windows Firewall profile(s) off: {string.Join(", ", FirewallProfilesOff)} — the block rules do nothing there"
            : "");

    /// <summary>Some applied layer lags behind the config: "enable" again refreshes it.</summary>
    public bool Stale => (HostsEntries > 0 && !HostsCurrent) || !NrptCurrent || !FirewallCurrent;
}

/// <summary>
/// Egress policy: the Claude HKLM policy and the machine-wide Codex requirements file. Reading
/// requires no rights; writing is administrator-only (the elevated helper).
/// </summary>
public sealed record EgressPolicyStatus(
    GuardState State,
    string? CurrentUrl,
    string ExpectedUrl,
    int? DisableWslSessions,
    int? DisableAutoUpdates,
    string? Detail = null)
{
    /// <summary>
    /// guard.managePolicy: false - this profile does not own the machine-wide policy. The layer is
    /// read for display but never judged, never voted and never written/removed.
    /// </summary>
    public bool Managed { get; init; } = true;

    /// <summary>Partial although the policy URL is the expected one: the Codex requirements file is behind.</summary>
    public bool RequirementsStale => State != GuardState.On && !CodexRequirementsOn && CurrentUrl == ExpectedUrl;

    /// <summary>The machine-wide Codex requirements file (codex.requirementsPath); null — Codex is off in the config.</summary>
    public CodexRequirementsValues? CodexRequirements { get; init; }

    /// <summary>The requirements read failed (kept for the detail; the layer is not on).</summary>
    public string? CodexRequirementsError { get; init; }

    /// <summary>Codex requirements are up to date, or the app is off in the config.</summary>
    public bool CodexRequirementsOn => CodexRequirementsError is null && (CodexRequirements is null || CodexRequirements.UpToDate);

    /// <summary>claude.enabled: false — the Claude registry half of the policy is not judged.</summary>
    public bool ClaudeEnabled { get; init; } = true;

    /// <summary>codex.enabled: false — the Codex requirements half of the policy is not judged.</summary>
    public bool CodexEnabled { get; init; } = true;
}

/// <summary>
/// Windows settings.json of Claude Code: the proxy env plus the maintained privacy/attribution
/// keys (ClaudeSettingsShape). Drift names the maintained values that are missing or different.
/// </summary>
public sealed record ClaudeSettingsStatus(
    GuardState State,
    string? CurrentProxy,
    string? CurrentNoProxy,
    string ExpectedProxy,
    string ExpectedNoProxy,
    bool FileMissing,
    string? Detail = null,
    IReadOnlyList<string>? Drift = null);

/// <summary>
/// The WinINET switch: Enabled is the system proxy being on at all, Ours — that the enabled server
/// is the address this installation wrote. A proxy enabled by the owner or another tool is Enabled
/// with Ours false: turning the switch off leaves it alone.
/// </summary>
public sealed record SystemProxyStatus(bool Enabled, string? Server, string? Override, string? Detail = null)
{
    public bool Ours { get; init; }

    /// <summary>An ownership record exists: then only the recorded address counts as ours.</summary>
    public bool HasRecord { get; init; }

    /// <summary>guard.manageSystemProxy: false — this profile does not own the per-user switch.</summary>
    public bool Managed { get; init; } = true;

    /// <summary>A PAC script is configured (AutoConfigURL): WinINET prefers it to the manual proxy.</summary>
    public bool PacScript { get; init; }

    /// <summary>Automatic proxy detection (WPAD) is on: WinINET prefers it to the manual proxy too.</summary>
    public bool AutoDetect { get; init; }

    /// <summary>What overrides the manual proxy, in words; null — nothing does.</summary>
    public string? Overridden => (PacScript, AutoDetect) switch
    {
        (true, true) => "a PAC script (AutoConfigURL) and automatic proxy detection",
        (true, false) => "a PAC script (AutoConfigURL)",
        (false, true) => "automatic proxy detection",
        _ => null,
    };
}

/// <summary>
/// Status of the Codex settings layer: the flags and the managed-proxy block are read from
/// config.toml, the proxy env from the .env of the same CODEX_HOME (the embedded core loads it
/// itself — see CodexEnvFile). Files that are absent (Codex is not installed or has never run)
/// mean the layer is off, a flag, block or env that is absent or stale — partial.
/// </summary>
public sealed record CodexSettingsStatus(
    GuardState State,
    bool? Enabled,
    bool FileMissing,
    bool EnvUpToDate,
    string? Detail = null)
{
    /// <summary>The value of `[features] system_proxy_fallback`; null — not set.</summary>
    public bool? SystemProxyFallback { get; init; }
    /// <summary>Whether config.toml carries the `[features.network_proxy]` block the guard maintains.</summary>
    public bool NetworkProxyUpToDate { get; init; }

    /// <summary>Whether config.toml carries the privacy switches: analytics/feedback off and the update check off.</summary>
    public bool PrivacyUpToDate { get; init; }
}
