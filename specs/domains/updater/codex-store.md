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

**Check** (`CheckAsync`): `Get-AppxPackage` by `codex.packageName` (absent -> `IOException`) ->
`StoreUpdateSource.HasUpdateAsync(storeProductId)` (a non-null catalog item = update; the
Store answer carries no version) -> if an update exists, `CodexVersionManifest` (GET
`codex.update.updateVersionUrl` through the live proxy; a manifest that is not a JSON object,
lacks a string `storeProductId` or names a different one is ignored; any failure = "no
version", never hides the update). Result:
`CodexUpdateCheck(Installed, UpdateAvailable, StoreUnavailable, OfferedVersion)`. A Store
failure is `StoreUnavailable=true` (Warn, not an error). No chain, no UAC.

**Update** (`UpdateAsync`): read the installed package (needs `PackageFamilyName`, else
`IOException`) -> close Codex (shared close contract; reported as the `Check` phase
deliberately) -> `UpdateAppByPackageFamilyNameAsync` (a null item -> `IOException` "the Store
queued no update…" — Codex is already closed) -> `onHandle` callback (run on a thread-pool
thread, so a UI caller marshals to its dispatcher; the window's "Stop" button cancels the Store
item) -> poll `GetStatus()` every 1 s until `Completed`/`Error`/
`Canceled`. `updateTimeoutSeconds` counts from the queue call, queueing included. Completed -> re-read: a version that moved forward
(numeric compare; same versions in other formats are equal) is `Installed`; unchanged or not
advanced is **NoChange** (CLI non-zero — Codex has no force-reinstall). Caller
cancellation cancels the Store item then rethrows; timeout cancels then throws.

The Store item is not the only progress source. Each status query is bounded (3 s). An overdue
query stays the only one in flight (Warn once per run): the run follows the installed version
until it returns, takes its answer and resumes the polling; if it returns with a failure, a
fresh query decides. While the item is in flight the installed package is re-read
every 10 s (`Get-AppxPackage`); a version that advanced past the one seen before the update is
the update having happened (Done, Info), because the Store installs and registers the package
itself and its item can keep reporting a stale percentage long after the registration. Both
bounds are constructor options with those defaults (the tests shrink them).

`StoreInstallPhase` (carried by `StoreInstallStatus`) maps the WinRT install state: `Waiting`, `Downloading`, `Installing`
(Installing/RestoringData), `Completed`, `Canceled`, `Error`.

## Error Handling

- Store/catalog failure -> `StoreUnavailable`, never a crashed check.
- No queued install item -> `IOException` naming the reason (the check may be stale).
- An unresponsive status query -> the installed-version checks carry the run until it returns
  (Warn, not an error).
- Timeout -> the installed version is re-read first (a silent Store install is a success),
  then the Store item is cancelled and the error surfaces.
- User cancel -> the Store item is cancelled (best effort, bounded) first, then the
  cancellation surfaces.
- A completed install with no new registered version -> `NoChange` (the same honesty rule as
  the MSIX pipeline).

## Invariants

- The check never closes Codex and never touches the Store beyond the catalog query.
- A manifest failure never hides an offered update (it only withholds the version number).
- The registered package version is the source of truth: an advance seen at any point ends the
  run as `Installed`, whatever the Store item reports.
- The update runs under one hard deadline (`updateTimeoutSeconds`), even when queueing, a Store
  status query or a package query blocks; only the re-read after `Completed`, the last re-read
  after the deadline and the cancel come on top, each bounded.
- Every `Get-AppxPackage` query of the Store update and its check is bounded (60 s).
- A cancellation the caller did not ask for is never reported as one: in the check the Store
  counts as unavailable.
- The Store item is always cancelled on the way out of a failed/cancelled/timed-out run; a
  blocked cancel call does not hold the run.

## Related Specs

- [Updater](README.md) — the shared skeleton and close semantics
- [Codex WSL runtime](codex-wsl-runtime.md) — the distro half kept in step after the Store pass
- [Codex launcher](../launchers/codex.md) — the same app identity the update keys on
- [Proxied apps](../../contracts/proxied-apps.md) — where the manifest URL lives
