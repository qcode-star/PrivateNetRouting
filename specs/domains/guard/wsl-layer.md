# WSL Layer

## Role

The optional in-distro half of the guard: a boot-layer runner wired into `/etc/wsl.conf`, a
startup script that refreshes the proxy address at every distro start, a Codex proxy-env
snippet, and the Claude and Codex settings sync into every configured distro.

## Key Files

- `src/PrivateNetRouting.Core/Guard/WslConfigGuard.cs` — `WslConfigGuard`, `NormalizeLf`, `DistroPayload`, boot-layer planning, per-distro sync/status
- `src/PrivateNetRouting.Core/Guard/WslConfigGuard.Remove.cs` — the removal (`guard wsl off`)

## Behavior

Inside a distro `127.0.0.1` is the distro itself, so the proxy address is the WSL NAT gateway. It
changes between WSL restarts, which is why it is recomputed at boot and at shell start instead of
being written once. In a skipped shape the address is the external upstream's and is baked in.

**Layer switch** (`wsl.mode`): `off`, no configured distro or both sync flags off — the layer is off;
`auto` — on when WSL answers and a configured distro is installed.

**Boot wiring**: `[boot] command` points at our marked runner, which executes every script of the
startup directory in name order and goes on past a failing one.

| Command in `wsl.conf` | Action |
|---|---|
| empty | install the runner |
| runs our runner path | keep the command, keep the runner file current (a foreign file there is replaced) |
| anything else | keep it as `00-user-boot-command.sh`, which runs first |

The preserved command is started in the background, as WSL itself ran it: a foreground daemon there
must not hold back the proxy refresh — `BootRunnerDoesNotWaitForTheOwnersCommand`.

A command that already runs the runner is never adopted: the runner would call itself at every boot.
The runner also refuses to start from inside itself, for command shapes the planner does not know.

**Startup script** (root, every distro start): refreshes the proxy address in the user's
`settings.json`; `NO_PROXY` is left to the sync. It also hands a root-owned `~/.claude` back to the
user — the directory only.

**Codex snippet** (`wsl.proxyEnvPath`): exports the proxy env **only** to shells that Codex starts;
ordinary shells, apt, pip and git stay direct. It also rewrites `$CODEX_HOME/.env`, because the core
applies that file over the exported env.

**Codex `config.toml`** gets the same shape as on Windows, through the same editor
([Settings sync](settings-sync.md)).

A distro is `On` only when every maintained value matches; an unknown gateway is `Partial`. Status and
sync skip a distro that is not running, with a reason: neither starts one.

**Removal** (`guard wsl off`) undoes the layer in the running distros, the profile's halves only,
whatever `wsl.mode` says. The runner is taken out of `wsl.conf` and the owner's command put back
only when nothing else needs the runner: other scripts in the startup directory, or a preserved
command edited by hand, keep it — `WslOffKeepsTheBootRunnerWhileTheOwnersScriptsNeedIt`,
`WslOffRemovesOurFilesAndGivesTheOwnersBootCommandBack`. Only files carrying our marker are
deleted, each after a backup copy. A preserved command script that `wsl.conf` runs directly is not
removed either — `WslOffKeepsThePreservedScriptThatWslConfRunsItself`.

## Error Handling

- A failing distro never stops the others — `WslSyncReportsADistroWhoseScriptDidNotRunAndKeepsGoing`,
  `WslDistroWithARepeatedJsonKeyDoesNotStopTheOthers`.
- `wsl.exe` can exit 0 after bash failed: a script succeeded only if it printed its `PNR=ok` marker.
- With `wsl.syncClaude` a distro without `python3` gets none of the Claude files, because the
  boot-time refresh needs it — `WslWithoutPython3IsReportedAndSyncRefuses`.
- The Claude half, the Codex env and the Codex config are written independently: a refusal of one
  still fails the distro but does not leave the others stale —
  `WslSyncRunsTheCodexHalfWhenTheClaudeHalfFails`.
- A file with a shape the editors cannot extend is left untouched and fails that distro with the
  reason — `WslSyncRefusesADistroSettingsFileWhoseRootOrEnvIsNotAnObject`,
  `WslSyncRefusesConflictingCodexNetworkShapesInTheDistroConfig`.
- A failed `~/.claude` handback fails the sync, but never the boot script: its proxy write matters
  more — `ClaudeDirectoryRepairTouchesOnlyARootOwnedDirectoryOfAnOrdinaryUser`.

## Invariants

- Everything sent into a distro is LF-only; a CRLF checkout would silently break bash —
  `WslBuildersEmitLfOnlyScripts`, `WslSyncSendsLfOnlyScriptsAndPayloads`.
- Config values cannot steer a root write: paths and names are validated, the startup script lives in
  a dedicated directory, values are shell-quoted —
  `ValidatorRejectsMalformedBanListsAndUnsafeWslPathsAndNames`,
  `WslSyncRefusesAStartupScriptOutsideADedicatedDirectory`,
  `ConfigValuesInTheDistroScriptsAreShellQuoted`.
- File content cannot forge the probe's markers: bodies travel as base64 —
  `Base64ProbeBodiesCannotForgeTheEndMarker`.
- A user's boot command survives as it was — `WslSyncPreservesForeignBootCommandAsTheFirstStartupScript`,
  `BootCommandIsReadTheWayWslConfParsesIt` — and the runner never loops —
  `WslBootLayerPlanAndWslConfEdits`, `BootRunnerRefusesToReenterItself`.
- Ordinary shells never see the proxy env — `CodexProxyEnvScriptExportsTheProxyToCodexShellsOnly`.
- A file the sync merges into (`settings.json`, `config.toml`, `wsl.conf`) is replaced only if it
  still holds what was read; the owner or the app may edit it meanwhile —
  `WslSyncRefusesToOverwriteAFileThatChangedSinceItWasRead`.
- Every write is verified, is atomic where the directory allows it, and never follows a failed
  backup — `WslWriteScriptsVerifyEveryWriteAndNeverOverwriteAfterAFailedBackup`,
  `WslSyncScriptsUsePrivateUniqueTempFilesAndCleanThemUp`.
- `wsl.syncClaude` owns the boot runner, the startup script and `settings.json`; `wsl.syncCodex` owns
  the snippet, `config.toml` and `.env`. They alone gate the distro files, so two profiles never
  write the same one ([Profiles](../configuration/profiles.md)).

## Related Specs

- [Guard](README.md) — how the layer votes in the status
- [Settings sync](settings-sync.md) — the maintained shapes written into the distro
- [Watchdog WSL stoppers](../watchdog/wsl-app-stoppers.md) — the same distro list, stopping instead of syncing
- [Configuration](../configuration/README.md) — `wsl.*` keys
