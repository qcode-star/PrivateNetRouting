# WSL Layer

## Role

The optional in-distro half of the guard: a boot-layer runner wired into `/etc/wsl.conf`, a
startup script that refreshes the proxy address at every distro start, a Codex proxy-env
snippet, the `respect_system_proxy = false` flag and the managed-proxy block of the distro's
Codex `config.toml`, and the Claude settings/env sync into every configured distro.

## Key Files

- `src/PrivateNetRouting.Core/Guard/WslConfigGuard.cs` — `WslConfigGuard`, `NormalizeLf`, `DistroPayload`, boot-layer planning, per-distro sync/status

## Behavior

**Layer evaluation** (`wsl.mode`): `off` -> off; both `syncClaude` and `syncCodex` off -> off
("nothing to sync"); no configured distros -> off; `on` -> on; `auto` -> on iff WSL answers and
at least one configured distro is installed.

**Boot wiring**: the startup script must live in a dedicated directory
(`…/<parent>/startup/<script>`, absolute, with at least one directory above `startup`) — otherwise sync refuses. The
`[boot] command` of `/etc/wsl.conf` is pointed at a marked runner
(`BootRunnerPath` = the startup dir's parent + `/startup.sh`). Planning
(`PlanBootLayer`) recognizes four cases:

| Command state | Runner state | Action |
|---|---|---|
| direct call of the runner path (see below) | marked ours | `AlreadyOurs` (the runner **file** is still compared and refreshed if stale) |
| direct call of the runner path | foreign file at the path | `TakeoverRunner` (replace the file, keep the command — wrapping would recurse) |
| empty | — | `InstallRunner` |
| something else | — | `AdoptForeignCommand` (preserved as `00-user-boot-command.sh`, runs first) |

A direct call is the runner path as a command of its own — alone, after `exec`, or as the
script of `bash`/`sh` (by any path, with options other than `-c`, `-s`, `-n`) — anywhere in a
compound line split on `;`, `&&`, `||`, `|` and a lone `&`. The runner also refuses to start
from inside itself (`PNR_BOOT_RUNNER_ACTIVE`), so a command shape the planner does not
recognize cannot loop at boot.

`SetBootCommand` edits only the `[boot] command` line of `wsl.conf`; everything else survives
byte for byte. The command is read the way WSL reads it (the escapes `\\`, `\"`, `\n`, `\t`,
`\b` decoded, unescaped double quotes dropped, `#` outside quotes starting a comment, single
quotes kept), so an adopted foreign command runs as it did from `wsl.conf`. The runner
executes every executable script of the startup dir in name order (skipping `*.pnr-bak-*`/`*.bak-*`), logs to `/var/log/wsl-boot.log`, and continues past a
failing script unless `FAIL_FAST=true`. The already-done marker is the `PNR-BOOT-RUNNER` line
inside the runner.

**Startup script** (root, at every distro start): refreshes every proxy env key of
`ClaudeSettingsShape.ProxyEnvKeys` in the distro user's `~/.claude/settings.json` to
`http://<host>:<port>` — host = the baked external address (`PNR_PROXY_HOST`) or the WSL NAT
default-route gateway (recomputed each start; 5×2 s retries); `NO_PROXY` is deliberately
untouched. A python3 heredoc does the JSON edit (unparsable/non-object files are refused and
left untouched; pid-suffixed temp + atomic replace; mode/owner preserved). It also creates
`~/.claude` owned by the user and runs the root-owned-`~/.claude` handback (only the directory,
only when owned by uid 0, never through a symlink, never for `root`).

**Codex snippet** (`wsl.proxyEnvPath`, under `/etc/profile.d/`): exports
`HTTP_PROXY`/`HTTPS_PROXY`/`ALL_PROXY`/`NO_PROXY`/`NODE_USE_ENV_PROXY` **only** to Codex shells
(marker: `CODEX_HOME` in the environment, or `BASH_EXECUTION_STRING` matching
`*codex*|*Codex*`); ordinary shells, apt, pip and git stay direct. The host is recomputed every
shell start (fixed address or `ip route show default`); the port is baked as
`PNR_CODEX_PROXY_PORT` (read back by the status). It also rewrites an existing `$CODEX_HOME/.env`
to the current gateway form whenever its `HTTP_PROXY` line differs, through a temp file and a
rename (an in-place write when the filesystem refuses the rename), without a backup (the launcher
restores the Windows form before every launch).

**Codex config.toml** (the distro user, `~/.codex/config.toml`): the flags
`[features] respect_system_proxy = false` and `system_proxy_fallback = false`, the same
`[features.network_proxy]` block the Windows guard maintains (`enabled = true`,
`allow_upstream_proxy = true`, `enable_socks5 = false`, `[features.network_proxy.domains]`
`"*" = "allow"`) and the same privacy switches (`[analytics] enabled = false`,
`[feedback] enabled = false`, top-level `check_for_update_on_startup = false`), written
surgically with the shared `CodexSettingsGuard`
editor and the `pnr-bak` backup helper. The flag off keeps the Linux core on
reqwest's default proxy behavior, so it reads the env the snippet exported; `true` would resolve
the system proxy first and, with the system proxy off, disable env routing. The network block
turns on the Linux core's managed proxy for sandboxed commands and lets that proxy use the same
env as its upstream. The permission profile still decides whether the sandbox has network. A file
with the `features` inline table, dotted `features.network_proxy.*` keys, `network_proxy`/`domains`
defined as a value or dotted key in their parent table, or an inline/dotted `analytics`/`feedback`
table is refused (the distro fails with the reason, nothing is rewritten); a missing file is
created with the flag, the block and the privacy switches.

**Per-distro sync/status**: a distro reads `On` only when every enabled check matches —
script port/host == expected, `settings.json` proxy env fully in sync, Codex env file with the
expected port/host/NO_PROXY, the Codex `config.toml` flags off, network-proxy block present and
privacy switches off, and `keysOk` (settings `NO_PROXY`, script `USER_NAME` == the configured user, boot wiring
`AlreadyOurs`, `python3` present when `syncClaude`, zero privacy/attribution drift). An unknown gateway -> `Partial`. Sync skips
not-installed/not-running distros with a reason and isolates per-distro failures.

## Error Handling

- The sync refuses a non-dedicated startup script path (nothing is written anywhere).
- With `wsl.syncClaude`, a distro without `python3` fails its sync before anything is written
  (the boot-time refresh script needs it), and its status reads `Partial` with that reason.
- A missing `PNR=ok` completion marker in any script output is a failure (wsl.exe exit codes
  hide bash failures).
- A root-owned `~/.claude` handback failure is fatal in the sync root step, log-only in the
  boot script.
- A script failure inside the distro leaves the user's files untouched ("left untouched — fix
  it by hand").
- A distro `config.toml` the shared editor cannot extend (an inline `features` table, dotted
  `features.network_proxy.*` keys, `network_proxy`/`domains` defined as a value or dotted key in
  their parent table, or an inline/dotted `analytics`/`feedback` table) fails that distro's sync
  with the reason; the file is not rewritten.

## Invariants

- Every WSL-bound text is LF-normalized at the boundary (`NormalizeLf`) — a CRLF checkout can
  never break a distro script.
- The config validator rejects WSL values that could steer a root write:
  `wsl.startupScriptPath` (with `syncClaude`) is a dedicated `startup` path without `..` or shell
  metacharacters; `wsl.proxyEnvPath` (with `syncCodex`, when set) is such a file under
  `/etc/profile.d/`; distro and user names are limited to ASCII letters, digits, `.`, `_`, `-`,
  with no leading `-` (and no leading digit for a user).
- A distro's status is evaluated in one structured pass (`Evaluate`): the verdict flags and the
  mismatch text are produced together; the bash `pnr_url_host` helper brackets IPv6 hosts with
  the same rule as `ClaudeEnvValues.UrlHost`.
- Temp files inside the distro have unique names (pid-suffixed for the boot script's settings
  write, `mktemp` files for the sync scripts) and are removed on exit (a concurrent sync and boot
  pass cannot tear each other's writes).
- The boot pass always ensures the runner file itself, even in the `AlreadyOurs` case.
- The status probe carries the `wsl.conf`, `settings.json` and `config.toml` bodies
  base64-encoded (file content cannot forge the marker lines); the sync scripts fail fast
  (`set -euo pipefail`) and report the failing step.
- Ordinary distro shells never see the proxy env (only Codex's do).
- The distro `config.toml` carries `respect_system_proxy = false` and
  `system_proxy_fallback = false` together with the network block and the privacy switches: the
  env exported by the snippet is the transport, and the distro has no system proxy to fall back
  to.
- The two halves are independent switches: `wsl.syncClaude` owns the boot runner/startup
  script/settings.json, `wsl.syncCodex` owns the profile.d snippet/config.toml/.env. They alone
  gate the distro files; `claude.enabled`/`codex.enabled` do not. In a
  two-profile setup each profile enables only its app's half, so the profiles never write the
  same files; the status row's "sync off" means both halves are off
  ([Profiles](../configuration/profiles.md)).

## Related Specs

- [Guard](README.md) — how the layer votes in the status
- [Settings sync](settings-sync.md) — the maintained shapes written into the distro
- [Watchdog WSL stoppers](../watchdog/wsl-app-stoppers.md) — the same distro list, stopping instead of syncing
- [Configuration](../configuration/README.md) — `wsl.*` keys
