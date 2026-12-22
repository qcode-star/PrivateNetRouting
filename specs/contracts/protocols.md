# Contract: Proxy <-> Wire Protocols

## Boundary Rule

Clients and upstreams depend on the exact wire semantics below (HTTP CONNECT out of the local
proxy, SOCKS5 toward upstreams, DoH toward resolvers); these are contracts with processes we
do not control, so a change here is a breaking change for every client.

## Interfaces

| Protocol | Direction | Endpoint | Implemented in |
|---|---|---|---|
| HTTP CONNECT | client -> forward proxy | `forwardProxy.listen` (default `127.0.0.1:18081`) | `ConnectRequestParser`, `ForwardProxyService` |
| SOCKS5 (RFC 1928/1929) | forward proxy / DoH -> upstream | `chain.tailscale.socksListen` or `chain.socks5.upstream` | `Socks5Client` |
| DoH (RFC 8484) | forward proxy -> resolvers | `http(s)://IP[:port]/dns-query` | `DohClient`, `DnsWire` |
| HTTP (plain GET) | updater -> feed/manifest | vendor update endpoints | `UpdateFeedUrlFinder`, `CodexVersionManifest` |

Two profiles never share a port: one application's traffic would go through the other's chain
([Profiles](../domains/configuration/profiles.md)).

## Initialization

The proxy answers from the moment its listener is bound; upstream sockets are dialed per request.

## Data Flow Across Boundary

**CONNECT**: `CONNECT <authority> HTTP/1.1`. The optional header `X-Pnr-Probe: 1` means "serve, but do
not count as activity". Answers: `200 Connection Established`, `400` (not a valid CONNECT), `403`
(forbidden target), `502` (failed before the tunnel). After the `200` the connection is an opaque,
half-close aware byte tunnel.

Which way the tunnel went, through the chain or by the direct route
([ADR-009](../decisions/009-direct-route-for-bypass-zones.md)), is invisible on this wire.

**SOCKS5**: one offered method; the address type is IPv4, IPv6 or a name; any non-zero reply is a
refusal.

**DoH**: `GET /dns-query?dns=<base64url>` with `Accept: application/dns-message`; the body is framed by
`Content-Length` or by the end of the connection, a chunked body is refused.

## Error Propagation

- A parsed request always gets a status, never a bare close; an incomplete or oversized header is closed
  without an answer.
- After the `200` nothing of ours is written: it would corrupt the client's TLS.
- Upstream and resolver errors end as a `502` or as a fail-over to another resolver.
- Error texts carry no URL paths, queries or control characters: they may hold tokens or forge log
  lines.

## Breaking Change Checklist

If you change X, you MUST also update Y:

- A status, the probe header or the accepted authority forms -> `docs/claude-proxy.md`,
  `docs/codex-proxy.md`, `ConnectRequestParserTests`, `ProxyHealthCheckTests`.
- What takes the direct route -> `DirectRoutePolicyTests`, the
  [security model](../architecture/security-model.md) and the bypass paragraph of
  `docs/claude-proxy.md`.
- The SOCKS5 methods or address types -> `Socks5ClientTests` and the rule that in the socks5 mode the
  name rides the CONNECT.
- DoH requests or answers -> `DohClientTests`, `DnsWireTests` and what the pool counts as a dead
  endpoint.
- The feed or manifest parsing -> `UpdaterTests`, `CodexTests`; a missing version never hides an update.
