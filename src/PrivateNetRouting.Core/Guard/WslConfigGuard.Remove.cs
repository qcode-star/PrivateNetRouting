using System.Text;
using PrivateNetRouting.Core.Configuration;

namespace PrivateNetRouting.Core.Guard;

/// <summary>What <c>guard wsl off</c> did in one distro. Removed names what is gone, Notes what was left and why.</summary>
public sealed record WslDistroRemoveResult(
    string Distro,
    bool Skipped,
    string? Reason,
    IReadOnlyList<string> Removed,
    IReadOnlyList<string> Notes,
    bool Failed = false);

/// <summary><c>guard wsl off</c> over the configured distros; SkippedReason — nothing was looked at.</summary>
public sealed record WslRemoveResult(string? SkippedReason, IReadOnlyList<WslDistroRemoveResult> Distros);

/// <summary>
/// The reverse of the sync: the proxy entries that point at this application leave the distro
/// files, the files the application generated are deleted, and the owner's [boot] command goes
/// back into wsl.conf. Privacy and attribution keys stay. The sync flags still say which half a
/// profile owns; wsl.mode does not gate the removal — turning the layer off is often why it runs.
/// </summary>
public sealed partial class WslConfigGuard
{
    private const string StartupScriptMarker = "Managed by PrivateNetRouting (wsl.startupScriptPath)";
    private const string EnvSnippetMarker = "Managed by PrivateNetRouting (wsl.proxyEnvPath)";

    /// <summary>
    /// The header as released builds wrote it (the "guard.wsl." key names): their files stay
    /// ours until a sync rewrites them.
    /// </summary>
    private static string ReleasedMarker(string marker) => marker.Replace("(wsl.", "(guard.wsl.", StringComparison.Ordinal);

    /// <summary>The files the removal needs beyond the state read of the sync.</summary>
    private sealed record WslRemoveRead(
        bool ScriptOurs,
        bool EnvOurs,
        int OtherScripts,
        string? UserCommandScript,
        string? DotEnv,
        string? DotEnvHash);

    public async Task<WslRemoveResult> RemoveAsync(CancellationToken ct)
    {
        if (!config.Wsl.SyncClaude && !config.Wsl.SyncCodex)
        {
            return new WslRemoveResult("nothing of this profile to remove (wsl.syncClaude and wsl.syncCodex are off)", []);
        }

        if (ConfiguredDistros().Count == 0)
        {
            return new WslRemoveResult("no distros configured (wsl.distros)", []);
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
            return new WslRemoveResult($"wsl is not available: {ex.Message}", []);
        }

        var results = new List<WslDistroRemoveResult>();
        foreach (var distro in ConfiguredDistros())
        {
            if (!installed.Contains(distro.Name, StringComparer.OrdinalIgnoreCase))
            {
                results.Add(new WslDistroRemoveResult(distro.Name, true, "distro is not installed", [], []));
                continue;
            }

            if (!running.Contains(distro.Name, StringComparer.OrdinalIgnoreCase))
            {
                results.Add(new WslDistroRemoveResult(distro.Name, true, "distro is not running — start it and run the command again", [], []));
                continue;
            }

            try
            {
                results.Add(await RemoveDistroAsync(distro, ct));
            }
            catch (Exception ex) when (!IsCallerCancellation(ex, ct))
            {
                results.Add(new WslDistroRemoveResult(distro.Name, false, $"removal failed: {ex.Message}", [], [], Failed: true));
            }
        }

        return new WslRemoveResult(null, results);
    }

