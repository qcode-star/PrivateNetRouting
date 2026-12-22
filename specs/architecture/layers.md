# Layers

## Context

PrivateNetRouting is one WPF application plus a headless CLI, both thin hosts over a shared
Core. The layering exists so that every piece of logic is testable without the UI and without
touching the real system: the tests project references Core only and substitutes fakes for
everything that would reach Windows.

## Layer Map

```
hosts     src/PrivateNetRouting.App (WPF, tray, windowless roles)   src/PrivateNetRouting.Cli (pnr)
            |  one facade: ProxyRuntime
Core      src/PrivateNetRouting.Core (all behavior)
            |  interfaces only
Windows   SystemOps implementations and module-specific stores
```

Dependencies go down only. Inside Core a module reaches another through injected interfaces or
delegates, never through its internals; `ProxyRuntime` is the one place that wires them.

## Responsibilities

| Layer | Owns | Never owns |
|---|---|---|
| App | presentation, dialogs, confirmations, UI preferences | business logic, direct OS manipulation beyond trivial shell-outs |
| Cli | arguments, prompts, exit codes, the handover before exit | business logic |
| Core | all behavior | WPF types, console I/O |
| System interfaces | the contract of each OS touchpoint | when and why to call it |

## Initialization

Config -> `ProxyRuntime.FromConfig` -> one facade for both hosts
([Host <-> Core](../contracts/host-core.md)). Composition happens once per process; the elevated
commands compose their own few implementations. A value captured at composition cannot be changed by a
reload, which then says "restart required" ([Configuration store](../domains/configuration/store.md)).

## Invariants

- Core builds and is tested without WPF, WinForms or a console; its only external package is
  `System.Management`.
- Every OS touchpoint sits behind an interface a test can fake
  ([System boundary](../contracts/system-boundary.md)).
- A business rule found in a host belongs in Core; the few deliberate duplications are listed in
  [Host <-> Core](../contracts/host-core.md).
- The WPF host never blocks the UI thread on Core work, and Core start/stop paths never capture the
  caller's `SynchronizationContext` — `StopCompletesUnderBlockedSynchronizationContext`.
- Colours, type, spacing and radii come from the `App.xaml` tokens; a control's own geometry may be set
  in place.

## Anti-Patterns

- **A Core module that creates a system implementation with no way to pass another** — it cannot be
  tested and hides the privilege it needs.
- **A host that reads or writes the config past `AppConfigStore`** — comments of the user's file and the
  restart note would be lost.
- **`.Result`/`.Wait()` on Core work from the UI thread** — a deadlock by design; hop to the thread pool
  first.
- **A new package in Core without a written reason** — the BCL and `SystemOps` come first.
- **A second composition root** — the lifecycle contracts would drift between the hosts.
