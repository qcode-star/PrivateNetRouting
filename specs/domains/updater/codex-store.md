# Codex Store Update

## Role

The Codex desktop app update through the Microsoft Store (WinRT `AppInstallManager`): search
the catalog by product id, hand the update to the Store, poll the install item — no downloads
of our own, no UAC, no chain.

## Key Files

- `src/PrivateNetRouting.Core/Updater/CodexUpdater.cs` — `CodexUpdater`, `CodexUpdateCheck`
- `src/PrivateNetRouting.Core/Updater/StoreUpdateSource.cs` — `StoreUpdateSource`, `IStoreUpdateSource`, `IStoreInstallHandle`, `StoreInstallStatus`, `StoreInstallPhase`
- `src/PrivateNetRouting.Core/Updater/CodexVersionManifest.cs` — `CodexVersionManifest` (OpenAI's offered-version manifest)

## Behavior

**Check**: the Store says only *that* there is an update, not which version. The version number comes
from OpenAI's manifest through the live proxy and is decoration: a missing or foreign manifest hides
the number, never the update.

**Update**: close Codex, queue the Store update, follow it. The close is reported as the `Check` phase
on purpose, so that the window does not claim an install that has not begun.

**Following the install**: the Store item is not trusted as the only source. The Store registers the
package itself, and its item can keep a stale percentage, or stop answering, long after that. So the
installed version is re-read alongside the polling, and a version that moved forward ends the run as
done. A status query that hangs stays the only one in flight; the version checks carry the run until
it returns.

## Error Handling

- A Store failure during the check is "Store unavailable", never a crashed check —
  `StoreFailureIsNotAnError`.
- A Store that queues nothing fails the run with the reason; Codex is already closed by then —
  `AStoreThatQueuesNothingFailsWithAClearMessage`.
- On a timeout the installed version is re-read before the item is cancelled: a silent install is a
  success — `TheTimeoutReReadsTheVersionBeforeCancelling`.
- A run that fails, times out or is cancelled cancels its Store item, and a cancel call that hangs
  does not hold the run — `CancellingTheRunCancelsTheQueuedStoreItem`,
  `AStoreUpdateTimeoutCancelsTheQueuedItem`, `AnExceptionFromTheHandleCallbackCancelsTheQueuedStoreItem`.

## Invariants

- The check never closes Codex and asks the Store nothing beyond the catalog.
- The registered package version is the source of truth, whatever the Store item reports —
  `AStaleStoreItemDoesNotHideTheInstalledUpdate`.
- Versions are compared as numbers — `AFormatOnlyVersionDifferenceIsNoChange`. Codex has no
  force-reinstall, so an unchanged version is always `NoChange`.
- One deadline (`updateTimeoutSeconds`) holds even when queueing, a status query or a package query
  hangs — `AStoreThatNeverAnswersTheQueueCallEndsWithTheTimeout`,
  `AStatusQueryThatNeverAnswersStillEndsWithTheTimeout`, `AHungPackageReReadEndsWithTheUpdateDeadline`.
- A cancellation the caller did not ask for is never reported as the user's —
  `ACancellationThatIsNotTheCallersMakesTheStoreUnavailable`.
- The handle callback runs on a thread-pool thread: a UI caller marshals to its dispatcher.

## Related Specs

- [Updater](README.md) — the shared skeleton and close semantics
- [Codex WSL runtime](codex-wsl-runtime.md) — the distro half kept in step after the Store pass
- [Codex launcher](../launchers/codex.md) — the same app identity the update keys on
- [Proxied apps](../../contracts/proxied-apps.md) — where the manifest URL lives
