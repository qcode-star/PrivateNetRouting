# CLI

## Purpose

The headless `pnr` console: every chain/proxy/guard/launch/update/log verb of the system, with
exit codes scripts can rely on, plus the hidden worker and elevated-helper bodies.

## Key Files

- `src/PrivateNetRouting.Cli/Program.cs` — `Main` dispatch, exit codes; the verbs in the `Program.*.cs`
  partials (launch, update, guard, logs, help)
- `src/PrivateNetRouting.Core/Cli/CliOptions.cs` — the option parsers, in Core so they are tested

## Core Types

The CLI has no domain model: it composes `ProxyRuntime` and maps outcomes to exit codes. The verbs and
their options are listed by `pnr help`.

## Flow

```
arguments -> hidden role?  run its body
          -> validate the verb and the options -> load the profile's config -> run -> exit code
```

**Exit codes** are the contract with scripts:

| Code | Meaning |
|---|---|
| 0 | success, or a normal no-op: a declined restart, a browser already running, a skipped proxy shape, `codex wsl status` of an unconfigured feature |
| 1 | a failure, a refusal, `NoChange` of an update, a ban that does not hold (`guard status --live`), both watchdog refusals, an invalid `--profile` |
| 2 | `check` found the chain dead; a helper without `--result-file` |
| 130 | cancelled with Ctrl+C, at a `[y/N]` prompt too |

**Commands that leave a client behind** (`chain up`, the launches, `browser`, the updates, and their
failure paths) wait for the idle stopper to be armed and hand the in-process proxy over to a detached
worker before they exit; otherwise the client would lose its proxy together with the console. A failed
handover makes the exit code non-zero.

**Prompts**: a flag answers in advance (`--yes`, `--restart`). `launch` with redirected input takes "no
restart" and goes ahead; any other prompt whose input ends without an answer is not a "no": nothing is
started and the exit code is 1.

## Invariants

- A flag the chosen mode would ignore is an error — `UpdateModesRefuseTheFlagsTheyWouldIgnore`.
- A malformed command is refused before the config is loaded, so a typo never creates the default
  config file.
- `--check-only` changes nothing: no application is started and no chain is raised, a dead one is
  exit 1 — `CheckOnlyReportsADeadProxyWithoutRaisingOrStartingClaude`,
  `CheckOnlyReportsADeadProxyWithoutRaisingOrStartingCodex`.
- A cancelled command leaves the chain links it raised up
  ([Orchestration](chain/orchestration.md)).
- The hidden markers are the same in both hosts ([Host <-> Core](../contracts/host-core.md)).
- Output is English and UTF-8.

## Configuration

No keys of its own.

## Extension Points

- A new verb: compose from `ProxyRuntime`, map outcomes to the exit-code conventions above,
  and keep prompts skippable behind a flag (the `--yes`/`--restart` pattern) for scripted use.

## Related Specs

- [Host <-> Core](../contracts/host-core.md) — the facade and exit contracts
- [Chain](chain/README.md), [Guard](guard/README.md), [Updater](updater/README.md) — the verbs' bodies
- [App shell](app-shell/README.md) — the GUI counterpart
