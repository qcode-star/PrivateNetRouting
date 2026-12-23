# Chain Card

## Role

The single lifecycle control of the main window: the animated chain rail, the status rows, the
launch action row and the stop row beneath it, the compact collapsed form, and the guards card.

## Key Files

- `src/PrivateNetRouting.App/MainWindow.xaml` + `src/PrivateNetRouting.App/MainWindow.Chain.cs` — the
  card and its status rows; `src/PrivateNetRouting.App/MainWindow.Launch.cs` (launch row),
  `src/PrivateNetRouting.App/MainWindow.Guards.cs` (guards card),
  `src/PrivateNetRouting.App/MainViewModel.cs`
- `src/PrivateNetRouting.App/ChainRail.cs` — the horizontal stage rail (markers on links, animations)
- `src/PrivateNetRouting.App/StepRail.cs`, `src/PrivateNetRouting.App/FormattedRuns.cs` — update-window rails and padded mono runs
- `src/PrivateNetRouting.App/LaunchPrompts.cs` — the shared restart-consent dialog
- `src/PrivateNetRouting.App/ErrorText.cs` — the frequent bring-up failures in the UI language

## Behavior

**Rail**: one stage per link of the current shape, so the external modes show fewer. A wait for
another process's operation, a UAC prompt and a node login are named in words next to the rail, because
each of them waits for the user or for somebody else. The login page opens once per address.

**Snapshots against operations**: polling and an operation draw the same rail. Every status read
carries an epoch, which moves when an operation begins or ends, and a sequence number; a late read is
dropped, so it never repaints a live operation. The end of an operation forgets the snapshot taken
before it: the next probe may wait out a silent exit, and a stopped chain must not read "fully up"
meanwhile.

**"Stop" while something is coming up** means "cancel it": only the links this operation raised are
rolled back. "Stop" during a stop waits.

**Stopping under the system proxy** is not asked about: the chain stops and the result is a warning
with the command that switches the proxy off ([System proxy](../guard/system-proxy.md)). From the tray
with the window hidden it is repeated as a notice, and on "Exit with full chain stop" as a dialog.

**Collapsed card**: an operation expands it and collapses it again on success; after a failure it stays
open. Only the user's own choice is saved.

**Status rows**: a counter that lives in another process is shown as "—", not as zero. The upstream
row shows the address; the tooltip may name the user, and neither ever the password. After a reload
that cannot take effect in place the row says that a restart applies it.

**Idle stopper checkbox** is a preference: over a stopped chain it stays checked and waits for the next
raise.

**Stop buttons** ([App stop](../launchers/app-stop.md)): no confirmation, the click is the decision.
The launch buttons keep their meaning: launching a running copy activates its window.

**Guards card**: per-layer words, and in the collapsed form one combined action. A layer without a vote
(another profile owns it, or the config turns it off) is neutral and says so: green or amber would
claim a state nobody here answers for. "Enable all" asks for
one elevation, goes on past a failed step, names the failures and keeps the verdict of the live probes
([Guard](../guard/README.md)).

## Error Handling

- A failed link is marked on its stage with the message; the card stays expanded.
- A failed proxy handover on exit is shown, and the exit continues.
- The checkbox saves the preference first: a failed save changes nothing, a failed start or stop of the
  stopper puts the preference back.
- A failed config reload is reported and the running values stay.

## Invariants

- At most one chain or launch operation at a time.
- A manual app stop is not a chain operation: launches and chain operations wait for it, and it never
  touches the rail or the chain.
- A cancelled bring-up leaves the chain as it was before.
- The rail is never repainted from a stale snapshot or one taken in the middle of an operation.
- Every state colour is paired with its word.

## Related Specs

- [App shell](README.md) — the window and tray around the card
- [Chain](../chain/README.md) — what the operations do underneath
- [App stop](../launchers/app-stop.md) — the stop row's operation
- [Guard](../guard/README.md) — the guards card's status model
- [Watchdog](../watchdog/README.md) — the idle stopper row
