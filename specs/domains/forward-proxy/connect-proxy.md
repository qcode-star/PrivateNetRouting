# Connect Proxy

## Role

The per-connection pipeline of the forward proxy: parse the CONNECT request, refuse forbidden
targets, resolve and dial the upstream, then relay bytes.

## Key Files

- `src/PrivateNetRouting.Core/Net/Proxy/ForwardProxyService.cs` — `HandleClientAsync` pipeline, `RunAcceptLoopAsync`, tunnel relay, WSL bind loop
- `src/PrivateNetRouting.Core/Net/Proxy/ConnectRequestParser.cs` — `ConnectRequest`, `ConnectRequestParser.TryParse`
- `src/PrivateNetRouting.Core/Net/Proxy/ConnectTargetPolicy.cs` — `IsForbidden(host)`, `IsForbidden(address)`
- `src/PrivateNetRouting.Core/Net/Proxy/DirectRoutePolicy.cs` - `GoesDirect(host, bypassZones, banNames)`, `IsInside(host, zones)`
- `src/PrivateNetRouting.Core/Net/Proxy/DirectRoute.cs` — `DirectRoute`, `ISystemResolver`, `IDirectDialer`
- `src/PrivateNetRouting.Core/Net/WslGateway.cs` — `FindIpv4()` (the WSL NAT gateway address)

## Behavior

Order matters: parse → target policy → route → dial → `200` → relay. The policy runs before any
resolution or dial, and once more on the resolved addresses.

**Parsing is strict on purpose.** Only `CONNECT`, only canonical dotted-quad IPv4 (forms like `1` or
`0x7f.1` would slip past the target policy), only LDH names. A client that never finishes its header
is closed quietly and is not a failure.

**Target policy**: loopback, unspecified, broadcast and link-local targets are refused, IPv4-mapped
forms included: on the sidecar's or the upstream's side they would reach that host's own services.
Private ranges and the tailnet stay allowed, they are legitimate destinations.

**Route**, first match wins:

| Route | Who resolves | Second check of the addresses |
|---|---|---|
| direct (bypass zone, not a ban name, never an IP literal) | the system resolver | yes: a direct dial could reach this machine's own loopback |
| socks5 | the trusted upstream, by name | impossible here: the address is never seen |
| tailscale | DoH | yes: defense against DNS rebinding |

When only some of the addresses are forbidden, the allowed ones are dialed; when all are, the answer
is `403`.

**Relay**: a clean end of one direction is a half-close, the other direction goes on. An error ends
both pumps through a shared cancellation, because on Windows a local shutdown does not wake a pending
read of the other side.

**WSL gateway**: with `bindWslGateway` a background loop keeps a second listener on the WSL NAT
gateway address and follows it, since a recreated WSL network changes the address.

## Error Handling

- The whole status vocabulary is `400` (not a valid CONNECT), `403` (forbidden target), `502` (failed
  before the tunnel) — `Replies400ToNonConnect`, `Replies502WhenResolveFails`.
- After the `200` no proxy byte may follow: it would land inside the client's TLS stream. The
  connection is just closed and is not a failed CONNECT.
- A bypass zone the system resolver does not know, or a failed direct dial, is `502`, never a retry
  over the chain — `ABypassZoneTheSystemResolverDoesNotKnowIs502`.
- Parse errors never echo URL paths, queries or control characters: a request line may carry a token
  — `ErrorsDoNotEchoUrlQueries`, `ErrorsReplaceControlCharactersInHostAndMethod`.
- Accept errors back off and warn once per error — `TheAcceptLoopBacksOffWarnsOnceAndEndsOnAStoppedListener`.

## Invariants

- A forbidden address is never dialed, whichever way the name resolved —
  `DialsOnlyTheAllowedAddressesOfAMixedResolution`, `ABypassZoneThatResolvesToLoopbackOnlyIsRefused`.
- The system resolver is asked about bypass zones only.
- Probe requests never touch the activity marker, or our own checks would keep the chain alive —
  `HealthProbeDoesNotTouchActivityMarker`.
- Bytes sent right behind the CONNECT header belong to the tunnel —
  `ForwardsBytesPipelinedBehindTheConnectHeader`.
- A half-close does not cut the answer — `HalfCloseFromTheClientStillDeliversTheAnswer`; an error on
  one side frees the connection even when the peer is silent — `ClientAbortEndsTheTunnelWhenTheServerIsSilent`.
- `FailedConnections` counts failures before the `200` only.

## Related Specs

- [Forward proxy](README.md) — domain overview and per-mode shapes
- [Listener supervisor](listener-supervisor.md) — who owns the listener
- [DoH resolution](../doh-resolution.md) — the resolver behind step 4
- [Protocols](../../contracts/protocols.md) — wire semantics relied on by clients
