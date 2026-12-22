# System Proxy

## Role

The WinINET system proxy on/off switch: point other Windows apps at the applications proxy
endpoint (opt-in), restoring the owner's own settings exactly when switched off. PAC scripts
and automatic detection are read and reported, never changed.

## Key Files

- `src/PrivateNetRouting.Core/Guard/SystemProxyStore.cs` — `ISystemProxyStore`, `WinInetSystemProxyStore`, `SystemProxyBypass`

## Behavior

Enabling saves the owner's server, bypass list and on/off state once and records the address we
wrote. Disabling acts only on our own value:

| Current server | Saved settings | Result of `off` |
|---|---|---|
| not ours | any | values untouched, a stale save is dropped |
| ours | none | proxy cleared and switched off |
| ours | present | the owner's settings restored, the save consumed |

"Ours" is the recorded address; our endpoint counts without a record only as the leftover of a
build that kept none. A PAC script or auto-detection wins over a manual proxy in Windows, so with
either present the state is `Partial` and `sysproxy on` warns.

## Error Handling

- A registry read error reads `Unknown` with the reason; it never fails the snapshot.

## Invariants

- The owner's settings come back exactly, and only once —
  `SysProxyOnRestoresTheOwnersEnabledProxyCompletely`, `SysProxyDoubleDisableKeepsTheRestoredUserSettings`.
- A proxy we did not write is never switched off — `SysProxyOffLeavesAForeignEnabledProxyUntouched`,
  `SysProxyStatusDoesNotClaimOurAddressOverAnotherRecord`.
- The record is written before the values: a crash in between never leaves our address without an
  owner.
- PAC and auto-detection stay untouched in every operation.
- The switch does not follow the chain, and a stop never touches it. While it points at the local
  proxy the idle stopper keeps the chain ([Usage probe](../watchdog/usage-probe.md)); a manual stop
  goes on at once and warns that Windows applications have no route until the chain is raised or
  `pnr guard sysproxy off` is run.
- One profile owns the switch (`guard.manageSystemProxy`); the others report it and refuse to change
  it ([Profiles](../configuration/profiles.md)).

## Related Specs

- [Guard](README.md) — where the status votes (SystemProxy is non-voting in the aggregate)
- [Configuration](../configuration/README.md) — the endpoint the switch writes
