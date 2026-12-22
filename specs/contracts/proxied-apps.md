# Contract: Application <-> Claude/Codex Files

## Boundary Rule

The application maintains only the keys and files listed here inside the two desktop apps'
own configuration; every other byte of those files belongs to the app and must survive.

## Interfaces

| Maintained shape | File | Maintained by | Consumed by |
|---|---|---|---|
| Claude Code proxy env + privacy + attribution | `~/.claude/settings.json` | `ClaudeSettingsGuard` (sync), the WSL startup script (proxy env keys) | the Claude Code engine |
| Managed egress policy | HKLM `SOFTWARE\Policies\Claude` (`egressProxyUrl`, `disableWslSessions = 0`, `disableAutoUpdates = 1`) | `RegistryEgressPolicyStore` (elevated) | Claude Desktop |
| Managed Codex requirements | `%ProgramData%\OpenAI\Codex\requirements.toml` (`[features] in_app_updates = false`, `daemon_updates = false`, `[feedback] enabled = false`, top-level `check_for_update_on_startup = false`) | `FileCodexRequirementsStore` (elevated) | Codex desktop and CLI |
| Codex proxy-mode flags + privacy switches + managed network proxy | `~/.codex/config.toml`, on Windows and in the distros (`[features] respect_system_proxy = false`, `system_proxy_fallback = false`, `[analytics] enabled = false`, `[feedback] enabled = false`, top-level `check_for_update_on_startup = false`, `[features.network_proxy]` + `.domains`) | `CodexSettingsGuard`; `WslConfigGuard` through the same editor | the Codex CLI core |
| Codex proxy env | `~/.codex/.env` (`HTTP_PROXY`, `HTTPS_PROXY`, `ALL_PROXY`, `NO_PROXY`, `NODE_USE_ENV_PROXY`) | `CodexEnvFile` (sync + launcher), the WSL snippet | the Codex CLI core |
| Launch flags | command line: `--proxy-server`, `--proxy-bypass-list` | `ClaudeLauncher`, `CodexLauncher` | the Chromium half of both apps |
| Browser profile files | profile dir: `user.js` / `Default/Preferences` + `.pnr-profile` | `BrowserProfileFiles` | Firefox / Chromium |

Why each key is there: [Settings sync](../domains/guard/settings-sync.md).

## Initialization

Written on demand by the sync and policy actions; the Codex `.env` also before every Codex launch, and
Firefox's `user.js` before every browser launch. On Windows an app disabled in the config gets nothing
written; in the distros `wsl.syncClaude`/`wsl.syncCodex` alone decide. With two profiles every file has
one writer, so it never carries two proxy addresses ([Profiles](../domains/configuration/profiles.md)).

## Data Flow Across Boundary

In: the `AppProxyEndpoint` address, the bypass list (fixed local entries, the `bypassDomains` zones in
both spellings, `directTlds` where the consumer knows wildcards) and the constants of the table.
Out: nothing but the comparison for the status. The network-proxy block allows every host: whether the
sandbox has network at all is decided by the app's permission profile, never by this contract.

## Error Propagation

- A malformed file, or one whose shape cannot be extended safely, is never rewritten: the sync refuses
  it with the reason.
- A sync pass backs a file up before it changes the content; the in-distro refreshes and the
  requirements file make no backup.

## Breaking Change Checklist

If you change X, you MUST also update Y — the compiler shows none of this:

- Any maintained key -> writing *and* the status comparison ("every maintained value matches"), the WSL
  copy, the status wording (Core text and the `Main.Guard.*` strings), the guard tests.
- The Codex flags, the privacy switches, the network-proxy block or the requirements file -> also
  `docs/codex-proxy.md`.
- The bypass list -> every spelling of it: Claude and Codex flags, the env of both, the system proxy
  bypass, the browser files.
- The Claude policy values -> also the wording in `DiagnosticsService`. The launcher's policy warning
  reads the address alone.
- The launch flags -> the parser that recognises a running copy (`ParseProxyUrl`),
  `docs/claude-proxy.md`, `docs/codex-proxy.md`.
