# Sidecar

## Role

The tailscale-mode internals: the userspace tailscaled daemon lifecycle (direct or elevated),
the keeper that keeps the engine alive, and the CLI wrapper the node is driven through.

## Key Files

- `src/PrivateNetRouting.Core/Chain/SidecarDaemon.cs` — `SidecarDaemon` (start/kill, stale handling, pipe liveness)
- `src/PrivateNetRouting.Core/Chain/SidecarKeeper.cs` — `SidecarKeeper` (watch-ipn bus subscriber)
- `src/PrivateNetRouting.Core/Chain/SidecarCli.cs` — `SidecarCli`, `AuthUrlExtractor`, `CliResult`
- `src/PrivateNetRouting.Core/Chain/TailscaleVersionProbe.cs` — `tailscaled --version` parsing (5 s limit)
- `src/PrivateNetRouting.Core/Chain/SystemControlUrlFinder.cs` — the system daemon's `ControlURL`

## Behavior

**Daemon**: a second, userspace `tailscaled` with its own state directory and named pipe, so the
system tailscale and its node are never touched. `up` never accepts the tailnet's DNS: this machine's
resolver stays as it is.

**When it asks for elevation**: before tailscale 1.104.1 the daemon's pipe belonged to Administrators,
and a daemon started without rights could not be driven. `elevation=auto` therefore elevates below
that version or when the version is unknown; a failed probe is retried, not remembered for the life of
the process.

**What runs elevated**: only the standard per-machine install, whatever the config names — the config
is user-writable and must not choose what runs as administrator. Without that install the elevated
start is refused; the elevated stop goes on without the CLI, because a stop must not be blocked.

**Whether it is alive** is answered by its named pipe. An elevated daemon hides its command line from
us, and only our daemon holds our pipe. Before a start our own hung processes, the ones that lost the
pipe, are killed; a listener that still holds the port after that is foreign and refuses the start.

**Keeper**: a permanent `watch-ipn` subscriber. The Windows userspace engine shuts down when its last
local client leaves, so without the keeper the node drops as soon as the CLI exits.

**Control server**: the configured one, else the one the node is already bound to, else the system
tailscale's (read-only), else the default.

## Error Handling

- Every CLI call has a hard limit; on it the child tree is killed and the error names the limit —
  `AHangingCallFailsWithinTheLimit`, `AHangingLoginFailsWithinTheLimit`.
- A daemon that survives a direct kill was probably started elevated: the error says so. A pipe that
  still answers after any stop fails it — `ARespondingPipeAfterTheKillFailsTheStop`,
  `AnElevatedStopWhosePipeStillAnswersFails`.
- A surviving keeper fails the stop — `AKeeperStillListedAfterTheKillFailsTheStop`.

## Invariants

- Only a process that carries our state directory or our pipe in its command line is ours, and it is
  checked again under a pinned handle before the kill, against pid reuse.
- Config values cannot break out of a command line — `DaemonLineRefusesAValueThatWouldBreakOutOfItsArgument`,
  `KeeperLineRefusesAValueThatWouldBreakOutOfItsArgument`,
  `DaemonLineDoesNotLetATrailingBackslashEscapeTheStatedirQuote`.
- Stopping a chain that is already down asks for no UAC —
  `AnElevatedStopWithADeadPipeAsksNoElevation`.
- A login address is taken only after tailscale's own "To authenticate" hint, once per hint: other
  addresses in the output are not logins — `UrlsBeforeTheHintAreIgnored`, `ItReportsOncePerHint`.

## Related Specs

- [Chain](README.md) — where these steps sit in the bring-up
- [Orchestration](orchestration.md) — who calls `EnsureStartedAsync`/`KillAsync`
- [Elevated helper](../elevated-helper.md) — the runas commands used here
- [Diagnostics](../diagnostics.md) — reads the same pipe/liveness facts
