using System.Diagnostics;
using System.Text;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Guard;

namespace PrivateNetRouting.Core.Watchdog;

public enum WslHostState
{
    /// <summary>There is nothing of ours in the distros (or no configured distro is running).</summary>
    None,

    /// <summary>The hosts are stopped (by RPC or by signal escalation).</summary>
    Stopped,

    /// <summary>Some processes remain — the stop was not confirmed.</summary>
    Stuck,

    /// <summary>The pass itself failed (wsl.exe): nothing is known about the hosts.</summary>
    Failed,
}

public sealed record WslHostStopResult(WslHostState State, string Detail);

/// <summary>
/// Graceful stop of the app hosts the Windows desktop apps leave inside the WSL distros:
/// the Claude remote host (daemon remote/srv/&lt;hash&gt;/server is stopped by its own binary via
/// RPC server.shutdown, ccd-cli sessions by the same; orphans — SIGTERM → SIGKILL escalation)
/// and the process trees of the Codex desktop app's core (SIGTERM → SIGKILL; a root is a codex
/// app-server whose environment carries CODEX_HOME — the desktop app's signature — and its
/// descendants go with it; a manually started codex CLI, or a shell that merely exports
/// CODEX_HOME, stays alone).
/// Only the RUNNING distros of the configured list are touched — no distro is booted just for
/// a check; the rest of the distro is left alone.
/// </summary>
public interface IWslAppHost
{
    Task<WslHostStopResult> StopAsync(CancellationToken ct);
}

/// <summary>One wsl.exe invocation: its exit code and the two character streams kept apart.</summary>
public sealed record WslProcessResult(int ExitCode, string StandardOutput, string StandardError)
{
    /// <summary>The historical combined view (stdout followed by stderr) the script callers parse.</summary>
    public string Combined => StandardOutput + StandardError;
}

/// <summary>Running wsl.exe with arguments and optional stdin (a fake for tests).</summary>
public interface IWslProcessRunner
{
    Task<string> RunAsync(IReadOnlyList<string> arguments, string? standardInput, Encoding outputEncoding, CancellationToken ct);

    /// <summary>
    /// The structured form: exit code and stdout/stderr separately. The default implementation
    /// adapts a plain <see cref="RunAsync"/> fake as a successful combined answer.
    /// </summary>
    async Task<WslProcessResult> RunWithResultAsync(IReadOnlyList<string> arguments, string? standardInput, Encoding outputEncoding, CancellationToken ct) =>
        new(0, await RunAsync(arguments, standardInput, outputEncoding, ct), "");
}

/// <summary>The distro list of `wsl --list` in every place, with its exit code checked and one trimming rule.</summary>
public static class WslDistroListing
{
    /// <summary>Names from `wsl --list` output: UTF-16LE with possible NULs, a `*` default marker and CRLF.</summary>
    public static IReadOnlyList<string> Parse(string output) =>
        output.Split('\n')
            .Select(line => line.Replace("\0", "").Trim().TrimStart('*').Trim())
            .Where(line => line.Length > 0)
            .ToList();

    /// <summary>Runs `wsl --list &lt;flag&gt; --quiet`; a non-zero exit code is a listing failure, never an empty list.</summary>
    public static async Task<IReadOnlyList<string>> ListAsync(IWslProcessRunner wsl, string flag, CancellationToken ct)
    {
        var result = await wsl.RunWithResultAsync(["--list", flag, "--quiet"], null, Encoding.Unicode, ct);
        if (result.ExitCode != 0)
        {
            var detail = result.StandardError.Trim();
            if (detail.Length == 0)
            {
                detail = result.StandardOutput.Trim();
            }

            throw new IOException($"wsl.exe --list {flag} --quiet failed (exit {result.ExitCode}){(detail.Length > 0 ? $": {detail}" : "")}");
        }

        return Parse(result.StandardOutput);
    }
}

