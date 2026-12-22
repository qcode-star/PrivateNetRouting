# Diagnostics

## Purpose

A read-only state summary (who listens on the chain ports, keeper/node or upstream, WSL bind,
counters, marker age, a detailed CONNECT roundtrip, the guard core, the idle stopper) shown in
the GUI and by `pnr status` — plus the log list/tail/rotate surface of `pnr logs`.

## Key Files

- `src/PrivateNetRouting.Core/Diagnostics/DiagnosticsService.cs` — `DiagnosticsService`, `DiagLine`, `DiagSection`, `DiagnosticsSummary`
- `src/PrivateNetRouting.Core/Diagnostics/LogStore.cs` — `LogStore`: `List`, `ReadTail`, `Rotate`

## Core Types

```csharp
public enum DiagMark { Neutral, Good, Warn, Bad }
public sealed record DiagLine(string Name, string Value, DiagMark Mark);
public sealed record DiagSection(string Key, IReadOnlyList<DiagLine> Lines);
// stable keys: chain | proxy | health | guards | watchdog | logs
public sealed record DiagnosticsSummary(bool ChainStopped, IReadOnlyList<DiagSection> Sections);
```

## Flow

`GetSummaryAsync` (whole summary under one 45 s deadline) composes:

- **chain**: daemon http/socks listeners with owner PIDs (TCP table, no PowerShell), the
  keeper (`watch-ipn` match -> `pid …`, else Warn "the chain may fall"), the node
  (`BackendState`); in socks5/http modes a single **egress** line instead (the upstream,
  the socks5 one with its user and never the password, plus reachability).
- **proxy**: running-with-pid / "port held by another process of ours" / stopped; listener
  list; the WSL bind (flagged when stale vs the current gateway); connection counters (or
  "n/a — the proxy lives in another process"); the activity marker's age (a stamp further in the
  future than the 5-minute tolerance reads `marker in the future — ignored`, Warn — the same rule
  as the watchdog usage probe). The local case is
  selected by `IsRunningInThisProcess`; the "held by" line names the TCP table's owner PID, so a
  summary built by `pnr status` never prints its own pid for the GUI's or a worker's listener.
- **health**: the CONNECT roundtrip `OK in N ms (first response line)` / `failed in N ms: …`;
  skipped when no probe is wanted.
- **guards**: egress policy (Claude registry policy + Codex requirements) + local ban core (without WSL/settings); an unmanaged policy says
  "not managed by this profile".
- **watchdog**: this profile's idle stopper running (`pid …`) or not — the stopper search is
  profile-scoped ([Profiles](configuration/profiles.md)).
- **logs**: directory + file count.

A fully stopped chain answers the short "normal" message instead (rendered by the consumers):
nothing is running and that is expected while neither app is needed. In the skipped shapes the
forward-proxy port is not consulted; the proxy section says "skipped — the applications point
at …" and the CONNECT roundtrip runs against the applications endpoint.

`LogStore`: `List()` (files matching `*.log`/`*.log.<digits>`, the digit suffix non-empty),
`ReadTail(name, lines)` (backwards chunked read, path traversal rejected; a non-positive count
returns no lines), `Rotate(name, keep)` (shift a free current `*.log` file — "rotated" /
"unknown log name" / "no such log file" / "not a current log" for a rotated copy / "locked by another process" when held / "rotation failed (…)" for another
IO failure).

## Error Handling

- The summary never starts or stops anything — every section degrades to a line with the
  reason instead of failing the snapshot.
- Diagnostic line names and values are technical machine text from Core (English by contract);
  the GUI localizes section headers and its own chrome around them.
- A whole-summary deadline overrun throws `TimeoutException` (the window reports it).
- A foreign owner of the proxy port is reported as "another process", not as a stopped chain.

## Invariants

- The summary is strictly read-only: no binds, no kills, no config writes.
- A socks5/http stopped chain ignores the tailnet daemon ports entirely.
- The socks5 upstream's password never appears anywhere in the summary.
- The forward-proxy pid is never the summary process's own pid unless that process holds the
  listener; a foreign owner is reported with its own pid from the TCP table.
- The "stopped chain" message is a normal state, rendered as such by both hosts.

## Configuration

No dedicated keys; the summary reads the live state plus `logging.directory` (logs section).

## Extension Points

- A new summary fact: add a `DiagLine` to the matching `DiagSection` with a `DiagMark`
  (the GUI colors by mark, the CLI prints the word) — keep the section keys stable, the
  hosts localize headers by them.

## Related Specs

- [Logging](logging.md) — what `LogStore` lists and rotates
- [Chain](chain/README.md) — the state the chain section reports
- [Guard](guard/README.md) — the guards core section
- [App shell](app-shell/README.md) — the DiagnosticsWindow consumer
