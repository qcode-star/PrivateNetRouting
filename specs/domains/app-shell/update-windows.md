# Update Windows

## Role

The two update windows — `UpdateWindow` (Claude MSIX) and `CodexUpdateWindow` (Store) — that
draw an update run live: step rails, progress, stop/defer, the `NoChange` failure, the update
dot sync, and the auto-close after a real installation.

## Key Files

- `src/PrivateNetRouting.App/UpdateWindow.xaml` + `src/PrivateNetRouting.App/UpdateWindow.xaml.cs` — the Claude MSIX window (4-step rail)
- `src/PrivateNetRouting.App/CodexUpdateWindow.xaml` + `src/PrivateNetRouting.App/CodexUpdateWindow.xaml.cs` — the Codex Store window (3-step rail + the WSL runtime step)
- `src/PrivateNetRouting.App/StepRail.cs` — `StepRailRow.Apply(ChainStepStatus, detail)` marker vocabulary
- `src/PrivateNetRouting.App/FormattedRuns.cs` — padded mono runs for detail/countdown lines
- `src/PrivateNetRouting.App/ChainUserSteps.cs` — the UAC and node-login steps of a bring-up,
  shared with the main window

## Behavior

**Stop and close** differ because the installers differ:

| | Claude (our own install) | Codex (the Store installs) |
|---|---|---|
| Stop | until the installation begins | for the whole run: it cancels the Store item, best effort |
| Close | refused during the installation | refused from the moment the Store took the item until it settles |

A refused close says why. From the chain bring-up on, closing otherwise asks first and cancels the
run; a mere check has nothing to lose and is cancelled without a question. Before a Claude
install closes a running Claude, the window pauses: install now or defer.

**No package address**: the window offers a manual URL and one chain raise; "no address known" is not
an update.

**WSL runtime half** (Codex): offered after the Store result is shown; whatever happens to it, the
Store result stays ([Codex WSL runtime](../updater/codex-wsl-runtime.md)).

**A chain raised from a window** shows its UAC and login hints there; closing the window cancels it.

**Skipped step**: neutral with a dash and "not needed", never the green tick of work done.

**Launch after an update** belongs to the main window: the update window closes, the chain card shows the
bring-up and its errors, and the main window [steps aside](README.md#flow) as after its own button.
While the main window is busy, the update window stays and says so.

**Update dot**: it lights for a concrete newer version of Claude, for any offered Codex update even
without a version number, and for a stale Codex WSL runtime; the tooltip names the half. The startup
checks and the finished runs of the windows keep it in sync.

**Auto-close** happens only after a real installation, with a visible countdown; any interaction
cancels it.

## Error Handling

- A failed or cancelled run marks its step, offers a retry and keeps the window open; a refused package
  fails the Download step, where the verification belongs.
- `NoChange` is shown as a failure with the version warning, and the dot stays.
- A cancelled Claude download keeps its parts; a cancelled Codex run cancels the Store item.
- A failed WSL half is a hint, and its part of the dot stays.

## Invariants

- Chain progress never repaints a step of another phase.
- The dot always matches the last resolved verdict; an unreachable Store found by the Codex window clears
  the Store half.
- The countdown never closes the window under an interacting user.
- A login address is shown in the window and never reaches the log.

## Related Specs

- [Updater](../updater/README.md) — the runs these windows drive
- [App shell](README.md) — the dot and the tray balloon live in the main window/tray
- [Chain card](chain-card.md) — the shared rail vocabulary