public sealed class WslProcessRunner : IWslProcessRunner
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public async Task<string> RunAsync(IReadOnlyList<string> arguments, string? standardInput, Encoding outputEncoding, CancellationToken ct) =>
        (await RunWithResultAsync(arguments, standardInput, outputEncoding, ct)).Combined;

    public async Task<WslProcessResult> RunWithResultAsync(IReadOnlyList<string> arguments, string? standardInput, Encoding outputEncoding, CancellationToken ct)
    {
        var info = CreateStartInfo(arguments, standardInput is not null, outputEncoding);

        // WSL_UTF8=1 switches the management output (`--list`) from UTF-16LE to UTF-8; the callers
        // decode as UTF-16 (the script output of a distro is not affected), so the switch is dropped
        info.Environment.Remove("WSL_UTF8");

        using var process = Process.Start(info)
            ?? throw new IOException("failed to start wsl.exe");

        // a cancelled call (the stopper's own timeout included) must not leave a hung wsl.exe behind
        using var killOnCancel = ct.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // already gone
            }
        });
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        if (standardInput is not null)
        {
            try
            {
                await process.StandardInput.WriteAsync(NormalizeScript(standardInput).AsMemory(), ct);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // wsl.exe exited without reading the script: its exit code and output say why
            }
        }

        await process.WaitForExitAsync(ct);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return new WslProcessResult(process.ExitCode, stdout, stderr);
    }

    /// <summary>The one wsl.exe start shape; input encoding is configured only when stdin is redirected.</summary>
    internal static ProcessStartInfo CreateStartInfo(
        IReadOnlyList<string> arguments,
        bool redirectStandardInput,
        Encoding outputEncoding)
    {
        var info = new ProcessStartInfo("wsl.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectStandardInput,
            StandardOutputEncoding = outputEncoding,
            StandardErrorEncoding = outputEncoding,
        };
        if (redirectStandardInput)
        {
            // the scripts carry Windows paths (a user profile may be non-ASCII): UTF-8 bytes are
            // what bash expects, never the console OEM code page the default would pick. The
            // property is valid only when stdin is redirected (the list calls have no stdin).
            info.StandardInputEncoding = Utf8NoBom;
        }

        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return info;
    }

    /// <summary>
    /// bash scripts are raw string literals in the source and capture its line endings: a CRLF
    /// checkout turns every line into "…\r", bash dies on the first one ("then\r" is a syntax
    /// error) and wsl.exe exit codes do not surface it. Every script fed to a distro goes
    /// through here, so LF is enforced.
    /// </summary>
    internal static string NormalizeScript(string script) =>
        script.Replace("\r\n", "\n").Replace("\r", "\n");
}

