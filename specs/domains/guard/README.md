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

`GuardState { On, Off, Partial, Unknown }` is the one vocabulary of every layer; each layer has its
own status record with a reason (`GuardModel.cs`), a `GuardSnapshot` carries all six.

## Flow

```
status:     six independent layer reads -> GuardSnapshot -> GuardAggregate (the collapsed card)
ban/policy: one elevation per action, "all on/off" included -> live probes when the ban changed
settings, WSL, system proxy: no elevation
enable all: elevated ban + policy -> settings -> WSL -> probes; a failed step does not stop the next,
            a failed ban does not keep the policy from being set
```

What a state means:

- `On` — everything the layer maintains is present **and** equals the config; `Partial` — something
  is present but missing, stale or overridden; `Off` — nothing of it is present, or the layer or its
  app is off in the config; `Unknown` — it could not be read. A read failure is never `Off` or `On`
  (an unreadable Codex requirements file makes the policy `Partial`).
- An unmanaged layer, a disabled app, the system proxy and a distro that is stopped or absent have
  no vote in the card. With `wsl.mode=on` and a failing `wsl.exe` the WSL row says `Unknown`, but
  has no vote either: nothing can leak through a WSL that does not run, and a vote would keep
  offering "enable all" with its UAC prompt.

## Invariants

- A ban that lags the config is `Partial`, never `On` — `ABanLaggingBehindTheConfigIsPartialNotOn`,
  `ABanWithFirewallRulesThatDoNotBlockIsPartial`.
- One broken layer never takes the snapshot down — `OneFailingLayerDoesNotTakeTheWholeSnapshotDown`;
  among voting layers `Unknown` dominates — `SummaryFoldsLayersUnknownDominatesAndMixesArePartial`.
- Every successful ban change, removal included, ends in live probes —
  `AllRunsOneCombinedElevatedCommandWithLiveChecks`,
  `EnableAllRunsEveryStepPastFailuresAndKeepsTheLiveVerdict`.
- A malformed maintained file is never rewritten: the status or the action says why instead.
- An app disabled in the config is left alone on the Windows side: nothing of it is written,
  created, applied or removed — `SettingsSyncAndStatusSkipAnApplicationOffInTheConfig`,
  `ElevatedPolicySkipsTheClaudeHalfWhenClaudeIsOff`. The distro files follow
  `wsl.syncClaude`/`wsl.syncCodex` alone ([WSL layer](wsl-layer.md)).
- The machine-wide policy (Claude registry + Codex requirements) and the per-user system proxy have
  one owning profile; the others show them and refuse to change them —
  `PolicyAndSystemProxyActionsAreRefusedWhenTheProfileDoesNotManageThem`,
  `ElevatedAllSkipsThePolicyWhenTheProfileDoesNotManageIt`. The ban is one shared set: either
  profile toggles it for the machine ([Profiles](../configuration/profiles.md)).
- The elevated helper uses the system PowerShell, hosts file and requirements path whatever the
  config says: the config is user-writable — `ElevatedHelperPinsPowerShellAndHostsToTheSystem`.
- Names, subnets and identifiers from the config are validated before they reach a system layer —
  `ValidatorRejectsMalformedBanListsAndUnsafeWslPathsAndNames`,
  `ValidatorRejectsUnsafeGuardIdentifiersAndFirewallGroupWildcards`.

## Configuration

`guard.*`; keys, defaults and comments are in `config/appsettings.example.json`. What is easy to get
wrong:

- `nrptRuleName`, `firewallGroup` and the hosts markers identify the one ban: after a change of
  them the ban applied earlier is no longer recognized, so turn it off first.
- Each `banProbes` name sits inside a ban tree but outside the hosts lists, otherwise the probe
  does not test NRPT.
- The ban lists live in the app sections (`claude.*`, `codex.*`); the guard applies their union.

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
