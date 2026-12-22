# Configuration

## Purpose

The single source of every tunable: `AppConfig` — a POCO tree with coded defaults, loaded from
the user config, validated once, and read by every module at composition. Also owns the
"applications proxy endpoint" derivation (`AppProxyEndpoint`), the chain/elevation enums, the
UI language resolution and the named profiles (`--profile <name>`, see
[Profiles](profiles.md)).

## Key Files

- `src/PrivateNetRouting.Core/Configuration/AppConfig.cs` - the model: `AppConfig` + section classes + coded defaults
- `src/PrivateNetRouting.Core/Configuration/BypassZone.cs` - the shared bypass-zone normalizer (bare, leading dot, `*.zone`; an entry that is not a domain — a `*` anywhere else, a quote — is dropped by every consumer)
- `src/PrivateNetRouting.Core/Configuration/AppConfigValidator.cs` — one validation pass with per-key messages
- `src/PrivateNetRouting.Core/Configuration/AppProfile.cs` — the `--profile` option, name validation, config path and `ProfileContext`
- `src/PrivateNetRouting.Core/Configuration/AppProxyEndpoint.cs` — `IsSkipped`/`Address`/`Url`/`EndPoint`/`Port`
- `src/PrivateNetRouting.Core/Configuration/ChainMode.cs` — `Tailscale`/`Socks5`/`Http` + parser (unknown -> `Tailscale`)
- `src/PrivateNetRouting.Core/Configuration/DaemonElevation.cs` — `Auto`/`Never`/`Always` + parser (unknown -> `Auto`)
- `src/PrivateNetRouting.Core/Configuration/AppLanguage.cs` — `Auto`/`Fallback`/`Supported`/`Resolve`

## Core Types

- `AppProxyEndpoint` — *the* address the applications point at: the local forward proxy, or the
  external upstream itself in the skipped shapes. Every consumer takes it from here.
- `AppConfig.BanHosts` / `BanTrees` / `FirewallSubnets` — computed unions of the Claude and Codex
  lists; the ban is one for both.
- `ProfileContext` — which config file, and the identity derived from it.

## Flow

```
--profile -> config path -> load (the default profile is created when missing) -> validate
          -> expand %VAR% in path keys -> ProxyRuntime.FromConfig
```

## Invariants

- Nothing environment-specific is hardcoded (rule #3). The repository ships placeholders only, apart
  from the documented public vendor constants the
  [security model](../../architecture/security-model.md) allows —
  `RepositoryTemplateParsesIntoTheExpectedDefaults`.
- The first-run file keeps `%VAR%` unexpanded, so no user name leaks into it —
  `FirstRunFileKeepsEnvironmentVariablesUnexpanded`.
- Endpoints are `IP:port` literals and are never resolved; a host name is a config error —
  `ValidationNamesTheKeyOfAHostNameWherePortAndIpAreParsed`.
- A listen address is never the unspecified one (`0.0.0.0`, `[::]`): the proxies ask for no
  credentials.
- Only the endpoints and paths of the mode in use are checked —
  `ValidationChecksOnlyTheEndpointsOfTheModeInUse`; an unused section may stay blank.
- A validation error names the key. Waits have an upper bound too, because an overlong value would
  overflow the timers — `ValidationRejectsPeriodsBeyondTheTimerRange`.
- An unknown enum value falls back to its documented default instead of failing the start.
- A value that ends in a command line is refused when it could break out of it —
  `ValidationRejectsAChainSocketThatWouldChangeTheCommandLine`,
  `ValidationRejectsChainPathsThatAreRelativeOrCarryCmdMetacharacters`.

## Configuration

The authoritative schema, with defaults and comments, is `config/appsettings.example.json`; the specs
of the modules name only what is easy to get wrong.

## Extension Points

- A new setting: add it to `AppConfig` with a coded default, to
  `config/appsettings.example.json` with a comment, and only then read it (rule #3). If the
  composition captures it at build time, add it to `AppConfigStore.CapturedAtComposition`, or a
  reload will claim to have applied it ([store.md](store.md)).
- A new mode value: extend the enum **and** its parser's fallback, and teach
  `AppProxyEndpoint`, the chain rail and the validator about it.

## Related Specs

- [Configuration store](store.md) — load/save/patch/reload semantics
- [Profiles](profiles.md) — `--profile`, the identity and the isolation rules
- [Host <-> Core](../../contracts/host-core.md) — who composes from this config
- [Security model](../../architecture/security-model.md) — what may and may not live in it