/// <summary>
/// Stopper via `wsl.exe -d &lt;distro&gt; -u root -- bash -s`: first the running distros are listed
/// (`--list --running`, wsl.exe output is UTF-16LE with possible NULs) and intersected with the
/// configured names — a distro that is not running is skipped without being started. In every
/// running configured distro the stop script runs once; the Claude and Codex passes are the
/// caller's choice (<c>stopClaude</c>/<c>stopCodex</c>): the idle auto-stop passes the apps
/// enabled in the config, the owner's manual stop passes exactly the app of its button.
/// </summary>
public sealed class WslAppHostStopper(
    IReadOnlyList<WslDistroConfig> distros,
    bool stopClaude,
    bool stopCodex,
    IWslProcessRunner wsl,
    TimeSpan? distroTimeout = null) : IWslAppHost
{
    /// <summary>Name-only construction (tests and callers that carry no users): the script then skips the RPC stop.</summary>
    public WslAppHostStopper(
        IReadOnlyList<string> names,
        bool stopClaude,
        bool stopCodex,
        IWslProcessRunner wsl,
        TimeSpan? distroTimeout = null)
        : this(
            names.Select(name => new WslDistroConfig { Name = name, User = "" }).ToList(),
            stopClaude,
            stopCodex,
            wsl,
            distroTimeout)
    {
    }
    /// <summary>
    /// Worst case of the stop script (RPC stops, SIGTERM and SIGKILL waits of both passes) with a
    /// margin; a wedged wsl.exe or app host must not hold the idle stop — and with it the chain
    /// stop that follows — forever.
    /// </summary>
    private static readonly TimeSpan DefaultDistroTimeout = TimeSpan.FromSeconds(120);

    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(30);

    public async Task<WslHostStopResult> StopAsync(CancellationToken ct)
    {
        IReadOnlyList<string> running;
        using (var listCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            listCts.CancelAfter(ListTimeout);
            try
            {
                running = await WslDistroListing.ListAsync(wsl, "--running", listCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException($"wsl.exe --list did not answer within {ListTimeout.TotalSeconds:0} s");
            }
        }
        var targets = new List<WslDistroConfig>();
        foreach (var distro in distros)
        {
            var name = distro.Name?.Trim() ?? "";
            if (name.Length == 0
                || !running.Contains(name, StringComparer.OrdinalIgnoreCase)
                || targets.Any(target => string.Equals(target.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            targets.Add(new WslDistroConfig { Name = name, User = distro.User?.Trim() ?? "" });
        }

        if (targets.Count == 0)
        {
            return new WslHostStopResult(WslHostState.None, "SKIP=no configured distro is running");
        }

        var details = new List<string>();
        var state = WslHostState.None;
        foreach (var distro in targets)
        {
            // as root, like the guard: another default user cannot read /proc/*/environ or the exe
            // links of the app hosts, nor signal them, and the stop would silently find nothing
            var limit = distroTimeout ?? DefaultDistroTimeout;
            using var distroCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            distroCts.CancelAfter(limit);
            WslHostStopResult result;
            try
            {
                var output = await wsl.RunAsync(
                    ["-d", distro.Name, "-u", "root", "--", "bash", "-s"],
                    Script(stopClaude, stopCodex, distro.User),
                    Encoding.UTF8,
                    distroCts.Token);
                result = Parse(output);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // the caller is not cancelling: this distro simply did not finish — report it as
                // unconfirmed and go on to the next distro and, in the end, the chain stop
                result = new WslHostStopResult(WslHostState.Stuck, $"timed out after {limit.TotalSeconds:0} s");
            }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // one broken distro must not leave the hosts of the others running
                result = new WslHostStopResult(WslHostState.Stuck, ex.Message);
            }

            details.Add($"[{distro.Name}] {result.State}: {result.Detail}");
            if (result.State == WslHostState.Stuck || (result.State == WslHostState.Stopped && state == WslHostState.None))
            {
                state = result.State;
            }
        }

        return new WslHostStopResult(state, string.Join(" | ", details));
    }

    internal static WslHostStopResult Parse(string output)
    {
        var lines = output.Split('\n').Select(line => line.Trim()).ToList();
        var stateLine = lines.FirstOrDefault(line => line.StartsWith("STATE=", StringComparison.Ordinal));
        var detail = string.Join(" | ", lines.Where(line => line.Length > 0 && !line.StartsWith("STATE=", StringComparison.Ordinal)));
        var state = stateLine?["STATE=".Length..] switch
        {
            "none" => WslHostState.None,
            "stopped" => WslHostState.Stopped,
            "stuck" => WslHostState.Stuck,
            _ => WslHostState.Stuck, // bash did not answer with a state — treat as an unconfirmed stop
        };
        if (stateLine is null)
        {
            detail = detail.Length > 0 ? $"no STATE in output: {detail}" : "no STATE in output";
        }

        return new WslHostStopResult(state, detail);
    }

    /// <summary>
    /// The stop script of one distro. Output contract: detail lines (English) plus the final
    /// STATE= line (none | stopped | stuck). The Claude pass: the daemon is stopped by its own
    /// binary (RPC), sessions and orphans — SIGTERM → SIGKILL. The Codex pass: the trees rooted
    /// at a codex app-server whose environment carries CODEX_HOME (what the desktop app passes to
    /// its WSL processes), SIGTERM → SIGKILL; CODEX_HOME alone marks no target.
    /// </summary>
    internal static string Script(bool stopClaude, bool stopCodex, string user = "") => $$"""
        set -u

        STOP_CLAUDE={{(stopClaude ? 1 : 0)}}
        STOP_CODEX={{(stopCodex ? 1 : 0)}}
        EXPECTED_USER={{WslConfigGuard.BashQuote(user)}}
        EXPECTED_UID=$(id -u -- "$EXPECTED_USER" 2>/dev/null || true)
        EXPECTED_HOME=$(getent passwd "$EXPECTED_USER" 2>/dev/null | cut -d: -f6 || true)

        # --- codex: the process trees of the desktop app's core (codex app-server + CODEX_HOME) ---
        # A root is a process whose environment carries CODEX_HOME (what the desktop app passes to
        # its WSL processes) AND whose argv runs the codex app-server; the targets are the roots
        # and their descendants. CODEX_HOME alone is not the app's signature: a user who exports it
        # in the profile (or forwards it through WSLENV) has it in tmux, editors, a manual codex.
        # This script and its ancestors are never targets: a CODEX_HOME forwarded through WSLENV
        # would otherwise make the stopper kill itself. /proc/<pid>/environ is the environment a
        # process was exec'd with, so every subshell the script forks shows the inherited
        # CODEX_HOME too: the variable is dropped here (helpers exec'd from now on do not carry
        # it), and the scan runs in this very shell - builtins only, no command substitution or
        # pipeline around it - so no forked copy of the script exists while /proc is being read.
        unset CODEX_HOME
        self_pids=" "
        q=$$
        while [ -n "$q" ] && [ "$q" -gt 0 ] 2>/dev/null; do
            self_pids="$self_pids$q "
            q=$(sed -e 's/^.*) //' "/proc/$q/stat" 2>/dev/null | awk '{print $2}')
        done
        CODEX_PIDS=""
        CODEX_N=0
        codex_scan() {
            local p pid entry arg line home runs_codex server changed
            local -A parent=() target=()
            CODEX_PIDS=""
            CODEX_N=0
            for p in /proc/[0-9]*; do
                pid=${p#/proc/}
                case "$self_pids" in *" $pid "*) continue ;; esac
                line=""
                { read -r line < "$p/stat"; } 2>/dev/null || continue
                line=${line##*) }
                set -f
                set -- $line
                set +f
                [ "${1:-}" = "Z" ] && continue
                parent[$pid]=${2:-0}
                home=0
                while IFS= read -r -d '' entry; do
                    case "$entry" in CODEX_HOME=*) home=1; break ;; esac
                done 2>/dev/null < "$p/environ"
                [ "$home" = "1" ] || continue
                runs_codex=0
                server=0
                while IFS= read -r -d '' arg; do
                    case "${arg##*/}" in codex|codex.js|codex-*) runs_codex=1 ;; esac
                    [ "$runs_codex" = "1" ] && [ "$arg" = "app-server" ] && server=1
                done 2>/dev/null < "$p/cmdline"
                [ "$server" = "1" ] && target[$pid]=1
            done
            changed=1
            while [ "$changed" = "1" ]; do
                changed=0
                for pid in "${!parent[@]}"; do
                    [ -n "${target[$pid]:-}" ] && continue
                    [ -n "${target[${parent[$pid]}]:-}" ] || continue
                    target[$pid]=1
                    changed=1
                done
            done
            for pid in "${!target[@]}"; do
                CODEX_PIDS="$CODEX_PIDS $pid"
                CODEX_N=$((CODEX_N + 1))
            done
        }
        # the targets are fixed by the first scan: a child the signal orphaned is re-parented and
        # is no longer a descendant, but it is still one of the app's processes until it is gone
        codex_alive() {
            local pid line alive=""
            CODEX_N=0
            for pid in $CODEX_PIDS; do
                line=""
                { read -r line < "/proc/$pid/stat"; } 2>/dev/null || continue
                line=${line##*) }
                [ "${line%% *}" = "Z" ] && continue
                alive="$alive $pid"
                CODEX_N=$((CODEX_N + 1))
            done
            CODEX_PIDS=$alive
        }
        codex_wait_gone() {
            local i=0
            while [ "$i" -lt "$1" ]; do
                codex_alive
                [ "$CODEX_N" -eq 0 ] && return 0
                sleep 1
                i=$((i + 1))
            done
            return 1
        }

        was_any=0
        codex_left=0
        if [ "$STOP_CODEX" = "1" ]; then
            codex_scan
            codex_left=$CODEX_N
            if [ "$codex_left" -gt 0 ]; then
                was_any=1
                echo "CODEX=$codex_left (codex app-server trees) - SIGTERM"
                kill -TERM $CODEX_PIDS 2>/dev/null
                if ! codex_wait_gone 10; then
                    echo "ESCALATE: SIGTERM did not help, codex left $CODEX_N - SIGKILL"
                    kill -KILL $CODEX_PIDS 2>/dev/null
                    sleep 2
                fi
                codex_alive
                codex_left=$CODEX_N
                echo "CODEX_REMAIN=$codex_left"
            fi
        fi

        # --- claude: the remote host daemon + its ccd-cli sessions ---
        list_daemons() { ps -eo pid,args --no-headers 2>/dev/null | awk '$2 ~ /\/\.claude\/remote\/srv\/[^/]+\/server$/ { print $1 }'; }
        list_children() { ps -eo pid,args --no-headers 2>/dev/null | awk '$2 ~ /\/\.claude\/remote\/ccd-cli\// { print $1 }'; }
        count_all() { ps -eo pid,args --no-headers 2>/dev/null | awk '$2 ~ /\/\.claude\/remote\/(srv|ccd-cli)\// { print $1 }' | wc -l | tr -d ' '; }
        wait_empty() {
            local i=0 left
            while [ "$i" -lt "$1" ]; do
                left=$(count_all)
                [ "$left" = "0" ] && return 0
                sleep 1
                i=$((i + 1))
            done
            return 1
        }

        if [ "$STOP_CLAUDE" = "1" ]; then
            daemons=$(list_daemons)
            children=$(list_children)
            if [ -n "$daemons" ]; then
                was_any=1
                for p in $daemons; do
                    exe=$(readlink -f "/proc/$p/exe" 2>/dev/null || echo "")
                    sock=$(tr '\0' '\n' < "/proc/$p/cmdline" 2>/dev/null | awk '/^--socket$/{getline; print; exit}')
                    owner_uid=$(awk '/^Uid:/{print $2; exit}' "/proc/$p/status" 2>/dev/null || echo "")
                    # the RPC binary comes from the user's home: never run it as root, only as
                    # the configured user and only after the process and socket belong to them
                    if [ -z "$EXPECTED_UID" ] || [ -z "$EXPECTED_HOME" ] || [ "$owner_uid" != "$EXPECTED_UID" ]; then
                        echo "SKIP pid=$p (not a process of user '$EXPECTED_USER')"
                        continue
                    fi
                    if [ -z "$exe" ] || [ "${exe#"$EXPECTED_HOME"/.claude/remote/srv/}" = "$exe" ] \
                        || [ -z "$sock" ] || [ "${sock#/}" = "$sock" ] || [ ! -S "$sock" ] \
                        || [ "$(stat -c %u -- "$sock" 2>/dev/null)" != "$EXPECTED_UID" ]; then
                        echo "SKIP pid=$p (exe='$exe' socket='$sock')"
                        continue
                    fi
                    if ! command -v runuser >/dev/null 2>&1; then
                        echo "SKIP pid=$p (runuser is not available)"
                        continue
                    fi
                    out=$(runuser -u "$EXPECTED_USER" -- timeout 20 "$exe" --stop --socket "$sock" 2>&1 | head -n 1)
                    echo "STOP pid=$p -> ${out:-<no output>}"
                done

                if ! wait_empty 15; then
                    echo "ESCALATE: after the RPC stop left $(count_all) - SIGTERM (daemon + sessions)"
                    kill -TERM $(list_daemons) $(list_children) 2>/dev/null
                    if ! wait_empty 10; then
                        echo "ESCALATE: SIGTERM did not help, left $(count_all) - SIGKILL"
                        kill -KILL $(list_daemons) $(list_children) 2>/dev/null
                        sleep 2
                    fi
                fi
            elif [ -n "$children" ]; then
                # no daemon, but ccd-cli sessions are left (daemon was killed by hand) - they still
                # hold the distro and memory, stop them.
                was_any=1
                echo "ORPHANS=$(echo "$children" | wc -l | tr -d ' ') (no daemon, ccd-cli sessions left) - SIGTERM"
                kill -TERM $children 2>/dev/null
                if ! wait_empty 10; then
                    echo "ESCALATE: SIGTERM did not help, left $(count_all) - SIGKILL"
                    kill -KILL $(list_children) 2>/dev/null
                    sleep 2
                fi
            fi
        fi

        # only the passes that ran contribute to the verdict: a Codex-only stop while Claude
        # hosts are alive is a clean stop, not a stuck one
        claude_left=0
        if [ "$STOP_CLAUDE" = "1" ]; then
            claude_left=$(count_all)
        fi
        total=$((claude_left + codex_left))
        echo "REMAIN=$total"
        if [ "$total" = "0" ]; then
            [ "$was_any" = "1" ] && echo "STATE=stopped" || echo "STATE=none"
        else
            echo "STATE=stuck"
        fi
        """;
}
