# Chain

## Purpose

Idempotent bring-up and shutdown of the whole proxy chain in one of three shapes picked by
`chain.mode`: the userspace tailscale sidecar (default), a trusted external SOCKS5 upstream, or
a provided plain HTTP proxy. The chain is the single lifecycle unit the GUI card, the CLI, the
launchers, and the watchdog operate on.

## Key Files

- `src/PrivateNetRouting.Core/Chain/ChainSupervisor.cs` — orchestration, operation lock, state, hooks, proxy handover; `ChainState`/`ChainStep`/`ChainRaisedLinks`/`IChainSupervisor`/`IProxyControl`/`ChainException`
- `src/PrivateNetRouting.Core/Chain/SidecarDaemon.cs` — userspace tailscaled lifecycle
- `src/PrivateNetRouting.Core/Chain/SidecarKeeper.cs` — `tailscale debug watch-ipn` keeper
- `src/PrivateNetRouting.Core/Chain/SidecarCli.cs` — `tailscale --socket <pipe> …` wrapper
- `src/PrivateNetRouting.Core/Chain/TailscaleVersionProbe.cs` — the elevation decision's version input
- `src/PrivateNetRouting.Core/Chain/SystemControlUrlFinder.cs` — the system daemon's ControlURL (read-only)
- `src/PrivateNetRouting.Core/Chain/ElevatedChain.cs` — elevated start/stop commands (see [Elevated helper](../elevated-helper.md))

## Core Types

- `ChainState.ProxyRunning` is null where the shape has no local proxy: "not applicable", not "down".
- `ChainRaisedLinks` records which links *this* call raised, so that a rollback takes down only them.
- `ChainStep.AuthUrl` carries the one-time login address to the user; the log gets a placeholder.
- `ChainException` names the link that failed.

## Flow

```
tailscale :  Daemon -> Keeper -> [login/up] -> Proxy -> Health
socks5/http: Egress -> [Proxy] -> Health        (Proxy omitted when the local proxy is skipped)
stop      :  Proxy -> down -> Daemon -> Keeper  (strict reverse, every step attempted)
```

| `chain.mode` | What runs | Notes |
|---|---|---|
| `tailscale` | userspace daemon + keeper + node + local proxy | DoH resolution; `forwardProxy.enabled=false` is refused |
| `socks5` | external SOCKS5 upstream + (usually) local proxy | names ride the CONNECT; no DoH machinery built |
| `http` | external HTTP proxy only | no local proxy anywhere (`forwardProxy.enabled` ignored) |

## Invariants

- Every operation is idempotent; a link that is already up is skipped and never counted as raised —
  `FullyAliveChainIsSkipped`, `StopRaisedLeavesTheLinksThatWereUpBefore`.
- Cancellation surfaces as `OperationCanceledException`, never as a chain failure: the GUI tells a stop
  during the bring-up from an error by it — `CancellationSurfacesUnwrappedFromEveryPhase`.
- A stop that has begun completes, even when its caller gives up: a half-stopped chain is worse.
- Operations of different processes are serialised — `OperationWaitsForTheCrossProcessLockAndProceedsOnRelease`.
- The tailscale mode refuses to run without the local proxy: nothing else there can resolve the banned
  names — `TailscaleModeWithDisabledProxyRefusesBringUp`.
- Every `tailscale up` names the control server the node is bound to: tailscale rejects an `up` that
  omits a non-default one — `UpMentionsTheControlServerTheNodeIsBoundTo`.

## Configuration

`chain.*`; keys, defaults and comments are in `config/appsettings.example.json`. What is easy to get
wrong:

- A change of `mode` applies after a restart: the shape is fixed when the supervisor is built.
- The upstreams (`socks5.upstream`, `http.upstream`) are `IP:port` only, they are never resolved.
- `tailscaledPath`/`cliPath` do not decide what runs elevated ([Sidecar](sidecar.md)).

## Extension Points

- A new chain shape: add a `ChainMode` value, branch the step order in `EnsureRunningCoreAsync`,
  teach `AppProxyEndpoint` and the rail stages (`ChainRail` label keys) about it, and cover the
  shape in `ChainSupervisorTests`.
- A new link in the bring-up: give it a component name, mark it in `ChainRaisedLinks` before
  starting, and add the matching stop step in strict reverse.

## Related Specs

- [Orchestration](orchestration.md) — bring-up/stop order, lock, hooks, handover
- [Sidecar](sidecar.md) — daemon/keeper/CLI internals of the tailscale mode
- [Elevated helper](../elevated-helper.md) — the only UAC path
- [Forward proxy](../forward-proxy/README.md) — the `Proxy` link
- [Configuration](../configuration/README.md) — `AppProxyEndpoint` derivation per mode
