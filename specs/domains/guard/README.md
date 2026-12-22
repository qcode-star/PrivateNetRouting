# Guard

## Purpose

Direct-access control for Claude and Codex: the managed egress policy, a three-layer local ban
(hosts + NRPT + firewall), the maintained settings/env shape of both apps (Windows and WSL),
and the WinINET system proxy. The guard status is read-only truth about all of it; every
successful ban apply or removal ends in live probes, never "it should work".

## Key Files

- `src/PrivateNetRouting.Core/Guard/GuardService.cs` — orchestration: status, ban/policy, settings/wsl/sysproxy sync, live probes
- `src/PrivateNetRouting.Core/Guard/GuardModel.cs` — `GuardKind`, `GuardState`, per-layer status records
- `src/PrivateNetRouting.Core/Guard/GuardAggregate.cs` — folds layer states into the collapsed-card summary
- `src/PrivateNetRouting.Core/Guard/GuardElevatedCommands.cs` - the elevated commands (see [Elevated helper](../elevated-helper.md))
- `src/PrivateNetRouting.Core/Guard/CodexRequirementsStore.cs` - the machine-wide Codex requirements file (policy layer)
- `src/PrivateNetRouting.Core/Guard/EgressPolicyStore.cs` - the Claude HKLM managed policy (policy layer); removal keeps
  `disableWslSessions` while foreign values remain under the key
- plus one file per layer: [ban-layers](ban-layers.md), [settings-sync](settings-sync.md), [wsl-layer](wsl-layer.md), [system-proxy](system-proxy.md)

## Core Types

```csharp
public enum GuardState { On, Off, Partial, Unknown }

public sealed record GuardSnapshot(/* six layer statuses */);
// LocalBanStatus, EgressPolicyStatus, ClaudeSettingsStatus, CodexSettingsStatus,
// SystemProxyStatus, WslConfigStatus — each carries GuardState + a reason/detail

public sealed record BanLiveChecks(bool? DnsBlocked, string DnsDetail,
    bool? DirectBlocked, string DirectDetail, bool? ProxiedAlive, string ProxiedDetail);
```

## Flow

```
GetStatusAsync -> six independent layer reads (a throwing layer is Unknown + reason,
                  one broken layer never takes the snapshot down)
operations:
  BanAsync(on/off)     -> one elevation (--elevated-guard-ban-on/off) -> LiveChecksAsync
  PolicyAsync(on/off)  -> one elevation (--elevated-guard-policy-on/off): Claude HKLM policy +
                          Codex requirements.toml
  AllAsync(on/off)     -> one elevation (--elevated-guard-all-on/off) = ban + policy -> LiveChecks
  EnableAllAsync()     -> one elevation (all-on) then settings sync then WSL sync (best-effort,
                          each failure isolated) then LiveChecks, whatever failed
  SyncSettingsAsync()  -> Claude settings.json + Codex config.toml/.env   (no elevation)
  SyncWslAsync()       -> the distro layer                              (no elevation)
  SetSystemProxyAsync(on/off)                                          (no elevation)
```

Layer verdicts:

| Layer | `On` requires | `Partial` | `Off` |
|---|---|---|---|
| Local ban | hosts block present+current AND NRPT > 0 AND firewall > 0, all current with config | any layer present but missing/stale | nothing present |
| Egress policy | each enabled app's half is in place: Claude — `egressProxyUrl` = expected AND `disableWslSessions=0` AND `disableAutoUpdates=1`; Codex — the requirements file up to date | one half in place / a value wrong / requirements present but lagging or unreadable | no enabled app carries any policy (no Claude url and no Codex requirements) |
| Claude settings | full proxy env in sync AND zero privacy/attribution drift | any drift | file absent; app disabled in config |
| Codex settings | `respect_system_proxy=false`, `system_proxy_fallback=false`, the network_proxy block, the privacy switches and `.env` up to date | any of them missing/wrong | both files absent; app disabled in config |
| WSL | every enabled check of every configured distro matches | mixed / unknown gateway | layer off / every distro off |
| SystemProxy | enabled AND ours AND no PAC/AutoDetect override | enabled otherwise | disabled |

The WSL layer status is `Unknown` when any configured distro cannot be judged (stopped, not
installed, probe failed). The collapsed-card aggregate counts active distros only. With
`wsl.mode=on` and a failing `wsl.exe` the layer is `Unknown` with no distro to judge, so it has no
vote either: the WSL row shows `Unknown` with the reason and the card is folded from the other
layers.

