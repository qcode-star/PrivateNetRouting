# WSL App Stoppers

## Role

`WslAppHostStopper` — stop the Claude and Codex app hosts inside the running configured WSL
distros. Two callers: the idle auto-stop (both apps enabled in the config, as the first
(minutes-long) step before the chain stop) and the owner's manual stop (exactly one app, from
the window — [App stop](../launchers/app-stop.md)).

## Key Files

- `src/PrivateNetRouting.Core/Watchdog/WslAppHost.cs` — `WslAppHostStopper`, `IWslProcessRunner`/`WslProcessRunner`, `IWslAppHost`, `WslHostState`

## Behavior

One root script per running configured distro; the caller chooses the passes.

**Codex**: a process counts only with both `CODEX_HOME` in its environment and `app-server` on its
command line, because a user may export `CODEX_HOME` in every shell. The descendants go with it. The
targets are fixed by the first scan, so nothing started later is caught.

**Claude**: the remote daemon is asked to stop by its own binary over RPC, which lets it close its
sessions; signals are the escalation, and sessions left without a daemon get signals directly. The RPC
runs as the distro's configured user, and only when the daemon, its socket and its binary belong to
that user.

The result is the worst of what the selected passes saw: stuck, stopped, nothing to stop. A Codex-only
stop does not report Claude hosts that keep running.

## Error Handling

- A distro that hangs or fails is reported as stuck with the reason, and the next one is visited —
  `StopperTimesOutAWedgedDistroAndMovesOn`, `StopperReportsABrokenDistroAsStuckAndMovesOn`.
- `wsl.exe` exit codes hide bash failures: a script that did not print its final state counts as stuck.
- A failed listing of the distros fails the run, it is not "nothing running" —
  `ListingFailureIsARunFailureNotNothingRunning`.

## Invariants

- Only running, configured distros are touched; nothing is booted or shut down —
  `DistroNotRunningSkipsBash`.
- A binary from a user's home is never executed as root —
  `StopScriptRunsTheClaudeRpcStopAsTheConfiguredUser`.
- The script never targets itself or its ancestors — `StopScriptNeverTargetsItselfOrItsAncestors`.
- Scripts are LF-only — `ScriptInputIsNormalizedToLf`.

## Related Specs

- [Watchdog](README.md) — where this pass runs in the idle loop
- [App stop](../launchers/app-stop.md) — the manual caller, one app at a time
- [Guard WSL layer](../guard/wsl-layer.md) — the distro configuration shared with the sync
- [Running app](../launchers/running-app.md) — the Windows-side counterpart
