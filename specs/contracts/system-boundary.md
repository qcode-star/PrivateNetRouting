# Contract: Core <-> Windows

## Boundary Rule

Core touches the operating system only through interfaces (implemented in `SystemOps` and
module-specific stores); nothing on the Windows side may be reached without an interface that the
tests can fake.

## Interfaces

Where to look before adding a new one:

| Interface | Package | Consumed By | Purpose |
|---|---|---|---|
| `IProcessFinder`, `IPortProbe`, `ITcpConnectionTable` | `SystemOps` | proxy, chain, launchers, watchdog, diagnostics | processes (WMI) and ports (iphlpapi, with owner pids), no admin needed |
| `IPowerShellExecutor` | `SystemOps` | guard, updater, Codex launcher | windowless PowerShell scripts |
| `IShortcutFactory`, `IShortcutStore` | `SystemOps` | browser profile, shortcut icons | desktop `.lnk` files |
| `IElevatedCommandRunner` | `Chain` | chain daemon, guard | the only way to elevation |
| `ISidecarDaemon`, `ISidecarKeeper`, `ISidecarCli` | `Chain` | `ChainSupervisor` | the tailscale sidecar |
| `IProxyStopChannel`, `ISystemResolver`, `IDirectDialer` | `Net/Proxy` | proxy | the stop request between processes; the direct route |
| `IDnsResolver`, `IDohEndpointSource` | `Net/Dns` | proxy, DoH pool | name resolution on the chain path |
| `IAppxPackageSource`, `IStoreUpdateSource`, `IMsixDownloader`, `IUpdateUrlFinder` | `Updater` | updaters | packages, the Store, downloads |
| `IRunningAppCloser` | `Launcher` | launchers, app stop | graceful close and tree kill |
| `IBanSystemOps`, `IEgressPolicyStore`, `ICodexRequirementsStore`, `ISystemProxyStore` | `Guard` | guard, elevated commands | NRPT and firewall, the managed policy files, WinINET |
| `IWslProcessRunner` | `Watchdog` | WSL stopper, WSL guard | `wsl.exe` and bash in a distro |
| `TimeProvider` | BCL | everything that waits or ages | an injectable clock |

Static helpers of the boundary that must be used instead of a local copy, because each closes a class
of mistakes: `ShellQuoting` and `CommandLineSafety` (injection), `ProcessMatch` (pid reuse),
`AtomicFile` (half-written files), `FileLock`/`ExclusiveFile` (a lock that cannot be opened is not a
held lock), `ElevatedHelperTrust` (what the elevated side may believe).

## Initialization

`ProxyRuntime.FromConfig` builds the implementations and injects them. A module may default an optional
constructor parameter to an implementation that needs no config; a test passes its own. The elevated
commands run in their own process and compose their few implementations from pinned locations.

## Data Flow Across Boundary

Out: command lines, scripts, registry values, files, sockets. In: process and TCP tables, script
output, file bytes. Output of `wsl.exe` and bash is believed only through a marker the script prints
itself (`PNR=ok`): the exit code of `wsl.exe` hides bash failures.

## Error Propagation

- An implementation that needs UAC or admin rights says so in its documenting comment and is reached
  through `IElevatedCommandRunner`.
- A failed system call becomes a typed exception at the module boundary; the elevated helper turns
  everything into `ElevatedResult`.
- A timeout kills the child tree and throws, it never leaves a half-running child.

## Breaking Change Checklist

If you change X, you MUST also update Y:

- An interface -> its fakes, shared (`tests/PrivateNetRouting.Tests/Fakes/`) and local to a test file.
- A command line that identifies a process of ours -> the matching in the supervisors: a worker of the
  previous build may still be running.
- The arguments of the elevated helper -> the dispatch of both hosts (`Program.cs`, `HeadlessHost.cs`)
  and `ElevatedHelperTests`.
- The marker convention of the WSL scripts -> every builder and parser of them, LF normalization
  included.
