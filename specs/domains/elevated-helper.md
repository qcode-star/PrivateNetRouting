# Elevated Helper

## Purpose

The single elevation mechanism of the system: the application launches a copy of itself with
`runas` (the only UAC prompt) to execute one marked command — chain daemon start/stop or guard
ban/policy apply/remove — and reads the outcome from a result file. Everything a helper takes
on trust from the user-writable environment is validated and pinned.

## Key Files

- `src/PrivateNetRouting.Core/Chain/ElevatedChain.cs` — `ElevatedRunner`, `ElevatedChainCommands` (`--elevated-start-daemon`, `--elevated-stop-chain`), `ElevatedResult`, `IElevatedCommandRunner`
- `src/PrivateNetRouting.Core/Guard/GuardElevatedCommands.cs` — `--elevated-guard-ban-on/off`, `-policy-on/off`, `-all-on/off`
- `src/PrivateNetRouting.Core/SystemOps/ElevatedHelperArguments.cs` — command-line build/parse, `--config`/`--env` profile variables
- `src/PrivateNetRouting.Core/SystemOps/ElevatedHelperHost.cs` — the shared shell of every helper command: validation, profile environment, pinned log, pinning hook, result file
- `src/PrivateNetRouting.Core/SystemOps/ElevatedHelperTrust.cs` — pinned locations, result-file shape, atomic result writes

## Core Types

`ElevatedResult(Ok, Detail)` — the only thing that comes back; a declined UAC is a normal negative
result.

## Flow

```
parent                                             elevated copy of the same exe
  | command marker, --result-file, --config, --env    |
  |-- runas ----------------------------------------->| validate -> pin -> run one command
  |<-- polls the result file, bounded ----------------| write the result atomically
  | gives up or is cancelled -> drops a .cancel file ->| aborts, undoes what it started
```

## Behavior

**Whose environment**: a UAC prompt may be answered by another account. The parent passes the asking
user's folders as `--env`, and config paths are expanded from that map only. `--config` names the
profile that asked.

**What the user's files may not decide**: the config and the environment are writable without rights, so
the helper takes system locations (the tailscale install, hosts, PowerShell, the Codex requirements
file, its own log and the result directory) from constants and warns when the config says otherwise.

**What it refuses**: a result file outside the pinned directory
(`%ProgramData%\PrivateNetRouting\elevated`) or name shape, a config that is not an
absolute local `.json`, a state directory it would create at an unsafe path, and a reparse point in
place of what it writes into the pinned directory (the directory itself, the log, the result): a
junction planted there would redirect an administrator's write. The state directory is the user's own
choice in the config, so only the shape of its path is checked, not what it resolves to.

**Late answers**: when the parent stops waiting it leaves a cancel marker, so a UAC prompt confirmed
later changes nothing, whatever the command. A daemon caught in the middle of its start is taken down
again; a guard action that already began runs to its end — a half-applied ban is worse than a whole one.

**Already elevated**: the command runs in-process, without a second prompt.

## Error Handling

- Every command writes exactly one result, a refusal included —
  `AHelperThatCannotLoadTheConfigReportsAFailureInsteadOfWritingNothing`.
- An unfinished or held result file is "not yet", not an error — `AnUnfinishedResultIsNotAnAnswerYet`,
  `AResultThatTheWriterStillHoldsIsNotAnError`; the file is read once more at the deadline —
  `AResultWrittenInTheLastDelayIntervalIsStillReturned`.
- A cancelled helper runs nothing — `AHelperWithACancelMarkerDoesNotRunItsCommand`.
- A cancelled helper reports a failure, never success —
  `AMidStartCancellationAfterTheListenerAppearsStopsItInsteadOfReportingSuccess`.

## Invariants

- The privileged surface is exactly the marked commands (`--elevated-start-daemon`,
  `--elevated-stop-chain`, `--elevated-guard-*`); the application itself is never restarted elevated.
- No value writable by the user names a binary or a system path the elevated side uses —
  `ChainBinariesArePinnedToTheStandardInstall`, `ElevatedHelperPinsPowerShellAndHostsToTheSystem`.
- Nothing is written outside the pinned directory on the word of an argument —
  `AWellNamedResultFileOutsideThePinnedDirectoryIsRefused`, `TheHelperLogIsPinnedToTheElevatedDirectory`.
- Config paths resolve as the asking user, never as the administrator —
  `TheHelperConfigIsExpandedWithTheAskingUsersVariables`.
- The helper only reads a config and never creates one — `TheHelperConfigLoadNeverCreatesAMissingFile`.
- Waiting for UAC never blocks the caller's thread — `RunAsPathDoesNotBlockTheCaller`.

## Configuration

`chain.tailscale.uacWaitSeconds` bounds the wait for the user. `logging.directory` and
`powerShellPath` are ignored in the helper, its locations are constants of `ElevatedHelperTrust`.

## Extension Points

- A new helper command: add the `--elevated-*` marker, teach `ElevatedHelperArguments.IsHelperCommand`
  and the hosts' dispatch (`Program.cs`, `HeadlessHost.cs`) about it, validate every new argument
  through `ElevatedHelperTrust`, and cover the refusal paths in `ElevatedHelperTests`.

## Related Specs

- [Security model](../architecture/security-model.md) — why the surface is this narrow
- [Chain sidecar](chain/sidecar.md) — the daemon commands' semantics
- [Guard](guard/README.md) — the guard commands' semantics
- [System boundary](../contracts/system-boundary.md) — `IElevatedCommandRunner` in the interface catalog
