using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Net;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Watchdog;

namespace PrivateNetRouting.Core.Guard;

/// <summary>State of the boot runner file (/etc/wsl.d/startup.sh by default) inside a distro.</summary>
internal enum WslBootRunnerState
{
    Missing,
    Ours,
    Foreign,
}

/// <summary>What the boot-layer step has to do for one distro.</summary>
internal enum WslBootPlan
{
    /// <summary>The runner is in place and marked, wsl.conf already points at it — nothing to do.</summary>
    AlreadyOurs,

    /// <summary>No usable [boot] command — write the runner and point the command at it.</summary>
    InstallRunner,

    /// <summary>
    /// The command already points at the runner path but the file is not ours (a foreign runner,
    /// e.g. the wrapper of the pre-application scheme) — replace the file, keep the command:
    /// wrapping a runner of the same directory into that directory would recurse.
    /// </summary>
    TakeoverRunner,

    /// <summary>A foreign command occupies the slot — preserve it as the first script of the startup directory and point wsl.conf at the runner.</summary>
    AdoptForeignCommand,
}

/// <summary>
/// Which of the fixed reasons a WSL status or sync result carries. The window picks its wording
/// by this, never by the English text; Other — the text is shown as it is.
/// </summary>
public enum WslReason
{
    Other,
    LayerModeOff,
    NothingToSync,
    NoDistrosConfigured,
    AutoNoneInstalled,
    DistroNotInstalled,
    DistroNotRunning,
    ScriptNotFound,
}

/// <summary>Status of one distro from wsl.distros. Sync — at least one half of the layer is enabled for this profile (a profile may own only its app's half).</summary>
public sealed record WslDistroStatus(
    string Distro,
    bool Sync,
    GuardState State,
    int? ScriptPort,
    string? CurrentProxy,
    string Reason,
    bool ProxyEnvPresent = false,
    int? ProxyEnvPort = null,
    bool Inactive = false)
{
    public WslReason Code { get; init; }
}

/// <summary>Status of the WSL layer: off (Reason explains) or an aggregate over distros. Warning — a read-only note about the environment (e.g. a loopback-only applications proxy endpoint the distros cannot reach).</summary>
public sealed record WslConfigStatus(
    GuardState State,
    IReadOnlyList<WslDistroStatus> Distros,
    int ExpectedPort,
    string? ExpectedProxy,
    string Reason,
    string? Warning = null)
{
    public WslReason Code { get; init; }

    public static WslConfigStatus LayerOff(string reason, WslReason code = WslReason.Other) =>
        new(GuardState.Off, [], 0, null, reason) { Code = code };

    /// <summary>The CLI-friendly status line of the WSL layer.</summary>
    public string Describe()
    {
        var parts = Distros.Count == 0
            ? [Reason]
            : Distros.Select(d =>
                $"{d.Distro}: {GuardText.State(d.State)}{(d.Sync ? "" : " (sync off)")} (claude script {(d.ScriptPort?.ToString() ?? "-")}, codex proxy env {(d.ProxyEnvPresent ? d.ProxyEnvPort?.ToString() ?? "present" : "missing")}){(d.Reason.Length > 0 ? $" - {d.Reason}" : "")}").ToList();
        if (Warning is not null)
        {
            parts.Add(Warning);
        }

        return string.Join("; ", parts.Where(part => part.Length > 0));
    }
}

public sealed record WslDistroSyncResult(
    string Distro,
    bool Skipped,
    string? Reason,
    string? ProxyUrl,
    bool SettingsWritten,
    string? SettingsBackup,
    bool ScriptWritten,
    string? ScriptBackup,
    bool ProxyEnvWritten = false,
    string? ProxyEnvBackup = null,
    bool BootRunnerWritten = false,
    bool UserCommandWritten = false,
    bool WslConfWritten = false,
    IReadOnlyList<string>? BootBackups = null,
    bool Failed = false,
    bool ClaudeDirChowned = false,
    bool CodexConfigWritten = false,
    string? CodexConfigBackup = null)
{
    public WslReason Code { get; init; }

    /// <summary>The error of a failed sync, without the words Reason puts around it.</summary>
    public string? Error { get; init; }
}

public sealed record WslSyncResult(bool LayerDisabled, string? Reason, IReadOnlyList<WslDistroSyncResult> Distros)
{
    public WslReason Code { get; init; }
}

