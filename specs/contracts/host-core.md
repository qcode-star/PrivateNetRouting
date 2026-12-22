# Contract: Hosts <-> Core

## Boundary Rule

The App and the CLI are thin hosts over one facade (`ProxyRuntime`); they present, prompt and
map exit codes — every business rule lives in Core, and both hosts observe the same lifecycle
contracts.

## Interfaces

| Interface | Package | Consumed By | Purpose |
|---|---|---|---|
| `ProxyRuntime` | `Core` | App, CLI, workers | the whole object graph and its lifecycle: start, stop, handover, health check, config reload |
| `AppConfigStore`, `AppProxyEndpoint` | `Core` | both hosts | the only way to the config and to the address the applications point at |
| `ProxyWorker`, `WatchdogWorker` | `Core` | both hosts | the bodies of the hidden worker roles |
| `ElevatedChainCommands`, `GuardElevatedCommands` | `Core` | both hosts | the bodies of the elevated commands |
| `WorkerMarker` of `ForwardProxySupervisor` and `WatchdogSupervisor` | `Core` | both hosts | how a running worker is recognised: the same marker in both |

## Initialization

Load the profile's config, then `ProxyRuntime.FromConfig` — once per process. The App creates its
single-instance events and the tray around it. Both hosts dispose the runtime on exit, the GUI off the
dispatcher: a blocking wait on it with a dispatcher continuation is a deadlock.

## Data Flow Across Boundary

Down: config values and the user's decisions. Core never asks a question itself: consent arrives as a
flag or a delegate (`LauncherOptions.RestartRunning`, `BrowserLauncherOptions.ConfirmDeadEgress`).
Up: result records, step progress and typed failures; the login address comes once, on a `ChainStep`.

## Error Propagation

- Cancellation is `OperationCanceledException` end to end; `ChainException` means a failed link, never
  a cancel.
- `NoChange` of an update is a failure in both hosts, except a `--force` reinstall.
- Exit codes are in [CLI](../domains/cli.md); the GUI shows the same outcomes as step states and
  dialogs.

## Breaking Change Checklist

If you change X, you MUST also update Y:

- The lifecycle of `ProxyRuntime` -> the start and exit paths of both hosts; run the GUI by hand, the
  hosts have no automated coverage.
- An outcome enum (`LaunchOutcome`, `UpdateOutcome`, `GuardState`) -> every consumer in both hosts
  (buttons, dots, exit codes), and the localization dictionaries when words changed.
- A hidden marker (`--proxy-worker`, `--watchdog-worker`, `--elevated-*`) -> the dispatch of both hosts
  (`Program.cs`, `HeadlessHost.cs`) and the identification in the supervisors.
- The handover on exit -> [CLI](../domains/cli.md) and `App.ExitFromTrayAsync`.

Kept in both hosts on purpose; a change to one must mirror the other: the restart-consent policy
(console prompt and `LaunchPrompts`), the ban verdict of `pnr guard status --live`, and the dispatch of
the elevated helper.
