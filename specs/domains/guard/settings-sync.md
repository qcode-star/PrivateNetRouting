# Settings Sync

## Role

The maintained shape of the two desktop apps' own configuration files: Claude Code's
`settings.json`, Codex's `config.toml`, `CODEX_HOME/.env` and the machine-wide `requirements.toml` —
surgical edits on Windows and (via the WSL layer) inside distros.

## Key Files

- `src/PrivateNetRouting.Core/Guard/ClaudeSettingsShape.cs` — the maintained key manifest
- `src/PrivateNetRouting.Core/Guard/ClaudeSettingsGuard.cs` — `ClaudeSettingsGuard`, `ClaudeEnvValues`, backup machinery
- `src/PrivateNetRouting.Core/Guard/BackupSlots.cs` — the numbered backup-slot contract shared by the C# writers and the WSL bash helpers
- `src/PrivateNetRouting.Core/Guard/CodexSettingsGuard.cs` - the `[features]` flags, privacy switches, managed network-proxy block and managed requirements editor
- `src/PrivateNetRouting.Core/Guard/TomlLineEditor.cs` - line-level TOML editing under that guard
- `src/PrivateNetRouting.Core/Guard/CodexEnvFile.cs` - the `.env` merge (shared with the Codex launcher)
- `src/PrivateNetRouting.Core/Guard/CodexRequirementsStore.cs` - the elevated machine-wide Codex requirements store

## Behavior

The exact keys are in `ClaudeSettingsShape`, `CodexSettingsGuard` and `CodexEnvFile`; the list of
files and owners is in [Proxied apps](../../contracts/proxied-apps.md). Why the shape is what it is:

**Claude `settings.json`** — the proxy address in every spelling the engine and its libraries read,
`NO_PROXY` built from `bypassDomains`, the privacy switches, and no commit attribution.
`CLAUDE_CODE_PROXY_RESOLVES_HOSTS` keeps name resolution on the proxy: the local resolver is
poisoned by the ban.

**Codex `.env`** is the transport. The desktop app strips the inherited proxy env from the processes
it spawns, and the CLI core loads this file itself. `NODE_USE_ENV_PROXY` is there because Codex's
helpers are Node programs that ignore the proxy env without it. At rest the file may hold the
loopback form or the WSL-gateway form (private IPv4, same port): both are up to date, because the
launcher and the WSL snippet each restore their own form before use.

**Codex `config.toml`** keeps every other route closed:

- `respect_system_proxy = false` — with `true` the core asks the system proxy first and, when that
  is off, pins a direct route and ignores `.env`: login and account requests go direct and fail.
- `system_proxy_fallback = false` — it is on by default and lets the bootstrap calls retry through
  the system proxy, the one route outside the proxy env.
- `[features.network_proxy]` with `allow_upstream_proxy` — sandboxed commands leave through our
  proxy too. It allows every host on purpose: it chains traffic, it does not filter it.
- `[analytics]`/`[feedback]` off and no startup update check. `analytics` is the master switch: the
  desktop shell's error and website reporting follow it.

**Codex `requirements.toml`** (machine-wide, written by the elevated policy action) switches off the
app's own updaters, which `config.toml` cannot; `pnr codex update` is the manual way. A
cloud-managed workspace policy ranks above this file.

Codex commit attribution is a server-side account setting (`commit_attribution_enabled`), so there
is nothing to maintain locally.

**Backups**: three `<name>.pnr-bak-<n>` slots, deduplicated by content, oldest reused. The contract
(`BackupSlots`) is shared with the bash helpers of the WSL scripts.

## Error Handling

- A file whose shape the editor cannot extend safely (a non-object `env` or root, inline or dotted
  Codex tables, a maintained value spread over several lines) is refused and left byte for byte — `SettingsSyncRefusesANonObjectRootOrEnvAndLeavesTheFileUntouched`,
  `CodexNetworkProxyRefusesConflictingShapesAndLeavesTheFileUntouched`,
  `CodexPrivacyRefusesShapesItCannotEditSurgically`, `CodexEditorsRefuseANonTableFeaturesValue`,
  `CodexEditorsRefuseToRewriteAMultiLineValue`.
- One app's failure never stops the other's sync — `SettingsSyncIsolatesTheFailingApplication`. The
  same holds between Codex's `config.toml` and `.env` —
  `CodexSyncWritesTheEnvFileEvenWhenTheConfigCannotBeExtended`.

## Invariants

- Only the maintained keys change; foreign keys survive, and in `config.toml` and `.env` every foreign
  line does — `SettingsSyncPreservesKeysAndBackups`,
  `CodexSettingsSyncAddsSectionAndKeepsEveryOtherLine`, `CodexEnvApplyMergesKeysAndKeepsForeignLines`,
  `CodexRequirementsShapeIsAppliedSurgicallyAndRemoved`. Foreign comments in `requirements.toml` are
  the owner's content too; `settings.json` is re-serialised, so its comments are lost.
- A backup precedes every content-changing rewrite by a sync pass; an unchanged file is not written —
  `SettingsBackupDeduplicatesAndReusesSlots`. The requirements file and the in-distro refreshes at
  boot and at shell start make no backup.
- A top-level Codex key never lands below a table header, where it would belong to that table —
  `CodexPrivacyPutsTheUpdateCheckBeforeTheFirstTable`.
- Proxy values always name the `AppProxyEndpoint` — `SettingsSyncPointsAtTheUpstreamWhenSkipped`.
- With the chain down the CLI cores that read the proxy entries have no route — they never fall
  back to a direct one. `guard settings off` and `guard wsl off` are the way out, and they take
  back the proxy half only: an entry goes when it holds what the sync writes (our address, the
  maintained Codex values); privacy, attribution and foreign values stay —
  `RemovingTheCodexProxyPartRestoresTheOwnersConfig`,
  `RemovingTheEnvProxyTakesOnlyTheValuesPointingAtUs`,
  `RemovingTheClaudeProxyEnvKeepsPrivacyAttributionAndForeignKeys`. The window has no button for
  it, and "Enable all" has no opposite.
- The guard never edits `[permissions]` or `default_permissions`: whether the Codex sandbox has
  network is the app's decision.
- One writer per file: `claude.enabled`/`codex.enabled` split the Windows files between the profiles,
  `wsl.syncClaude`/`wsl.syncCodex` the distro files ([Profiles](../configuration/profiles.md)).

## Related Specs

- [Guard](README.md) — status semantics (`On` = zero drift)
- [WSL layer](wsl-layer.md) — the in-distro copy of this shape
- [Proxied apps](../../contracts/proxied-apps.md) — the contract these files belong to
- [Codex launcher](../launchers/codex.md) — the same `.env` refreshed at launch
