# System Proxy

## Role

The WinINET system proxy on/off switch: point other Windows apps at the applications proxy
endpoint (opt-in), restoring the owner's own settings exactly when switched off. PAC scripts
and automatic detection are read and reported, never changed.

## Key Files

- `src/PrivateNetRouting.Core/Guard/SystemProxyStore.cs` — `ISystemProxyStore`, `WinInetSystemProxyStore`, `SystemProxyBypass`

## Behavior

Registry: `HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings` — values
`ProxyServer`, `ProxyOverride`, `ProxyEnable`; own-record `ProxyServer.pnr-ours`; saves
`ProxyServer.pnr-saved`, `ProxyOverride.pnr-saved`, `ProxyEnable.pnr-saved`.

**Enable** (`Enable(server, bypass)`): save the owner's `ProxyServer`/`ProxyOverride`/
enabled-state once (skipped when the current values are already ours, or when the save already
holds the current server, override and enabled-state), write the record **first** (a crash between writes never leaves our value
without a record), then the values, `ProxyEnable=1`, and a WinINET settings-change notification.

**Disable** (`Disable(ourServer?)`): "ours" = the current server matches the recorded value;
only when no record exists (a pre-record build) does a server equal to our endpoint count as
ours. The status judges ownership by the same rule. Outcomes (`SystemProxyDisableOutcome`):

| Ours? | Save present? | Action |
|---|---|---|
| no | no | values untouched: `LeftForeign` when a proxy is enabled with a server, else `NothingOurs` |
| no | yes | stale save dropped (with the record); values untouched, same two outcomes |
| yes | no | values deleted, `ProxyEnable=0` (`Cleared`) |
| yes | yes | owner's values + enabled-state restored; save + record consumed (`Restored`) |

**PAC/AutoDetect**: `AutoConfigURL` (non-empty = PAC) and the auto-detect bit in
`Connections\DefaultConnectionSettings` are read into `SystemProxyStatus.Overridden` — the
status is `Partial` when one overrides the manual proxy, `sysproxy on` warns, and neither is
ever modified.

**Bypass** (`SystemProxyBypass.Build`): fixed base entries (loopback, `<local>`, `*.local`,
private-range masks, `172.16–31.*`) + `*.tld` per `directTlds` + each `bypassDomains` zone in
both forms.

## Error Handling

- A registry read error -> `Unknown` status, no operation attempted.
- A repeated `off` never wipes a user's restored settings (recognized by the address this
  installation writes and by the saved state).

## Invariants

- The owner's own `ProxyServer`/`ProxyOverride`/enabled-state are restored exactly, once —
  the save is consumed by the restore.
- The record is written before the values (crash-safe ordering).
- A foreign manual proxy (not the address this installation writes) is never disabled by
  switching off; switching on saves it before replacing it, and switching off restores it.
- PAC and auto-detection stay untouched in every operation.
- The switch is per user and single-valued: a profile with `guard.manageSystemProxy=false`
  reports it as not managed and `pnr guard sysproxy on|off` refuses — one profile owns it
  ([Profiles](../configuration/profiles.md)).

## Related Specs

- [Guard](README.md) — where the status votes (SystemProxy is non-voting in the aggregate)
- [Configuration](../configuration/README.md) — the endpoint the switch writes
