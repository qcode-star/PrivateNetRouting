# DoH Resolution

## Purpose

DNS-over-HTTPS (RFC 8484) name resolution for the tailscale mode: the forward proxy resolves
target names through DoH endpoints dialed over the sidecar's SOCKS5 upstream, because the
system resolver is poisoned by the direct-access ban and the tsdial dialer never consults the
netstack DNS. The endpoint pool is auto-filled from the tailnet netmap and optionally seeded
from config.

## Key Files

- `src/PrivateNetRouting.Core/Net/Dns/DnsWire.cs` — minimal RFC 1035 wire codec (A queries, response parse, NXDOMAIN typing)
- `src/PrivateNetRouting.Core/Net/Dns/DohClient.cs` — one DoH query over SOCKS5 (plain http or https)
- `src/PrivateNetRouting.Core/Net/Dns/DohEndpoint.cs` — `DohEndpoint` record + seed parsing
- `src/PrivateNetRouting.Core/Net/Dns/DohEndpointPool.cs` — pool: discovery, parallel probes, live-first ordering, cooldown, refresh
- `src/PrivateNetRouting.Core/Net/Dns/DohResolver.cs` — hedged multi-endpoint resolution + `CachingDnsResolver`
- `src/PrivateNetRouting.Core/Net/Dns/IDnsResolver.cs` — `IDnsResolver`, `ResolveResult`
- `src/PrivateNetRouting.Core/Net/Dns/TailscaleNetmapDohSource.cs` — `IDohEndpointSource` over `tailscale debug netmap`

## Core Types

- `DohEndpoint` — the dial address is always an IP; `HostName` only feeds TLS SNI and the certificate
  check of a named resolver.
- `ResolveResult.Alternates` — further addresses of the same answer, tried when the first one refuses.
- `DnsNegativeAnswerException` — "the name does not exist", a different thing from "the endpoint failed".

## Flow

```
proxy -> cache (TTL clamp, one lookup per name at a time, short negative cache)
      -> resolver: races the live endpoints with a stagger, the first positive answer wins
      -> one query over SOCKS5
```

**Pool**: discovered endpoints first, then the seed. Every endpoint is probed with a real query, so a
resolver that serves only its own split-DNS routes sinks to the back. The pool is lazy: with nothing
asked there are no probes and no `tailscale` process. While it is empty it retries on demand with a
backoff, since the chain may only be coming up.

**Discovery** reads `tailscale debug netmap`. A resolver given by name is resolved once with the
*system* resolver: resolver names are not under the ban, and there is nothing else to ask yet.

## Error Handling

- An endpoint failure, a bad certificate included, cools that endpoint down and fails over —
  `AFailingEndpointFailsOverAtOnceAndIsMarkedDead`.
- "No such name" is final only when every endpoint said so; mixed with failures it is an error, not an
  absent name — `EveryEndpointAnsweringNegativelyIsAFinalNegative`,
  `NegativesMixedWithFailuresAreNotAFinalNegative`.
- A truncated or malformed answer is an endpoint failure, never an empty answer that would be cached —
  `TruncatedQuestionIsAnErrorNotAnEmptyAnswer`, `TruncatedBitIsARetryableErrorNotANegativeAnswer`.
- Chunked DoH answers are not supported and count as a failure —
  `RejectsChunkedTransferEncodingWithAClearError`.

## Invariants

- The system resolver never sees a target name on this path.
- A negative answer neither promotes nor cools an endpoint, and a fast negative does not beat a slower
  positive — `ANegativeAnswerDoesNotPromoteTheEndpoint`, `AFastNegativeDoesNotBeatASlowerPositive`.
- An answer lives no longer than the shortest TTL of its CNAME chain — `FoldsCnameTtlIntoTheMinimum`.
- A caller that gives up does not cancel the lookup others wait for —
  `ACancelledCallerDoesNotCancelTheSharedLookup`.
- A failed discovery keeps the endpoints found earlier —
  `FailedDiscoveryKeepsPreviouslyDiscoveredEndpoints`.
- No background work before the first request — `AnUnusedPoolDoesNoBackgroundWork`.

## Configuration

`forwardProxy.doh*` and `cacheTtl*`; keys, defaults and comments are in
`config/appsettings.example.json`. What is easy to get wrong:

- `dohSeed` takes IP-literal hosts only; resolvers given by name come only from the discovery.
- `dohProbeName` is a name the resolvers of the pool are expected to answer: an endpoint that does not
  is counted dead.

## Extension Points

- A new endpoint source: implement `IDohEndpointSource` and pass it to the pool ctor (the
  netmap source is just one implementation).
- A different hedge/failover policy: `DohResolver` takes an injectable `query` delegate and
  `hedgeDelay`; keep the failover invariants above.

## Related Specs

- [Forward proxy](forward-proxy/README.md) — the consumer of `IDnsResolver`
- [SOCKS5 client](socks5-client.md) — every DoH dial goes through it
- [Chain](chain/README.md) — the netmap source uses the chain's CLI and socket
- [Protocols](../contracts/protocols.md) — DoH wire expectations
