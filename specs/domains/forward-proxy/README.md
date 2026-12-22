# Forward Proxy

## Purpose

A local HTTP CONNECT proxy that puts every client (Claude Desktop policy, Claude Code/Codex
proxy env, the WSL sync, the updater, the health checks, the browser profile) behind one
address. It exists because the tailscale sidecar's own proxies resolve names with the system
resolver (the tsdial dialer never consults the netstack DNS) while the direct-access ban
blackholes exactly those names, and because the clients speak HTTP CONNECT, which a plain
SOCKS5 upstream does not answer. It is also the translator between the CONNECT world and the
SOCKS5 sidecar (or a trusted SOCKS5/HTTP upstream in the other chain modes), and the one place
that can let the bypass zones out directly: a client that cannot keep a bypass list of its own
still reaches the intranet through it.

## Key Files

- `src/PrivateNetRouting.Core/Net/Proxy/ForwardProxyService.cs` — the CONNECT proxy itself: listeners, per-connection pipeline, tunnel relay, WSL-gateway rebind, counters
- `src/PrivateNetRouting.Core/Net/Proxy/ForwardProxySupervisor.cs` — listener placement (in-process vs detached worker), busy-port rule, stop channel, kill semantics, handover
- `src/PrivateNetRouting.Core/Net/Proxy/ConnectRequestParser.cs` — CONNECT first-line parsing and host validation
- `src/PrivateNetRouting.Core/Net/Proxy/ConnectTargetPolicy.cs` — target refusal rules
- `src/PrivateNetRouting.Core/Net/Proxy/DirectRoutePolicy.cs` — which targets take the direct route (pure predicates)
- `src/PrivateNetRouting.Core/Net/Proxy/DirectRoute.cs` — `DirectRoute`, the system resolver and the direct dialer behind interfaces
- `src/PrivateNetRouting.Core/Net/Proxy/ProxyHealthCheck.cs` — CONNECT-roundtrip liveness check
- `src/PrivateNetRouting.Core/Net/Proxy/ProxyStopChannel.cs` — session-local stop requests to an in-process owner
- `src/PrivateNetRouting.Core/Net/Proxy/ProxyWorker.cs` — body of the `--proxy-worker` detached process

## Core Types

```csharp
public interface IProxyControl {
    bool IsRunning;
    bool IsOwned;              // the listener belongs to this profile
    void EnsureOwnedOrFree();  // refuses a named profile's port held by another process
    Task StartAsync(CancellationToken);
    Task StopAsync();
}

public interface IProxyStatistics {
    bool IsRunning;
    bool IsRunningInThisProcess => IsRunning;
    IReadOnlyList<string> ListenerEndpoints;
    int ActiveConnections;
    long TotalConnections;
    long FailedConnections;
    bool CountersAreLocal => true;   // false when another process holds the port
}

public interface IForwardProxyInstance : IProxyControl, IProxyStatistics;

public sealed record ConnectRequest(string Host, int Port, bool IsProbe = false);

// the direct route of the bypass zones: the lists are providers over the live config, so a
// reload (new bypass zones, copied ban lists) reaches the next CONNECT without recreating the proxy.
// Normalized snapshots are cached while a provider returns the same list instance with the same
// length, so a reload replaces a list rather than editing it in place
public sealed class DirectRoute(Func<IEnumerable<string>> bypassZones,
    Func<IEnumerable<string>> banNames, ISystemResolver resolver,
    IDirectDialer dialer);   // GoesDirect(host), ZoneCount, Resolver, Dialer
```

The supervisor (`ForwardProxySupervisor`) implements the same two interfaces over either the
in-process service or a detached worker, and adds `DetachAsync` (hand the listener to a
worker). In the skipped shapes it is an honest no-op (`skipped=true`): never running, nothing
to start/stop/detach.

## Flow

```
client -> ForwardProxyService.HandleClientAsync
           (detailed pipeline: connect-proxy.md)
        -> bypass zone: the system resolver + a direct dial from this machine
        -> anything else: upstream (SOCKS5 to the sidecar listener or the trusted upstream)
```

