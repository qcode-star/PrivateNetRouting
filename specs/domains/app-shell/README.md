# App Shell

## Purpose

The WPF host: one single-instance process per profile with a tray icon, the main window (chain
card, guards card, the launch/stop row), the update/diagnostics/profile windows, and the
windowless roles (detached proxy worker, idle stopper, elevated helper commands) that run before
WPF starts. Profiles: [Profiles](../configuration/profiles.md).

## Key Files

- `src/PrivateNetRouting.App/Program.cs` — `Main`: `HeadlessHost.TryRun` first, else WPF
- `src/PrivateNetRouting.App/HeadlessHost.cs` — windowless roles + crash logging
- `src/PrivateNetRouting.App/App.xaml` + `src/PrivateNetRouting.App/App.xaml.cs` — `ShutdownMode`, single-instance mutex + events, tray wiring, exit paths, startup checks
- `src/PrivateNetRouting.App/TrayIcon.cs` — the WinForms `NotifyIcon` menu and balloon;
  `src/PrivateNetRouting.App/DarkMenuRenderer.cs` paints the menu in the application's colours
- `src/PrivateNetRouting.App/MessageDialog.xaml` (+ code-behind) — every question and message of the
  application
- `src/PrivateNetRouting.App/AppIcons.cs` — the icon family (`Assets/*.ico`) for the windows, the
  tray and the profile's desktop shortcuts, picked by [the profile's icon variant](../configuration/profiles.md#identity)
- `src/PrivateNetRouting.App/MainWindow.xaml` + `src/PrivateNetRouting.App/MainWindow.xaml.cs` — the
  window: chain card, guards card, the launch actions with their stop buttons. The partial files beside
  it hold one area each: `src/PrivateNetRouting.App/MainWindow.Chain.cs` (detail: [Chain card](chain-card.md)),
  `src/PrivateNetRouting.App/MainWindow.Guards.cs`, `src/PrivateNetRouting.App/MainWindow.Launch.cs`,
  `src/PrivateNetRouting.App/MainWindow.Updates.cs`, `src/PrivateNetRouting.App/MainWindow.Shell.cs`
  (tray, sizing, config reload)
- `src/PrivateNetRouting.App/MainViewModel.cs` — the window's bound state
- `src/PrivateNetRouting.App/DiagnosticsWindow.xaml`, `src/PrivateNetRouting.App/BrowserProfileWindow.xaml`, `src/PrivateNetRouting.App/AboutWindow.xaml` (+ code-behinds)
- `src/PrivateNetRouting.App/Theme.cs`, `WindowTheme.cs`, `App.xaml` — the UI token dictionary

## Core Types

- `HeadlessHost` — the windowless roles; they never create an `Application` or a dispatcher.
- `App` — the single instance, the tray wiring and the exit paths.

## Flow

```
Main -> windowless role?  run it and exit
     -> another instance of this profile?  signal it (show / launch) and exit
     -> window + tray + startup checks
close / minimize -> hide to the tray
app launched     -> its window gets the focus, ours hides to the tray
exit             -> tray menu or the end of the Windows session
```

**Exit**: a bring-up or a launch in flight is cancelled and its rollback awaited, so the chain is left
as it was before that operation. Then "Exit" hands the in-process proxy to a detached worker and the
chain keeps serving; "Exit with full chain stop" takes it down. The idle stopper outlives both. An
exit is refused only while an update window is installing. A manual app stop neither delays the exit
nor is cancelled by it. Without a tray icon there would be no way back to a hidden window, so then
closing the window exits.

**After a launch** of Claude or Codex the application takes the screen. The window hides only once the
application's own window is there: a started process may still fail, and then the result line must be
in view — `WaitsForTheWindowAndNotForTheProcess`. The focus is passed before the hiding, because
Windows would otherwise give it to the next window of the desktop, and only while it is ours —
`TheFocusIsNotTakenFromAnotherApplication`. A click or a key press in the window meanwhile keeps it
open. A browser launch, a failed, declined or cancelled one hides nothing.

**Startup checks** (Claude, Codex, the application itself) run once per start — the Claude one again
when the chain is seen fully up, at most daily (`UpdateRecheckTests`) — are read-only, raise no
chain and ask no UAC. The Claude check asks the update feed only over a live proxy; with the chain
down it has the AppX journal alone and may see no offered version.

## Invariants

- The named events are created before the mutex, so a second instance that loses the race always finds
  them; they are disposed after it.
- Two profiles are two processes with their own mutexes, events, titles and tray icons; the installer
  sees any of them through one shared `AnyInstance` mutex.
- The icon tells the profile: neutral, Claude or Codex, by the enabled apps —
  `TheEnabledAppDecidesTheVariant`. Desktop shortcuts of the profile follow it, an icon the owner chose
  is never replaced — `AnIconTheOwnerChoseIsNeverReplaced`.
- Closing or minimizing the window never stops the proxy or the idle stopper.
- Polling runs only while the window is visible, and probes run off the UI thread.
- Every visual value comes from the `App.xaml` tokens, windows reference keys only; a state is always a
  word next to the colour; machine data is monospaced.

## Configuration

`ui.*`; keys, defaults and comments are in `config/appsettings.example.json`. `claude.enabled` and
`codex.enabled` also decide which buttons, tray items and startup checks exist, and the icon.

## Extension Points

- A new tray action: reuse the chain card's command paths (same code as the buttons) and let
  enablement follow the card's flags.
- A question or a message: `MessageDialog.Show`, not `MessageBox`. It also works before the main window
  exists, and falls back to the system box when its own window cannot be built.
- A new window: take the tokens from `App.xaml` via `Theme`, keep long waits off the UI thread
  (async/await + dispatcher queues).

## Related Specs

- [Chain card](chain-card.md) — the lifecycle control surface
- [Update windows](update-windows.md) — UpdateWindow / CodexUpdateWindow
- [Localization](localization.md) — language switching
- [Host <-> Core](../../contracts/host-core.md) — what the shell composes
- [CLI](../cli.md) — the other host
