# Launchers

## Purpose

Start the two desktop apps (Claude, Codex) through the proxy chain: verify the chain live,
bring it up idempotently on failure, build the proxy flags/bypass lists, warn about a policy
gap or an already running copy without flags, and handle the restart-consent flow. Also owns
the scan/report/close machinery for an already running copy, and the owner's manual stop of
either app on Windows and in WSL ([App stop](app-stop.md)).

## Key Files

- `src/PrivateNetRouting.Core/Launcher/ClaudeLauncher.cs` — `ClaudeLauncher`, `ClaudeBypassList`, `LauncherOptions`, `LaunchOutcome`, `LaunchResult`
- `src/PrivateNetRouting.Core/Launcher/CodexLauncher.cs` — `CodexLauncher`, `CodexLaunchOutcome`, `CodexLaunchResult` (package-context launch; detail in [Codex](codex.md))
- `src/PrivateNetRouting.Core/Launcher/RunningApp.cs` — `RunningApp`, `RunningAppState`, `IRunningAppCloser`, `WindowsRunningAppCloser` (detail in [Running app](running-app.md))
- `src/PrivateNetRouting.Core/Launcher/AppStopper.cs` — `AppStopper`, `AppStopTarget`, `AppStopResult` (detail in [App stop](app-stop.md))
- `src/PrivateNetRouting.Core/Launcher/LaunchedAppWindow.cs` — the wait for the application's window and the focus hand-over ([App shell](../app-shell/README.md#flow))

## Core Types

- `LaunchResult.ChainRaised` / `ChainRaisedLinks` — whether this launch raised the chain and which
  links, for a rollback that takes down nothing else.
- `RunningAppState` — not running, running through our proxy, running without it
  ([Running app](running-app.md)).

## Flow

```
live CONNECT check -> dead? raise the chain -> policy missing? warn (Claude only)
  -> running copy without our proxy? restart with consent, otherwise only report
  -> start with the proxy flags
manual stop: close the app on Windows -> its hosts in the running distros; the chain is untouched
```

**Bypass list**: the local and private ranges are fixed in the code, the config contributes zone names
only, each as `zone` and `*.zone`, because Chromium treats them as different entries.

**The flags are not what carries the bypass zones for every shell.** Under the managed egress policy
Claude Desktop sets its own proxy switches, and the policy's bypass list replaces the one the launcher
passed; there the forward proxy's direct route lets the zones out
([ADR-009](../../decisions/009-direct-route-for-bypass-zones.md)). The flags keep their value for a
launch without the policy and for the other Chromium shells.

## Invariants

- The consent to restart a running copy is asked by the caller (dialog or prompt); Core only reports
  the state and closes on a yes.
- A launch never closes a copy that already runs through our proxy —
  `RunningClaudeWithOurProxyIsOnlyReported`. The owner's manual stop closes any copy
  ([ADR-008](../../decisions/008-manual-app-stop.md)).
- A missing policy warns and never blocks the launch — `PolicyMismatchWarnsButLaunches`.
- A chain that cannot be raised stops the launch: the app is not started past the proxy —
  `ChainFailureStopsLaunch`.
- The address always comes from `AppProxyEndpoint`, never from `forwardProxy.listen`: in the skipped
  shapes they differ — `SkippedShapeLaunchCarriesTheUpstreamEndpoint`.
- A cancelled GUI launch rolls back only the links it raised; a cancelled CLI launch leaves the chain
  up and hands the proxy over ([CLI](../cli.md)).

## Configuration

`claude.*`, `codex.*`, `bypassDomains`, `restartGraceSeconds`; keys, defaults and comments are in
`config/appsettings.example.json`. What is easy to get wrong:

- `claude.processName` serves only the updater's close step; the running-copy detection and the manual
  stop look for the fixed `claude` name part and the install folder.
- `codex.processName` is not the application's name: the Codex window runs as `ChatGPT`.

## Extension Points

- A new proxied app: add its section to `AppConfig`, a launcher following the same skeleton
  (health -> chain -> warnings -> running-copy -> start with flags), and its update dot wiring
  in the hosts. Keep the consent policy in the hosts.

## Related Specs

- [Codex](codex.md) — the package-context launch and env refresh
- [Running app](running-app.md) — the scan/close contract
- [App stop](app-stop.md) — the owner's manual stop (Windows + WSL)
- [Chain](../chain/README.md) — the bring-up behind step 1
- [Guard](../guard/settings-sync.md) — the settings/env layer the flags mirror
- [Proxied apps](../../contracts/proxied-apps.md) — the maintained shapes the flags belong to
