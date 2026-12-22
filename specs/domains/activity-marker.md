# Activity Marker

## Purpose

A tiny mtime-based signal that says "proxied traffic happened recently": the idle stopper
reads it to keep the chain alive under traffic the process scan cannot see, and diagnostics
reports its age. The updater refreshes it during downloads so auto-stop cannot kill the chain
under a running download.

## Key Files

- `src/PrivateNetRouting.Core/Runtime/ActivityMarker.cs` — `ActivityMarker(string path, TimeSpan minInterval, TimeProvider? time = null)`

## Core Types

`ActivityMarker.Touch()` — the only operation; the modification time of the file is the whole payload.

## Flow

```
CONNECT that got its 200 (not a probe), a download tick, a successful chain raise -> Touch
idle probe, diagnostics -> read the age
```

A raise touches it, so that a chain just brought up does not look idle.

## Error Handling

- A failed touch is swallowed: the marker is auxiliary and must not break a tunnel —
  `AnActivityMarkerFailureDoesNotBreakAnEstablishedTunnel`; it does not use up the interval either —
  `AFailedActivityMarkerWriteDoesNotConsumeTheInterval`.
- A missing or unreadable marker is no signal, not "idle"
  ([Usage probe](watchdog/usage-probe.md)).

## Invariants

- Our own probes never touch it, otherwise the application would keep its chain alive by checking it —
  `HealthProbeDoesNotTouchActivityMarker`.
- Throttling uses the monotonic clock: a step of the wall clock neither suppresses touches nor lets a
  burst through.
- A stamp far in the future is not activity — `MarkerStampedFarInTheFutureIsNotActivity`.
- Without a local proxy there is no marker and no signal.

## Configuration

`forwardProxy.activityMarkerPath` and `activityTouchIntervalSeconds`; the freshness window on the
reading side is `watchdog.checkSeconds`, so the touch interval has to stay well below it.

## Extension Points

- A new activity source: call `Touch()` on meaningful traffic only (never per-tick noise) and
  make sure the corresponding probe path counts it; probe-style traffic must stay excluded.

## Related Specs

- [Forward proxy](forward-proxy/connect-proxy.md) — the primary writer
- [Watchdog](watchdog/usage-probe.md) — the reader whose idle verdict depends on it
- [Updater](updater/claude-msix.md) — keeps it fresh during downloads
- [Diagnostics](diagnostics.md) — reports its age
