# Chain Orchestration

## Role

`ChainSupervisor` — the exact bring-up/stop sequences, the cross-process operation lock, the
cancellation contract, the raise/stop hooks, and the proxy handover.

## Key Files

- `src/PrivateNetRouting.Core/Chain/ChainSupervisor.cs` — `EnsureRunningCoreAsync`, `StopCoreAsync`, `HandOverProxyAsync`, `ChainRaisedLinks`

## Behavior

**Bring-up**: the order is in [Chain](README.md). What it does not say:

- A daemon process without its listener is stale: it is killed and started anew, and that counts as
  raised.
- The login runs only for a node that says `NeedsLogin`; a node that is merely down goes straight to `up`.
  `NoState` is not an answer yet: a daemon killed without a `down` connects by itself on the next start
  and says `NoState` until the control server sends the network map. The bring-up waits for it, because
  a login started meanwhile throws away a valid key — `ANodeStillConnectingIsWaitedForNotLoggedIn`.
- The shapes without a sidecar check the upstream itself first, so a dead upstream is named as such
  and not as a health failure of our proxy.
- Health is an answer of the target itself, not an open port and not a CONNECT status: an upstream may
  report success before it has reached anything, so the check ends with the target's TLS handshake —
  `ASuccessStatusWithASilentTargetIsAFailedProbe`, `EgressIsReachableOnlyWhenTheTargetAnswers`. The
  target's certificate is not judged: that is the client's business.
- "Stopped" is decided by our own links. An external upstream stays reachable over a stopped chain and
  counts only in the shapes without a local proxy, where it is all there is —
  `Socks5StoppedChainIsStoppedEvenWithUntestedUpstream`.

**Rollback attribution**: a link is marked in `ChainRaisedLinks` *before* its start, under the lock, so
a start cut in the middle is rolled back too, and a caller cancelled while waiting for the lock rolls
back nothing.

**Locking**: one operation at a time inside the process and, through a lock file beside the chain log,
between processes; a dead holder releases it with its handle. The wait has no deadline, because a
bring-up legitimately holds the lock through a UAC prompt and a login; the caller's token ends it. A
lock that cannot be opened is logged and ignored: an ACL problem must not make the chain
uncontrollable. Profiles with their own log directory do not wait for each other
([Profiles](../configuration/profiles.md)).

**Idle stop** never waits: when any operation is in flight it skips, and it asks "still idle?" once
more under the locks. The manual stop waits.

**Hooks**: `chainRaised` fires only after a complete bring-up and re-arms the idle stopper;
`chainStopped` fires when nothing of ours runs any more and takes it down. A rollback that leaves the
earlier links up does not fire it.

**Proxy handover** runs under the same lock with a bounded wait
([Listener supervisor](../forward-proxy/listener-supervisor.md)).

## Error Handling

- A failed bring-up rolls nothing back: the links it raised stay up, a repeated bring-up skips
  them, and a stop takes them down. Only a cancelled GUI bring-up or launch rolls back; a cancelled
  `pnr` command leaves the links up. An update window's bring-up counts until the chain has
  answered: a later cancel (download, install) leaves it — `ChainRaisedLinks.BroughtUp`.
- A stop goes on past a failed step and reports the first failure at the end —
  `FailedDaemonKillStillStopsTheKeeper`, `AFailedDownFailsTheStopAfterRunningToTheEnd`.
- A probe that hangs counts as a failed attempt; the phase ends at its deadline —
  `HealthDeadlineCapsAHangingProbe`, `HangingUpstreamEgressEndsAtTheDeadlineNotAsACancellation`.
- A failing hook never hides the failure of a step — `AFailingHookDoesNotReplaceTheStepFailure`.

## Invariants

- A second bring-up that waited finds the links up and claims none of them —
  `AConcurrentBringUpIsNotAttributedToTheWaitingOne`.
- An idle stop never delays or cuts another operation —
  `IdleStopSkipsWithoutWaitingForABringUpInFlight`, `IdleStopSkipsWithoutWaitingForAnotherProcessesOperation`,
  `IdleStopSkipsWhenActivityResumedBeforeTheStop`.
- A bring-up over a live chain still checks health, and its success still fires `chainRaised`.
- Reading the state changes nothing.
- The core runs off the caller's `SynchronizationContext` —
  `ChainOperationsDoNotRunOrCaptureOnTheCallersSynchronizationContext`.

## Related Specs

- [Chain](README.md) — shapes and vocabulary
- [Sidecar](sidecar.md) — what Daemon/Keeper/Node steps actually run
- [Listener supervisor](../forward-proxy/listener-supervisor.md) — the detach behind handover
- [Watchdog](../watchdog/README.md) — the hooks' consumers
