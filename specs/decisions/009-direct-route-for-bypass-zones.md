# ADR-009: The direct route of the bypass zones in the forward proxy

## Status

Accepted

## Context

Every client is pointed at the forward proxy, and the bypass zones (the intranet names of the
owner's network) are handed to each client as its own bypass list: `NO_PROXY` for the
env-driven cores, `--proxy-bypass-list` for the Chromium shells. Claude Desktop under the
managed egress policy does not keep that list: the pinned policy makes the app set the proxy
switches itself, and the policy's own bypass list (loopback and `*.local`) replaces the one the
launcher passed — so the shell's requests to the intranet zones arrive at the proxy as ordinary
CONNECTs and ride the chain. There they depend on the far end instead of the machine's own path
to the intranet: a SOCKS5 upstream resolves the names itself and has no route to them, and a
tailnet exit carries them only while it advertises the routes and its resolvers answer the names
— and even then the traffic leaves through the chain's exit, unlike every other client, which
reaches the same zones directly by its own bypass list. The proxy's standing rule — a target
name is never resolved with the system resolver, the one poisoned by the direct-access ban —
keeps it that way.

## Decision

The forward proxy gets a **direct route**. A CONNECT whose host is a name inside a configured
bypass zone (`bypassDomains`: the zone itself or anything under it) and inside no ban name
(the hosts list and the NRPT trees together) leaves the machine on its own network path: the
system resolver answers (hosts, NRPT, the DNS of whatever network is up), every answered address
is checked by the target policy, and the dial is made directly. The route:

- applies in both shapes where the local proxy runs (tailscale and socks5 with the proxy on);
- never falls back to the chain - a zone is either reached directly or the CONNECT fails;
- is the only place where the proxy asks the system resolver, and never about a ban name: the
  direct-access ban wins over any bypass entry, and a banned host outside the NRPT trees (the
  hosts list carries such names) is a ban name too;
- reads the live config lists: a reload replaces the bypass zones and copies the ban lists in
  place, and the next CONNECT sees the fresh lists without recreating the proxy;
- accepts the bypass-zone spellings interchangeably (bare, leading dot, `*.zone`);
- is not taken by IP literals - the zones are names;
- is off by itself while no zone is configured.

## Consequences

- Positive: the intranet is reached the way every other client reaches it — on the machine's own
  path, whatever the chain behind the proxy can or cannot carry — for the clients that cannot
  keep a bypass list of their own; one list (`bypassDomains`) drives every consumer.
- Positive: no new setting — the list already means "these zones do not go through the proxy"
  everywhere else.
- Positive: the ban layers hold on the direct path as well: it relies on the system resolver
  and the host's own routing, which is exactly what those layers sit on.
- Negative: the proxy has a second egress path. A direct dial would reach this machine's own
  loopback for real, so the resolved-address refusal matters more here than on the chain path.
- Negative: in the skipped shapes (the http mode, socks5 with the proxy off) there is no local
  proxy and therefore no direct route — the clients' own bypass lists are all there is.
- The data-flow invariant "a name on the chain path is never resolved by the system resolver"
  stands; it is stated with this one exception.

## Alternatives Considered

- **Declare that the shell does not need the intranet** — rejected: no present need had to be
  proven for it to be the wrong default. A corporate MCP server, or an intranet URL the shell
  fetches, would depend on the chain's far end knowing the zone — fine on a tailnet that
  advertises the routes, broken behind a SOCKS5 upstream — with nothing short of a code change
  to fix it.
- **Teach the client** — not available: the policy's bypass list is the vendor's and fixed, and
  the launcher's flags are overridden by it.
- **Carry the intranet through the chain** (a subnet route behind the exit) — works only where
  the exit advertises the routes and its resolvers answer the names, and sends intranet traffic
  out through the chain's exit; the direct route asks nothing of the chain.
- **Send every private-range address direct as well** — rejected: the chain reaches private
  ranges and the tailnet through the sidecar on purpose (subnet routes); only names inside the
  configured zones take the direct route.

## Related Specs

- [Forward proxy](../domains/forward-proxy/README.md),
  [Connect proxy](../domains/forward-proxy/connect-proxy.md),
  [Data flow](../architecture/data-flow.md),
  [Security model](../architecture/security-model.md),
  [Ban layers](../domains/guard/ban-layers.md)
