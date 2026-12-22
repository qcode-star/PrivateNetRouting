# Listener Supervisor

## Role

Decides where the forward proxy's listener lives (this process or a detached worker) and
enforces the single-owner rule for the port across processes.

## Key Files

- `src/PrivateNetRouting.Core/Net/Proxy/ForwardProxySupervisor.cs` — placement, busy-port rule, stop channel, kill, `DetachAsync`
- `src/PrivateNetRouting.Core/Net/Proxy/ProxyWorker.cs` — `--proxy-worker` body (shared by `pnr` and the App)
- `src/PrivateNetRouting.Core/Net/Proxy/ProxyStopChannel.cs` — `IProxyStopChannel`, `NamedEventProxyStopChannel`

## Behavior

Shapes: `skipped=true` (http mode, or socks5 with `forwardProxy.enabled=false`) makes every
method an honest no-op — `IsRunning` false, counters zero, empty `ListenerEndpoints`, a log
line naming the external endpoint the applications point at.

Liveness answers: `IsRunning` is port liveness (the in-process service, a detached worker or
another of our processes all count), `IsRunningInThisProcess` is true only for the in-process
service (the diagnostics use it to decide whether the pid they print is their own; a listener
owned elsewhere is reported with the owner's pid from the TCP table), and `IsOwned` is
profile-scoped: a named profile counts only its own worker or its own in-process listener — of
this process or of another one (the profile's GUI seen from `pnr` or the idle stopper), which
answers on the profile's stop channel (`HasOwner`, signals nothing). A foreign listener on the
same port is not this profile's chain; the default profile keeps the port-liveness rule.

**Start** (`EnsureOwnedOrFree` + `StartLockedAsync`):
1. Port ownership: a named profile's busy `forwardProxy.listen` whose owner is not this profile
   (neither its worker nor an in-process owner of its own) fails with an explicit `IOException`
   naming the profile (the chain calls `EnsureOwnedOrFree` before its already-running skip, so the Proxy step fails with `ChainException` instead of
   silently using the wrong chain); the default profile keeps reusing any busy listener. Never
   bind a busy port.
2. Already running -> return (idempotent).
3. Port already listening -> log "already listening — reusing the running owner".
4. `forwardProxy.detached` -> spawn the worker; else start the in-process service and begin
   listening for stop requests.

**Worker spawn** (`StartWorkerAsync`): command line `{currentExe} --proxy-worker --listen
{config.Listen}` (`WorkerMarker`, `ProxyWorker.ListenOption`; a named profile appends `--profile <name>`), spawned through `cmd` with
stdout to NUL and stderr to `forward-proxy.err.log` beside the log directory. The `--listen`
value overrides the worker's own disk config. The supervisor polls the port every 250 ms up to
`workerStartWaitSeconds`; the cmd pid dying first is an immediate `IOException` pointing at
the error log; timeout/cancellation kills the spawned tree and throws.

**Stop** (`StopLockedAsync`):
1. In-process service running -> stop it.
2. Else enumerate the port's owners (`ITcpConnectionTable`): PIDs whose command line contains
   `--proxy-worker` and whose profile matches are "our worker" -> kill whole tree, wait up to `workerStopWaitSeconds`
   for the port to release (250 ms polling; a still-busy port warns).
3. No worker identified -> `RequestOwnerStop()` on the stop channel: an in-process owner of
   ours (the GUI or a foreground `pnr proxy`) is asked to stop and waited for. A foreign or
   unidentifiable owner (e.g. an elevated process hidden from non-elevated WMI) is left
   running with a warning.

**Stop channel** (`NamedEventProxyStopChannel`): a session-local AutoReset named event per
profile and port — `Local\PrivateNetRouting.ProxyStop.{port}` for the default profile and
`Local\PrivateNetRouting.ProxyStop.{name}.{port}` for a named one. The owner registers
`Listen(profile, port, callback)`; the asker calls `Request(profile, port)` (true only if an
owner of that profile was listening) or `HasOwner(profile, port)` (a probe; an event that exists
but cannot be opened is an elevated owner of the same profile), so a named profile never signals
another profile's owner.
The supervisor serializes a remote stop request with its own lifecycle under one semaphore and
drops stale ones: a request aimed at a listener that already went away must not stop its
successor. Signalling failures (`UnauthorizedAccess`, `IOException` — an elevated owner) are
treated as foreign.

**Detach/handover** (`DetachAsync`): stop listening for stop requests, stop the in-process
service, spawn the worker — clients see only a short gap. If the port is already held (by a
worker or anyone), leave it as-is. If the spawn fails (spawn error, timeout, cancellation), the
in-process listener is started again (and listens for stop requests again) before the error is
rethrown and a restore failure is logged as an error — a failed handover never leaves the proxy
without a listener. The chain-level wrapper
`ChainSupervisor.HandOverProxyAsync` runs this under the chain operation lock, bounded by
`forwardProxy.handoverLockWaitSeconds` (past the bound: hand over without the lock + warning).

## Error Handling

- Spawn timeout/cancellation kills the spawned tree before throwing.
- A worker that dies before binding surfaces as `IOException` with the stderr log name.
- A stale stop request is ignored (logged Debug), never applied to a newer listener.
- Stop tolerates a foreign owner (warning only) — it is never killed.
- A failed handover restores the in-process listener before the error surfaces; only a failed
  restore leaves the port without an owner (logged as an error).

## Invariants

- Exactly one owner of the port at a time; a second start reuses rather than binds.
- Only a process identified by the `--proxy-worker` marker in its command line is ever killed —
  and its profile (`--profile`, none for the default profile) must match this profile's: a
  named profile never adopts or stops another profile's worker or in-process owner; a busy port
  owned by another process is an explicit error there, not a silent route through the wrong
  chain, and the chain state reports it as not running for this profile
  ([Profiles](../configuration/profiles.md)).
- `IsRunning` answers from the port, identically for GUI and CLI; `IsOwned` restricts the answer
  to this profile's own listener for a named profile.
- `CountersAreLocal` is false when another process holds the port (the counters would describe
  only this process's idle instance).
- The handover waits for the chain lock first, so it follows another process's chain operation;
  the wait is bounded, and past the bound it proceeds without the lock (with a warning).
- A failed handover leaves the in-process listener running (restored), unless the restore itself
  fails (logged).

## Related Specs

- [Forward proxy](README.md) — what the listener serves
- [Chain orchestration](../chain/orchestration.md) — `HandOverProxyAsync` lock semantics
- [App shell](../app-shell/README.md) — tray "Exit" handover
- [CLI](../cli.md) — commands that leave a client behind and hand over