    private async Task<WslDistroRemoveResult> RemoveDistroAsync(WslDistroConfig distro, CancellationToken ct)
    {
        var read = await ReadInsideAsync(distro, ct);
        var extra = await ReadForRemovalAsync(distro, ct);
        var notes = new List<string>();
        var removed = new List<string>();

        // an empty file parses to no root and is not a refusal: there is nothing of ours in it
        if (config.Wsl.SyncClaude && read.SettingsNotObject)
        {
            throw new IOException("~/.claude/settings.json is not a JSON object with an object \"env\" — fix it by hand, nothing was removed");
        }

        var rootOutput = await wsl.RunAsync(
            ["-d", distro.Name, "-u", "root", "--", "bash", "-s"], BuildRemoveRootScript(read, extra, notes), Encoding.UTF8, ct);
        RequireCompleted(rootOutput, $"removal of the generated files in '{distro.Name}'");
        removed.AddRange(RemovedIn(rootOutput));

        var userScript = BuildRemoveUserScript(read, extra);
        if (userScript is not null)
        {
            var userOutput = await wsl.RunAsync(["-d", distro.Name, "-u", distro.User, "--", "bash", "-s"], userScript, Encoding.UTF8, ct);
            RequireCompleted(userOutput, $"removal of the proxy entries in '{distro.Name}'");
            foreach (var (marker, name) in new[] { ("SETTINGS", "settings.json proxy env"), ("CFG", "config.toml proxy keys"), ("DOTENV", ".env proxy env") })
            {
                if (userOutput.Contains(marker + "=written", StringComparison.Ordinal))
                {
                    removed.Add(name);
                }
            }
        }

        return new WslDistroRemoveResult(distro.Name, false, null, removed, notes);
    }

