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

```csharp
public interface IElevatedCommandRunner {
    Task<ElevatedResult> RunAsync(string command, CancellationToken ct);
}
public sealed record ElevatedResult(bool Ok, string Detail);

public static class ElevatedHelperArguments {
    // <command-marker> --result-file "<path>" [--config "<path>"] [--env "NAME=value"]…
    public static string Build(string command, string resultFile, string? configPath,
                               IReadOnlyDictionary<string, string>? profileEnvironment);
    public static bool IsHelperCommand(string? arg);   // --elevated-* markers
}
```

## Flow

```
parent (unelevated)                     elevated copy of the same exe
  |  build command line (--result-file, --config, --env)     |
  |-- Process.Start(Verb="runas") -------------------------->|
  |                                  validate: result file shape, config path, stateDir
  |                                  pin system binaries/paths
  |                                  execute the command body (chain / guard)
  |                                  write result file (ok <detail> | fail <message>), atomic
  |<-- poll result file every 500 ms (uacWaitSeconds bound) --|
  cancel while waiting -> drop "<result>.cancel" marker -> helper aborts/kills what it started
```

## Behavior

**Invocation** (`ElevatedRunner.RunAsync`): both paths hand their blocking work off the caller's
thread. Already elevated (or bypassed) -> run in-process on the thread pool (no UAC); else
result-path preparation and self-exe `Process.Start` with `UseShellExecute=true,
Verb="runas"`, hidden window, run off the caller's thread. A declined UAC (`Win32Exception`)
becomes `ElevatedResult(false, "UAC declined: …")`.

**Command line**: `<command-marker> --result-file "<path>" [--config "<path>"] [--env
"NAME=value"]…`. `--env` carries the asking user's profile variables (`APPDATA`,
`LOCALAPPDATA`, `USERPROFILE`, `TEMP`, `TMP`) and the standard Windows location variables
(`WINDIR`, `SystemRoot`, `ProgramFiles`, `ProgramFiles(x86)`, `ProgramData`) — validated:
absolute, no double quote, `%` or line break, no trailing backslash, exact names; anything else is
dropped/refused. The helper expands config paths from that map only, so paths resolve as the
asking user, not as the administrator; a `%VAR%` outside the map is a validation error (never a
fallback to the process environment). `--config` is the running profile's config path (the
default profile's `appsettings.json` or `profiles\<name>.json`), so the elevated action —
including a stop requested from a cancelled start — applies exactly the profile that asked
([Profiles](../domains/configuration/profiles.md)).

**Result file**: under the pinned `%ProgramData%\PrivateNetRouting\elevated` directory, name
shape `<command>=<8-hex-nonce>.result`; content `ok <detail>` / `fail <message>`, written
atomically (temp + rename). The parent polls every 500 ms up to `uacWaitSeconds` and reads
once more at the deadline; with no result it drops the `.cancel` marker (a UAC prompt confirmed
late starts nothing) and reports the start as not confirmed. The `.cancel` suffix marker aborts
or kills an in-flight helper; results older than a day are
swept.

**What the helper refuses**: a result file outside the pinned shape, a non-absolute/non-`.json`
config path, a stateDir that is not an absolute inert local path ("refusing to create it as
administrator"). It also refuses to write through a reparse point: a junction or symlink in
place of the pinned directory or its parent, the result file or the helper log. The chain helper
pins the system Tailscale install for the daemon start
(differing `tailscaledPath`/`cliPath` values are warned and ignored); the guard helper
pins the system hosts file, PowerShell and Codex requirements file (`PinSystemLocations`).

**Command bodies**:
- `--elevated-start-daemon` — cancel-marker check, binary pinning, dev flag from the pinned
  binary's version, daemon start, listener wait (`daemonWaitSeconds`); the marker is checked
  before the listener probe on every iteration and again before reporting success. A mid-start
  cancel kills our sidecar processes of that profile (the shared `KillOurProcesses`) and waits
  up to 3 s until they are gone; a survivor fails the start.
- `--elevated-stop-chain` — optional `tailscale down` via the pinned CLI (skipped with a
  warning when absent), kill by statedir/socket, verify, "still there" -> failure.
- `--elevated-guard-*` — hosts block apply/remove, NRPT rule, firewall group, DNS cache flush
  (tolerant), HKLM policy apply/remove, and after a ban-on: warn-only DNS probes of each
  configured probe name.

## Error Handling

- Every command writes exactly one result file; failures are `fail <message>` content, not
  silent exits.
- A refusal is an immediate non-zero exit with the reason in the result file.
- `BanPartiallyRemovedException` (guard ban-off): every layer is attempted, then the
  aggregated failure is raised.
- Cancellation while waiting surfaces as `OperationCanceledException` and drops the `.cancel`
  marker so the helper aborts what it started. A helper aborted by the cancel marker reports a
  failure result (`cancelled before the start`/`cancelled before the stop`, not `ok`); a start
  cancelled mid-way stops the daemon it started and waits until it is gone.

## Invariants

- The privileged surface is exactly the commands above — nothing else runs elevated.
- A user-writable config value never names a binary or path the elevated side executes;
  system locations are pinned.
- The result file is the only channel from helper to parent; it lives in the pinned directory
  and matches the expected name shape.
- An already elevated host runs the command in-process — no nested UAC.
- Helper logs go to the pinned `chain-elevated.log` (chain commands) or `guard-elevated.log`
  (guard commands) regardless of the user's logging config.
- The helper only reads an existing config and never creates one; a missing file is a failure.

## Configuration

| Key | Default | Notes |
|---|---|---|
| `chain.tailscale.uacWaitSeconds` | 90 | how long the parent polls the result file |
| `logging.directory` | — | ignored in the helper (its log is pinned) |
| `powerShellPath` | system PowerShell | overridden to the system one in the guard helper |

The pinned helper directory (`%ProgramData%\PrivateNetRouting\elevated`) and the result-file name
shape are code constants (`ElevatedHelperTrust`), not config.

## Extension Points

- A new helper command: add the `--elevated-*` marker, teach `ElevatedHelperArguments.IsHelperCommand`
  and the hosts' dispatch (`Program.cs`, `HeadlessHost.cs`) about it, validate every new argument
  through `ElevatedHelperTrust`, and cover the refusal paths in `ElevatedHelperTests`.

## Related Specs

- [Security model](../architecture/security-model.md) — why the surface is this narrow
- [Chain sidecar](chain/sidecar.md) — the daemon commands' semantics
- [Guard](guard/README.md) — the guard commands' semantics
- [System boundary](../contracts/system-boundary.md) — `IElevatedCommandRunner` in the interface catalog
