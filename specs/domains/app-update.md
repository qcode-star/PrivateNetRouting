# App Self-Update

## Purpose

Check the application's own GitHub releases against the running version and offer to open the
releases page when a newer one exists. Deliberately no auto-install — the installer is a manual
per-user step.

## Key Files

- `src/PrivateNetRouting.Core/AppUpdate/AppUpdateChecker.cs` — `AppUpdateChecker`, `AppUpdateCheck`, `IAppReleaseFeed`
- `src/PrivateNetRouting.Core/AppUpdate/GitHubAppReleaseFeed.cs` — anonymous `api.github.com` latest-release feed

## Core Types

`AppUpdateCheck.HasUpdate` is true only for a readable, strictly newer release; everything unclear is
"no update".

## Flow

```
"?" menu:    check -> offer, "up to date" or the failure, always answered
GUI startup: check -> offer; a failure goes to the log only
```

The request is anonymous and does not depend on the chain: the check has to work before the chain is
up.

## Error Handling

- Network failures reach the caller — `FeedFailurePropagates`: the menu shows them, the start check
  logs them and never interrupts the start.
- Nothing published, a malformed body or an unparsable tag is "no update" —
  `NotFoundMeansNothingPublished`, `MalformedBodyMeansNothingPublished`,
  `UnparsableLatestTagMeansNoUpdate`.

## Invariants

- The check is read-only: no download, no install, no chain, no UAC. The offer opens the releases
  page in the browser.
- The current version is the assembly's; the release workflow enforces that the release tag matches
  `Directory.Build.props`.

## Configuration

`ui.checkAppUpdatesOnStart` turns the start check off; the menu check always works.

## Extension Points

- A different release source: implement `IAppReleaseFeed` and wire it in
  `RuntimeBuilder.BuildHostServices` (the `ProxyRuntime` composition in
  `src/PrivateNetRouting.Core/ProxyRuntime.cs`) — the comparison and the offer stay as they are.

## Related Specs

- [App shell](app-shell/README.md) — the "?" menu and the start check
- [Updater](updater/README.md) — the desktop apps' updates (different concern)
