# Codex WSL Runtime

## Role

The Codex Linux CLI inside the WSL distros. The desktop app provisions it once and never refreshes
it, while the model catalog the CLI receives is gated by its version: a stale runtime misses newly
offered models. The application compares it with the Windows CLI, announces a stale one and updates it
on the owner's confirmation.

## Key Files

- `src/PrivateNetRouting.Core/Updater/CodexWslUpdater.cs` — `CodexWslUpdater`, `CodexWslStatus`,
  `CodexWslDistroStatus`, `CodexWslUpdateResult`, `IWindowsCodexCli`, `WindowsCodexCli`
- `src/PrivateNetRouting.App/CodexUpdateWindow.xaml.cs` — the WSL step after the Store pass
- `src/PrivateNetRouting.App/App.xaml.cs` — the startup check (`RunStartupCodexUpdateCheckAsync`)
- `src/PrivateNetRouting.Cli/Program.cs` — `pnr codex wsl status|update`

## Behavior

**Which version is right**: the one the Windows `codex.exe` inside the installed app package prints.
The app package version is a different numbering and is never compared.

**Status of a distro**: a stopped one is reported as stopped and is not started; a running one without
a runtime is stale (the install is the update). When the version cannot be read, the distro is neither
up to date nor stale: no badge, no offer, the reason is shown. An update skips such a distro unless
`--distro` names it, which reinstalls its runtime.

**Update**: the package comes from OpenAI's release CDN through the application proxy, since the host
is under the direct-access ban; the chain is raised when the proxy is down. The new runtime lands in a
fresh directory beside the old one and must answer `--version` before `current` switches to it. The
previous runtime is kept, older ones are removed. A session already running keeps its old binary until
it reconnects.

**When it is offered**: a background check at startup sets the same badge as a Store update; after a
Store pass the window offers the update. The Store result is shown first, and a refusal or a failure
of the WSL half never changes it.

## Error Handling

- One distro that hangs or fails its probe does not affect the others —
  `AHungDistroFailsItsProbeAndLeavesTheOthers`, `UpdateSkipsAnUnreadableDistroAndUpdatesTheOthers`; a
  hung listing fails the whole check — `AHungDistroListingFailsTheCheck`.
- An unreadable Windows CLI: the status carries the reason, the update throws —
  `WindowsCliWithoutVersionFailsTheStatus`.
- A release manifest without the tag or the digest is refused: it is a misdirected page —
  `ReleaseManifestDigestNeedsTheTagAndTheAsset`.
- A distro that stopped during the install fails the run — `UpdateFailsWhenADistroStoppedDuringTheInstall`.
- One deadline (`codex.wsl.timeoutSeconds`) covers the download and all installs.

## Invariants

- A check is read-only: no chain, no UAC, no distro start.
- Nothing reaches a distro before the package matched the manifest's sha256 and named the expected
  version and target — `APackageFailingItsVerificationLeavesNoStage`.
- A cached package that turns out broken leaves the cache, so the next run downloads it anew; a
  cancellation or a disk error keeps it — `ABrokenPackageLeavesTheCache`,
  `ACancelledUnpackKeepsTheCachedPackage`.
- The switch is atomic: after any failure `current` still points at the previous runtime —
  `InstallScriptIsLfOnlyAndSwitchesCurrent`.
- Parallel runs do not disturb each other: a stage per run, one download per target, leftovers of a
  killed run removed only when no live run can own them — `EveryRunUnpacksIntoItsOwnStage`,
  `StagesAbandonedByAKilledRunAreRemovedOnceNoRunCanOwnThem`.
- A successful update drops the cache of the other releases: only directories named like a
  version, and none another run holds — `ASuccessfulUpdateRemovesTheCacheOfOtherVersions`.
- The install runs only on the owner's explicit confirmation, never from the startup check.

## Configuration

`codex.wsl.*`, see [Updater](README.md). `windowsCliPath` is relative to the package's install
location and `runtimeRoot` to the distro user's home: both follow the layout of the vendor's app and
may move with its release.

## Related Specs

- [Updater](README.md) — the shared skeleton
- [Codex Store update](codex-store.md) — the Windows half
- [WSL layer](../guard/wsl-layer.md) — the distro scripts and the proxy env
