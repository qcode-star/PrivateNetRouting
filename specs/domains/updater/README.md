# Updater

## Purpose

Manual updates of the two desktop apps behind one contract: Claude Desktop as an MSIX package
through the chain, Codex through the Microsoft Store, and the Codex Linux CLI inside the WSL
distros. A run that did not move the version is reported as a failure, never as a success.

## Key Files

- `src/PrivateNetRouting.Core/Updater/ClaudeUpdater.cs` — the MSIX orchestrator (detail: [Claude MSIX update](claude-msix.md))
- `src/PrivateNetRouting.Core/Updater/CodexUpdater.cs` — the Store orchestrator (detail: [Codex Store update](codex-store.md))
- `src/PrivateNetRouting.Core/Updater/CodexWslUpdater.cs` — the distro Linux CLI (detail: [Codex WSL runtime](codex-wsl-runtime.md))
- `src/PrivateNetRouting.Core/Updater/UpdaterChain.cs` — the shared `Chain` phase step (live CONNECT roundtrip, on failure an idempotent bring-up, then the roundtrip again)
- `src/PrivateNetRouting.Core/Updater/ClaudeProcessSource.cs` — running-Claude handles for the close step (shared)
- `src/PrivateNetRouting.Core/Updater/ProcessClose.cs` — `ProcessCloser`, the close step of both app updaters
- `src/PrivateNetRouting.Core/Updater/PowerShellAppxPackageSource.cs` — `Get-AppxPackage`/`Add-AppxPackage` wrapper

## Core Types

`UpdateOutcome.NoChange` is the honest "the run finished, the version did not move": a failed run for
the CLI. `UpdateRunResult.Reinstall` marks the one accepted exception, a `--force` reinstall of the
installed version.

## Flow

```
Claude:    check -> URL -> chain -> download -> verify -> close -> install -> re-read the version
Codex:     Store check -> close -> Store update -> follow it -> re-read the version
Codex WSL: Windows CLI version vs each running distro -> chain -> download -> verify -> install -> re-read
```

The close before an install reaches hidden windows too, because the app usually sits in the tray:
`WM_CLOSE` to every top-level window, a wait, then a tree kill.

## Invariants

- An update check never raises the chain, never asks for UAC and never starts a distro; the Claude
  feed is asked only over an already-live proxy — `CheckSkipsFeedAndFallsBackToJournalWhenProxyDead`,
  `UpToDateRunTouchesNeitherChainNorDownloader`.
- The re-read version decides, not the installer's answer — `AnInstallThatKeepsTheVersionIsNoChange`,
  `AStoreUpdateThatKeepsTheVersionIsNoChange`.
- A package of the installed version closes nothing and installs nothing without `--force` —
  `InstallAsyncOfTheInstalledVersionReinstallsOnlyWithForce`.
- Downloads keep the activity marker fresh, so the idle auto-stop never takes the chain down under
  them — `DownloadKeepsActivityMarkerFresh`.
- A cached package that fails verification or is refused by the installer is removed unless
  `--keep-file`; a file the user pointed at is never deleted —
  `ACachedPackageThatFailsTheVerificationIsRemovedUnlessKept`, `InstallNeverDeletesAFileOutsideTheCache`.
- `--keep-running` really keeps the app: no close and no forced shutdown by the installer; an install
  over a package in use fails instead — `KeepRunningSkipsClosingAndStillInstalls`.

## Configuration

`claude.update.*`, `codex.update.*`, `codex.wsl.*`; keys, defaults and comments are in
`config/appsettings.example.json`. What is easy to get wrong:

- `claude.update.packageHost` is a security gate, not only a search filter: a package URL off this
  host is refused.
- An empty `updateFeedUrl` turns the feed off and leaves the Windows journal as the only automatic
  source; an empty `updateVersionUrl` only hides the version number of a Codex update.
- `wsl.distros` is shared with the guard and the watchdog; an empty list turns the WSL runtime off.

## Extension Points

- A new package source: implement `IAppxPackageSource` (installed packages + install) or
  `IUpdateUrlFinder` (URL discovery) and wire it in `RuntimeBuilder.BuildUpdaters` (the
  `ProxyRuntime` composition in `src/PrivateNetRouting.Core/ProxyRuntime.cs`).
- A new app updater: follow the skeleton — check without side effects, one chain phase, a
  resumable or store-backed transfer, identity verification, `NoChange` honesty.

## Related Specs

- [Claude MSIX update](claude-msix.md) — URL finders, downloader, verification, flags
- [Codex Store update](codex-store.md) — the Store flow and version manifest
- [Codex WSL runtime](codex-wsl-runtime.md) — the Linux CLI inside the distros
- [Chain](../chain/README.md) — the `Chain` phase of the Claude run
- [Activity marker](../activity-marker.md) — kept fresh during downloads
