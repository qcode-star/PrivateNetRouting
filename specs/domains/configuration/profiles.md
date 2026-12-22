# Profiles

## Role

Two applications need two different chains at the same time: Claude Desktop goes through the
tailscale sidecar, Codex through an external SOCKS5 upstream. A profile is a named config file
plus one process tree of its own; the default profile is the config without a name. The process
boundary is the isolation: each profile composes its own `ProxyRuntime`, so the core stays
single-chain by construction. The machine-wide guard values are the exception: they are
single-valued and have exactly one owning profile.

## Key Files

- `src/PrivateNetRouting.Core/Configuration/AppProfile.cs` — option parsing/validation,
  path resolution, `ProfileContext`
- `src/PrivateNetRouting.Core/Configuration/AppConfig.cs` — `profile.name`,
  `guard.managePolicy`/`manageSystemProxy`
- `src/PrivateNetRouting.App/App.xaml.cs` — one GUI per profile (mutex/events/AnyInstance)
- `src/PrivateNetRouting.Cli/Program.cs` — the global option, the profile config everywhere
- `src/PrivateNetRouting.Core/ProxyRuntime.cs` — the profile carried by the runtime

## Behavior

### Selection

`--profile <name>` or `--profile=<name>` anywhere among the arguments of the GUI, `pnr` and the detached
workers; without it, the default profile. Names are case-insensitive, because the file system is. `profile.name` in the
config is for display only, the identity comes from the option.

A named profile has to exist: a file created silently from the defaults would collide with the running
profile's ports and logs. `pnr --profile <name> config init` creates it with its own log directory, activity marker, tailscale
state directory and pipe (`ANewNamedProfileGetsItsOwnResources`), and reminds about the ports and the
guard ownership, which it does not guess.

### Identity

Every OS-level name is derived from the profile: the single-instance mutex and events, the proxy stop
event, the `--profile` in the command lines of the workers, the window title, the tray tooltip and the
icon. The default profile keeps the names without a suffix, so an upgrade recognises what an earlier
build left running.

### Isolation

What the second profile's config must have of its own:

- `forwardProxy.listen`;
- `logging.directory` — the chain lock and the watchdog spawn lock live next to the log, so a shared
  directory makes the profiles wait for each other;
- `forwardProxy.activityMarkerPath` — otherwise the traffic of one keeps the other's chain alive;
- for a second *tailscale* profile also `stateDir`, `socket`, `socksListen` and `httpListen`.

Who maintains which file is split by `claude.enabled`/`codex.enabled` on Windows and by
`wsl.syncClaude`/`wsl.syncCodex` in the distros.

### Guard ownership

The Claude HKLM policy, the machine-wide Codex requirements file and the per-user WinINET switch have
one value each, so one profile owns them: `guard.managePolicy` for the first two,
`guard.manageSystemProxy` for the switch. For the others the layer is shown, not judged, has no vote
in the card, and a change is refused. The ban is not owned: one set of identifiers and the same lists
in both profiles, and either may toggle it for the machine.

## Error Handling

- A missing named profile, an unusable name or two different names are errors, never a silent fall-back
  to the default — `ANamedProfileMustExistButTheDefaultOneMayAppear`,
  `AMissingValueAndTwoDifferentNamesAreErrors`, `AnUnusableNameIsRefused`.
- A busy port of a foreign listener fails the bring-up instead of routing through the wrong chain —
  `NamedProfileForeignListenerFailsBringUpAndRollbackLeavesItAlone`,
  `DefaultProfileCountsOnlyAProxyThatMayBeItsOwn`
  ([Listener supervisor](../forward-proxy/listener-supervisor.md)).

## Invariants

- No profile stops, signals or adopts another profile's proxy, worker or idle stopper —
  `Stop_NamedProfileDoesNotSignalAnotherProfilesInProcessOwner`, `FindFiltersStoppersByProfile`.
- A foreign listener is never reported as this profile's running proxy —
  `NamedProfileForeignListenerIsNotReportedAsRunningInState`.
- One application never keeps the other profile's chain alive —
  `OnlyTheEnabledAppsProcessesKeepTheChain`.
- The elevated helper, the reload and every settings write use the path of the profile that asked.
- The desktop applications themselves are machine-wide: a manual stop from any profile stops the app for
  all.

## Related Specs

- [Configuration](README.md) — the model and defaults
- [Configuration store](store.md) — load/save/update semantics per path
- [App shell](../app-shell/README.md) — single instance and the window/tray identity
- [Guard](../guard/README.md) — the single-owner flags
- [Watchdog](../watchdog/README.md) — the profile-scoped stopper
- [ADR-007](../../decisions/007-profiles.md)
