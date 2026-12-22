# Configuration Store

## Role

`AppConfigStore` — load/create the user config, write UI changes surgically so comments and
layout survive (`JsonTextPatch`), and reload into a running composition with an honest
"restart required" note.

## Key Files

- `src/PrivateNetRouting.Core/Configuration/AppConfigStore.cs` — `LoadOrCreate`, `Update`/`UpdateAsync`, `ReloadInto`, `GetDefaultConfigPath`
- `src/PrivateNetRouting.Core/Configuration/JsonTextPatch.cs` — the byte-level surgical editor
- `src/PrivateNetRouting.Core/SystemOps/AtomicFile.cs` — one-step replace (temp + `File.Replace`/`Move`, symlink resolution, brief retry of momentary failures — a sharing violation, a replace Windows left unfinished with both names usable, a target that appeared meanwhile — move fallback when the target vanished; the temp file is kept when a failed replace left no target)

## Behavior

**Load**: only the path keys are expanded, and only in memory. The elevated helper passes the asking
user's variables as an explicit map; then the map is the only source, and an unknown `%VAR%` is an
error, because falling back to the administrator's environment would point at another user's folders.

**Update**: the file belongs to the user, who comments and arranges it. A write therefore changes only
the bytes of the changed values; comments, order, unknown keys and formatting stay. When that is
impossible, the file is rewritten whole, with a log line that the comments are lost. A symlinked config
is written through the link.

**Reload**: the values are copied into the running composition, except `forwardProxy` and `chain`: the
running proxy and chain must stay one snapshot. Values captured at composition
(`AppConfigStore.CapturedAtComposition`) cannot change in place either. When any of these differ, the
reload reports "restart required", and goes on reporting it until the file matches the running values.

## Error Handling

- A failed save leaves the previous file whole — `AFailedSaveKeepsThePreviousConfigIntact`.
- A short sharing violation is waited out — `LoadWaitsOutAShortSharingViolation`.
- When two processes create the file at once, the loser reads the winner's. There is no cross-process
  lock for updates beyond that.
- A failed queued write does not stop the next one — `AFailedQueuedUpdateDoesNotStopTheNextOne`.

## Invariants

- An ordinary UI write keeps comments and layout —
  `UpdateEditsOnlyTheValueSpanAndKeepsCommentsAndFormatting`; a change of nothing does not touch the
  file — `UpdateThatChangesNothingDoesNotTouchTheFile`.
- Writes of one process are serialised and land in the order they were asked for —
  `ConcurrentUpdatesNeitherCollideNorLoseAChange`, `UpdateAsyncWritesInTheOrderTheyWereAskedFor`.
- The restart note comes from what actually differs, not from "the file changed" —
  `ReloadOfAnUnchangedProxyAndChainNeedsNoRestart`,
  `ConsecutiveReloadsAgainstTheCompositionSnapshotBothNeedARestartUntilTheValueIsRestored`.
- A named profile is never created by a load, a reload or a settings write, only by `config init` —
  `UpdateWithoutCreateMissingFailsOnAMissingFile`, `ReloadOfAMissingNamedProfileFailsWithoutCreatingIt`.
- Every writer of a profile's config uses that profile's path.
- New coded defaults are never merged into an existing file: lists the user has, the ban lists included,
  are the user's. A new default reaches a fresh config or an omitted key only; an existing install
  gets it by an explicit edit.

## Related Specs

- [Configuration](README.md) — the model and its invariants
- [Host <-> Core](../../contracts/host-core.md) — `ReloadConfig`/`ConfigNeedsRestart` surfaced to the UI
