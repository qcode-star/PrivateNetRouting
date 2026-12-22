# Browser Profile

## Purpose

A dedicated browser profile that always egresses through the chain: created once through the
dialog ("?" help menu), then launched by the "Browser" button or the desktop shortcut. Two
phases — creation (write the profile files, record the config) and launch (probe the egress,
start) — and two families: Firefox (managed `user.js`) and Chromium (command-line flags plus a
WebRTC policy seed).

## Key Files

- `src/PrivateNetRouting.Core/Launcher/BrowserProfile.cs` — `BrowserProfileFiles`, `BrowserProfileFolderKind`, `BrowserProfileCommandLine`, `BrowserExecutableLocator`, `BrowserProfileService`, `BrowserEgress`
- `src/PrivateNetRouting.Core/Launcher/BrowserLauncher.cs` — `BrowserLauncher`, `BrowserLauncherOptions`, `BrowserLaunchOutcome`, `BrowserBypassList`
- `src/PrivateNetRouting.App/BrowserProfileWindow.xaml` + `src/PrivateNetRouting.App/BrowserProfileWindow.xaml.cs` — the creation dialog

## Core Types

- `BrowserProfileFolderKind` — whose folder it is; decides whether we may write into it at all.
- `BrowserEgress` — the one place that turns `browser.egress` and the chain mode into an address.

## Flow

```
creation (once):  dialog -> whose folder? -> profile files -> optional shortcut -> browser.* in the config
launch (every):   whose folder? -> probe of the egress -> dead? ask -> start
```

| `browser.egress` | Endpoint | Name resolution | Needs our process? |
|---|---|---|---|
| `forward-proxy` (default) | `AppProxyEndpoint` | proxy side, past the ban | yes, except in a skipped shape |
| `chain` | the sidecar's or the external upstream | tailscale: the system resolver, so banned names do **not** open and the launch warns; socks5/http: the upstream | no (the chain only) |

## Invariants

- Only the profile folder is touched, never the browser's system settings or the everyday profile.
- A browser's real data folder is refused at creation and at launch —
  `ARealChromiumUserDataDirIsRefused`, `ARealFirefoxProfileIsRefused`,
  `ChromeLaunchRefusesOnlyAnEverydayDataFolder`. A merely non-empty foreign folder stops a launch for
  Firefox only: Chromium writes nothing into it at launch.
- One instance per profile — `ASecondLaunchOnTheSameLauncherDoesNotStartTheBrowserTwice`,
  `IsOurBrowserRunningMatchesTheWholeProfilePathOnly`.
- The launch opens no URL of its own — `PrivateAndUrlOptionsOnlyComeFromTheCaller`.
- A named profile gets its own browser folder and shortcut name —
  `NamedProfileSuffixesTheSuggestedFolderAndTheDefaultShortcut`.
- Without a profile the button offers to create one; nothing is created silently.

## Configuration

`browser.*` is written by the creation dialog; keys and defaults are in
`config/appsettings.example.json`. An unknown `egress` means `forward-proxy`; an empty
`executablePath` means the standard places are searched at launch.

## Extension Points

- A new browser family: implement its file set in `BrowserProfileFiles`, its command line in
  `BrowserProfileCommandLine`, add a `BrowserKind` value and locator candidates; keep the
  classification and probe contracts unchanged.
- A new egress shape: teach `BrowserEgress.Resolve` and the dead-egress ownership rule
  (`ChainOwnsEgress`) about it.

## Related Specs

- [Profile files](profile-files.md) — creation, classification, per-family files
- [Launch](launch.md) — probe, dead-egress question, start
- [Forward proxy](../forward-proxy/README.md) — the default egress
- [Chain](../chain/README.md) — the `chain` egress
