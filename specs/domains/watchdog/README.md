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

```csharp
public interface IClaudeUsageProbe {
    string? GetInUseReason(TimeSpan idleWindow);   // null = idle; fail-closed
}
// WatchdogSupervisor: WorkerMarker = "--watchdog-worker"
//   StartAsync / StopAsync / FindStopperPids / TrackAutoStart / LastAutoStart
```

## Flow

```
RunAsync(loop):
  every watchdog.checkSeconds (first poll after one interval):
    reason = usageProbe.GetInUseReason(checkSeconds)
    busy?  -> Debug log, continue
    idle:
      Info "auto-stop"
      stop app hosts in RUNNING configured distros   (WSL step; skipped when none)
      re-check activity   (only when the WSL step ran — minutes passed)
      still idle -> Chain.TryStopIdleAsync through the orchestrator:
                     one non-waiting attempt at both operation locks,
                     activity re-checked under them (a chain raise touches the
                     activity marker where a local proxy runs, so a chain
                     raised meanwhile reads as in use there)
        skipped (false: another operation in flight or activity resumed)
              -> tick ends without stopping, not counted as a failure
        stopped -> stopper exits
        failure -> ChainStopFailedException counted;
                   3 consecutive -> give up, rethrow, stopper exits
```

Logging: every tick is Debug; Info carries only a busy-reason change and the auto-stop itself.

**Stopper forms**:
- GUI idle-stop checkbox and auto-start -> detached worker (`--watchdog-worker` spawned through `cmd`, stderr to
  `watchdog.err.log`) that outlives the application and switches itself off after the idle
  stop. Never written to autostart.
- `pnr watchdog` -> foreground stopper in the terminal.

**One stopper at a time** (`WatchdogWorker.RefusalReason`): the foreground form refuses beside
any running stopper (exit 1 — a refusal); a worker steps aside only for another worker
with a lower pid (never for a foreground stopper — a race leaves the worker); a stopped chain
refuses ("nothing to watch"). Spawn is serialized by `watchdog.spawn.lock` (fail-open).

**Liveness/identity**: read from process command lines (WMI prefilter, then exact argument
splitting): the GUI/worker form by the `--watchdog-worker` marker, `pnr.exe` by `watchdog` as
the first argument after the global options (`pnr logs show watchdog` is not a stopper); the
executable directory must be this installation's, and the profile must match (`--profile` in
the command line; a default-profile worker carries none) — one profile's stop, chain-stopped
hook or status never touches another profile's stopper. Stop pins each stopper's process handle,
re-checks its identity and kills its process tree (pid-reuse guard), sparing the calling stopper.

**autoStart** (`watchdog.autoStart`, default on): after every successful chain raise the
orchestrator's hook re-arms the stopper fire-and-forget (tracked so a CLI can await it before
exit). The chain-stopped hook takes the stopper down (the calling stopper spares itself and
exits). In the GUI the flag is the idle stopper's single checkbox: checked starts the stopper
now (over a live chain) and keeps it armed; unchecked stops it; a down chain shows "waiting for
the chain" until the next raise. The CLI uses `pnr watchdog` (foreground) for the same
lifecycle.

## Invariants

- The stopper cannot run over a down chain: the GUI checkbox keeps the choice but starts
  nothing (the next raise arms it), and `pnr watchdog` refuses.
- Racing workers leave exactly one, chosen by the pid tie-break. Foreground stoppers take no
  tie-break: two started at the same instant can both refuse.
- The WSL pass never boots a distro — only already running ones are visited.
- A completed chain stop takes the stopper down through the chain-stopped hook.
- Nothing here is ever registered in autostart (AGENTS.md rule #4).

## Configuration

| Key | Default | Notes |
|---|---|---|
| `watchdog.checkSeconds` | 600 | poll interval and activity window |
| `watchdog.autoStart` | `true` | re-arm after every successful raise |
| `watchdog.workerStartWaitSeconds` / `workerStopWaitSeconds` | 15 / 10 | worker spawn/stop bounds |
| `wsl.distros`, `claude.enabled`, `codex.enabled` | — | which distros and app hosts the WSL step stops; `wsl.mode` and the sync flags govern only the config sync |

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
