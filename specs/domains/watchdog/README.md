# Watchdog

## Purpose

Idle auto-stop: while the chain is up and nothing uses it, stop the app hosts inside the
running configured WSL distros and then the chain itself — so the tailnet node, the proxy and
the WSL app hosts do not linger unattended. The stopper lives only over a live chain and never
registers itself in autostart. The same in-distro pass, with one app selected, backs the
window's manual stop ([App stop](../launchers/app-stop.md)) — that caller does not need the
chain.

## Key Files

- `src/PrivateNetRouting.Core/Watchdog/WatchdogService.cs` — the idle-stop loop
- `src/PrivateNetRouting.Core/Watchdog/ClaudeUsageProbe.cs` — the activity signals (detail: [Usage probe](usage-probe.md))
- `src/PrivateNetRouting.Core/Watchdog/WslAppHost.cs` — in-distro app-host stopping (detail: [WSL app stoppers](wsl-app-stoppers.md))
- `src/PrivateNetRouting.Core/Watchdog/WatchdogSupervisor.cs` — stopper lifecycle (spawn/find/stop), autoStart hook
- `src/PrivateNetRouting.Core/Watchdog/WatchdogWorker.cs` — the `--watchdog-worker` body, one-stopper rules

## Core Types

- `IClaudeUsageProbe` answers "why is the chain in use"; null means idle, and a probe that cannot tell
  answers "in use".
- `WatchdogSupervisor` finds stoppers by process command lines: there is no pid file to go stale.

## Flow

```
every checkSeconds:  in use? -> wait for the next check
                     idle    -> stop the app hosts in the running distros
                             -> in use again? -> wait for the next check
                             -> try to stop the chain -> the stopper exits
```

The second look is there because the WSL pass takes minutes. The chain stop is the non-waiting one of
[Orchestration](../chain/orchestration.md): with another operation in flight the tick is skipped, and
a skip is not a failure.

**Two forms**: a detached worker, armed by the GUI checkbox and by `watchdog.autoStart` after every
successful raise, which outlives the application; and `pnr watchdog` in the foreground. A foreground
stopper refuses to start beside any other; a worker steps aside only for another worker with a lower
pid, so racing workers leave exactly one.

**Whose stopper it is**: this installation's directory and this profile. A command line that merely
mentions the watchdog is not a stopper.

The GUI checkbox is a choice, not a state: over a down chain it stays checked and waits for the next
raise.

## Invariants

- The stopper never runs over a down chain, and a completed chain stop takes it down —
  `WorkerRefusesToRunBesideALowerPidStopperOrOverAStoppedChain`.
- Activity that resumes at any moment before the stop keeps the chain —
  `ActivityRegainedDuringTheWslPassKeepsTheChain`, `ActivityRegainedBeforeTheStopLockKeepsTheChain`.
- A chain that cannot be stopped is given up after three failures in a row —
  `ChainStopThatKeepsFailingGivesUpAfterThreeTries`, `RegainedActivityResetsTheFailedStopCount`.
- One worker per profile — `ConcurrentStartsSpawnASingleWorker`, `ForegroundStopperRefusesBesideAWorkerWhateverThePids`.
- A stop touches only this profile's and this installation's stoppers and re-checks the identity before
  the kill — `FindFiltersStoppersByProfile`, `FindIgnoresAnotherInstallationsStopper`,
  `StopRechecksTheIdentityBeforeTheKill`.
- A failed WSL step does not keep the chain: nobody is using it, and a permanently broken WSL would
  otherwise disable the idle stop for good — `AFailingWslStopStillStopsTheChain`.
- The WSL pass never boots a distro.
- Nothing here is ever registered in autostart (AGENTS.md rule #4).

## Configuration

`watchdog.*`; keys, defaults and comments are in `config/appsettings.example.json`. What is easy to
get wrong:

- `checkSeconds` is both the poll interval and the window in which an activity still counts.
- Which app hosts are stopped in the distros follows `claude.enabled`/`codex.enabled` and
  `wsl.distros`; `wsl.mode` and the sync flags govern only the config sync.

## Extension Points

- A new activity signal: add it to `ClaudeUsageProbe.GetInUseReason` in priority order and
  keep the fail-closed rule (a throwing signal means "busy", never "idle").
- A new stoppable host inside a distro: extend `WslAppHostStopper` with its own pass, gated by
  its app-enabled flag.

## Related Specs

- [Usage probe](usage-probe.md) — the busy/idle signals
- [WSL app stoppers](wsl-app-stoppers.md) — the in-distro stop pass
- [App stop](../launchers/app-stop.md) — the owner's manual stop (one app, no chain needed)
- [Chain orchestration](../chain/orchestration.md) — the stop and the hooks
- [Activity marker](../activity-marker.md) — the freshness signal
