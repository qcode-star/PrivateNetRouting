# Claude MSIX Update

## Role

The Claude Desktop update orchestrator: version check, package URL discovery, chunked download
through the proxy chain, Publisher verification, and the MSIX install.

## Key Files

- `src/PrivateNetRouting.Core/Updater/ClaudeUpdater.cs` — `ClaudeUpdater`, `UpdateOptions`, `UpdateCheckResult`, `PackageVerificationException`
- `src/PrivateNetRouting.Core/Updater/UpdateUrlFinder.cs` — `UpdateFeedUrlFinder`, `PowerShellJournalUrlFinder`, `PackageUrl`, `IUpdateUrlFinder`
- `src/PrivateNetRouting.Core/Updater/FragmentDownloader.cs` — `FragmentDownloader`, `ByteSize`
- `src/PrivateNetRouting.Core/Updater/MsixPackage.cs` — `MsixIdentity`, `TryReadIdentity`
- `src/PrivateNetRouting.Core/Updater/PackageVersion.cs` — four-component version compare

## Behavior

**Where the package URL comes from**, first match wins: `--url`; Claude's own update feed; the
Windows AppX deployment journal, which remembers the URL of the app's own last update attempt. The
feed needs a live proxy (its host is under the ban), the journal works without one. A source that
fails is a warning and the next one is tried.

When no source gives an address, the run raises the chain and asks again. This is the only case where
a run that ends `UpToDate` may have raised the chain.

**Download**: ranges in parallel, resumable after a failure or a cancel. Parts are bound to one exact
(url, length, chunk size); anything else would assemble a file from two packages. The disk check
counts the missing parts, the assembled copy beside them and the install headroom. A second download
of the same target is refused.

**Verification**: Name, Publisher and architecture of the manifest inside the package against the
installed package, and a version not older than the installed one. Windows checks the signature itself
at install; our check exists to refuse a wrong package *before* Claude is closed.

**Install**: the verified package is reused, not read again. An `--install-from` file goes through the
same verification.

**Flags**: a flag the chosen mode would ignore is an error, not silence —
`UpdateModesRefuseTheFlagsTheyWouldIgnore`.

## Error Handling

- No address found means "no address known", never "an update exists" —
  `MissingUrlFailsAfterChainRaiseWithHintToPassUrl`.
- A failed or cancelled download keeps its parts — `ExhaustedRetriesFailAndKeepParts`,
  `CancellationKeepsDownloadedParts`.
- A damaged cached package counts as a failed verification, so the next run downloads it anew —
  `ACorruptCachedPackageIsDiscardedSoTheNextRunRedownloadsIt`.
- A chain that cannot be raised stops the run before the download — `ChainFailureStopsBeforeDownload`.

## Invariants

- Every URL, a manual one included, passes one gate: https, the exact package host, `.msix`, no
  userinfo; redirects are not followed — `APackageUrlMustBeHttpsToThePackageHostWithoutUserinfo`,
  `DownloaderDoesNotFollowARedirectOffThePackageHost`.
- Another publisher, application or architecture, or an older version, is refused before Claude is
  closed — `PublisherMismatchStopsBeforeInstall`, `APackageOfAnotherApplicationIsRejectedByVerification`,
  `VerifyRefusesAPackageOlderThanTheInstalledOne`.
- Parts of another cut are never reused — `PartsOfAnotherCutAreDiscardedBeforeTheDownload`,
  `ACompleteFileOfAnotherUrlIsDownloadedAnew`; a server that ignores the range fails the fragment —
  `FullBodyInsteadOfRangeFailsFragment`.
- `--force` accepts only a reinstall of the version it asked for: a newer package that did not land is
  still a failure — `AForcedUpdateThatDoesNotReachThePackageIsNotAReinstall`.
- A successful update drops the parts of other downloads nobody is running; ready packages stay —
  `ASuccessfulUpdateRemovesTheAbandonedPartsOfOtherDownloads`.
- Cleanup never touches a file outside `cacheDir` — `AFileOutsideTheCacheIsNeverRemovedOnAFailedVerification`.

## Related Specs

- [Updater](README.md) — the shared skeleton and close semantics
- [Activity marker](../activity-marker.md) — refreshed during the download
- [Chain](../chain/README.md) — the `Chain` phase
- [Protocols](../../contracts/protocols.md) — the feed/journal expectations
