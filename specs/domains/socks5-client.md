# SOCKS5 Client

## Purpose

The RFC 1928 SOCKS5 client behind every SOCKS5 dial: target addresses for the forward proxy
(tailscale and socks5 modes), DoH endpoints (tailscale mode) and the chain egress check (socks5
mode; the http mode checks egress with `ProxyHealthCheck`). Optionally authenticates with
RFC 1929 user/pass (the socks5 mode's trusted upstream).

## Key Files

- `src/PrivateNetRouting.Core/Net/Socks/Socks5Client.cs` — `Socks5Client`, `ParseEndPoint`

## Core Types

`Socks5Client.ConnectAsync` has two forms: by `IPAddress`, when we resolved the name ourselves, and by
host name, when the upstream is trusted to resolve it.

## Behavior

Exactly one method is offered: RFC 1929 when credentials are set, no-auth otherwise. With credentials
configured the client never falls back to an anonymous session.

## Flow

```
TCP to the upstream -> method -> [user/password] -> CONNECT -> the socket goes to the caller
```

## Error Handling

- A refusal by the upstream or a malformed reply is an `IOException` with the reason; a timeout is an
  `OperationCanceledException`. The socket is disposed on any failure —
  `ThrowsWhenUpstreamRejectsTheCredentials`.
- Half of a credential pair is refused when the client is built, not at the first dial —
  `ConstructorRequiresUserAndPasswordTogether`.

## Invariants

- No DNS resolution ever happens inside this client: the upstream is an IP literal from the config,
  and a target name goes to the upstream as it is — `DialsByNamePassingItToTheUpstream`.
- A name that is an IP literal is dialed by IP — `NameThatIsAnIpLiteralDialsByIp`.

## Configuration

`chain.socks5.*` (the trusted upstream and its optional credentials), `chain.tailscale.socksListen`
(our sidecar, no authentication) and `forwardProxy.socksTimeoutSeconds` (one bound for the dial and
the handshake); defaults are in `config/appsettings.example.json`.

## Extension Points

- A new upstream shape: add a `ConnectAsync` overload for its addressing and keep the error
  vocabulary (`IOException` for protocol refusals, `OperationCanceledException` for timeouts).

## Related Specs

- [Forward proxy](forward-proxy/README.md) — dials targets through this client
- [DoH resolution](doh-resolution.md) — dials DoH endpoints through this client
- [Chain](chain/README.md) — owns which upstream address is configured per mode
- [Protocols](../contracts/protocols.md) — the SOCKS5 wire contract
