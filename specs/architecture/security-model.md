# Security Model

## Context

Two concerns meet here: keeping Claude/Codex traffic exclusively on the proxy chain (the
direct-access control), and keeping the repository and the privileged surface safe (no
secrets, minimal elevation, no injection). The application defends the first with layered
guards and the proxy's own refusals, and the second with a narrow runas helper and strict
repository rules.

## Direct-Access Enforcement

Each layer closes what the others cannot, and each is visible on its own in the guard status:

| Layer | Mechanism | Covers |
|---|---|---|
| Managed policy | the Claude HKLM policy and the Codex requirements file | Claude Desktop's own egress; its built-in updater, whose requests bypass the pinned proxy; Codex's own updaters and feedback |
| hosts block | managed block between config markers | finite known names |
| NRPT | one rule for all subtrees | wildcard DNS trees |
| Firewall | outbound Block by subnet | direct-by-IP paths |
| Settings sync | proxy env and privacy keys of the CLI cores | the CLI cores inside both apps, with no way around the env |
| WSL layer | startup script + shell snippet per distro | the CLI cores inside WSL |
| WinINET | system proxy on/off with save/restore | other Windows apps (opt-in) |

The exact values are in [Proxied apps](../contracts/proxied-apps.md), the states and the live probes in
[Guard](../domains/guard/README.md). Profiles do not multiply this surface: the ban is one for the
machine, and every single-valued setting has one owner
([Profiles](../domains/configuration/profiles.md)).

## Proxy Refusal Rules (defense in depth)

The proxy refuses targets that mean "this host itself": loopback, unspecified, broadcast and
link-local, by address and, where it resolves names, by the resolved address too
([Connect proxy](../domains/forward-proxy/connect-proxy.md)). It serves CONNECT only, never plain HTTP.
In the socks5 mode the trusted upstream resolves the names, so there the check covers literals only.

**The direct route** ([ADR-009](../decisions/009-direct-route-for-bypass-zones.md)) is the one
path where a dial leaves this machine itself, so the same refusals carry more weight there:

- it is offered to a name inside a `bypassDomains` zone only, and never to a ban name: the ban wins
  over any bypass entry;
- the resolved address is checked before the dial, which would otherwise reach this machine's own
  services;
- hosts, NRPT and the firewall hold on it unchanged, since it uses the system resolver and routing;
- it opens nothing new: a process that can reach the proxy could dial the same addresses itself.

## Elevation Model

- The application runs per user and unelevated. Elevation is a separate launch of the same binary for
  one marked command ([Elevated helper](../domains/elevated-helper.md)).
- The privileged surface is exactly: the hosts block, the NRPT rule, the firewall group, the HKLM policy
  values, the machine-wide Codex requirements file, the DNS cache flush, and start/stop of the sidecar
  daemon.
- The helper treats its arguments and the config as hostile input: they are writable without rights.

## Secrets and Identifiers

- The user config may hold the socks5 upstream's credentials and nothing else secret; any other secret
  uses Windows Credential Manager / DPAPI.
- The repository carries no environment-specific values, placeholders only. Machine facts live in the
  git-ignored `.secret.agents.md` and in the user config.
- The one exception is documented public vendor constants that are part of the product the
  application wraps: the Claude/Codex service domains and ban lists, the Anthropic/OpenAI firewall
  subnets, the package names and the Store product id, the public update feed and manifest URLs. They
  live in `AppConfig` and are mirrored by `config/appsettings.example.json`.
- Logs and status lines may name proxied hosts and the socks5 user, never a password or a login token.

## Invariants

- No drivers, no WFP callouts, no DLL injection, no LSP — all routing is proxy and policy
  ([ADR-001](../decisions/001-routing-without-drivers.md)).
- A user-writable config value never decides what runs elevated.
- The elevated helper writes its files only in the pinned directory, apart from the surface above.
- The forward proxy has no client authentication and says so in the log when `listen` is not a
  loopback address.
- Bypass lists and `NO_PROXY` always contain the loopback entries, whatever the config says.
- The repository stays anonymous: the diff is reviewed before every commit (AGENTS.md rule #2).

## Anti-Patterns

- **Creating a parallel ban rule with new identifiers** — status and removal find the ban by the
  configured `guard.*` identifiers.
- **Trusting a path from `--config`/`--env` in the elevated helper without validation** — it runs as
  administrator on user-writable input.
- **Writing real endpoints into an example, a spec or a log sample** — placeholders and documentation
  ranges only.
- **"Improving" the guard with a driver or injection** — see
  [ADR-001](../decisions/001-routing-without-drivers.md).
- **Reporting a ban as on while one layer lags the config** — staleness is `Partial` and re-offers the
  apply.
