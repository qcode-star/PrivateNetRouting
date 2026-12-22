# App Stop

## Role

The owner's manual stop of one desktop app: its processes on Windows and its hosts inside the
running configured WSL distros, exposed as `ProxyRuntime.AppStopper` and the two buttons under
the launch row.

## Key Files

- `src/PrivateNetRouting.Core/Launcher/AppStopper.cs` — `AppStopper`, `AppStopTarget`, `AppStopResult`
- `src/PrivateNetRouting.Core/Launcher/RunningApp.cs` — the Windows close (`RunningApp.CloseAsync`, `IRunningAppCloser`)
- `src/PrivateNetRouting.Core/Watchdog/WslAppHost.cs` — the WSL pass (`WslAppHostStopper`, one app's flags)
- `src/PrivateNetRouting.App/MainWindow.xaml` + `.xaml.cs` — the stop row, `RunStopAppAsync`, `ReportAppStop`

## Behavior

The WSL pass runs only after the Windows close has returned: a closing app may restart its WSL host
while its own process is still alive — `WslPassRunsAfterTheWindowsClose`.

The result keeps the halves apart: what was closed on Windows, what happened in WSL, what survived.
The window says it in words, "nothing to stop" and "not confirmed" included.

The operation cannot be cancelled and never paints the chain rail; launches wait until it ends.

## Error Handling

- A `wsl.exe` failure is the state of the WSL half, with its reason, and keeps the Windows half —
  `AWslFailureKeepsTheWindowsHalfOfTheResult`; a cancellation stays one — `ACancelledStopStaysCancelled`.
- A failed process scan is "not checked", never "not running" —
  `AFailedProcessScanIsNotReportedAsNotRunning`.
- A survivor or a stuck distro is reported, never retried —
  `WindowsSurvivorsAndAStuckWslStopAreReported`.

## Invariants

- Only the target app is touched: CLI processes with the same image name and the other desktop app stay
  — `StopClaudeClosesItsProcessesAndRunsOnlyTheClaudeWslPass`, `StopCodexUsesOnlyTheCodexPass`.
- An app disabled in the config is not stopped — `DisabledAppIsNotStoppedAtAll`.
- No distro is booted for a stop, and the chain is never touched.
- The desktop apps are machine-wide: a stop from any profile's window stops the app for every profile.

## Related Specs

- [Launchers](README.md) — the launch/restart flow and its scoped consent rule
- [Running app](running-app.md) — the Windows close contract
- [WSL app stoppers](../watchdog/wsl-app-stoppers.md) — the in-distro pass reused here
- [Chain card](../app-shell/chain-card.md) — the UI row and the busy interlocks
- [ADR-008](../../decisions/008-manual-app-stop.md)
