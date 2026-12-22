# Settings Sync

## Role

The maintained shape of the two desktop apps' own configuration files: Claude Code's
`settings.json` (proxy env + privacy + attribution), Codex's `config.toml` (the sysproxy flag,
the privacy switches and the managed network-proxy block) and `CODEX_HOME/.env` (the proxy env
the embedded CLI core loads) — surgical edits with backups, on Windows and (via the WSL layer)
inside distros.

## Key Files

- `src/PrivateNetRouting.Core/Guard/ClaudeSettingsShape.cs` — the maintained key manifest
- `src/PrivateNetRouting.Core/Guard/ClaudeSettingsGuard.cs` — `ClaudeSettingsGuard`, `ClaudeEnvValues`, backup machinery
- `src/PrivateNetRouting.Core/Guard/BackupSlots.cs` — the numbered backup-slot contract shared by the C# writers and the WSL bash helpers
- `src/PrivateNetRouting.Core/Guard/CodexSettingsGuard.cs` - the `[features]` flags, privacy switches, managed network-proxy block and managed requirements editor
- `src/PrivateNetRouting.Core/Guard/CodexEnvFile.cs` - the `.env` merge (shared with the Codex launcher)
- `src/PrivateNetRouting.Core/Guard/CodexRequirementsStore.cs` - the elevated machine-wide Codex requirements store

## Behavior

**Claude `settings.json` maintained keys** (`ClaudeSettingsShape`):

| Group | Keys | Value |
|---|---|---|
| Proxy env (9 spellings) | `HTTPS_PROXY`, `HTTP_PROXY`, `https_proxy`, `http_proxy`, `ALL_PROXY`, `all_proxy`, `CLAUDE_CODE_HTTP_PROXY`, `CLAUDE_CODE_HTTPS_PROXY`, `grpc_proxy` | the AppProxyEndpoint URL |
| No-proxy (2 cases) | `NO_PROXY`, `no_proxy` | `BuildNoProxy(bypassDomains)` |
| Resolution switch | `CLAUDE_CODE_PROXY_RESOLVES_HOSTS` | `"1"` |
| Privacy (11 keys) | `DISABLE_TELEMETRY`, `DISABLE_ERROR_REPORTING`, `DISABLE_BUG_COMMAND`, `DISABLE_FEEDBACK_COMMAND`, `CLAUDE_CODE_DISABLE_FEEDBACK_SURVEY`, `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC`, `DISABLE_AUTOUPDATER`, `CLAUDE_CODE_DISABLE_FEATURE_FLAGS`, `DISABLE_GROWTHBOOK`, `DO_NOT_TRACK`, `CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL` | `"1"` |
| Attribution | `includeCoAuthoredBy` (root, `false`), `attribution = {commit:"", pr:"", sessionUrl:false}` | empty trailers, no session link |

`NO_PROXY` = `localhost`, `127.0.0.1`, `::1`, `.local` + each `bypassDomains` zone in two forms
(`zone`, `.zone`). Every other key of the file survives; the file is re-serialised (indented
JSON — comments of the original are not kept). A non-object `env`/root is a hard refusal: the
status reads `Unknown` and `Sync` throws `InvalidDataException` with the file untouched.

**Codex `config.toml`**, the maintained tables and top-level key:

| Table / key | Keys | Value |
|---|---|---|
| `[features]` | `respect_system_proxy`, `system_proxy_fallback` | `false`, `false` |
| `[features.network_proxy]` | `enabled`, `allow_upstream_proxy`, `enable_socks5` | `true`, `true`, `false` |
| `[features.network_proxy.domains]` | `"*"` | `"allow"` |
| `[analytics]` | `enabled` | `false` |
| `[feedback]` | `enabled` | `false` |
| top-level | `check_for_update_on_startup` | `false` |

The flag is maintained **off**: with `true` Codex resolves the system proxy first and, when the
system proxy is disabled, pins the route to direct (`no_proxy()`), so the proxy env of `.env` is
ignored — login token exchange (`auth.openai.com/oauth/token`) and the desktop account/workspace
requests then go direct and fail. With `false` the core keeps reqwest's default proxy behavior,
which reads `HTTP_PROXY`/`HTTPS_PROXY`/`ALL_PROXY` from `.env`; that is the transport.

The second flag of the same table is maintained **off** as well: `system_proxy_fallback` is a
stable core feature, on by default, that lets the core's bootstrap calls (login, token exchange)
retry a replay-safe request through the system proxy while the system-proxy switch is off - the
one route by which a request could leave outside the proxy env. Off, the transport has a single
path; the ordinary HTTP transport never used the fallback and does not change. Both flags are
edited by the same routine (`CodexSettingsGuard.Apply`, one pass per key): each one is rewritten
in place or inserted after the `[features]` header, after the first dotted sibling, or into the
inline table - a table defined by dotted keys gets the second flag as a dotted key too, never a
second `[features]` header.

