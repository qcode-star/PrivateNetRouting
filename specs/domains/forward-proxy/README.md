# Forward Proxy

## Purpose

A local HTTP CONNECT proxy that puts every client (Claude Desktop policy, Claude Code/Codex
proxy env, the WSL sync, the updater, the health checks, the browser profile) behind one
address. It exists because the tailscale sidecar's own proxies resolve names with the system
resolver (the tsdial dialer never consults the netstack DNS) while the direct-access ban
blackholes exactly those names, and because the clients speak HTTP CONNECT, which a plain
SOCKS5 upstream does not answer. It is also the one place that can let the bypass zones out
directly: a client that cannot keep a bypass list of its own still reaches the intranet through it.

## Key Files

- `src/PrivateNetRouting.Core/Net/Proxy/ForwardProxyService.cs` — the CONNECT proxy itself: listeners, per-connection pipeline, tunnel relay, WSL-gateway rebind, counters
- `src/PrivateNetRouting.Core/Net/Proxy/ForwardProxySupervisor.cs` — listener placement (in-process vs detached worker), busy-port rule, stop channel, kill semantics, handover
- `src/PrivateNetRouting.Core/Net/Proxy/ConnectRequestParser.cs` — CONNECT first-line parsing and host validation
- `src/PrivateNetRouting.Core/Net/Proxy/ConnectTargetPolicy.cs` — target refusal rules
- `src/PrivateNetRouting.Core/Net/Proxy/DirectRoutePolicy.cs` — which targets take the direct route (pure predicates)
- `src/PrivateNetRouting.Core/Net/Proxy/DirectRoute.cs` — `DirectRoute`, the system resolver and the direct dialer behind interfaces
- `src/PrivateNetRouting.Core/Net/Proxy/ProxyHealthCheck.cs` — liveness check: CONNECT through the proxy, then a TLS answer of the target
- `src/PrivateNetRouting.Core/Net/Proxy/ProxyStopChannel.cs` — session-local stop requests to an in-process owner
- `src/PrivateNetRouting.Core/Net/Proxy/ProxyWorker.cs` — body of the `--proxy-worker` detached process

## Core Types

- `IProxyControl` / `IProxyStatistics` — implemented by the service itself and by
  `ForwardProxySupervisor`, which stands in front of either the in-process service or a detached
  worker. `IsRunning` answers from the port, `IsOwned` only for this profile's own listener.
- `ConnectRequest.IsProbe` — our own health checks; they never count as activity.
- `DirectRoute` takes the zone and ban lists as providers over the live config, so a reload reaches
  the next CONNECT. It caches by list instance: a reload replaces a list and never edits it in place.

## Flow

```
client -> forbidden target?  403, nothing is dialed
       -> bypass zone, not a ban name: the system resolver + a direct dial from this machine
       -> anything else: the chain
```

| Shape | Local proxy | Name resolution | Upstream dial |
|---|---|---|---|
| tailscale | always runs (off = refused bring-up) | DoH through the SOCKS5 upstream | by IP via `chain.tailscale.socksListen` |
| socks5 + enabled | runs | by the trusted upstream (the name rides CONNECT) | `chain.socks5.upstream` |
| socks5 + disabled | does not exist | by the trusted upstream | clients point at `chain.socks5.upstream` itself |
| http | never runs (`forwardProxy.enabled` ignored) | by the provided HTTP proxy | clients point at `chain.http.upstream` |

Where the proxy does not exist there is no direct route either.

## Invariants

- The chain path never asks the system resolver: the ban poisons it.
- A name inside a bypass zone leaves directly in every shape where the proxy runs and never falls back
  to the chain ([ADR-009](../../decisions/009-direct-route-for-bypass-zones.md)) —
  `ABypassZoneTakesTheDirectRoute`, `AFailedDirectDialIs502`.
- A ban name (a hosts entry or inside an NRPT tree) never leaves directly, whatever the zones say —
  `ABanNameInsideABypassZoneNeverGoesDirect`, `ABanHostOutsideTheTreesInABypassZoneNeverGoesDirect`.
- CONNECT to this machine itself is refused before any dial, and so are names that resolve to it where
  the proxy resolves names — `RefusesTargetsThatWouldReachTheUpstreamsOwnHost`,
  `RefusesANameThatResolvesToAForbiddenAddress`.
- One owner per port: a busy port is never bound over, only this profile's listener on it is reused, and
  a foreign owner is never killed
  ([Listener supervisor](listener-supervisor.md)).
- A failed start leaves nothing bound — `AFailedStartAfterTheBindStopsTheListenerItBound`.
- Start, stop and dispose never capture the caller's `SynchronizationContext`: the GUI blocks on them
  — `StopCompletesUnderBlockedSynchronizationContext`.
- The WSL-gateway listener and the activity marker belong to every shape where the proxy runs, not to
  one mode.

## Configuration

`forwardProxy.*`; keys, defaults and comments are in `config/appsettings.example.json`. What is easy
to get wrong:

- `enabled=false` means three things: no local proxy in socks5, a refused bring-up in tailscale,
  nothing in http.
- `listen` on a non-loopback address opens the chain to anyone who reaches it: there is no client
  authentication, only a warning at start.
- The direct route has no key of its own: it follows the top-level `bypassDomains`, like every other
  consumer of that list.

## Extension Points

- A new upstream transport: implement the dial as a method beside `Socks5Client` usage in
  `ForwardProxyService` and select it from the mode flag in the `ProxyRuntime` composition
  (`RuntimeBuilder.BuildSocksClient`/`BuildDoh`/`BuildProxy`).
- A new refusal rule: add it to `ConnectTargetPolicy` (pure static predicates — testable) and
  cover it in `ConnectTargetPolicyTests`.
- A new client of the proxy: take the address from `AppProxyEndpoint` (never hardcode
  `forwardProxy.listen`) — see [Configuration](../configuration/README.md).

## Related Specs

- [Connect proxy](connect-proxy.md) — the per-connection pipeline in detail
- [Listener supervisor](listener-supervisor.md) — placement, workers, stop channel, handover
- [DoH resolution](../doh-resolution.md) — name resolution in the tailscale mode
- [SOCKS5 client](../socks5-client.md) — upstream dialing
- [Chain](../chain/README.md) — the proxy is a chain link (`Proxy` step)
- [ADR-009](../../decisions/009-direct-route-for-bypass-zones.md) — why the bypass zones leave directly
- [Protocols](../../contracts/protocols.md) — the CONNECT wire contract
