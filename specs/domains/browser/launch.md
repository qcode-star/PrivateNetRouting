# Browser Launch

## Role

The launch half of the browser profile: probe the chosen egress, decide what to do when it is
dead, and start the browser.

## Key Files

- `src/PrivateNetRouting.Core/Launcher/BrowserLauncher.cs` — `BrowserLauncher`, `BrowserLauncherOptions`, `BrowserLaunchOutcome`, `IsOurBrowserRunning`

## Behavior

A dead egress is a question to the user, and the question depends on whose egress it is:

| Egress | A yes means |
|---|---|
| ours (the sidecar, or our forward proxy) | raise the chain, probe again, start |
| external (a trusted upstream) | start anyway: there is nothing of ours to raise |

A no cancels the launch. A caller that cannot ask gets an error, never a silent start past a dead
proxy.

Firefox's `user.js` is refreshed at every launch. A Chromium folder is seeded only while it is fresh:
a folder in use belongs to the browser.

"Already running" also covers a launch of the last few seconds, because the process list shows a new
process with a delay.

## Error Handling

- No one to ask about a dead egress — `DeadEgressWithoutAQuestionFailsTheLaunch`; a refusal starts
  nothing — `RefusedQuestionOverADeadEgressStartsNothing`.
- A malformed egress address is a warning and "not reachable".
- With `egress=chain` in the tailscale mode the launch warns that banned names will not open —
  `ChainEgressInTailscaleWarnsAboutTheSystemResolver`.

## Invariants

- The folder is judged before any probe or start.
- The probe is a bare TCP connect and sends nothing.
- Chromium never starts from a fresh folder without the WebRTC policy, and a non-empty folder is never
  written at launch — `ChromeLaunchLeavesANonEmptyProfileFolderUntouched`.
- A chain raised from here is drawn in the chain card like a manual bring-up.

## Related Specs

- [Browser profile](README.md) — phases and egress modes
- [Profile files](profile-files.md) — what the command line and files contain
- [Chain orchestration](../chain/orchestration.md) — the raise behind a confirmed dead egress
