# Update Windows

## Role

The two update windows — `UpdateWindow` (Claude MSIX) and `CodexUpdateWindow` (Store) — that
draw an update run live: step rails, progress, stop/defer, the `NoChange` failure, the update
dot sync, and the 30 s auto-close after a real installation.

## Key Files

- `src/PrivateNetRouting.App/UpdateWindow.xaml` + `src/PrivateNetRouting.App/UpdateWindow.xaml.cs` — the Claude MSIX window (4-step rail)
- `src/PrivateNetRouting.App/CodexUpdateWindow.xaml` + `src/PrivateNetRouting.App/CodexUpdateWindow.xaml.cs` — the Codex Store window (3-step rail + the WSL runtime step)
- `src/PrivateNetRouting.App/StepRail.cs` — `StepRailRow.Apply(ChainStepStatus, detail)` marker vocabulary
- `src/PrivateNetRouting.App/FormattedRuns.cs` — padded mono runs for detail/countdown lines
- `src/PrivateNetRouting.App/ChainUserSteps.cs` — the UAC and node-login steps of a bring-up,
  shared with the main window

## Behavior

**Step rails**: UpdateWindow `Check / Chain / Download / Install`; CodexUpdateWindow
`Check / Download / Install`. Markers: Pending hollow, Active accent fill, Done check, Failed
cross, Skipped drawn as Done. The link left of a stage takes the upstream stage's color.

**Progress**: a determinate bar + percentage when byte totals are known (download detail via
`FormattedRuns`: padded done/total/rate/ETA, ~1 s repaint; the ETA and a 3-minute stall hint
are UpdateWindow's), a breathing
indeterminate bar otherwise.

**Stop/close rules**: in UpdateWindow "Stop" is enabled only before the installation — the Chain,
Download and package-verification phases. In the Codex window it stays enabled for the whole run,
the Store's installation included: it cancels the Store item (best effort — the Store may still
finish a registration it has begun) and is the way out while "Close" is refused. "Close" is
disabled and refused (`Update.Install.NoClose`) during Install, and in the Codex window from the
moment the Store accepts the item until it settles, download included; closing during the other
earlier phases asks for confirmation. The verification belongs to the Download step and turns it
failed on a refused package. UpdateWindow
adds a pre-install pause when Claude is running (`Install now`/`Defer`; Stop = defer) and the
no-address path (manual URL panel + one offer to raise the chain).

**WSL runtime step** (Codex only): the window checks the distro runtime with the Store catalog
(read-only, no chain, no distro started). After an up-to-date Store or a finished install a
stale runtime is offered (Yes/No, the versions named; the chain is raised by the core if the
proxy is down), the download drives the same bar and the detail line while the Store rail
stays as it is, and a success clears the WSL half of the badge. A refusal or a failure is a
hint — the Store result stays. The close refusal of the Store item ends with the Store pass:
during the WSL update "Close" is enabled and closing asks for confirmation.

**Chain bring-up from a window** (the Claude run, the Codex WSL update, "Launch Claude"/"Launch
Codex"): a daemon start that needs UAC and a node login show their hint, and the login page
opens once per URL (the link stays on the detail line; it never reaches the log). Closing the
window cancels the bring-up (a launch also stops the chain links it had already started), and the main window refreshes its chain card after either window
closes.

**NoChange**: the install step turns Failed with the `NoChange` detail and the version warning;
the run finishes "failed"; the update dot **stays**.

**Update dot sync** (in the main window): the dot clears when the installed version is up to
date and lights when a concrete offered version exists (Claude) / an update is available or
the Codex WSL runtime lags the app's CLI (Codex); the startup checks and the update windows'
finished runs both keep it in sync (an unreachable Store found by the Codex window clears the
Store half), the tooltip naming the half (both, joined by a line break,
when they coincide). A Claude update is announced only with a concrete offered version ("no
address known" is not "an update exists"); a Codex update is announced whether or not the
offered version is known. The startup announce is an accent dot + a tray balloon.

**Auto-close**: after a real installation the window closes itself in 30 s with a visible
countdown (padded seconds via `FormattedRuns`); any interaction — a click outside a button, a
button press, a key — cancels the countdown and keeps the window open.

## Error Handling

- A failed phase marks its step Failed (cross) with the error detail; the run finishes "failed"
  with Retry offered and the window stays open.
- A failed WSL runtime step is a hint; the Store result (up to date or installed) is not
  undone and the dot for the WSL half stays.
- `NoChange` marks the install step failed with the version warning and keeps the update dot.
- A refused close during Install (`Update.Install.NoClose`) is a message, not a silent no-op.
- A cancelled run cancels the underlying work (Claude download keeps its resume parts; Codex
  cancels the Store item) and marks the step Failed.

## Invariants

- Chain progress never repaints a step of another phase: UpdateWindow applies chain steps only
  in its Chain phase; CodexUpdateWindow's chain steps touch the user hints and the detail line,
  never the rail.
- The dot state always matches the last resolved version verdict.
- The countdown never closes the window under an interacting user.
- Install-phase errors keep the window open with the step marked failed and the retry offered.

## Related Specs

- [Updater](../updater/README.md) — the runs these windows drive
- [App shell](README.md) — the dot and the tray balloon live in the main window/tray
- [Chain card](chain-card.md) — the shared rail vocabulary
