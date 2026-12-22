# Diagnostics

## Purpose

A read-only state summary (who listens on the chain ports, keeper/node or upstream, WSL bind,
counters, marker age, a detailed CONNECT roundtrip, the guard core, the idle stopper) shown in
the GUI and by `pnr status` — plus the log list/tail/rotate surface of `pnr logs`.

## Key Files

- `src/PrivateNetRouting.Core/Diagnostics/DiagnosticsService.cs` — `DiagnosticsService`, `DiagLine`, `DiagSection`, `DiagnosticsSummary`
- `src/PrivateNetRouting.Core/Diagnostics/LogStore.cs` — `LogStore`: `List`, `ReadTail`, `Rotate`

## Core Types

`DiagSection.Key` is stable: the hosts localize the section headers by it. Names and values of the
lines are machine text and stay English.

## Flow

```
live state -> sections: chain | proxy | health | guards | watchdog | logs   (one overall deadline)
```

- A fully stopped chain answers with a short notice instead of a wall of red: nothing running is normal
  while neither app is needed — `StoppedChainIsAShortNotice`.
- In the external modes the sidecar lines give way to one egress line; in the skipped shapes the check
  runs against the address the applications point at.
- The guard section covers the policy and the ban only, without the settings files and the distros —
  `GuardCoreStatusSkipsSettingsAndWsl`.

## Error Handling

- A section that fails becomes a line with the reason, the rest is still shown —
  `ASectionFailureDegradesToAWarningLineInsteadOfFailingTheSummary`.
- An overrun of the overall deadline is reported as such.
- A log held by another process is reported as locked, not as rotated —
  `RotateFileHeldOpenByAnotherProcessFails`.

## Invariants

- The summary is strictly read-only: no binds, no kills, no config writes.
- The upstream's password never appears.
- A listener is reported with its owner's pid; our own pid appears only when we hold it —
  `AProxyPortHeldByAnotherProcessReportsItsOwner`. A foreign owner of the port is "another process",
  not a stopped chain — `ForeignProxyHolderIsNotAStoppedChain`.
- Counters of a proxy in another process are shown as not available, never as zeros.
- A log name cannot lead outside the log directory — `ResolveRejectsPathsOutsideTheLogDirectory`.

## Configuration

No dedicated keys.

## Extension Points

- A new summary fact: add a `DiagLine` to the matching `DiagSection` with a `DiagMark`
  (the GUI colors by mark, the CLI prints the word) — keep the section keys stable, the
  hosts localize headers by them.

## Related Specs

- [Logging](logging.md) — what `LogStore` lists and rotates
- [Chain](chain/README.md) — the state the chain section reports
- [Guard](guard/README.md) — the guards core section
- [App shell](app-shell/README.md) — the DiagnosticsWindow consumer
