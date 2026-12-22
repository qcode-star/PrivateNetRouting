# Logging

## Purpose

One canonical file per log, shared by every process (GUI in the tray, `pnr` from a terminal,
detached workers), with levelled records and size rotation that loses nothing even across
crashes and concurrent writers.

## Key Files

- `src/PrivateNetRouting.Core/Logging/FileLog.cs` — `FileLog` + `LogRotation` (shift/lock/staging/orphan fold)
- `src/PrivateNetRouting.Core/Logging/LogLevel.cs` — `Debug`/`Info`/`Warn`/`Error` + parser
- `src/PrivateNetRouting.Core/Diagnostics/LogStore.cs` — list/tail/external rotation (see [Diagnostics](diagnostics.md))

## Core Types

`FileLog` holds no handle between records, so several processes write one file and any of them may
rotate it.

## Flow

```
record -> below the level? dropped -> file too big? rotate -> append
```

What belongs to which level is in AGENTS.md ("Code conventions").

## Behavior

**Rotation between processes** runs under a lock file, and the size is checked again under it: a log
another process has just rotated is left alone. A held file or lock postpones the rotation, writing
goes on and a later record tries again.

**Crash in the middle of a rotation**: the current file is first staged under a name with the pid. A
staging file whose process is gone is appended to the newest age file *before* the ages shift; one of a
live process is a rotation in flight and is not touched.

**Manual rotation** (`pnr logs rotate`) takes a current log only; its aged copies move with it.

## Error Handling

- A log failure never fails the operation being logged — `ALogIoFailureDoesNotThrowOutOfWrite`,
  `ALogFileHeldWithoutSharingDoesNotFailTheConstructor`. Only a log directory that cannot be created
  fails the start.
- A failed shift puts the current log back — `AFailedShiftPutsTheCurrentLogBackWithoutLoss`.

## Invariants

- One file per log name for the whole system, never a file per process —
  `FileLogWritersShareTheSingleFile`.
- A rotation loses no record — `RotateFoldsTheStagingFilesOfACrashedRotationIntoTheAgeChain`,
  `RotateLeavesTheStagingFileOfALiveRotationAlone`.
- A log is not rotated twice by two processes — `ASizeRotationOfAnAlreadyRotatedLogShiftsNothing`.
- Records are English.

## Configuration

`logging.*`; keys, defaults and comments are in `config/appsettings.example.json`. Two profiles need
two directories ([Profiles](configuration/profiles.md)). The elevated helper logs into its pinned
directory whatever the config says.

## Extension Points

- A new subsystem log: add one `FileLog` through the `ProxyRuntime` composition's `NewLog` helper
  (`RuntimeBuilder` in `src/PrivateNetRouting.Core/ProxyRuntime.cs`; the composition owns every
  log) and keep the one-file-per-name rule.

## Related Specs

- [Diagnostics](diagnostics.md) — listing, tailing and manual rotation
- [Configuration](configuration/README.md) — `logging.*`
- [Layers](../architecture/layers.md) — who writes what