The network-proxy block turns on Codex's own managed proxy for the commands a permission profile
lets out to the network, and `allow_upstream_proxy` makes that proxy use the proxy env of
`.env` for its upstream — the command traffic then leaves through the AppProxyEndpoint instead of
a direct route. The domain entry allows every host: the layer is a chaining layer, not a filter.
The permission profile still decides whether the sandbox has network at all; the guard never
edits `[permissions]` or `default_permissions`. The editor recognizes the flags inside
`[features]`, the top-level dotted form and an inline `features = { … }` table; it rewrites the
line in place (keeping key spelling, spacing and inline comment), inserts after `[features]` or a
dotted sibling, or appends the section. Multi-line values are tracked so a header inside a string
is not mistaken for a section; newline style is kept. The network block is edited by section
form only: `features = { … }`, top-level `features.network_proxy.*` keys, `network_proxy = …` or
`network_proxy.*` inside `[features]`, and `domains = …` or `domains.*` inside
`[features.network_proxy]` are refused with `InvalidDataException` rather than rewritten into
invalid TOML; the status reports the network block as not up to date for those shapes. An
already-correct text is returned unchanged (idempotence).

The privacy switches are maintained in the same file. `analytics.enabled = false` is the master
switch: it disables OpenAI analytics across Codex surfaces; the desktop shell keys its Sentry
error reporting, website reporting and Datadog sink off the same flag, and the Statsig metrics
exporter follows it. `feedback.enabled = false` disables feedback uploads and background Guardian
review retention. `check_for_update_on_startup = false` stops the CLI core's startup update check.
The desktop app updates itself on its own - as a Store package, or through its built-in
in-app updater, which is on by default and checks and installs updates by itself. The in-app
updater is switched off in the machine-wide Codex requirements file (see below); `pnr codex
update` is the manual Store pass. `analytics` and `feedback` are edited by section form only -
an inline table or dotted keys are refused with `InvalidDataException`; the top-level key is
rewritten in place or inserted before the first table header (after a header it would belong to
that table). An already-correct text is returned unchanged (idempotence).

