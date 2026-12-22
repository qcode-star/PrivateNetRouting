# Contract: Application <-> Claude/Codex Files

## Boundary Rule

The application maintains only the keys and files listed here inside the two desktop apps'
own configuration; every other byte of those files belongs to the app and must survive.

## Interfaces

| Maintained shape | File | Maintained by | Consumed by |
|---|---|---|---|
| Claude Code proxy env + privacy + attribution | `~/.claude/settings.json` | `ClaudeSettingsGuard` (sync), WSL startup script (all proxy env keys) | the Claude Code engine |
| Managed egress policy | HKLM `SOFTWARE\Policies\Claude` (`egressProxyUrl`, `disableWslSessions`, `disableAutoUpdates`) | `EgressPolicyStore` (elevated) | Claude Desktop |
| Managed Codex requirements | `%ProgramData%\OpenAI\Codex\requirements.toml` (`[features] in_app_updates = false`, `[features] daemon_updates = false`, `[feedback] enabled = false`, top-level `check_for_update_on_startup = false`) | `FileCodexRequirementsStore` (elevated, via `ICodexRequirementsStore`) | Codex desktop and CLI |
| Codex proxy-mode flags + privacy switches + managed network proxy | `~/.codex/config.toml` (`[features] respect_system_proxy = false`, `system_proxy_fallback = false`, `[analytics] enabled = false`, `[feedback] enabled = false`, top-level `check_for_update_on_startup = false`, `[features.network_proxy]` + `.domains`) | `CodexSettingsGuard` | the Codex CLI core |
| Codex proxy env | `~/.codex/.env` (`HTTP_PROXY`, `HTTPS_PROXY`, `ALL_PROXY`, `NO_PROXY`, `NODE_USE_ENV_PROXY`) | `CodexEnvFile` (sync + launcher refresh + WSL snippet) | the Codex CLI core |
| Codex flags + privacy switches + managed network proxy in the distro | `<distro>:~/.codex/config.toml` (`[features] respect_system_proxy = false`, `system_proxy_fallback = false`, `[analytics] enabled = false`, `[feedback] enabled = false`, top-level `check_for_update_on_startup = false`, `[features.network_proxy]` + `.domains`) | `WslConfigGuard` (the shared `CodexSettingsGuard` editor) | the Codex CLI core inside WSL |
| Claude launch flags | command line: `--proxy-server`, `--proxy-bypass-list` | `ClaudeLauncher` | Claude Desktop (Chromium) |
| Codex launch flags + env | package-context command line + PowerShell env | `CodexLauncher` | the Codex desktop app + its children |
| Browser profile files | profile dir: `user.js` / `Default/Preferences` + `.pnr-profile` | `BrowserProfileFiles` | Firefox / Chromium |

## Initialization

Written on demand: `pnr guard settings sync` / the GUI guards card / the WSL sync; the managed
policy files by `pnr guard policy on` / the guards card (elevated); refreshed by the Codex
launcher before every launch. The browser launch rewrites Firefox `user.js` and the
`.pnr-profile` marker (creating `prefs.js` when absent) and seeds a fresh Chromium profile folder
(`Default/Preferences` + marker). No Windows-side file of an app disabled in the config
(`claude.enabled`/`codex.enabled`) is written; the distro files are gated by
`wsl.syncClaude`/`wsl.syncCodex` alone.
With two profiles each file has one writer — the Claude profile owns Claude's files, the Codex
profile owns Codex's — so one file never carries two proxy endpoints
([Profiles](../domains/configuration/profiles.md)).

## Data Flow Across Boundary

Into the files: the AppProxyEndpoint URL, the `NO_PROXY`/bypass list (base entries fixed in
code + `bypassDomains` zones in two spellings + `directTlds` `*.tld` where the consumer knows
TLD wildcards), the privacy/attribution constants, the `respect_system_proxy = false` and
`system_proxy_fallback = false` flags, the Codex privacy switches (`analytics`/`feedback` off,
update check off) and the managed-network-proxy block. Into the policy key: the endpoint URL,
`disableWslSessions = 0` and `disableAutoUpdates = 1`. Into the Codex requirements file:
`[features] in_app_updates = false`, `[features] daemon_updates = false`,
`[feedback] enabled = false` and `check_for_update_on_startup = false` (foreign keys and
comments survive). The block's `domains`
entry allows every host; the permission profile, never this contract, decides whether the
sandbox has network. Out of the files: nothing is read except for the drift comparison (status)
and the `.env`-gateway-form acceptance.

## Error Propagation

- A malformed maintained file is never rewritten (`InvalidDataException`/`Unknown` status).
- A non-object `env`/root in `settings.json` is a hard refusal for the whole sync of that file.
- Backups (`.pnr-bak-<n>`, three slots, mtime-ordered, content-deduped) precede every
  content-changing rewrite of the app-owned files by a sync pass; the boot script's and the
  snippet's in-distro refreshes and the Codex requirements store make none.

## Breaking Change Checklist

If you change X, you MUST also update Y:

- Add/rename/remove a maintained key -> `ClaudeSettingsShape`/`CodexEnvFile` (or the config.toml
  editor), the sync status comparison (status = "every maintained value matches"), the WSL
  payload where it mirrors the shape, and the tests (`GuardTests`).
- Change the Codex proxy-mode flags or the network-proxy block -> `CodexSettingsGuard.FindValue`/
  `FindFallbackValue`/`Apply`/`ConfigUpToDate`/`NetworkProxyUpToDate`/`ApplyNetworkProxy`, the WSL copy
  (`WslConfigGuard`: the read probe, the `Evaluate` status comparison and the sync pass), the
  status wording (`CodexSettingsGuard.DescribeStatus`, `GuardService.BuildItems`, the
  `Main.Guard.Settings.Codex.*` strings), `docs/codex-proxy.md` (the flag and sandbox paragraphs)
  and `GuardTests`.
- Change the Codex privacy switches -> `CodexSettingsGuard.PrivacyUpToDate`/`ApplyPrivacy`/
  `ConfigUpToDate`, the WSL copy (the shared `ConfigUpToDate` and `ApplyPrivacy` call, the
  `Evaluate` status comparison), the status wording (`CodexSettingsGuard.DescribeStatus`, the GUI
  strings), `docs/codex-proxy.md` and `GuardTests`.
- Change the bypass/NO_PROXY construction -> every consumer spelling (Claude flags, Codex env,
  system proxy bypass, browser prefs/command line), `ClaudeEnvValues`, and `LauncherTests`/
  `BrowserProfileTests`/`GuardTests`.
- Change the policy value names or shape -> `EgressPolicyStore`, the status wording
  (`GuardService.PolicyDetailText`/`BuildItems`, `DiagnosticsService`, the
  `Main.Guard.Policy.*` strings) and `GuardTests`. The launcher's policy warning reads the URL
  alone and follows only a change of that value.
- Change the Codex requirements shape -> `CodexSettingsGuard.ReadRequirements`/`ApplyRequirements`/
  `RemoveRequirements`, `FileCodexRequirementsStore`, the status wording
  (`CodexRequirementsValues.Describe`, `GuardService.PolicyDetailText`), the elevated policy
  detail, `docs/codex-proxy.md` and `GuardTests`.
- Change the launch flag spellings -> `ClaudeLauncher`/`CodexLauncher`, the running-copy parser
  (`ParseProxyUrl`), and the docs (`docs/claude-proxy.md`, `docs/codex-proxy.md`).
