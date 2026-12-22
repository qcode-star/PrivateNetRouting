# Data Flow

## Context

Four lifecycles carry the system's traffic and control: a proxied CONNECT request, a chain
operation (bring-up/stop), the idle auto-stop cycle, and an application update run. Every other
flow is a variant of these. This document shows where they touch each other; the steps are in the
domain specs.

## CONNECT Request Lifecycle (forward proxy)

```
client -> parse (400) -> target policy (403) -> route -> dial (502) -> 200 -> marker -> byte relay
                                                  |- bypass zone: system resolver, direct dial
                                                  |- tailscale:   DoH, then by IP through the sidecar
                                                  '- socks5:      the name rides to the trusted upstream
```

Exists only where the local proxy runs. Detail: [Connect proxy](../domains/forward-proxy/connect-proxy.md).

## Chain Operation Lifecycle

```
lock (process, then between processes) -> links in order -> health -> chainRaised -> arms the idle stopper
stop: links in reverse, all of them -> chainStopped -> takes the idle stopper down
```

Detail: [Chain orchestration](../domains/chain/orchestration.md).

## Idle Auto-Stop Cycle

```
in use? -> stop the app hosts in WSL (minutes) -> in use? -> chain stop without waiting for the locks
```

Detail: [Watchdog](../domains/watchdog/README.md).

## Update Run Lifecycle (Claude MSIX)

```
versions -> package URL -> chain -> download (keeps the marker fresh) -> verify -> close -> install -> re-read
```

Detail: [Claude MSIX update](../domains/updater/claude-msix.md). Codex uses the same skeleton with the
Microsoft Store as the installer ([Codex Store update](../domains/updater/codex-store.md)).

## Invariants

- After the `200` the stream belongs to the client's TLS: no proxy bytes follow.
- A target name is resolved by the proxy (DoH) or by the trusted upstream, never by the poisoned system
  resolver. The direct route of a bypass zone is the one exception, by design
  ([ADR-009](../decisions/009-direct-route-for-bypass-zones.md)): intranet names are configured exactly
  in the system resolver, and it is never asked about a ban name.
- Our own probes are served but are not activity, otherwise the idle stop would never come.
- A rollback stops exactly the links the cancelled operation raised.
- A download is activity: the idle stop never takes the chain from under it.

## Anti-Patterns

- **Resolving a target with the system resolver on the chain path** — the ban blackholes exactly those
  names.
- **Skipping the second activity check after the WSL pass** — a client started during those minutes
  would lose its chain.
- **Wrapping `OperationCanceledException` into `ChainException`** — the GUI can no longer tell a cancel
  from a failure.
- **Ending a chain stop at the first failed step** — a daemon would survive a failed `down`.
