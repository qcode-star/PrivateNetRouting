# Ban Layers

## Role

The three local layers of the direct-access ban — a managed hosts block, one NRPT rule for all
subtrees, a firewall outbound Block by subnet — plus the staleness comparison and the live
probes that verify a change on real traffic.

## Key Files

- `src/PrivateNetRouting.Core/Guard/HostsFileBlock.cs` — managed block in the hosts file
- `src/PrivateNetRouting.Core/Guard/BanSystemOps.cs` — `IBanSystemOps`, `PowerShellBanSystemOps` (NRPT + firewall)
- `src/PrivateNetRouting.Core/Guard/BanLayersMatch.cs` — applied-vs-configured comparison
- `src/PrivateNetRouting.Core/Guard/GuardService.cs` — `LiveChecksAsync`, `BanAsync`, `AllAsync`
- `src/PrivateNetRouting.Core/Guard/GuardElevatedCommands.cs` — the elevated apply/remove of the layers

## Behavior

Each layer closes what the others cannot ([ADR-004](../../decisions/004-three-layer-ban.md)):

| Layer | Closes | Shape |
|---|---|---|
| hosts | finite known names | one block between the config markers, `0.0.0.0 <name>` |
| NRPT | whole subtrees | one rule, every apex as `<apex>` and `.<apex>`, answered by `127.0.0.1` |
| firewall | direct-by-IP | one group, outbound Block, one rule per address family |

- A layer is compared with the config, not just found: a lagging one makes the ban `Partial`, and
  re-applying fixes it. So do rules of the group that are disabled or do not block.
- A layer whose list is empty is not wanted: applying only removes it, the status does not require
  it, and its leftovers make the ban `Partial`. All lists empty — `Off` —
  `ALayerWithAnEmptyListIsNotRequiredAndItsLeftoversArePartial`.
- A switched-off Windows Firewall profile is a warning, not a state: re-applying the ban cannot fix it.
- Live probes per `guard.banProbes` name: DNS, then a direct HTTPS request (only when DNS resolves),
  then the proxied roundtrip. A TLS error means the host was reached, so the path is open. Any open
  probe makes the verdict open; what was not exercised is "not checked", never "blocked".

## Error Handling

- Removal attempts every layer and then reports the ones that stayed —
  `ElevatedBanOffWithAnUnterminatedHostsBlockStillRemovesTheOtherLayers`,
  `ElevatedBanOffWithAFailingNrptRemovalStillRemovesTheFirewallAndThePolicy`.
- An unreadable layer makes the ban `Unknown`, not "no rules" —
  `ABrokenBanLayerOutputIsReportedAsUnknown`, `HostsReadFailureIsNotReportedAsAbsent`.
- A failed or partial change reports its error without probing; only "enable all" probes anyway.

## Invariants

- A hosts block without its end marker is never rewritten: its extent is unknown and foreign lines
  could be lost — `HostsBlockWithoutEndMarkerIsNeverRewritten`.
- Foreign hosts lines and the file encoding survive —
  `HostsApplyPreservesNonAsciiForeignLines`, `HostsApplyPreservesUtf8BomAndText`.
- Applying and removing are idempotent; there is one ban per set of `guard.*` identifiers, never a
  parallel one, and rules with other names are not touched.
- Config values reach the elevated PowerShell only through `ShellQuoting.PowerShellSingleQuote`: it
  also doubles the typographic quotes PowerShell accepts as an apostrophe —
  `BanScriptsEscapeTypographicSingleQuotes`.
- A verdict needs evidence: `ProbeVerdictsCombineAnyOpenProbeMakesItOpen`,
  `ElevatedProbeTimeoutIsNotEstablishedRatherThanBlocked`.

## Related Specs

- [Guard](README.md) — status semantics and orchestration
- [Elevated helper](../elevated-helper.md) — where these scripts run
- [Security model](../../architecture/security-model.md) — the layer stack