/// <summary>
/// WSL layer of the guard. The layer is entirely optional: wsl.mode = on | off | auto
/// (auto — on only if WSL is present and at least one configured distro is installed); with
/// both wsl.syncClaude and wsl.syncCodex off there is nothing to maintain — the layer reports off.
/// The Claude layer (wsl.syncClaude, every configured distro): the startup script
/// (proxy address = IP of the Windows side of WSL NAT + application port) and the maintained
/// shape of ~/.claude/settings.json (proxy env + NO_PROXY, the privacy switches and the
/// attribution keys — ClaudeSettingsShape). A file is rewritten only when its content actually
/// changes; before a rewrite the previous version is preserved unless an identical copy is already
/// among the `.pnr-bak-*` backups (the matching copy is touched instead, so mtime order mirrors the
/// states most recently preserved); the copies live in three numbered slots, the one preserved
/// longest ago is reused (the legacy `.bak-<timestamp>` naming is cleaned up on every sync).
/// Status is read-only and only in running distros (they are not started just for a
/// check); sync does not start a distro — it skips it with a reason.
///
/// The same sync writes the Codex proxy env layer (wsl.proxyEnvPath, gated by wsl.syncCodex):
/// the Codex desktop app runs codex *inside* the distro
/// (wsl.exe -d … --exec /usr/bin/bash -lc …), where 127.0.0.1 is the distro itself and none of
/// the Windows proxies exist. The snippet is a profile.d file, so it is read by every login
/// shell, but it exports the proxy only to the shells Codex itself starts — the desktop app
/// passes CODEX_HOME into the distro for its processes, and the codex command name is the
/// fallback; ordinary terminals, apt, pip and git keep the direct route.
///
/// The same sync wires the boot layer of every synced distro: the [boot] command of
/// /etc/wsl.conf is pointed at a marked runner (/etc/wsl.d/startup.sh, see BuildBootRunner)
/// that executes every script of the startup directory in name order. A foreign command
/// occupying the slot is preserved as 00-user-boot-command.sh (runs first); a foreign file
/// already sitting at the runner path is replaced — wrapping it into the directory it serves
/// would recurse. The state is recognized by the runner marker: an already-done distro gets
/// no new wiring (PlanBootLayer), but the runner file itself is still kept current.
/// </summary>
public sealed class WslConfigGuard(
    AppConfig config,
    IWslProcessRunner wsl,
    Func<System.Net.IPAddress?>? gatewayProvider = null)
{
    private readonly Func<System.Net.IPAddress?> _gateway = gatewayProvider ?? WslGateway.FindIpv4;

    /// <summary>The canonical settings.json encoding shared with the boot-time Python writer (same indentation and relaxed escaping — otherwise the two writers fight over bytes).</summary>
    internal static readonly JsonSerializerOptions SettingsJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public async Task<WslConfigStatus> ReadAsync(CancellationToken ct)
    {
        var (enabled, reason, code) = await EvaluateLayerWithCodeAsync(ct);
        if (!enabled)
        {
            return WslConfigStatus.LayerOff(reason, code);
        }

        var expectedPort = ClaudeEnvValues.Port(config);
        var expectedProxy = ClaudeEnvValues.WslProxyUrl(_gateway(), config);
        IReadOnlyList<string> running;
        IReadOnlyList<string> installed;
        try
        {
            running = await ListDistrosAsync("--running", ct);
            installed = await ListDistrosAsync("--quiet", ct);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            // a forced-on layer on a machine without WSL reports unknown with the reason instead
            // of breaking the whole guard status
            return new WslConfigStatus(GuardState.Unknown, [], expectedPort, expectedProxy, $"wsl is not available: {ex.Message}");
        }

        var distros = new List<WslDistroStatus>();
        foreach (var distro in ConfiguredDistros())
        {
            distros.Add(await ReadDistroAsync(distro, running, installed, expectedPort, expectedProxy, ct));
        }

        return new WslConfigStatus(Aggregate(distros), distros, expectedPort, expectedProxy, "", ReachabilityWarning(config));
    }

    /// <summary>
    /// Read-only note for the status (no firewall or listen changes on our own — rule #6): with
    /// the local proxy skipped the applications endpoint is the upstream's inbound, and a
    /// loopback-only one is unreachable from the distros — the synced proxy addresses would point
    /// at nothing. The upstream has to listen on the WSL-facing address (and Windows firewall
    /// must allow it); the exact listen setup is the owner's side.
    /// </summary>
    internal static string? ReachabilityWarning(AppConfig config)
    {
        if (!AppProxyEndpoint.IsSkipped(config))
        {
            return null;
        }

        var endpoint = AppProxyEndpoint.EndPoint(config);
        return !System.Net.IPAddress.IsLoopback(endpoint.Address)
            ? null
            : $"the applications proxy endpoint {endpoint} is loopback-only — unreachable from the distros; " +
              "the upstream must listen on the WSL-facing address (and Windows firewall must allow it)";
    }

    public async Task<WslSyncResult> SyncAsync(CancellationToken ct)
    {
        var (enabled, reason, code) = await EvaluateLayerWithCodeAsync(ct);
        if (!enabled)
        {
            return new WslSyncResult(true, reason, []) { Code = code };
        }

        IReadOnlyList<string> running;
        IReadOnlyList<string> installed;
        try
        {
            running = await ListDistrosAsync("--running", ct);
            installed = await ListDistrosAsync("--quiet", ct);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            // a forced-on sync on a machine without WSL is skipped with the reason, nothing touched
            return new WslSyncResult(true, $"wsl is not available: {ex.Message}", []);
        }

        var gateway = _gateway();
        var results = new List<WslDistroSyncResult>();
        foreach (var distro in ConfiguredDistros())
        {
            if (!installed.Contains(distro.Name, StringComparer.OrdinalIgnoreCase))
            {
                results.Add(new WslDistroSyncResult(distro.Name, true, "distro is not installed", null, false, null, false, null) { Code = WslReason.DistroNotInstalled });
                continue;
            }

            if (!running.Contains(distro.Name, StringComparer.OrdinalIgnoreCase))
            {
                results.Add(new WslDistroSyncResult(distro.Name, true, "distro is not running", null, false, null, false, null) { Code = WslReason.DistroNotRunning });
                continue;
            }

            // one broken distro must not abort the others: its failure becomes its own result
            // (reported through the same skipped-with-reason surface); cancellation still propagates
            try
            {
                results.Add(await SyncDistroAsync(distro, gateway, ct));
            }
            catch (Exception ex) when (!IsCallerCancellation(ex, ct))
            {
                results.Add(new WslDistroSyncResult(distro.Name, true, $"sync failed: {ex.Message}", null, false, null, false, null, Failed: true) { Error = ex.Message });
            }
        }

        return new WslSyncResult(false, null, results);
    }

    // a distro's content can throw almost anything (a repeated JSON key is an ArgumentException)
    private static bool IsCallerCancellation(Exception ex, CancellationToken ct) =>
        ex is OperationCanceledException && ct.IsCancellationRequested;

    /// <summary>Distros with the required fields; the config order is preserved.</summary>
    internal IReadOnlyList<WslDistroConfig> ConfiguredDistros() =>
        config.Wsl.Distros
            .Where(d => !string.IsNullOrWhiteSpace(d.Name) && !string.IsNullOrWhiteSpace(d.User))
            .ToList();

    /// <summary>
    /// Layer on/off: off — always off; an empty list of configured distros — off; both sync
    /// flags off — nothing to maintain, off; on — on; auto — on only if WSL responds and at
    /// least one configured distro is installed (running wsl with no distros prints a message
    /// instead of names — no name will match, output localization does not matter).
    /// </summary>
    internal async Task<(bool Enabled, string Reason)> EvaluateLayerAsync(CancellationToken ct)
    {
        var (enabled, reason, _) = await EvaluateLayerWithCodeAsync(ct);
        return (enabled, reason);
    }

    private async Task<(bool Enabled, string Reason, WslReason Code)> EvaluateLayerWithCodeAsync(CancellationToken ct)
    {
        var mode = config.Wsl.Mode.Trim().ToLowerInvariant();
        var configured = ConfiguredDistros();
        if (mode == "off")
        {
            return (false, "wsl layer is disabled (wsl.mode=off)", WslReason.LayerModeOff);
        }

        if (!config.Wsl.SyncClaude && !config.Wsl.SyncCodex)
        {
            return (false, "nothing to sync (wsl.syncClaude and wsl.syncCodex are off)", WslReason.NothingToSync);
        }

        if (configured.Count == 0)
        {
            return (false, "no distros configured (wsl.distros)", WslReason.NoDistrosConfigured);
        }

        if (mode == "on")
        {
            return (true, "", WslReason.Other);
        }

        try
        {
            var installed = await ListDistrosAsync("--quiet", ct);
            return configured.Any(d => installed.Contains(d.Name, StringComparer.OrdinalIgnoreCase))
                ? (true, "", WslReason.Other)
                : (false, "auto: none of the configured distros is installed", WslReason.AutoNoneInstalled);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            return (false, $"auto: WSL is not available ({ex.Message})", WslReason.Other);
        }
    }

    private async Task<WslDistroStatus> ReadDistroAsync(
        WslDistroConfig distro,
        IReadOnlyList<string> running,
        IReadOnlyList<string> installed,
        int expectedPort,
        string? expectedProxy,
        CancellationToken ct)
    {
        // the row's "sync off" means both halves are off: a profile may own only one app's layer
        var anySync = config.Wsl.SyncClaude || config.Wsl.SyncCodex;
        if (!installed.Contains(distro.Name, StringComparer.OrdinalIgnoreCase))
        {
            return new WslDistroStatus(distro.Name, anySync, GuardState.Unknown, null, null, "distro is not installed", Inactive: true) { Code = WslReason.DistroNotInstalled };
        }

        if (!running.Contains(distro.Name, StringComparer.OrdinalIgnoreCase))
        {
            return new WslDistroStatus(distro.Name, anySync, GuardState.Unknown, null, null, "distro is not running", Inactive: true) { Code = WslReason.DistroNotRunning };
        }

        try
        {
            var read = await ReadInsideAsync(distro, ct);
            if (config.Wsl.SyncClaude && !read.ScriptPresent)
            {
                return new WslDistroStatus(distro.Name, anySync, GuardState.Off, null, read.SettingsProxy, "startup script not found") { Code = WslReason.ScriptNotFound };
            }

            // a layer that is not synced cannot be stale: its signals are ignored
            var expected = new WslExpected(
                expectedPort,
                ClaudeEnvValues.WslFixedHost(config),
                expectedProxy,
                ClaudeEnvValues.BuildNoProxy(config.BypassDomains),
                distro.User,
                BootRunnerPath(config.Wsl.StartupScriptPath),
                config.Wsl.SyncClaude,
                config.Wsl.SyncCodex,
                // no path configured: the sync writes no env file, so none is expected
                config.Wsl.SyncCodex && !string.IsNullOrWhiteSpace(config.Wsl.ProxyEnvPath));
            var evaluation = Evaluate(read, expected);
            if (config.Wsl.SyncClaude && expectedProxy is null)
            {
                // the expected proxy cannot be computed (the WSL NAT gateway is gone, or the
                // endpoint is loopback-only): the proxy state is uncheckable — that is not "on",
                // the distro is partial with the reason
                var mismatch = evaluation.Describe();
                var reason = (evaluation.OkWithoutProxy ? "" : mismatch.Length > 0 ? mismatch + "; " : "")
                    + "the WSL gateway is unknown — the expected proxy cannot be checked";
                return new WslDistroStatus(
                    distro.Name,
                    anySync,
                    GuardState.Partial,
                    read.ScriptPort,
                    read.SettingsProxy,
                    reason,
                    read.ProxyEnvPresent,
                    read.ProxyEnvPort);
            }

            // the SyncClaude-and-unknown-proxy case returned above, so here a live sync always
            // carries the expected proxy address
            return new WslDistroStatus(
                distro.Name,
                anySync,
                evaluation.AllOk ? GuardState.On : GuardState.Partial,
                read.ScriptPort,
                read.SettingsProxy,
                evaluation.AllOk ? "" : evaluation.Describe(),
                read.ProxyEnvPresent,
                read.ProxyEnvPort);
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, ct))
        {
            return new WslDistroStatus(distro.Name, anySync, GuardState.Unknown, null, null, $"failed to read: {ex.Message}");
        }
    }

    /// <summary>
    /// The bash helpers embedded in every sync script (each script is a separate bash pass), driven
    /// by the <see cref="BackupSlots"/> contract shared with the C# writers: <c>pnr_bak</c> preserves
    /// a file in a numbered `.pnr-bak-` slot unless an identical copy already exists — then just
    /// touches it (mtime order mirrors the states most recently preserved; fresh copies are touched
    /// too, cp -p keeps the source mtime); a free slot is used first, else the one preserved longest
    /// ago is reused; <c>pnr_put</c> replaces a file atomically; <c>pnr_prune</c> keeps the newest
    /// slots and removes legacy `.bak-<timestamp>` copies. Emits `<prefix>=<path>` only for a fresh
    /// copy, so a deduplicated backup simply produces no BACKUP line.
    /// </summary>
    internal static readonly string PnrBakFn = BuildBackupHelpers();

    /// <summary>
    /// The bash twin of <see cref="ClaudeEnvValues.UrlHost"/>: an IPv6 literal is bracketed for a
    /// URL host and an already-bracketed value is kept; both WSL scripts call this one helper.
    /// </summary>
    internal static readonly string BashUrlHostFn = NormalizeLf("""
        pnr_url_host() {
            case "$1" in
                \[*\]) printf '%s\n' "$1" ;;
                *:*) printf '[%s]\n' "$1" ;;
                *) printf '%s\n' "$1" ;;
            esac
        }
        """);

    private static string BuildBackupHelpers()
    {
        var numbers = string.Join(' ', BackupSlots.Numbers);
        var slotClass = "[" + string.Concat(BackupSlots.Numbers) + "]";
        return NormalizeLf($$"""
            pnr_bak() {
                # pnr_bak <file> <prefix>: copy <file> to <file>{{BackupSlots.Prefix}}<n> unless an identical
                # backup copy already exists — a state is preserved only once (then just touched,
                # so mtime order mirrors the recently preserved states).
                # A directory the writer cannot create files in (e.g. a ~/.claude made by root) can still
                # hold writable slot files: then the slot preserved longest ago is overwritten in place.
                local f="$1" prefix="$2" b n slot=""
                for b in "$f"{{BackupSlots.Prefix}}*; do
                    [ -f "$b" ] || continue
                    if cmp -s "$f" "$b"; then
                        touch "$b"
                        return 0
                    fi
                done
                if [ -w "$(dirname "$f")" ]; then
                    for n in {{numbers}}; do
                        if [ ! -e "$f{{BackupSlots.Prefix}}$n" ]; then
                            slot="$f{{BackupSlots.Prefix}}$n"
                            break
                        fi
                    done
                fi
                if [ -z "$slot" ]; then
                    slot=$(ls -1t "$f"{{BackupSlots.Prefix}}{{slotClass}} 2>/dev/null | tail -n 1 || true)
                fi
                if [ -z "$slot" ]; then
                    echo "FAILED: no backup slot for $f ($(dirname "$f") is not writable by $(id -un))"
                    return 1
                fi
                cp -p "$f" "$slot" && touch "$slot" && echo "$prefix=$slot"
            }
            pnr_put() {
                # pnr_put <new> <dest>: replaces <dest> with the payload file. The payload must be
                # non-empty (a failed decode or a full /tmp leaves an empty one), and the write goes
                # through a temp file next to <dest>, so a failure never leaves a truncated file
                # behind; mode and owner of an existing file are kept, a symlink is followed.
                # A directory the writer cannot create files in (a ~/.claude made by root by an older
                # boot script) with a writable file in it: the file is rewritten in place and the
                # result is compared with the payload (the caller has already preserved it).
                local new="$1" dest tmp
                dest=$(readlink -f "$2" 2>/dev/null || true)
                [ -n "$dest" ] || dest="$2"
                [ -s "$new" ] || { echo "FAILED: empty payload for $2"; return 1; }
                if [ -f "$dest" ] && [ -w "$dest" ] && [ ! -w "$(dirname "$dest")" ]; then
                    if cat "$new" > "$dest" && cmp -s "$new" "$dest"; then
                        return 0
                    fi
                    echo "FAILED: in-place write of $dest did not complete"
                    return 1
                fi
                # the pid in the name: a sync pass and a boot-script pass writing the same file at
                # once must not tear each other's temp file
                tmp="$dest.pnr-tmp.$$"
                cat "$new" > "$tmp" || { rm -f "$tmp"; echo "FAILED: cannot write $tmp"; return 1; }
                if [ -f "$dest" ]; then
                    chmod --reference="$dest" "$tmp" 2>/dev/null || true
                    chown --reference="$dest" "$tmp" 2>/dev/null || true
                fi
                mv -f "$tmp" "$dest" || { rm -f "$tmp"; echo "FAILED: cannot replace $dest"; return 1; }
            }
            pnr_prune() {
                # pnr_prune <file>: keep the newest {{BackupSlots.Count}} backup slots, remove legacy timestamped copies
                local f="$1"
                ls -1t "$f"{{BackupSlots.Prefix}}* 2>/dev/null | tail -n +{{BackupSlots.Count + 1}} | xargs -r -d '\n' rm -f || true
                find "$(dirname "$f")" -maxdepth 1 -name "$(basename "$f"){{BackupSlots.LegacyBashPattern}}" -type f -delete || true
            }
            """);
    }

    private async Task<WslDistroSyncResult> SyncDistroAsync(WslDistroConfig distro, System.Net.IPAddress? gateway, CancellationToken ct)
    {
        // only the Claude pass bakes the gateway address (into settings.json): the Codex snippet
        // recomputes it at every shell start, so a Codex-only sync needs no gateway here
        var proxy = ClaudeEnvValues.WslProxyUrl(gateway, config);
        var read = await ReadInsideAsync(distro, ct);

        // the halves are independent: a refusal in one does not leave the others stale
        List<Exception> failures = [];
        async Task HalfAsync(Func<Task> half)
        {
            try
            {
                await half();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                failures.Add(ex);
            }
        }

        // The Claude layer (wsl.syncClaude): the boot layer (the [boot] command of /etc/wsl.conf →
        // the marked runner that executes the startup directory), the maintained shape of
        // ~/.claude/settings.json and the startup script refreshing the proxy address on every
        // distro start. Off — none of the passes run, nothing of the Claude side is touched.
        var scriptPath = config.Wsl.StartupScriptPath;
        var runnerPath = BootRunnerPath(scriptPath);
        var bootCommand = ExtractBootCommand(read.WslConfText);
        var bootPlan = PlanBootLayer(runnerPath, bootCommand, read.BootRunner);
        var bootRunnerWritten = false;
        var userCommandWritten = false;
        var wslConfWritten = false;
        List<string> bootBackups = [];
        var settingsOutput = "";
        var scriptOutput = "";
        var claudeDirChowned = false;
        await HalfAsync(async () =>
        {
            if (!config.Wsl.SyncClaude)
            {
                return;
            }

            if (proxy is null)
            {
                throw new IOException($"WSL NAT gateway (vEthernet) not found for '{distro.Name}' — is WSL up?");
            }

            if (!IsDedicatedStartupScriptPath(config.Wsl.StartupScriptPath))
            {
                throw new IOException(
                    $"wsl.startupScriptPath '{config.Wsl.StartupScriptPath}' must live in a dedicated directory named 'startup' "
                    + "(e.g. /etc/wsl.d/startup/10-claude-proxy.sh): the boot runner executes every script of that directory as root");
            }

            if (read.SettingsNotObject)
            {
                // the boot script refuses such a file as well: it holds the owner's permissions,
                // hooks and model, and replacing it would lose them — nothing is written
                throw new IOException(
                    $"~/.claude/settings.json of '{distro.User}' in '{distro.Name}': the top level or \"env\" is not a JSON object — fix it by hand, the Claude files of the distro are left untouched");
            }

            if (!read.Python3Present)
            {
                throw new IOException(
                    $"python3 is not installed in '{distro.Name}' — the boot-time proxy refresh script needs it; install python3 and sync again");
            }

            // the boot pass always ensures the runner file itself (cmp makes it a no-op when
            // current); the plan decides only about the preserved user command and the wsl.conf edit
            var wslConfText = bootPlan is WslBootPlan.InstallRunner or WslBootPlan.AdoptForeignCommand
                ? SetBootCommand(read.WslConfText, runnerPath)
                : read.WslConfText ?? string.Empty;
            var bootScript = BuildBootSyncScript(
                bootPlan, runnerPath, UserCommandPath(scriptPath), StartupDir(scriptPath),
                bootCommand, wslConfText);
            var bootOutput = await wsl.RunAsync(["-d", distro.Name, "-u", "root", "--", "bash", "-s"], bootScript, Encoding.UTF8, ct);
            RequireCompleted(bootOutput, $"boot layer sync in '{distro.Name}'");
            bootRunnerWritten = bootOutput.Contains("RUNNER=written", StringComparison.Ordinal);
            userCommandWritten = bootOutput.Contains("USERCMD=written", StringComparison.Ordinal);
            wslConfWritten = bootOutput.Contains("WSLCONF=written", StringComparison.Ordinal);
            bootBackups = bootOutput.Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.StartsWith("BACKUP_", StringComparison.Ordinal))
                .Select(l => l[(l.IndexOf('=') + 1)..].Trim())
                .ToList();

            // an older boot script created ~/.claude as root: the user-side write below could neither
            // back up nor replace settings.json there, so a root step hands the directory back first
            var ownerOutput = await wsl.RunAsync(
                ["-d", distro.Name, "-u", "root", "--", "bash", "-s"], BuildClaudeDirOwnerScript(distro.User), Encoding.UTF8, ct);
            RequireCompleted(ownerOutput, $"~/.claude ownership check in '{distro.Name}'");
            claudeDirChowned = ownerOutput.Contains("CLAUDEDIR=chowned", StringComparison.Ordinal);

            // distro settings.json: the maintained shape (gateway proxy env + NO_PROXY, the
            // privacy switches and the attribution keys), foreign keys are preserved; the backup
            // is made only when the content actually changes
            var root = read.SettingsRoot ?? [];
            ClaudeSettingsShape.Apply(root, proxy!, ClaudeEnvValues.BuildNoProxy(config.BypassDomains)); // checked above for the Claude pass
            var json = root.ToJsonString(SettingsJsonOptions);

            var settingsScript = NormalizeLf($$"""
                set -euo pipefail
                {{PnrBakFn}}
                umask 077
                SETTINGS="$HOME/.claude/settings.json"
                mkdir -p "$HOME/.claude" || { echo "FAILED: cannot create $HOME/.claude"; exit 1; }
                NEW=$(mktemp /tmp/.pnr-settings-XXXXXX) || { echo "FAILED: cannot write the payload to /tmp"; exit 1; }
                trap '[ -n "$NEW" ] && rm -f -- "$NEW"' EXIT
                echo '{{DistroPayload(json)}}' | base64 -d > "$NEW" || { echo "FAILED: cannot write the payload to /tmp"; exit 1; }
                if [ -f "$SETTINGS" ] && cmp -s "$NEW" "$SETTINGS"; then
                    echo SETTINGS=unchanged
                else
                    if [ -f "$SETTINGS" ]; then pnr_bak "$SETTINGS" BACKUP || { echo "FAILED: backup of $SETTINGS"; exit 1; }; fi
                    pnr_put "$NEW" "$SETTINGS" || exit 1
                    echo SETTINGS=written
                fi
                rm -f "$NEW" || true
                pnr_prune "$SETTINGS"
                echo PNR=ok
                """);
            settingsOutput = await wsl.RunAsync(["-d", distro.Name, "-u", distro.User, "--", "bash", "-s"], settingsScript, Encoding.UTF8, ct);
            RequireCompleted(settingsOutput, $"settings.json sync in '{distro.Name}'");

            // startup script: refreshes the proxy address on every distro start
            var scriptContent = BuildStartupScript(distro.User, ClaudeEnvValues.Port(config), ClaudeEnvValues.WslFixedHost(config));
            var rootScript = NormalizeLf($$"""
                set -euo pipefail
                {{PnrBakFn}}
                umask 077
                SCRIPT={{BashQuote(scriptPath)}}
                NEW=$(mktemp /tmp/.pnr-startup-XXXXXX) || { echo "FAILED: cannot write the payload to /tmp"; exit 1; }
                trap '[ -n "$NEW" ] && rm -f -- "$NEW"' EXIT
                echo '{{DistroPayload(scriptContent)}}' | base64 -d > "$NEW" || { echo "FAILED: cannot write the payload to /tmp"; exit 1; }
                mkdir -p "$(dirname "$SCRIPT")" || { echo "FAILED: cannot create $(dirname "$SCRIPT")"; exit 1; }
                if [ -f "$SCRIPT" ] && cmp -s "$NEW" "$SCRIPT"; then
                    echo SCRIPT=unchanged
                else
                    if [ -f "$SCRIPT" ]; then pnr_bak "$SCRIPT" BACKUP || { echo "FAILED: backup of $SCRIPT"; exit 1; }; fi
                    pnr_put "$NEW" "$SCRIPT" || exit 1
                    chmod 755 "$SCRIPT" || { echo "FAILED: cannot chmod $SCRIPT"; exit 1; }
                    echo SCRIPT=written
                fi
                rm -f "$NEW" || true
                pnr_prune "$SCRIPT"
                echo PNR=ok
                """);
            scriptOutput = await wsl.RunAsync(["-d", distro.Name, "-u", "root", "--", "bash", "-s"], rootScript, Encoding.UTF8, ct);
            RequireCompleted(scriptOutput, $"startup script sync in '{distro.Name}'");
        });

        // Codex proxy env: a profile.d snippet exporting the proxy to the shells Codex itself
        // starts inside the distro (see the class comment). wsl.syncCodex=false leaves the
        // file alone — the layer is then reported as off for this distro, not as a mismatch.
        var envPath = config.Wsl.ProxyEnvPath;
        var envWritten = false;
        string? envBackup = null;
        await HalfAsync(async () =>
        {
            if (config.Wsl.SyncCodex && !string.IsNullOrWhiteSpace(envPath))
            {
                var envContent = BuildCodexProxyEnvScript(
                    ClaudeEnvValues.Port(config),
                    ClaudeEnvValues.BuildNoProxy(config.BypassDomains),
                    ClaudeEnvValues.WslFixedHost(config));
                var envScript = NormalizeLf($$"""
                    set -euo pipefail
                    {{PnrBakFn}}
                    umask 077
                    ENVFILE={{BashQuote(envPath)}}
                    NEW=$(mktemp /tmp/.pnr-codexenv-XXXXXX) || { echo "FAILED: cannot write the payload to /tmp"; exit 1; }
                    trap '[ -n "$NEW" ] && rm -f -- "$NEW"' EXIT
                    echo '{{DistroPayload(envContent)}}' | base64 -d > "$NEW" || { echo "FAILED: cannot write the payload to /tmp"; exit 1; }
                    mkdir -p "$(dirname "$ENVFILE")" || { echo "FAILED: cannot create $(dirname "$ENVFILE")"; exit 1; }
                    if [ -f "$ENVFILE" ] && cmp -s "$NEW" "$ENVFILE"; then
                        echo ENVFILE=unchanged
                    else
                        if [ -f "$ENVFILE" ]; then pnr_bak "$ENVFILE" BACKUP || { echo "FAILED: backup of $ENVFILE"; exit 1; }; fi
                        pnr_put "$NEW" "$ENVFILE" || exit 1
                        chmod 644 "$ENVFILE" || { echo "FAILED: cannot chmod $ENVFILE"; exit 1; }
                        echo ENVFILE=written
                    fi
                    rm -f "$NEW" || true
                    pnr_prune "$ENVFILE"
                    echo PNR=ok
                    """);
                var envOutput = await wsl.RunAsync(["-d", distro.Name, "-u", "root", "--", "bash", "-s"], envScript, Encoding.UTF8, ct);
                RequireCompleted(envOutput, $"codex proxy env sync in '{distro.Name}'");
                envWritten = envOutput.Contains("ENVFILE=written", StringComparison.Ordinal);
                envBackup = envWritten ? FindBackupName(envOutput) : null;
            }
        });

        // Codex config.toml of the distro: the flag off and the managed-proxy block that make the
        // sandboxed command traffic go through Codex's own proxy and then the exported upstream (the
        // gateway address from the profile.d snippet). Foreign lines survive, the file belongs to
        // the distro user, and a shape the network editor cannot extend is a per-distro failure.
        var codexConfigWritten = false;
        string? codexConfigBackup = null;
        await HalfAsync(async () =>
        {
            if (config.Wsl.SyncCodex)
            {
                string updated;
                try
                {
                    updated = CodexSettingsGuard.ApplyPrivacy(CodexSettingsGuard.ApplyNetworkProxy(CodexSettingsGuard.Apply(read.CodexConfigText)));
                }
                catch (InvalidDataException ex)
                {
                    throw new IOException($"~/.codex/config.toml of '{distro.User}' in '{distro.Name}': {ex.Message}", ex);
                }

                if (!read.CodexConfigPresent || read.CodexConfigText != updated)
                {
                    var configScript = NormalizeLf($$"""
                        set -euo pipefail
                        {{PnrBakFn}}
                        umask 077
                        CFG="$HOME/.codex/config.toml"
                        mkdir -p "$HOME/.codex" || { echo "FAILED: cannot create $HOME/.codex"; exit 1; }
                        NEW=$(mktemp /tmp/.pnr-codexcfg-XXXXXX) || { echo "FAILED: cannot write the payload to /tmp"; exit 1; }
                        trap '[ -n "$NEW" ] && rm -f -- "$NEW"' EXIT
                        echo '{{DistroPayload(updated)}}' | base64 -d > "$NEW" || { echo "FAILED: cannot write the payload to /tmp"; exit 1; }
                        if [ -f "$CFG" ] && cmp -s "$NEW" "$CFG"; then
                            echo CODEXCFG=unchanged
                        else
                            if [ -f "$CFG" ]; then pnr_bak "$CFG" BACKUP || { echo "FAILED: backup of $CFG"; exit 1; }; fi
                            pnr_put "$NEW" "$CFG" || exit 1
                            chmod 600 "$CFG" || { echo "FAILED: cannot chmod $CFG"; exit 1; }
                            echo CODEXCFG=written
                        fi
                        rm -f "$NEW" || true
                        pnr_prune "$CFG"
                        echo PNR=ok
                        """);
                    var configOutput = await wsl.RunAsync(["-d", distro.Name, "-u", distro.User, "--", "bash", "-s"], configScript, Encoding.UTF8, ct);
                    RequireCompleted(configOutput, $"codex config.toml sync in '{distro.Name}'");
                    codexConfigWritten = configOutput.Contains("CODEXCFG=written", StringComparison.Ordinal);
                    codexConfigBackup = codexConfigWritten ? FindBackupName(configOutput) : null;
                }
            }
        });

        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Throw(failures[0]);
        }

        if (failures.Count > 1)
        {
            throw new IOException(string.Join("; ", failures.Select(f => f.Message)), failures[0]);
        }

        var settingsWritten = settingsOutput.Contains("SETTINGS=written", StringComparison.Ordinal);
        var scriptWritten = scriptOutput.Contains("SCRIPT=written", StringComparison.Ordinal);
        return new WslDistroSyncResult(
            distro.Name,
            Skipped: false, Reason: null, proxy,
            SettingsWritten: settingsWritten,
            SettingsBackup: settingsWritten ? FindBackupName(settingsOutput) : null,
            ScriptWritten: scriptWritten,
            ScriptBackup: scriptWritten ? FindBackupName(scriptOutput) : null,
            ProxyEnvWritten: envWritten,
            ProxyEnvBackup: envBackup,
            BootRunnerWritten: bootRunnerWritten,
            UserCommandWritten: userCommandWritten,
            WslConfWritten: wslConfWritten,
            BootBackups: bootBackups,
            ClaudeDirChowned: claudeDirChowned,
            CodexConfigWritten: codexConfigWritten,
            CodexConfigBackup: codexConfigBackup);
    }

    /// <summary>
    /// Everything this guard sends into a distro rides bash — piped to `bash -s` or embedded as
    /// a base64 payload written to a file — and a single CR breaks it (a syntax error on the
    /// first line, a "bad interpreter", a payload that never matches its file again) while
    /// wsl.exe still exits 0. Raw multiline string literals take the line endings of the source
    /// checkout, so every script and payload is normalized to LF at the boundary: the checkout's
    /// line endings must not reach the distros.
    /// </summary>
    internal static string NormalizeLf(string text) => text.Replace("\r\n", "\n").Replace("\r", "\n");

    /// <summary>
    /// A config value as one bash single-quoted word: spaces, `$`, backquotes and globs stay
    /// literal, an embedded single quote is closed, escaped and reopened ('\'').
    /// </summary>
    internal static string BashQuote(string value) => ShellQuoting.BashSingleQuote(value);

    /// <summary>The base64 payload of a file destined for inside a distro, LF-normalized.</summary>
    internal static string DistroPayload(string content) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(NormalizeLf(content)));

    /// <summary>
    /// bash failures inside the distro are invisible to wsl.exe exit codes (a CRLF checkout once
    /// killed every script on the first line with a syntax error while the sync reported success),
    /// so the scripts end with a marker line and its absence is an error carrying the output.
    /// </summary>
    private static void RequireCompleted(string output, string what)
    {
        if (output.Contains("PNR=ok", StringComparison.Ordinal))
        {
            return;
        }

        var detail = string.Join(" | ", output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));
        if (detail.Length > 400)
        {
            detail = detail[..400] + "...";
        }

        throw new IOException($"{what}: the script did not run to the end: {detail}");
    }

    private static string? FindBackupName(string output) =>
        output.Split('\n')
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith("BACKUP=", StringComparison.Ordinal)) is { } line
            ? line["BACKUP=".Length..].Trim()
            : null;

    private async Task<IReadOnlyList<string>> ListDistrosAsync(string listFlag, CancellationToken ct) =>
        await WslDistroListing.ListAsync(wsl, listFlag, ct);

    internal sealed record WslRead(
        bool ScriptPresent,
        int? ScriptPort,
        string? ScriptUser,
        bool SettingsPresent,
        string? SettingsProxy,
        JsonObject? SettingsRoot,
        bool ProxyEnvPresent = false,
        int? ProxyEnvPort = null,
        string? WslConfText = null,
        WslBootRunnerState BootRunner = WslBootRunnerState.Missing,
        string? ScriptHost = null,
        string? ProxyEnvHost = null,
        bool SettingsNotObject = false,
        string? ProxyEnvNoProxy = null,
        bool CodexConfigPresent = false,
        string? CodexConfigText = null,
        bool Python3Present = true);

    /// <summary>What a distro in sync carries, from the config.</summary>
    private sealed record WslExpected(
        int Port,
        string? Host,
        string? Proxy,
        string NoProxy,
        string User,
        string RunnerPath,
        bool ClaudeExpected,
        bool ProxyEnvExpected,
        bool ProxyEnvFileExpected);

    /// <summary>A string value of the "env" object of the distro settings.json; null — absent.</summary>
    private static string? SettingsEnv(WslRead read, string name) =>
        (read.SettingsRoot?["env"] as JsonObject)?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>The [boot] command of wsl.conf runs our marked runner (the state the sync leaves).</summary>
    private static bool BootWired(WslRead read, string runnerPath) =>
        PlanBootLayer(runnerPath, ExtractBootCommand(read.WslConfText), read.BootRunner) == WslBootPlan.AlreadyOurs;

    /// <summary>One trip into the distro for all state (root: sees both /etc and home).</summary>
    private async Task<WslRead> ReadInsideAsync(WslDistroConfig distro, CancellationToken ct)
    {
        var scriptPath = config.Wsl.StartupScriptPath;
        var envPath = config.Wsl.ProxyEnvPath;
        // the user's real home (root, or one outside /home), not /home/<user>: the sync writes
        // through $HOME as that user, so the read has to look at the same file
        const string settingsPath = "\"$PNR_HOME/.claude/settings.json\"";
        const string codexConfigPath = "\"$PNR_HOME/.codex/config.toml\"";
        var runnerPath = BootRunnerPath(scriptPath);

        // An empty path would make `[ -f  ]` true and `grep -E …` with no file read the rest of
        // the probe script from stdin, so a block exists only for a configured path; the paths
        // are single-quoted words, so a path with spaces stays one argument.
        var scriptProbe = string.IsNullOrWhiteSpace(scriptPath)
            ? "echo SCRIPT=missing"
            : $"""
            if [ -f {BashQuote(scriptPath)} ]; then
                echo SCRIPT=present
                grep -E '^PORT=' {BashQuote(scriptPath)} 2>/dev/null || true
                grep -E '^PNR_PROXY_HOST=' {BashQuote(scriptPath)} 2>/dev/null || true
                grep -E '^USER_NAME=' {BashQuote(scriptPath)} 2>/dev/null || true
            else
                echo SCRIPT=missing
            fi
            """;
        var envProbe = string.IsNullOrWhiteSpace(envPath)
            ? "echo PROXYENV=missing"
            : $"""
            if [ -f {BashQuote(envPath)} ]; then
                echo PROXYENV=present
                grep -E '^PNR_CODEX_PROXY_PORT=' {BashQuote(envPath)} 2>/dev/null || true
                grep -E '^PNR_CODEX_PROXY_HOST=' {BashQuote(envPath)} 2>/dev/null || true
                grep -E '^[[:space:]]*export NO_PROXY=' {BashQuote(envPath)} 2>/dev/null | head -n 1 || true
            else
                echo PROXYENV=missing
            fi
            """;
        var probe = NormalizeLf($"""
            PNR_HOME=$(getent passwd {BashQuote(distro.User)} | cut -d: -f6)
            [ -n "$PNR_HOME" ] || PNR_HOME={BashQuote("/home/" + distro.User)}
            if command -v python3 >/dev/null 2>&1; then echo PYTHON3=present; else echo PYTHON3=missing; fi
            {scriptProbe}
            {envProbe}
            if [ -f {BashQuote(runnerPath)} ]; then
                if grep -q '{BootRunnerMarker}' {BashQuote(runnerPath)} 2>/dev/null; then
                    echo RUNNER=ours
                else
                    echo RUNNER=foreign
                fi
            else
                echo RUNNER=missing
            fi
            if [ -f /etc/wsl.conf ]; then
                echo WSLCONF=present
                echo WSLCONF=base64
                base64 < /etc/wsl.conf | tr -d '\n'
                echo
                echo WSLCONF=END
            else
                echo WSLCONF=missing
            fi
            if [ -f {settingsPath} ]; then
                echo SETTINGS=present
                echo SETTINGS=base64
                base64 < {settingsPath} | tr -d '\n'
                echo
                echo SETTINGS=END
            else
                echo SETTINGS=missing
            fi
            if [ -f {codexConfigPath} ]; then
                echo CODEXCFG=present
                echo CODEXCFG=base64
                base64 < {codexConfigPath} | tr -d '\n'
                echo
                echo CODEXCFG=END
            else
                echo CODEXCFG=missing
            fi
            echo PNR=ok
            """);
        var output = await wsl.RunAsync(["-d", distro.Name, "-u", "root", "--", "bash", "-s"], probe, Encoding.UTF8, ct);
        RequireCompleted(output, $"state read of '{distro.Name}'");
        return ParseRead(output);
    }

    internal static WslRead ParseRead(string output)
    {
        bool scriptPresent = false, settingsFilePresent = false, proxyEnvPresent = false;
        int? port = null, proxyEnvPort = null;
        string? user = null, proxy = null, wslConf = null, scriptHost = null, proxyEnvHost = null, proxyEnvNoProxy = null;
        var bootRunner = WslBootRunnerState.Missing;
        JsonObject? root = null;
        var settingsNotObject = false;
        bool codexConfigPresent = false;
        string? codexConfig = null;
        var python3Present = true;

        var lines = output.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            switch (line)
            {
                case "SCRIPT=present":
                    scriptPresent = true;
                    break;
                case "SCRIPT=missing":
                    scriptPresent = false;
                    break;
                case "PROXYENV=present":
                    proxyEnvPresent = true;
                    break;
                case "PROXYENV=missing":
                    proxyEnvPresent = false;
                    break;
                case "PYTHON3=present":
                    python3Present = true;
                    break;
                case "PYTHON3=missing":
                    python3Present = false;
                    break;
                case "RUNNER=ours":
                    bootRunner = WslBootRunnerState.Ours;
                    break;
                case "RUNNER=foreign":
                    bootRunner = WslBootRunnerState.Foreign;
                    break;
                case "RUNNER=missing":
                    bootRunner = WslBootRunnerState.Missing;
                    break;
                case "WSLCONF=present":
                    // wsl.conf body — up to the WSLCONF=END line (or the end of the output). The
                    // base64 line keeps file content from forging the marker; the plain form is
                    // kept for already-canned test outputs.
                    var confEnd = Array.IndexOf(lines, "WSLCONF=END", i + 1);
                    var confBody = lines[(i + 1)..(confEnd > 0 ? confEnd : lines.Length)];
                    var confBase64 = confBody.Length > 0 && confBody[0].TrimEnd('\r') == "WSLCONF=base64";
                    wslConf = confBase64
                        ? Encoding.UTF8.GetString(Convert.FromBase64String(string.Concat(confBody[1..]).Trim()))
                        : string.Join('\n', confBody);
                    i = confEnd > 0 ? confEnd : lines.Length;
                    break;
                case "WSLCONF=missing":
                    wslConf = null;
                    break;
                case "SETTINGS=present":
                    settingsFilePresent = true;
                    // settings.json body — up to the SETTINGS=END line (or the end of the output)
                    var end = Array.IndexOf(lines, "SETTINGS=END", i + 1);
                    var settingsBody = lines[(i + 1)..(end > 0 ? end : lines.Length)];
                    var settingsBase64 = settingsBody.Length > 0 && settingsBody[0].TrimEnd('\r') == "SETTINGS=base64";
                    var rawJson = settingsBase64
                        ? Encoding.UTF8.GetString(Convert.FromBase64String(string.Concat(settingsBody[1..]).Trim()))
                        : string.Join('\n', settingsBody);
                    // a UTF-8 BOM (an editor on the Windows side) survives the probe and Trim, and
                    // the JSON parser refuses it — the boot script reads the same file as utf-8-sig
                    var jsonText = rawJson.Trim().TrimStart('\uFEFF').Trim();
                    if (jsonText.Length > 0)
                    {
                        root = JsonNode.Parse(jsonText) as JsonObject;
                        // a root or an "env" that is not an object: the sync refuses, like the boot script
                        settingsNotObject = root is null || (root.ContainsKey("env") && root["env"] is not JsonObject);
                        // a wrong JSON type (a number/bool/object) reads as absent, like any
                        // other wrong value: the sync rewrites the key instead of failing the read
                        proxy = ClaudeSettingsShape.Text((root?["env"] as JsonObject)?["HTTPS_PROXY"]);
                    }

                    i = end > 0 ? end : lines.Length;
                    break;
                case "SETTINGS=missing":
                    settingsFilePresent = false;
                    break;
                case "CODEXCFG=present":
                    codexConfigPresent = true;
                    // config.toml body — up to the CODEXCFG=END line (or the end of the output);
                    // a BOM from an editor on the Windows side is not TOML
                    var cfgEnd = Array.IndexOf(lines, "CODEXCFG=END", i + 1);
                    var cfgBody = lines[(i + 1)..(cfgEnd > 0 ? cfgEnd : lines.Length)];
                    var cfgBase64 = cfgBody.Length > 0 && cfgBody[0].TrimEnd('\r') == "CODEXCFG=base64";
                    if (cfgBase64)
                    {
                        codexConfig = Encoding.UTF8.GetString(Convert.FromBase64String(string.Concat(cfgBody[1..]).Trim()))
                            .TrimStart('\uFEFF');
                    }
                    else
                    {
                        codexConfig = string.Join('\n', cfgBody).TrimStart('\uFEFF');
                        // the plain probe lines lose the file's final newline; config.toml is
                        // written with one and Apply keeps it, so reconstruct it here
                        if (codexConfig.Length > 0)
                        {
                            codexConfig += "\n";
                        }
                    }

                    i = cfgEnd > 0 ? cfgEnd : lines.Length;
                    break;
                case "CODEXCFG=missing":
                    codexConfigPresent = false;
                    break;
                default:
                    if (line.StartsWith("PORT=", StringComparison.Ordinal)
                        && int.TryParse(line["PORT=".Length..], out var parsed))
                    {
                        port = parsed;
                    }
                    else if (line.StartsWith("PNR_CODEX_PROXY_PORT=", StringComparison.Ordinal)
                             && int.TryParse(line["PNR_CODEX_PROXY_PORT=".Length..], out var envPort))
                    {
                        proxyEnvPort = envPort;
                    }
                    else if (line.StartsWith("PNR_CODEX_PROXY_HOST=", StringComparison.Ordinal))
                    {
                        proxyEnvHost = line["PNR_CODEX_PROXY_HOST=".Length..].Trim().Trim('\'', '"');
                    }
                    else if (line.TrimStart().StartsWith("export NO_PROXY=", StringComparison.Ordinal))
                    {
                        proxyEnvNoProxy = UnquoteShellWord(line.TrimStart()["export NO_PROXY=".Length..].Trim());
                    }
                    else if (line.StartsWith("PNR_PROXY_HOST=", StringComparison.Ordinal))
                    {
                        scriptHost = line["PNR_PROXY_HOST=".Length..].Trim().Trim('\'', '"');
                    }
                    else if (line.StartsWith("USER_NAME=", StringComparison.Ordinal))
                    {
                        // a single-quoted word, an embedded quote written as '\''
                        user = line["USER_NAME=".Length..].Trim().Trim('\'', '"').Replace("'\\''", "'");
                    }

                    break;
            }
        }

        return new WslRead(scriptPresent, port, user, settingsFilePresent, proxy, root, proxyEnvPresent, proxyEnvPort, wslConf, bootRunner, scriptHost, proxyEnvHost, settingsNotObject, proxyEnvNoProxy, codexConfigPresent, codexConfig, python3Present);
    }

    /// <summary>One shell word back to its text: '…' (an embedded quote written as '\'') or "…".</summary>
    internal static string UnquoteShellWord(string word)
    {
        if (word.Length >= 2 && word[0] == '\'' && word[^1] == '\'')
        {
            return word[1..^1].Replace("'\\''", "'");
        }

        return word.Length >= 2 && word[0] == '"' && word[^1] == '"' ? word[1..^1] : word;
    }

    /// <summary>
    /// The Codex proxy env layer: a profile snippet that exports the application proxy to the
    /// shells Codex itself starts inside the distro and to nothing else. Markers: the desktop app
    /// always passes CODEX_HOME into the distro for its own processes, and the codex command name
    /// catches a launch started by hand from such a shell. Ordinary shells, apt, pip and git keep
    /// the direct route. The host address is recomputed at every shell start: 127.0.0.1 inside the
    /// distro is the distro itself, and the WSL NAT address changes with every WSL restart, so a
    /// baked address would rot. The port is baked at sync time (PNR_CODEX_PROXY_PORT — the line
    /// `pnr guard status` reads back). Besides exporting the variables, the snippet rewrites
    /// "$CODEX_HOME/.env" to the gateway address when it exists: the Codex core loads that file
    /// over the inherited environment (see CodexEnvFile), so the exports alone would be overridden
    /// by the loopback form the Windows side keeps there. The Windows launcher refreshes the file
    /// back before every launch.
    /// </summary>
    internal static string BuildCodexProxyEnvScript(int port, string noProxy, string? fixedHost = null) => NormalizeLf($$"""
        # Managed by PrivateNetRouting (wsl.proxyEnvPath) — do not edit by hand.
        # Exports the application's forward proxy to the Codex CLI running inside this distro:
        # the desktop app passes CODEX_HOME into the distro for its own processes (the marker),
        # the codex command name is the fallback. Everything else — ordinary shells, apt, pip,
        # git — keeps the direct route.
        {{BashUrlHostFn}}
        PNR_CODEX_PROXY_PORT={{port}}
        {{(fixedHost is null ? "" : $"PNR_CODEX_PROXY_HOST='{fixedHost}'")}}
        _pnr_codex_shell=0
        if [ -n "${CODEX_HOME:-}" ]; then
            _pnr_codex_shell=1
        fi
        case "${BASH_EXECUTION_STRING:-}" in
            *codex*|*Codex*) _pnr_codex_shell=1 ;;
        esac
        if [ "$_pnr_codex_shell" = "1" ]; then
            _pnr_host_ip="${PNR_CODEX_PROXY_HOST:-}"
            if [ -z "$_pnr_host_ip" ]; then
                _pnr_host_ip=$(ip route show default 2>/dev/null | awk '{print $3; exit}')
            fi
            if [ -n "$_pnr_host_ip" ]; then
                _pnr_url_host=$(pnr_url_host "$_pnr_host_ip")
                export HTTP_PROXY="http://$_pnr_url_host:$PNR_CODEX_PROXY_PORT"
                export HTTPS_PROXY="$HTTP_PROXY"
                export ALL_PROXY="$HTTP_PROXY"
                export NODE_USE_ENV_PROXY=1
                export NO_PROXY={{BashQuote(noProxy)}}
                _pnr_env="$CODEX_HOME/.env"
                # a .env written on the Windows side may carry CRLF: the check ignores the CR, and
                # the rewrite leaves LF lines (otherwise every login shell would rewrite it again)
                if [ -f "$_pnr_env" ] && ! tr -d '\r' < "$_pnr_env" | grep -qxF "HTTP_PROXY=$HTTP_PROXY"; then
                    _pnr_dst=$(readlink -f "$_pnr_env" 2>/dev/null)
                    [ -n "$_pnr_dst" ] || _pnr_dst="$_pnr_env"
                    _pnr_tmp=$(mktemp "${_pnr_dst}.pnr-XXXXXX")
                    awk -v _proxy="$HTTP_PROXY" -v _no_proxy="$NO_PROXY" '
                        BEGIN { _h=0; _s=0; _a=0; _n=0; _x=0 }
                        { sub(/\r$/, "") }
                        /^[ \t]*(export[ \t]+)?HTTP_PROXY[ \t]*=/  { print "HTTP_PROXY=" _proxy;  _h=1; next }
                        /^[ \t]*(export[ \t]+)?HTTPS_PROXY[ \t]*=/ { print "HTTPS_PROXY=" _proxy; _s=1; next }
                        /^[ \t]*(export[ \t]+)?ALL_PROXY[ \t]*=/   { print "ALL_PROXY=" _proxy;   _a=1; next }
                        /^[ \t]*(export[ \t]+)?NO_PROXY[ \t]*=/    { print "NO_PROXY=" _no_proxy; _n=1; next }
                        /^[ \t]*(export[ \t]+)?NODE_USE_ENV_PROXY[ \t]*=/ { print "NODE_USE_ENV_PROXY=1"; _x=1; next }
                        { print }
                        END {
                            if (!_h) print "HTTP_PROXY=" _proxy
                            if (!_s) print "HTTPS_PROXY=" _proxy
                            if (!_a) print "ALL_PROXY=" _proxy
                            if (!_n) print "NO_PROXY=" _no_proxy
                            if (!_x) print "NODE_USE_ENV_PROXY=1"
                        }' "$_pnr_dst" > "$_pnr_tmp" && [ -s "$_pnr_tmp" ] && {
                        # two shells starting at once must not tear the file: the new content
                        # replaces it in one rename (the mode kept); a rename the filesystem
                        # refuses falls back to the in-place write
                        chmod --reference="$_pnr_dst" "$_pnr_tmp" 2>/dev/null
                        mv -f "$_pnr_tmp" "$_pnr_dst" 2>/dev/null || cat "$_pnr_tmp" > "$_pnr_dst"
                    }
                    rm -f "$_pnr_tmp"
                fi
                unset _pnr_env _pnr_dst _pnr_tmp _pnr_url_host
            fi
            unset _pnr_host_ip
        fi
        unset _pnr_codex_shell
        """);

    /// <summary>Marker line inside the boot runner by which the sync recognizes its own file.</summary>
    internal const string BootRunnerMarker = "PNR-BOOT-RUNNER";

    /// <summary>
    /// The boot runner next to the startup directory: /etc/wsl.d/startup/10-….sh →
    /// /etc/wsl.d/startup.sh. Manual string work: the paths are Linux-side and
    /// System.IO.Path would rewrite the separators on Windows.
    /// </summary>
    internal static string BootRunnerPath(string startupScriptPath)
    {
        var startupDir = StartupDir(startupScriptPath);
        var rootEnd = startupDir.LastIndexOf('/');
        return (rootEnd > 0 ? startupDir[..rootEnd] : "/etc") + "/startup.sh";
    }

    /// <summary>
    /// The runner executes every script of the startup directory as root at each distro start, so
    /// the directory must be a dedicated one: …/<parent>/startup/<script>. A script path such as
    /// /usr/local/bin/x.sh would make /usr/local/bin the startup directory and run everything in it.
    /// </summary>
    internal static bool IsDedicatedStartupScriptPath(string startupScriptPath)
    {
        var parts = startupScriptPath.Trim().Split('/');
        return startupScriptPath.StartsWith('/')
            && parts.Length >= 4
            && parts[^2] == "startup"
            && parts[^1].Length > 0;
    }

    private const string UserCommandName = "00-user-boot-command.sh";

    /// <summary>The preserved foreign [boot] command, as the first script of the startup directory.</summary>
    internal static string UserCommandPath(string startupScriptPath) =>
        StartupDir(startupScriptPath) + "/" + UserCommandName;

    private static string StartupDir(string startupScriptPath)
    {
        var script = startupScriptPath.TrimEnd('/');
        var dirEnd = script.LastIndexOf('/');
        return dirEnd > 0 ? script[..dirEnd] : "/etc/wsl.d/startup";
    }

    /// <summary>
    /// Value of the [boot] command key as WSL reads it (see UnescapeWslConfValue); null when
    /// the section, the key or the value is missing or empty. Other sections and comment lines
    /// are ignored.
    /// </summary>
    internal static string? ExtractBootCommand(string? wslConfText)
    {
        if (string.IsNullOrEmpty(wslConfText))
        {
            return null;
        }

        var inBoot = false;
        foreach (var raw in wslConfText.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
            {
                continue;
            }

            if (line.StartsWith('['))
            {
                inBoot = line.Equals("[boot]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inBoot)
            {
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0 || !line[..eq].Trim().Equals("command", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = UnescapeWslConfValue(line[(eq + 1)..].Trim()).Trim();
            return value.Length == 0 ? null : value;
        }

        return null;
    }

    /// <summary>
    /// A wsl.conf value the way WSL parses it: the escapes `\\`, `\"`, `\n`, `\t`, `\b` are
    /// decoded (any other backslash is literal), an unescaped double quote toggles quoting and
    /// is dropped, `#` outside quotes starts a comment; single quotes are ordinary characters.
    /// </summary>
    private static string UnescapeWslConfValue(string raw)
    {
        var value = new StringBuilder(raw.Length);
        var quoted = false;
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c == '\\' && i + 1 < raw.Length)
            {
                char? decoded = raw[i + 1] switch
                {
                    '\\' => '\\',
                    '"' => '"',
                    'n' => '\n',
                    't' => '\t',
                    'b' => '\b',
                    _ => null,
                };
                if (decoded is not null)
                {
                    value.Append(decoded.Value);
                    i++;
                    continue;
                }
            }

            if (c == '"')
            {
                quoted = !quoted;
                continue;
            }

            if (c == '#' && !quoted)
            {
                break;
            }

            value.Append(c);
        }

        return value.ToString();
    }

    /// <summary>
    /// Surgical edit: only the [boot] command line changes (normalized to command="…"),
    /// every other line survives byte for byte; a missing key is inserted after [boot],
    /// a missing section is appended, a missing file is created.
    /// </summary>
    internal static string SetBootCommand(string? original, string command)
    {
        var escaped = command
            .Replace("\\", "\\\\", StringComparison.Ordinal) // first: the other escapes add backslashes
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal)
            .Replace("\b", "\\b", StringComparison.Ordinal);
        var line = $"command=\"{escaped}\"";
        if (string.IsNullOrEmpty(original))
        {
            return $"[boot]\n{line}\n";
        }

        var lines = original.Split('\n').ToList();
        var boot = lines.FindIndex(l => l.Trim().Equals("[boot]", StringComparison.OrdinalIgnoreCase));
        if (boot < 0)
        {
            var head = original.EndsWith("\n") ? original : original + "\n";
            return $"{head}\n[boot]\n{line}\n";
        }

        var sectionEnd = lines.FindIndex(boot + 1, l => l.TrimStart().StartsWith('['));
        if (sectionEnd < 0)
        {
            sectionEnd = lines.Count;
        }

        for (var i = boot + 1; i < sectionEnd; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith(';'))
            {
                continue;
            }

            var eq = trimmed.IndexOf('=');
            if (eq <= 0 || !trimmed[..eq].Trim().Equals("command", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            lines[i] = line;
            return string.Join('\n', lines);
        }

        lines.Insert(boot + 1, line);
        return string.Join('\n', lines);
    }

    /// <summary>The boot-layer plan for one distro from the state read inside it.</summary>
    internal static WslBootPlan PlanBootLayer(string runnerPath, string? bootCommand, WslBootRunnerState runnerState)
    {
        // A command that executes the runner (`runnerPath`, through `bash`/`sh` with options or
        // `exec`, with redirection/backgrounding or as one command of a compound line) already
        // runs it: adopting it would preserve it as 00-user-boot-command.sh, which the runner
        // executes first — it would call the runner again at every boot, endlessly. Such a
        // command is left exactly as the owner wrote it. A mere mention (`echo runnerPath`,
        // `rm -f runnerPath`, `runnerPath.disabled`) is not execution and is adopted as foreign.
        if (bootCommand is not null && CommandRunsRunner(bootCommand, runnerPath))
        {
            return runnerState == WslBootRunnerState.Ours ? WslBootPlan.AlreadyOurs : WslBootPlan.TakeoverRunner;
        }

        return string.IsNullOrWhiteSpace(bootCommand) ? WslBootPlan.InstallRunner : WslBootPlan.AdoptForeignCommand;
    }

    private static bool CommandRunsRunner(string command, string runnerPath) =>
        SplitShellSegments(command).Any(segment => SegmentRunsRunner(ShellWords(segment), runnerPath));

    private static bool SegmentRunsRunner(List<string> words, string runnerPath)
    {
        var i = 0;
        if (i < words.Count && words[i] == "exec")
        {
            i++;
            while (i < words.Count && words[i].StartsWith('-'))
            {
                i += words[i] == "-a" ? 2 : 1; // `exec -a name` takes a value
            }
        }

        if (i < words.Count && words[i][(words[i].LastIndexOf('/') + 1)..] is "bash" or "sh")
        {
            i++;
            while (i < words.Count && words[i].Length > 1 && words[i][0] is '-' or '+')
            {
                var option = words[i++];
                if (option == "--")
                {
                    break;
                }

                if (option.StartsWith("--", StringComparison.Ordinal))
                {
                    if (option is "--rcfile" or "--init-file")
                    {
                        i++;
                    }

                    continue;
                }

                // -c takes a command string, -s reads stdin, -n only checks the syntax:
                // none of them runs the script named next
                if (option[0] == '-' && option.AsSpan(1).IndexOfAny('c', 's', 'n') >= 0)
                {
                    return false;
                }

                if (option[^1] is 'o' or 'O')
                {
                    i++; // `-o pipefail`, `-eO extglob`
                }
            }
        }

        return i < words.Count && string.Equals(words[i], runnerPath, StringComparison.Ordinal);
    }

    private static IEnumerable<string> SplitShellSegments(string command)
    {
        var quote = '\0';
        var start = 0;
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                continue;
            }

            if (c is ';' or '\n')
            {
                yield return command[start..i];
                start = i + 1;
                continue;
            }

            if ((c is '&' or '|') && i + 1 < command.Length && command[i + 1] == c)
            {
                yield return command[start..i];
                i++;
                start = i + 1;
                continue;
            }

            // a lone `&` backgrounds and separates; in `>&`, `<&`, `&>` it is a redirection
            if (c == '|'
                || (c == '&'
                    && (i == 0 || command[i - 1] is not ('>' or '<'))
                    && (i + 1 >= command.Length || command[i + 1] != '>')))
            {
                yield return command[start..i];
                start = i + 1;
            }
        }

        if (start <= command.Length)
        {
            yield return command[start..];
        }
    }

    private static List<string> ShellWords(string segment)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        var quote = '\0';
        foreach (var c in segment)
        {
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c is '\'' or '"')
            {
                quote = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    words.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
        {
            words.Add(current.ToString());
        }

        return words;
    }

    /// <summary>
    /// The boot runner the [boot] command of /etc/wsl.conf points at: it executes every
    /// executable script of the startup directory in name order (00-… first). Semantics of
    /// the hand-written wrapper of the pre-application scheme it replaces: the same boot
    /// log, one failing script does not stop the rest. The marker line is what the sync
    /// recognizes its own file by.
    /// </summary>
    internal static string BuildBootRunner(string startupDir) => NormalizeLf($$"""
        #!/bin/bash
        # {{BootRunnerMarker}}: managed by PrivateNetRouting (wsl) — do not edit by hand.
        # Runs at WSL start (the [boot] command of /etc/wsl.conf points here) and executes
        # every executable script of {{startupDir}} in name order (00-… first).
        # Logs to /var/log/wsl-boot.log; one failing script does not stop the rest unless
        # FAIL_FAST=true is set in the environment. The owner's preserved [boot] command runs in
        # the background, as WSL ran it: nothing waits for it, FAIL_FAST does not apply to it.
        USER_COMMAND={{BashQuote(UserCommandName)}}
        LOG_FILE="/var/log/wsl-boot.log"
        SCRIPT_DIR={{BashQuote(startupDir)}}
        FAIL_FAST="${FAIL_FAST:-false}"

        export PATH="/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"

        log() { echo "[$(date '+%Y-%m-%d %H:%M:%S')] $1" >> "$LOG_FILE"; }

        # A startup script that calls this runner again would loop at every boot.
        if [ -n "${PNR_BOOT_RUNNER_ACTIVE:-}" ]; then
            log "[SKIP] the runner is already running, not starting it again"
            exit 0
        fi
        export PNR_BOOT_RUNNER_ACTIVE=1

        run_script() {
            if "$1" >> "$LOG_FILE" 2>&1; then
                log "[OK] $2"
            else
                log "[FAIL] $2 (exit $?)"
                return 1
            fi
        }

        [ -d "$SCRIPT_DIR" ] || mkdir -p "$SCRIPT_DIR"
        log "=== [START] WSL boot sequence (PrivateNetRouting runner) ==="

        shopt -s nullglob
        files=("$SCRIPT_DIR"/*)
        shopt -u nullglob

        for script in "${files[@]}"; do
            [ -f "$script" ] || continue
            name=$(basename "$script")
            case "$name" in
                *.pnr-bak-*|*.bak-*)
                    log "[SKIP] $name - backup, not a startup script"
                    continue
                    ;;
            esac
            if [ ! -x "$script" ]; then
                log "[SKIP] $name - not executable"
                continue
            fi
            log "--- [EXEC] $name ---"
            if [ "$name" = "$USER_COMMAND" ]; then
                ( trap '' HUP; run_script "$script" "$name" ) < /dev/null &
                continue
            fi
            if ! run_script "$script" "$name" && [ "$FAIL_FAST" = "true" ]; then
                log "[ABORT] FAIL_FAST is on, stopping the sequence"
                exit 1
            fi
        done

        log "=== [DONE] WSL boot sequence ==="
        """);

    /// <summary>The foreign [boot] command preserved as a script (the 00- name keeps it first).</summary>
    internal static string BuildUserCommandScript(string command) => NormalizeLf($$"""
        #!/bin/bash
        # The [boot] command previously written in /etc/wsl.conf, preserved by
        # PrivateNetRouting when its boot runner took over the wsl.conf entry.
        # The 00- name keeps it ahead of the other startup scripts.
        {{command}}
        """);

    /// <summary>
    /// One root pass for the whole boot layer: the runner (all plans), the preserved
    /// foreign command (adoption only) and the wsl.conf edit (when the command must
    /// change). Every block is the usual idempotent write: compare, backup, replace.
    /// </summary>
    private static string BuildBootSyncScript(
        WslBootPlan plan,
        string runnerPath,
        string userCommandPath,
        string startupDir,
        string? userCommand,
        string wslConfText)
    {
        var sb = new StringBuilder();
        sb.Append($$"""
            set -euo pipefail
            {{PnrBakFn}}
            umask 077
            RUNNER={{BashQuote(runnerPath)}}
            NEW=$(mktemp /tmp/.pnr-runner-XXXXXX) || { echo "FAILED: cannot write the payload to /tmp"; exit 1; }
            trap '[ -n "$NEW" ] && rm -f -- "$NEW"' EXIT
            echo '{{DistroPayload(BuildBootRunner(startupDir))}}' | base64 -d > "$NEW" || { echo "FAILED: cannot write the payload to /tmp"; exit 1; }
            mkdir -p "$(dirname "$RUNNER")" || { echo "FAILED: cannot create $(dirname "$RUNNER")"; exit 1; }
            if [ -f "$RUNNER" ] && cmp -s "$NEW" "$RUNNER"; then
                echo RUNNER=unchanged
            else
                if [ -f "$RUNNER" ]; then pnr_bak "$RUNNER" BACKUP_RUNNER || { echo "FAILED: backup of $RUNNER"; exit 1; }; fi
                pnr_put "$NEW" "$RUNNER" || exit 1
                chmod 755 "$RUNNER" || { echo "FAILED: cannot chmod $RUNNER"; exit 1; }
                echo RUNNER=written
            fi
            rm -f "$NEW" || true
            pnr_prune "$RUNNER"

            """);

        if (plan == WslBootPlan.AdoptForeignCommand && !string.IsNullOrWhiteSpace(userCommand))
        {
            sb.Append($$"""
                USERCMD={{BashQuote(userCommandPath)}}
                NEW=$(mktemp /tmp/.pnr-usercmd-XXXXXX) || { echo "FAILED: cannot write the payload to /tmp"; exit 1; }
                trap '[ -n "$NEW" ] && rm -f -- "$NEW"' EXIT
                echo '{{DistroPayload(BuildUserCommandScript(userCommand))}}' | base64 -d > "$NEW" || { echo "FAILED: cannot write the payload to /tmp"; exit 1; }
                mkdir -p "$(dirname "$USERCMD")" || { echo "FAILED: cannot create $(dirname "$USERCMD")"; exit 1; }
                if [ -f "$USERCMD" ] && cmp -s "$NEW" "$USERCMD"; then
                    echo USERCMD=unchanged
                else
                    if [ -f "$USERCMD" ]; then pnr_bak "$USERCMD" BACKUP_USERCMD || { echo "FAILED: backup of $USERCMD"; exit 1; }; fi
                    pnr_put "$NEW" "$USERCMD" || exit 1
                    chmod 755 "$USERCMD" || { echo "FAILED: cannot chmod $USERCMD"; exit 1; }
                    echo USERCMD=written
                fi
                rm -f "$NEW" || true
                pnr_prune "$USERCMD"

                """);
        }

        if (plan is WslBootPlan.InstallRunner or WslBootPlan.AdoptForeignCommand)
        {
            sb.Append($$"""
                WSLCONF="/etc/wsl.conf"
                NEW=$(mktemp /tmp/.pnr-wslconf-XXXXXX) || { echo "FAILED: cannot write the payload to /tmp"; exit 1; }
                trap '[ -n "$NEW" ] && rm -f -- "$NEW"' EXIT
                echo '{{DistroPayload(wslConfText)}}' | base64 -d > "$NEW" || { echo "FAILED: cannot write the payload to /tmp"; exit 1; }
                if [ -f "$WSLCONF" ] && cmp -s "$NEW" "$WSLCONF"; then
                    echo WSLCONF=unchanged
                else
                    if [ -f "$WSLCONF" ]; then pnr_bak "$WSLCONF" BACKUP_WSLCONF || { echo "FAILED: backup of $WSLCONF"; exit 1; }; fi
                    pnr_put "$NEW" "$WSLCONF" || exit 1
                    chmod 644 "$WSLCONF" || { echo "FAILED: cannot chmod $WSLCONF"; exit 1; }
                    echo WSLCONF=written
                fi
                rm -f "$NEW" || true
                pnr_prune "/etc/wsl.conf"

                """);
        }

        sb.Append("echo PNR=ok\n");
        return NormalizeLf(sb.ToString());
    }

    /// <summary>
    /// The root step before the user-side settings.json write: a ~/.claude that belongs to root
    /// (an older boot script created it with mkdir as root) is handed back to the user with the
    /// user's primary group. Only the directory itself — its files keep their owners — and never
    /// through a symlink or for the root user. Output: CLAUDEDIR=chowned when it acted, PNR=ok.
    /// </summary>
    internal static string BuildClaudeDirOwnerScript(string user) => NormalizeLf($$"""
        set -euo pipefail
        USER_NAME={{BashQuote(user)}}
        USER_HOME=$(getent passwd "$USER_NAME" | cut -d: -f6 || true)
        [ -n "$USER_HOME" ] || USER_HOME="/home/$USER_NAME"
        {{ClaudeDirOwnerRepair("echo \"FAILED: cannot hand $USER_HOME/.claude back to $USER_NAME\"; exit 1")}}
        echo PNR=ok
        """);

    /// <summary>
    /// The repair itself, shared by the sync's root step and the boot-time startup script (both
    /// run as root with USER_NAME and USER_HOME set). <paramref name="onFailure"/> — the shell
    /// action of a failed chown: fatal for the sync step, a log line at boot (the proxy write
    /// that follows must still happen).
    /// </summary>
    internal static string ClaudeDirOwnerRepair(string onFailure) => $$"""
        if [ "$USER_NAME" != "root" ] && [ -d "$USER_HOME/.claude" ] && [ ! -L "$USER_HOME/.claude" ] &&
            [ "$(stat -c %u "$USER_HOME/.claude")" = "0" ]; then
            if chown "$USER_NAME:$(id -gn "$USER_NAME" 2>/dev/null || echo "$USER_NAME")" "$USER_HOME/.claude"; then
                echo CLAUDEDIR=chowned
            else
                {{onFailure}}
            fi
        fi
        """;

    /// <summary>Startup script text (proxy address and port come from the application config).</summary>
    internal static string BuildStartupScript(string user, int port, string? fixedHost = null)
    {
        var proxyKeys = "[" + string.Join(", ", ClaudeSettingsShape.ProxyEnvKeys.Select(key => $"'{key}'")) + "]";
        return NormalizeLf($$"""
        #!/bin/bash
        # Managed by PrivateNetRouting (wsl.startupScriptPath). Keeps the Claude Code proxy
        # env pointing at the Windows side of the WSL NAT gateway, where the application's
        # forward proxy listens. Runs from /etc/wsl.d/startup.sh at WSL start (as root);
        # safe to run by hand. Idempotent: NO_PROXY is not touched (it is synced from
        # Windows by the app), all proxy env spellings are refreshed.
        set -euo pipefail
        {{BashUrlHostFn}}
        TAG="[10-claude-proxy]"
        USER_NAME={{BashQuote(user)}}
        USER_HOME=$(getent passwd "$USER_NAME" | cut -d: -f6 || true)
        [ -n "$USER_HOME" ] || USER_HOME="/home/$USER_NAME"
        SETTINGS="$USER_HOME/.claude/settings.json"
        PORT={{port}}
        {{(fixedHost is null ? "" : $"PNR_PROXY_HOST='{fixedHost}'")}}

        # Host IP: the external upstream's own address when the application's endpoint is one
        # (PNR_PROXY_HOST above), otherwise the default gateway of the WSL NAT. resolv.conf is
        # not used: with dnsTunneling enabled it holds 10.255.255.4/254, not the host address.
        HOST_IP="${PNR_PROXY_HOST:-}"
        if [ -z "$HOST_IP" ]; then
            for i in 1 2 3 4 5; do
                HOST_IP=$(ip route show default 2>/dev/null | awk '{print $3; exit}' || true)
                [ -n "$HOST_IP" ] && break
                sleep 2
            done
        fi
        if [ -z "$HOST_IP" ]; then
            echo "$TAG default route not found - exiting without changes"
            exit 0
        fi
        # an IPv6 literal goes into the URL in brackets; /dev/tcp below takes it bare
        URL_HOST=$(pnr_url_host "$HOST_IP")
        PROXY="http://$URL_HOST:$PORT"

        # Proxy liveness does not gate the config write: the Windows chain may come up later.
        if timeout 3 bash -c "</dev/tcp/$HOST_IP/$PORT" 2>/dev/null; then
            echo "$TAG proxy $PROXY responds"
        else
            echo "$TAG proxy $PROXY not responding yet (host chain coming up?) - writing the config anyway"
        fi

        # The script runs as root: a directory created here must belong to the user (Claude
        # Code, running as the user, creates projects/, todos/ and credentials inside it), and
        # the primary group is looked up — it is not always named like the user.
        USER_GROUP=$(id -gn "$USER_NAME" 2>/dev/null || echo "$USER_NAME")
        [ -d "$USER_HOME/.claude" ] || install -d -o "$USER_NAME" -g "$USER_GROUP" -m 755 "$USER_HOME/.claude"
        # a ~/.claude an older version of this script created as root is handed back to the user
        {{ClaudeDirOwnerRepair("echo \"$TAG cannot hand $USER_HOME/.claude back to $USER_NAME\"")}}
        # An existing settings.json that cannot be parsed is never rewritten: it holds the
        # owner's permissions, hooks and model, and a boot-time writer has no way to ask.
        # The file is replaced through a temp file, so a failure never leaves it half written.
        if python3 - "$SETTINGS" "$PROXY" <<'PYEOF'
        import json, os, sys
        path, proxy = sys.argv[1], sys.argv[2]
        proxy_keys = {{proxyKeys}}
        real = os.path.realpath(path)
        data = {}
        if os.path.exists(real):
            try:
                # utf-8-sig: a BOM from a Windows editor is not a parse error
                with open(real, encoding='utf-8-sig') as f:
                    text = f.read()
                if text.strip():
                    data = json.loads(text)
                if not isinstance(data, dict) or not isinstance(data.get('env', {}), dict):
                    raise ValueError('the top level or "env" is not an object')
            except Exception as e:
                print('cannot parse %s (%s)' % (path, e))
                sys.exit(3)
        env = data.setdefault('env', {})
        for key in proxy_keys:
            env[key] = proxy
        # the pid in the name: a sync pass and a boot-script pass writing the same file at
        # once must not tear each other's temp file
        tmp = '%s.pnr-tmp.%d' % (real, os.getpid())
        with open(tmp, 'w', encoding='utf-8') as f:
            json.dump(data, f, indent=2, ensure_ascii=False)
        if os.path.exists(real):
            st = os.stat(real)
            os.chmod(tmp, st.st_mode & 0o7777)
            os.chown(tmp, st.st_uid, st.st_gid)
        os.replace(tmp, real)
        PYEOF
        then
            chown "$USER_NAME:$USER_GROUP" "$SETTINGS" 2>/dev/null || true
            echo "$TAG proxy $PROXY written to $SETTINGS"
        else
            echo "$TAG $SETTINGS left untouched - fix it by hand, the next WSL start retries"
            exit 1
        fi
        """);
    }

    internal static GuardState Aggregate(IReadOnlyList<WslDistroStatus> distros)
    {
        if (distros.Any(d => d.State == GuardState.Unknown))
        {
            return GuardState.Unknown;
        }

        if (distros.All(d => d.State == GuardState.On))
        {
            return GuardState.On;
        }

        return distros.All(d => d.State == GuardState.Off) ? GuardState.Off : GuardState.Partial;
    }

    /// <summary>
    /// One evaluation of the distro state against the expected shape: the verdict flags and the
    /// human-readable mismatches are produced together, so the status and its reason cannot drift
    /// apart when a maintained key changes.
    /// </summary>
    private sealed record WslEvaluation(
        bool PortOk,
        bool ProxyOk,
        bool ProxyEnvOk,
        bool CodexConfigOk,
        bool ClaudeKeysOk,
        IReadOnlyList<string> Mismatches)
    {
        public bool AllOk => PortOk && ProxyOk && ProxyEnvOk && CodexConfigOk && ClaudeKeysOk;

        public bool OkWithoutProxy => PortOk && ProxyEnvOk && CodexConfigOk && ClaudeKeysOk;

        public string Describe() => string.Join("; ", Mismatches);
    }

    private static WslEvaluation Evaluate(WslRead read, WslExpected expected)
    {
        var expectedProxy = expected.Proxy;
        var mismatches = new List<string>();
        var portOk = true;
        var proxyOk = true;
        var proxyEnvOk = true;
        var codexConfigOk = true;
        var claudeKeysOk = true;

        if (expected.ClaudeExpected)
        {
            portOk = read.ScriptPort == expected.Port && read.ScriptHost == expected.Host;
            if (read.ScriptPort != expected.Port)
            {
                mismatches.Add($"script PORT={read.ScriptPort ?? -1} (expected {expected.Port})");
            }

            if (read.ScriptHost != expected.Host)
            {
                mismatches.Add($"script host={read.ScriptHost ?? "<gateway>"} (expected {expected.Host ?? "<gateway>"})");
            }

            if (expectedProxy is not null)
            {
                if (read.SettingsProxy != expectedProxy)
                {
                    mismatches.Add($"settings HTTPS_PROXY={read.SettingsProxy ?? "<none>"} (expected {expectedProxy})");
                }

                var httpProxy = SettingsEnv(read, "HTTP_PROXY");
                if (httpProxy != expectedProxy)
                {
                    mismatches.Add($"settings HTTP_PROXY={httpProxy ?? "<none>"} (expected {expectedProxy})");
                }

                // the rest of the proxy env PNR maintains (all protocols, both cases, the fixed
                // switches): one line naming every key that does not carry its expected value
                if (read.SettingsRoot?["env"] is JsonObject settingsEnv)
                {
                    var stale = ClaudeSettingsShape.ProxyEnvKeys
                        .Where(key => key is not ("HTTPS_PROXY" or "HTTP_PROXY")
                            && ClaudeSettingsShape.Text(settingsEnv[key]) != expectedProxy)
                        .Concat(ClaudeSettingsShape.ProxyFixedEnv.Keys
                            .Where(key => ClaudeSettingsShape.Text(settingsEnv[key]) != ClaudeSettingsShape.ProxyFixedEnv[key]))
                        .ToList();
                    if (stale.Count > 0)
                    {
                        mismatches.Add("settings proxy env not in sync: " + string.Join(", ", stale));
                    }
                }

                proxyOk = read.SettingsProxy == expectedProxy
                    && ClaudeSettingsShape.ProxyEnvInSync(read.SettingsRoot?["env"] as JsonObject, expectedProxy, expected.NoProxy);
            }
            else
            {
                // no expected proxy to compare against: the proxy half is uncheckable here
                proxyOk = false;
                if (read.SettingsProxy is null)
                {
                    mismatches.Add("settings.json has no HTTPS_PROXY");
                }
            }

            if (read.SettingsPresent
                && ClaudeSettingsShape.NoProxyEnvKeys.Any(key => SettingsEnv(read, key) != expected.NoProxy))
            {
                mismatches.Add("settings NO_PROXY differs from the config");
            }

            // the rest of what the Claude pass maintains: NO_PROXY, the user the startup script
            // serves, python3 for the boot refresh, and the boot wiring that runs it — a missing
            // [boot] command leaves the script dead even though the file is there
            claudeKeysOk = SettingsEnv(read, "NO_PROXY") == expected.NoProxy
                && read.ScriptUser == expected.User
                && read.Python3Present
                && BootWired(read, expected.RunnerPath)
                && (read.SettingsRoot is not { } settingsRoot || ClaudeSettingsShape.DriftOf(settingsRoot).Count == 0);

            if (read.ScriptUser != expected.User)
            {
                mismatches.Add($"script USER_NAME={read.ScriptUser ?? "<none>"} (expected {expected.User})");
            }

            if (!BootWired(read, expected.RunnerPath))
            {
                mismatches.Add("the [boot] command of /etc/wsl.conf does not run the startup runner");
            }

            if (!read.Python3Present)
            {
                mismatches.Add("python3 is not installed — the boot-time proxy refresh cannot run");
            }

            if (read.SettingsRoot is { } root && ClaudeSettingsShape.DriftOf(root) is { Count: > 0 } drift)
            {
                mismatches.Add("settings.json keys not set: " + string.Join(", ", drift));
            }
        }

        if (expected.ProxyEnvExpected)
        {
            // the Codex layer inside the distro: the flag off (so the core keeps reqwest's env proxy
            // behavior and reads the exported proxy env) and the managed-proxy block that chains
            // sandboxed commands through that env
            if (expected.ProxyEnvFileExpected)
            {
                proxyEnvOk = read.ProxyEnvPresent
                    && read.ProxyEnvPort == expected.Port
                    && read.ProxyEnvHost == expected.Host
                    && read.ProxyEnvNoProxy == expected.NoProxy;
                if (!read.ProxyEnvPresent)
                {
                    mismatches.Add("codex proxy env file not found");
                }
                else if (read.ProxyEnvPort != expected.Port)
                {
                    mismatches.Add($"codex proxy env PORT={read.ProxyEnvPort?.ToString() ?? "<none>"} (expected {expected.Port})");
                }
                else if (read.ProxyEnvHost != expected.Host)
                {
                    mismatches.Add($"codex proxy env host={read.ProxyEnvHost ?? "<gateway>"} (expected {expected.Host ?? "<gateway>"})");
                }
                else if (read.ProxyEnvNoProxy != expected.NoProxy)
                {
                    mismatches.Add("codex proxy env NO_PROXY differs from the config");
                }
            }

            codexConfigOk = CodexSettingsGuard.ConfigUpToDate(read.CodexConfigText);
            if (CodexSettingsGuard.FindValue(read.CodexConfigText) != false)
            {
                mismatches.Add(CodexSettingsGuard.FindValue(read.CodexConfigText) is { } flag
                    ? $"codex config.toml sets respect_system_proxy = {flag.ToString().ToLowerInvariant()} (expected false)"
                    : "codex config.toml does not set respect_system_proxy = false");
            }

            if (CodexSettingsGuard.FindFallbackValue(read.CodexConfigText) != false)
            {
                mismatches.Add(CodexSettingsGuard.FindFallbackValue(read.CodexConfigText) is { } flag
                    ? $"codex config.toml sets system_proxy_fallback = {flag.ToString().ToLowerInvariant()} (expected false)"
                    : "codex config.toml does not set system_proxy_fallback = false");
            }

            if (!CodexSettingsGuard.NetworkProxyUpToDate(read.CodexConfigText))
            {
                mismatches.Add("codex config.toml has no network_proxy block");
            }

            if (!CodexSettingsGuard.PrivacyUpToDate(read.CodexConfigText))
            {
                mismatches.Add("codex config.toml has no analytics/feedback privacy switches or update check off");
            }
        }

        return new WslEvaluation(portOk, proxyOk, proxyEnvOk, codexConfigOk, claudeKeysOk, mismatches);
    }
}