    private static IEnumerable<string> RemovedIn(string output) =>
        output.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("REMOVED=", StringComparison.Ordinal))
            .Select(line => line["REMOVED=".Length..]);

    /// <summary>The root half: wsl.conf first (a refused rewrite must leave what it points at), then the files.</summary>
    private string BuildRemoveRootScript(WslRead read, WslRemoveRead extra, List<string> notes)
    {
        var scriptPath = config.Wsl.StartupScriptPath;
        var sb = new StringBuilder();
        sb.Append($"set -euo pipefail\n{PnrBakFn}\numask 077\n");

        if (config.Wsl.SyncClaude)
        {
            if (!IsDedicatedStartupScriptPath(scriptPath))
            {
                throw new IOException($"wsl.startupScriptPath '{scriptPath}' is not inside a dedicated 'startup' directory — nothing was removed");
            }

            var runnerPath = BootRunnerPath(scriptPath);
            var userCommandPath = UserCommandPath(scriptPath);
            if (read.BootRunner == WslBootRunnerState.Ours)
            {
                var command = extra.UserCommandScript is { } script ? PreservedCommand(script) : null;
                if (extra.OtherScripts > 0)
                {
                    notes.Add($"the boot runner {runnerPath} stays: the startup directory holds other scripts it runs");
                }
                else if (extra.UserCommandScript is not null && command is null)
                {
                    notes.Add($"the boot runner {runnerPath} stays: {userCommandPath} was edited by hand, move its commands into /etc/wsl.conf yourself");
                }
                else
                {
                    var bootCommand = ExtractBootCommand(read.WslConfText);
                    if (bootCommand is not null && CommandRunsRunner(bootCommand, runnerPath))
                    {
                        var wslConf = command is null ? RemoveBootCommand(read.WslConfText!) : SetBootCommand(read.WslConfText, command);
                        sb.Append($$"""
                            WSLCONF="/etc/wsl.conf"
                            {{BuildWriteBlock("WSLCONF", "WSLCONF", "wslconf", wslConf, backupLabel: "BACKUP_WSLCONF", mode: "644", readHash: read.WslConfHash)}}

                            """);
                    }

                    sb.Append(BuildDeleteBlock(runnerPath, "boot runner"));
                    if (extra.UserCommandScript is not null)
                    {
                        if (bootCommand is not null && CommandRunsRunner(bootCommand, userCommandPath))
                        {
                            notes.Add($"{userCommandPath} stays: /etc/wsl.conf runs it");
                        }
                        else
                        {
                            sb.Append(BuildDeleteBlock(userCommandPath, "preserved boot command script"));
                        }
                    }
                }
            }

            if (extra.ScriptOurs)
            {
                sb.Append(BuildDeleteBlock(scriptPath, "startup script"));
            }
        }

        if (config.Wsl.SyncCodex && extra.EnvOurs)
        {
            sb.Append(BuildDeleteBlock(config.Wsl.ProxyEnvPath, "codex env snippet"));
        }

        sb.Append("echo PNR=ok\n");
        return NormalizeLf(sb.ToString());
    }

    /// <summary>The distro user's own files; null — nothing in them points at this application.</summary>
    private string? BuildRemoveUserScript(WslRead read, WslRemoveRead extra)
    {
        var proxy = ClaudeEnvValues.WindowsProxyUrl(config);
        var noProxy = ClaudeEnvValues.BuildNoProxy(config.BypassDomains);
        var blocks = new StringBuilder();

        if (config.Wsl.SyncClaude && read.SettingsRoot is { } root && ClaudeSettingsShape.RemoveProxy(root, proxy, noProxy))
        {
            blocks.Append($$"""
                SETTINGS="$HOME/.claude/settings.json"
                {{BuildWriteBlock("SETTINGS", "SETTINGS", "settings", root.ToJsonString(SettingsJsonOptions), directory: "\"$HOME/.claude\"", readHash: read.SettingsHash)}}

                """);
        }

        if (config.Wsl.SyncCodex && read.CodexConfigText is { } codexConfig)
        {
            var updated = CodexSettingsGuard.RemoveProxy(codexConfig);
            if (updated != codexConfig)
            {
                blocks.Append($$"""
                    CFG="$HOME/.codex/config.toml"
                    {{BuildWriteBlock("CFG", "CFG", "codexcfg", updated, mode: "600", directory: "\"$HOME/.codex\"", readHash: read.CodexConfigHash)}}

                    """);
            }
        }

        if (config.Wsl.SyncCodex && extra.DotEnv is { } dotEnv)
        {
            var updated = CodexEnvFile.Remove(dotEnv, CodexEnvFile.Values(config));
            if (updated != dotEnv)
            {
                blocks.Append($$"""
                    DOTENV="$HOME/.codex/.env"
                    {{BuildWriteBlock("DOTENV", "DOTENV", "dotenv", updated, mode: "600", directory: "\"$HOME/.codex\"", readHash: extra.DotEnvHash)}}

                    """);
            }
        }

        return blocks.Length == 0
            ? null
            : NormalizeLf($"set -euo pipefail\n{PnrBakFn}\numask 077\n{blocks}echo PNR=ok\n");
    }

    /// <summary>A generated file goes after a backup copy, like every other change the application makes.</summary>
    private static string BuildDeleteBlock(string path, string what) => NormalizeLf($$"""
        GONE={{BashQuote(path)}}
        if [ -f "$GONE" ]; then
            pnr_bak "$GONE" BACKUP || { echo "FAILED: backup of $GONE"; exit 1; }
            rm -f -- "$GONE" || { echo "FAILED: cannot remove $GONE"; exit 1; }
            echo {{BashQuote("REMOVED=" + what)}}
        fi
        pnr_prune "$GONE"

        """);

    /// <summary>The owner's one-line command inside the script the sync preserved it in; null — edited since.</summary>
    private static string? PreservedCommand(string script)
    {
        const string placeholder = "\u0001";
        var head = BuildUserCommandScript(placeholder);
        head = head[..head.IndexOf(placeholder, StringComparison.Ordinal)];
        var text = NormalizeLf(script);
        if (!text.StartsWith(head, StringComparison.Ordinal))
        {
            return null;
        }

        var command = text[head.Length..].TrimEnd('\n');
        return command.Length == 0 || command.Contains('\n') ? null : command;
    }

    /// <summary>
    /// The [boot] command line removed; a [boot] section left with nothing goes too, with the
    /// blank line that set it apart. Every other line survives byte for byte.
    /// </summary>
    internal static string RemoveBootCommand(string original)
    {
        var lines = original.Split('\n').ToList();
        var boot = lines.FindIndex(l => l.Trim().Equals("[boot]", StringComparison.OrdinalIgnoreCase));
        if (boot < 0)
        {
            return original;
        }

        var end = lines.FindIndex(boot + 1, l => l.TrimStart().StartsWith('['));
        end = end < 0 ? lines.Count : end;
        for (var i = end - 1; i > boot; i--)
        {
            var trimmed = lines[i].Trim();
            var eq = trimmed.IndexOf('=');
            if (eq > 0 && !trimmed.StartsWith('#') && !trimmed.StartsWith(';')
                && trimmed[..eq].Trim().Equals("command", StringComparison.OrdinalIgnoreCase))
            {
                lines.RemoveAt(i);
                end--;
            }
        }

        if (lines.Skip(boot + 1).Take(end - boot - 1).All(string.IsNullOrWhiteSpace))
        {
            var atEnd = end >= lines.Count;
            lines.RemoveRange(boot, end - boot);
            if (atEnd)
            {
                while (lines.Count > 0 && lines[^1].Trim().Length == 0)
                {
                    lines.RemoveAt(lines.Count - 1);
                }

                if (lines.Count > 0)
                {
                    lines.Add(""); // the final newline
                }
            }
        }

        return string.Join('\n', lines);
    }

    private async Task<WslRemoveRead> ReadForRemovalAsync(WslDistroConfig distro, CancellationToken ct)
    {
        var scriptPath = config.Wsl.StartupScriptPath;
        var envPath = config.Wsl.ProxyEnvPath;
        string Ours(string name, string path, string marker) => string.IsNullOrWhiteSpace(path)
            ? $"echo {name}=no"
            : $"if grep -qF -e {BashQuote(marker)} -e {BashQuote(ReleasedMarker(marker))} {BashQuote(path)} 2>/dev/null; then echo {name}=yes; else echo {name}=no; fi";
        string Body(string name, string path) =>
            $"if [ -f {path} ]; then echo {name}=base64; base64 < {path} | tr -d '\\n'; echo; echo {name}=END; fi";

        var startupDir = BashQuote(StartupDir(scriptPath));
        var userCommandPath = BashQuote(UserCommandPath(scriptPath));
        var probe = NormalizeLf($"""
            PNR_HOME=$(getent passwd {BashQuote(distro.User)} | cut -d: -f6)
            [ -n "$PNR_HOME" ] || PNR_HOME={BashQuote("/home/" + distro.User)}
            {Ours("SCRIPTOURS", scriptPath, StartupScriptMarker)}
            {Ours("ENVOURS", envPath, EnvSnippetMarker)}
            others=0
            for f in {startupDir}/*; do
                [ -f "$f" ] || continue
                case "$f" in {BashQuote(scriptPath)}|{userCommandPath}|*.pnr-bak-*|*.bak-*) continue ;; esac
                others=$((others + 1))
            done
            echo OTHERSCRIPTS=$others
            {Body("USERCMD", userCommandPath)}
            {Body("DOTENV", "\"$PNR_HOME/.codex/.env\"")}
            echo PNR=ok
            """);
        var output = await wsl.RunAsync(["-d", distro.Name, "-u", "root", "--", "bash", "-s"], probe, Encoding.UTF8, ct);
        RequireCompleted(output, $"file read of '{distro.Name}'");

        var lines = output.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        string? BodyOf(string name, out string? hash)
        {
            hash = "";
            var start = lines.IndexOf(name + "=base64");
            if (start < 0)
            {
                return null;
            }

            var end = lines.IndexOf(name + "=END", start + 1);
            var content = Convert.FromBase64String(string.Concat(lines.Take(end < 0 ? lines.Count : end).Skip(start + 1)).Trim());
            return Encoding.UTF8.GetString(Hashed(content, out hash));
        }

        var others = lines.FirstOrDefault(line => line.StartsWith("OTHERSCRIPTS=", StringComparison.Ordinal));
        var userCommand = BodyOf("USERCMD", out _);
        var dotEnv = BodyOf("DOTENV", out var dotEnvHash);
        return new WslRemoveRead(
            lines.Contains("SCRIPTOURS=yes"),
            lines.Contains("ENVOURS=yes"),
            // unknown is "there may be some": the runner then stays
            others is not null && int.TryParse(others["OTHERSCRIPTS=".Length..], out var count) ? count : 1,
            userCommand,
            dotEnv,
            dotEnvHash);
    }
}