Per-mode shape (decided by `chain.mode` and `forwardProxy.enabled`):

| Shape | Local proxy | Name resolution | Upstream dial |
|---|---|---|---|
| tailscale | always runs (off = refused bring-up) | DoH through the SOCKS5 upstream | by IP via `chain.tailscale.socksListen` |
| socks5 + enabled | runs | by the trusted upstream (name rides CONNECT) | `chain.socks5.upstream`, optional RFC 1929 |
| socks5 + disabled | does not exist | by the trusted upstream | clients point at `chain.socks5.upstream` itself |
| http | never runs (`forwardProxy.enabled` ignored) | by the provided HTTP proxy | clients point at `chain.http.upstream` |

**Direct route** ([ADR-009](../../decisions/009-direct-route-for-bypass-zones.md)): in both
shapes where the local proxy runs, a CONNECT to a name inside a `bypassDomains` zone (and
outside every ban name — the hosts list and the NRPT trees) does not take the upstream column at
all - the system resolver answers, the target policy checks the answer, the dial leaves this
machine on its own network path. `DirectRoutePolicy.GoesDirect` is the whole decision (pure);
the resolver and the dialer are behind `ISystemResolver`/`IDirectDialer` (`SystemDnsResolver`,
`TcpDirectDialer` in production). `RuntimeBuilder.BuildProxy` in the `ProxyRuntime` composition
(`src/PrivateNetRouting.Core/ProxyRuntime.cs`) builds the route with providers over the live
config, so a reload reaches the next CONNECT; with no zone configured the decision is false for
every host. The skipped shapes have no proxy and no route.

## Invariants

- A busy port is bound by nobody: a supervisor that finds the port listening reuses the running
  owner and reports `IsRunning` from the port.
- Stop kills only a worker identified by the `--proxy-worker` marker in its command line; any
  foreign or unidentifiable owner is left alone with a warning.
- The proxy refuses (403) CONNECT to loopback/link-local/unspecified targets before any dial,
  including addresses a name resolves to where the proxy resolves names.
- A name inside a bypass zone takes the direct route in every shape where the proxy runs: the
  system resolver answers and every answered address passes the target policy before the dial —
  never a fall-back to the chain.
- A ban name (a hosts entry or inside a NRPT tree) never takes the direct route, whatever the
  bypass zones say; the chain path never asks the system resolver.
- Once `200 Connection Established` is on the wire, no proxy error bytes follow.
- A failed `StartAsync` leaves nothing bound (rollback of every listener it bound).
- `StartAsync`/`StopAsync`/`DisposeAsync` never capture the caller's `SynchronizationContext`
  (the GUI blocks on them).
- The WSL-gateway bind and the activity marker apply to every shape where the proxy runs, not
  to any mode in particular.

## Configuration

`forwardProxy.*` (`config/appsettings.example.json` is the authoritative schema):

| Key | Default | Notes |
|---|---|---|
| `enabled` | `true` | `false`: skipped shape in socks5, refused in tailscale, ignored in http |
| `listen` | `127.0.0.1:18081` | non-loopback logs a warning (no client authentication) |
| `bindWslGateway` | `true` | extra listener on the WSL NAT gateway, rebound on gateway change |
| `detached` | `false` | listener lives in a `--proxy-worker` process |
| `workerStartWaitSeconds` / `workerStopWaitSeconds` | 15 / 10 | worker spawn/stop polling bounds |
| `handoverLockWaitSeconds` | 60 | handover lock wait bound |
| `healthCheckHost` / `healthCheckPort` | public API host / 443 | CONNECT-roundtrip target |
| `socksTimeoutSeconds`, `headerTimeoutSeconds` | 12, 30 | upstream dial, direct dial and system resolution, client header read |
| `activityMarkerPath`, `activityTouchIntervalSeconds` | `%APPDATA%\PrivateNetRouting\proxy-activity`, 60 | see [Activity marker](../activity-marker.md) |

The direct route has no key of its own: it follows the top-level `bypassDomains` (empty — no
route), which every other consumer of the bypass list reads as well.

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
