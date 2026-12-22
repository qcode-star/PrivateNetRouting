# Listener Supervisor

## Role

Decides where the forward proxy's listener lives (this process or a detached worker) and
enforces the single-owner rule for the port across processes.

## Key Files

- `src/PrivateNetRouting.Core/Net/Proxy/ForwardProxySupervisor.cs` — placement, busy-port rule, stop channel, kill, `DetachAsync`
- `src/PrivateNetRouting.Core/Net/Proxy/ProxyWorker.cs` — `--proxy-worker` body (shared by `pnr` and the App)
- `src/PrivateNetRouting.Core/Net/Proxy/ProxyStopChannel.cs` — `IProxyStopChannel`, `NamedEventProxyStopChannel`

## Behavior

**Three answers about liveness**, each for a different question:

| Answer | Question |
|---|---|
| `IsRunning` | does anything listen on the port — the same answer for the GUI and the CLI |
| `IsRunningInThisProcess` | is it us (whose pid and counters to print) |
| `IsOwned` | is it this profile's chain |

**Ownership by profile**: a profile accepts only its own worker or its own in-process listener and
otherwise fails the start with an error: the traffic would silently go through another profile's chain
or a foreign program. A holder whose command line cannot be read (an elevated process) is the one
difference: the default profile reuses it with a warning, as it may be its own proxy started with
higher rights; a named profile refuses it. The chain asks this (`EnsureOwnedOrFree`) before it decides
that the proxy is already up.

**Stop**: an in-process listener stops itself; a worker is recognised by the `--proxy-worker` marker
and the profile in its command line and is killed with its tree; an in-process owner in another of our
processes is *asked* over the stop channel, a session-local named event per profile and port. Anyone
else, an elevated process we cannot read included, is left alone with a warning.

**Worker**: `--listen` on its command line overrides the config on disk, so the worker listens where
the spawner waits even when the file changed in between.

**Handover** (`DetachAsync`): the in-process listener stops and a worker takes the port, so the chain
survives the exit of the window. It runs under the chain operation lock, in order not to cut into
another process's bring-up; the wait is bounded, and past the bound it proceeds with a warning: a
bring-up that waits for a UAC prompt or a login must not keep the exit hanging.

In the skipped shapes every method is an honest no-op: nothing is running, nothing is started.

## Error Handling

- A worker that dies early or never listens fails the start, and its tree is killed —
  `Start_Detached_Fails_AtOnce_WhenTheWorkerExitsEarly`,
  `Start_Detached_KillsTheSpawnedWorker_WhenItNeverListens`.
- A failed handover starts the in-process listener again before the error surfaces; only a failed
  restore leaves the port without an owner — `Detach_Fails_WhenWorkerNeverListens`.
- A stop request aimed at a listener that is already gone must not stop its successor —
  `AStaleStopRequestDoesNotStopTheRestartedListener`.

## Invariants

- Exactly one owner of the port; a second start reuses it — `Start_SkipsBind_WhenPortAlreadyHeld`.
- Only a process with our marker and our profile is ever killed — `Stop_LeavesForeignOwner_Alone`,
  `Stop_AnOwnerThatCannotBeSignalledIsLeftAloneAsForeign`.
- A listener read as not this profile's is never adopted — `DefaultProfileRefusesAForeignListener`,
  `DefaultProfileReusesAnUnreadableListenerWithAWarning`.
- A named profile never adopts, stops or signals another profile's listener —
  `Start_NamedProfile_RefusesAListenerOfAnotherProfile`,
  `Stop_NamedProfileDoesNotSignalAnotherProfilesInProcessOwner` ([Profiles](../configuration/profiles.md)).
- Counters are shown as ours only while no other process holds the port —
  `Counters_AreLocal_OnlyWhenNoOtherProcessHoldsTheListener`.

## Related Specs

- [Forward proxy](README.md) — what the listener serves
- [Chain orchestration](../chain/orchestration.md) — `HandOverProxyAsync` lock semantics
- [App shell](../app-shell/README.md) — tray "Exit" handover
- [CLI](../cli.md) — commands that leave a client behind and hand over
