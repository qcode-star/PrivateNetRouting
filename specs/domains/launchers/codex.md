# Codex Launcher

## Role

Start the Codex desktop app (a Microsoft Store MSIX) with the proxy on every path the packaged
stub allows: proxy env + flags in a package-context launch, and a refreshed `CODEX_HOME/.env`
for the embedded CLI core.

## Key Files

- `src/PrivateNetRouting.Core/Launcher/CodexLauncher.cs` — `CodexLauncher`, `BuildLaunchScript()`
- `src/PrivateNetRouting.Core/Guard/CodexEnvFile.cs` — the `.env` merge/refresh (shared with the guard sync)

## Behavior

The skeleton is shared with Claude ([Launchers](README.md)). What differs:

- **The start goes through `Invoke-CommandInDesktopPackage`.** The packaged stub loses arguments and a
  DCOM activation loses the environment; only a launch in the package context delivers both to the
  real entry point.
- **`.env` is refreshed before every launch.** The embedded CLI core reads this file and not the env of
  the desktop app. A WSL session may have left the NAT-gateway form there; the launcher restores the
  Windows form ([Settings sync](../guard/settings-sync.md)).

## Error Handling

- An absent package or a failed script fails the launch with the reason —
  `LaunchScriptFailureStopsTheLaunch`.
- A running copy without our flags follows the common contract ([Running app](running-app.md)); it is
  recognised by its install folder, because the process name is shared with the ChatGPT app —
  `ForeignChatGptProcessesAreNotMistakenForCodex`.

## Invariants

- The flags, the env and the `.env` file name the same `AppProxyEndpoint` —
  `LaunchScriptCarriesEnvFlagsAndPackageContext`, `LaunchRefreshesTheEnvFileTheCoreLoads`. For the CLI
  core the file is the authoritative one.
- Foreign lines of the `.env` survive byte for byte — `CodexEnvApplyMergesKeysAndKeepsForeignLines`.

## Configuration

`codex.packageName`, `appId` and `appExecutable` follow the vendor's package and may move with its
release; defaults are in `config/appsettings.example.json`.

## Related Specs

- [Launchers](README.md) — the shared skeleton
- [Guard settings sync](../guard/settings-sync.md) — the same `.env` shape maintained by the sync
- [Proxied apps](../../contracts/proxied-apps.md) — the maintained-file contract
