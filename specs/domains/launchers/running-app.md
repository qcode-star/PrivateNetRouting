# Running App

## Role

The shared already-running machinery for both desktop apps: state scan, log report, and the
graceful-then-forced close behind the restart-consent flow and the owner's manual stop.

## Key Files

- `src/PrivateNetRouting.Core/Launcher/RunningApp.cs` — `RunningApp`, `RunningAppInfo`, `RunningAppState`, `IRunningAppCloser`, `WindowsRunningAppCloser`, `RunningAppCloseResult`

## Behavior

**Scan**: a process belongs to the app when its name *and* its install-path marker match; the name
alone would also catch the Claude Code CLI and the ChatGPT app. One process with our proxy URL makes
the whole family "through the proxy": the apps are single-instance, and their helper children do not
carry the flag.

**Close**: `WM_CLOSE` first, a bounded wait, a tree kill of what is left, then an honest count. The
result reports how many processes of the family went away, not how each of them went: children fall
with their parent, so a split into closed and killed would mislead.

## Error Handling

- A failed scan is a warning: a launch goes on as with "not running", a close reports that it could not
  check. Nothing is closed on a guess.
- A process we cannot open is counted as existing, but never closed or killed; survivors are reported,
  not retried.

## Invariants

- Processes are pinned by handle before anything is closed, so a recycled pid is never killed —
  `RestartPinsTheScannedProcessesBeforeClosingOrKillingAny`, `RealCloserKillsOnlyWhatItPinned`.
- System IME windows never receive `WM_CLOSE` — `TheRestartCloseSkipsTheSystemImeWindows`.
- Never an immediate kill: the application always gets its time to close.
- A process that only shares the name is not the app — `ClaudeCodeCliIsNotMistakenForTheDesktopApp`,
  `AProcessWhosePathMerelyContainsThePackageNameIsNotCodex`.

## Related Specs

- [Launchers](README.md) — who calls Inspect/Report/Close
- [App stop](app-stop.md) — the manual stop's Windows half
- [Updater](../updater/README.md) — its own close step before an update install, over the same window-closing primitive (`WindowCloser`)
- [Watchdog](../watchdog/wsl-app-stoppers.md) — the in-distro counterpart