**Live probes** (`LiveChecksAsync`, after every successful ban change): DNS resolution of each
`guard.banProbes` name (`HostNotFound`/`NoData` = blocked), a direct HTTPS GET with proxies
off (connection error/timeout = blocked; TLS errors and responses = open), and the proxied
CONNECT roundtrip through the chain (down = "skipped", not a verdict). Combined: any open =
open; all blocked = blocked; otherwise null ("not checked").

## Invariants

- A ban is `On` only when all three local layers are present **and** current with the config —
  a lagging layer makes it `Partial`, and the card re-offers the apply.
- A malformed maintained file (unparseable `settings.json`, unterminated hosts block) is never
  rewritten: status `Unknown`/refusal instead.
- An app disabled in the config (`claude.enabled`/`codex.enabled=false`) is skipped on the
  Windows side: no file of it there is written or created, policy on/off neither applies nor
  removes its managed policy, and its half has no vote in the policy and settings status. The
  WSL layer is switched by `wsl.syncClaude`/`wsl.syncCodex` alone ([WSL layer](wsl-layer.md)).
- The elevated helper pins system locations (PowerShell, hosts file) regardless of config.
- `GuardAggregate` treats SystemProxy as non-voting; a layer with no verdict has no vote;
  Unknown dominates; all voting layers on = all-on.
- A profile owns the machine-wide values by config: `guard.managePolicy=false` /
  `guard.manageSystemProxy=false` make the layer display-only - not judged, not voted, never
  applied or removed (the GUI disables the policy buttons, the CLI refuses, the elevated
  combined action skips the policy). `guard.managePolicy` owns both machine-wide managed
  configurations: the Claude HKLM policy and the Codex requirements file. The ban is shared by
  design: one set of identifiers, the same lists in every profile; either profile may toggle it
  for the machine ([Profiles](../configuration/profiles.md)).

## Configuration

`guard.*` (rule identifiers — the app maintains one ban with these identifiers, never a
parallel one):

| Key | Default | Notes |
|---|---|---|
| `hostsFile` | `%SystemRoot%\System32\drivers\etc\hosts` | env vars expanded |
| `hostsBeginMarker` / `hostsEndMarker` / `hostsComment` | managed-block markers | exact-line matches |
| `nrptRuleName` / `nrptComment` | rule identifiers | DisplayName/Comment of the one NRPT rule; single-line, ruleName non-empty |
| `firewallGroup` | rule identifier | Group of the firewall Block rules; single-line, non-empty, no wildcards `* ? [ ]`, no leading `@` |
| `managePolicy` | `true` | false - another profile owns the machine-wide managed policy (Claude registry + Codex requirements) |
| `manageSystemProxy` | `true` | false - another profile owns the per-user WinINET switch |
| `banProbes` | 2 probe names | inside ban trees, outside hosts lists |

The validator requires every `banHosts`, `banTrees` and `guard.banProbes` entry to be a plain
host name (ASCII letters, digits, `-`, `_`; no leading or trailing dot), every `firewallSubnets`
entry to be an IP address or subnet, the hosts markers to be non-empty single lines and the hosts
comment a single line.

The name lists themselves (`claude.banHosts/banTrees/firewallSubnets`, same for `codex`) live
in the app sections; the union is exposed as `BanHosts`/`BanTrees`/`FirewallSubnets`. The Codex
requirements path is `codex.requirementsPath` (default
`%ProgramData%\OpenAI\Codex\requirements.toml`); the elevated helper pins it to the system
location like the hosts file.

## Extension Points

- A new guard layer: give it a status record in `GuardModel`, a read in `GetStatusAsync`
  (isolate failures as `Unknown`), and — if it applies changes — a command behind the
  elevated helper plus live probes.
- A new maintained key: add it to `ClaudeSettingsShape`/`CodexEnvFile` and cover it in both
  the sync and the status comparison (status = "every maintained value matches").

## Related Specs

- [Ban layers](ban-layers.md) — hosts/NRPT/firewall and the probes
- [Settings sync](settings-sync.md) — settings.json / config.toml / .env shapes
- [WSL layer](wsl-layer.md) — the distro layer
- [System proxy](system-proxy.md) — the WinINET switch
- [Security model](../../architecture/security-model.md) — how the layers compose