**Codex managed requirements** (`codex.requirementsPath`, default
`%ProgramData%\OpenAI\Codex\requirements.toml`): the policy layer writes the machine-wide shape
`[features] in_app_updates = false` (the desktop app's own updater off), `[features]
daemon_updates = false` (the CLI app-server daemon's own updater off), `[feedback] enabled =
false` and the top-level `check_for_update_on_startup = false`. It is written and removed by the
elevated policy action (`pnr guard policy on|off`, the guards card, Enable all/Disable all) via
`FileCodexRequirementsStore`; `guard.managePolicy` owns it with the Claude HKLM policy, and the
elevated helper pins the path to the system location. Foreign keys and comments survive; an
already-correct text is returned unchanged; a foreign inline `feedback = { : }` or dotted
`feedback.*` shape is refused with `InvalidDataException`; removing the maintained keys deletes
the file when no other content remains. A system requirements file ranks below a workspace Agent
Security policy, so a cloud-managed workspace policy still wins.

Codex's own commit/PR attribution is deliberately not maintained here and is not a `config.toml`
key: the core's `git-attribution` extension resolves `commit_attribution_enabled` from the
account or workspace settings on the backend and only then instructs the model to append
`Co-authored-by: Codex <noreply@openai.com>` / `Generated with Codex`. A failed policy lookup
falls back to disabled. Turning it off is an account/workspace action, not a local edit.

**Codex `.env`** (`CodexEnvFile`): maintained keys in order `HTTP_PROXY`, `HTTPS_PROXY`,
`ALL_PROXY`, `NO_PROXY`, `NODE_USE_ENV_PROXY` (proxies = the AppProxyEndpoint URL;
`NO_PROXY` = `BuildNoProxy`; `NODE_USE_ENV_PROXY` = `1` — Node's built-in HTTP clients ignore the
proxy env without it, and Codex's browser/computer-use helpers are Node programs). Any spelling of
a maintained key (lowercase, `export ` prefix) is rewritten to canonical uppercase `KEY=value`;
foreign lines keep their content; line endings are unified to the file's style (CRLF when the file
has any) and the file always ends with a newline. The `.env` check takes
the last occurrence of a key (like the dotenv loaders): a stale duplicate after a good line is
not up to date. `UpToDate` accepts the Windows form **or** the WSL-gateway resting form (same
scheme `http`, same port, host a private
IPv4) for the proxy values; `NO_PROXY` and `NODE_USE_ENV_PROXY` must match exactly. The launcher
refreshes the Windows form back before every launch.

**Backup machinery** (shared): before a sync pass rewrites a file, the file is copied to `<name>.pnr-bak-<n>` —
three numbered slots; a free slot first, else the oldest-mtime slot is reused. A state already
present among the backups is not copied again — that copy is mtime-touched instead (so mtime
order mirrors preserved states). After every sync `PruneBackups` keeps the 3 newest and deletes
legacy `<name>.bak-<timestamp>` copies. The slot contract (`BackupSlots`) is shared by the C#
writers and the bash `pnr_bak`/`pnr_prune` helpers embedded in the WSL sync scripts, so both
sides keep the same slot count, naming, deduplication and pruning rules.

**App gating**: `claude.enabled=false` / `codex.enabled=false` — the app's Windows-side files
are never written or created, its status reads `Off` with "not synced", and its half has no
vote. The distro files are gated by `wsl.syncClaude` / `wsl.syncCodex` instead.

## Error Handling

- A malformed maintained file is never rewritten (status `Unknown`, `Sync` refuses).
- A root `features` defined as a non-table value is refused with `InvalidDataException` by the
  `config.toml` and requirements editors.
- A `features` inline table, dotted `features.network_proxy.*` keys, or `network_proxy`/`domains`
  defined as a value or dotted key in their parent table leave the network block unedited: `Sync`
  refuses with `InvalidDataException` instead of producing invalid TOML (the flag editor still
  supports those shapes for `respect_system_proxy`).
- An inline `analytics = { … }` / `feedback = { … }` table or dotted `analytics.*` /
  `feedback.*` keys leave the privacy switches unedited: `Sync` refuses with
  `InvalidDataException`.
- The managed Codex requirements editor refuses a foreign inline `feedback = { ... }` table or
  dotted `feedback.*` keys with `InvalidDataException`; the elevated policy action reports the
  refusal as the failure instead of rewriting the file. The elevated helper pins
  `codex.requirementsPath` to the system location, ignoring a config value that differs
  (logged as a warning).
- Per-app failures are isolated (`SettingsSyncResult.ClaudeError`/`CodexError`) — one app's
  failure never stops the other's sync.
- A write only happens when the content actually differs (idempotence); backups are still
  pruned.

## Invariants

- Only the maintained keys are touched; every foreign line of `config.toml` and `.env`
  survives, with line endings unified and a final newline added.
- A backup (deduped by content) precedes every content-changing rewrite made by the sync passes,
  on Windows and in the distros. The Codex requirements file, the boot script's refresh of the
  distro `settings.json` and the snippet's rewrite of the distro `.env` make no backup.
- Both apps' proxy values always name the AppProxyEndpoint — never a hardcoded port.
- The guard never edits `[permissions]` or `default_permissions`: whether the Codex sandbox has
  network is the app's decision; the network block only chains traffic that the profile allows.
- `respect_system_proxy` is always `false`: the `.env` proxy env is the transport. `true` switches
  the core to the system proxy and, with the system proxy off, disables env routing altogether.
- `system_proxy_fallback` is always `false`: with the system-proxy switch off it is the one
  route by which a core request could leave outside the proxy env.
- The privacy switches are always `false` (analytics, feedback) and the update check always off;
  a top-level key never lands below a table header, where it would belong to that table.
- The machine-wide Codex requirements file maintains `in_app_updates = false`,
  `daemon_updates = false`, `feedback.enabled = false` and `check_for_update_on_startup = false`;
  the app disabled in the config (`codex.enabled=false`) keeps its requirements file untouched
  by policy on/off.
- The Codex commit/PR attribution policy is server-side (`commit_attribution_enabled`): the guard
  never writes it into `config.toml` or any other file.
- The sync is the same shape on Windows and in the WSL layer (shared manifest): the WSL layer
  writes the Codex `.env` and the same `[features.network_proxy]` block into the distro's
  `~/.codex/config.toml` (see [WSL layer](wsl-layer.md)).
- One writer per file: the profiles split the apps (`claude.enabled`/`codex.enabled` on Windows,
  `wsl.syncClaude`/`wsl.syncCodex` in the distros), so the Claude profile writes only Claude's
  files and the Codex profile only Codex's; one file never receives two profiles' proxy endpoints ([Profiles](../configuration/profiles.md)).

## Related Specs

- [Guard](README.md) — status semantics (`On` = zero drift)
- [WSL layer](wsl-layer.md) — the in-distro copy of this shape
- [Proxied apps](../../contracts/proxied-apps.md) — the contract these files belong to
- [Codex launcher](../launchers/codex.md) — the same `.env` refreshed at launch
