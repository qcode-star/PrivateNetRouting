# Usage Probe

## Role

`ClaudeUsageProbe` — decide whether anything is using the chain: processes, connections to the
proxy, connections to the chain egress listener, the activity marker's freshness, and the system
proxy.

## Key Files

- `src/PrivateNetRouting.Core/Watchdog/ClaudeUsageProbe.cs` — `IClaudeUsageProbe`, `ClaudeUsageProbe`, `IEstablishedConnectionCounter`, `TcpEstablishedConnectionCounter`

## Behavior

The first signal that hits names the reason:

1. **Processes** of the enabled apps. Claude is counted by name alone, on purpose: the Claude Code CLI
   on Windows is a `claude.exe` too and uses the same proxy. Codex is filtered by its install folder,
   because its process name is shared with unrelated applications.
2. **Connections to the proxy endpoint**, or to the external one when the applications point there.
3. **Connections to the sidecar's SOCKS listener** (tailscale mode): the browser profile may go
   straight to it, past the proxy, and would be cut off.
4. **The activity marker**: covers Claude Code in WSL, which has no Windows process. A stamp far in the future
   proves nothing. Without a local proxy there is no marker, and the signal is absent, not "idle".
5. **The system proxy** pointing at the local proxy: other Windows programs depend on the chain, and
   stopping it would leave them without a network. The address decides, not `guard.manageSystemProxy`;
   without a local proxy the signal is absent — `TheSystemProxyPointingAtTheLocalProxyKeepsTheChain`,
   `TheSystemProxyMeansNothingWithoutALocalProxy`.

## Error Handling

- A signal that throws means "in use", with the source named: a chain left running costs less than one
  taken from under a working application — `UsageProbeFailsClosedWhenASourceFails`.

## Invariants

- The order of the signals is fixed — `UsageProbePriorityProcessesOverConnectionsOverMarker`.
- An app disabled in the config is not counted: two profiles run side by side, and one app must not
  keep the other profile's chain alive — `OnlyTheEnabledAppsProcessesKeepTheChain`
  ([Profiles](../configuration/profiles.md)).
- A foreign process with the Codex name never keeps the chain alive —
  `ForeignProcessWithTheCodexImageNameDoesNotKeepTheChain`; any process with `claude` in its name does.
- Only the listening side of a connection is counted: Windows shows a loopback connection as two rows,
  and an outbound connection to the same port number elsewhere proves nothing — `EstablishedConnectionsCountTheListeningSideOnly`.

## Related Specs

- [Watchdog](README.md) — the loop consuming this verdict
- [Activity marker](../activity-marker.md) — the freshness source
- [Forward proxy](../forward-proxy/README.md) — the proxy connection source
- [System proxy](../guard/system-proxy.md) — the switch behind the last signal
