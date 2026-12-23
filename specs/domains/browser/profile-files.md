# Browser Profile Files

## Role

The creation half of the browser profile: folder classification, the per-family proxy files,
the shortcut, and the config write-back.

## Key Files

- `src/PrivateNetRouting.Core/Launcher/BrowserProfile.cs` — `BrowserProfileFiles`, `BrowserProfileCommandLine`, `BrowserExecutableLocator`, `BrowserProfileService`

## Behavior

**Whose folder it is** — the order decides, the first match wins:

1. absent → fresh;
2. our marker, or our managed `user.js` (profiles older than the marker) → ours;
3. the folder from the config, unless it lies inside the everyday browser data → ours;
4. signs of browser data → **refused**, nothing is written or launched;
5. anything else inside → foreign, the dialog only advises; empty → fresh.

Rule 3 has its exception because a config that points at the everyday profile must not make it ours.

**Firefox**, all in `user.js`, which wins over what is entered in the UI:

- every protocol through the egress, names resolved on the proxy side, no direct fail-over, the
  browser's own DoH and built-in VPN off: each of these would otherwise be a way past the proxy;
- WebRTC off: it goes around the proxy and reveals the real address (calls do not work in this
  profile);
- the Terms-of-Use answer goes into a one-time `prefs.js` seed instead: in `user.js` it would be
  pinned forever.

**Chromium**: the proxy rides the command line; WebRTC is limited by a policy in
`Default/Preferences`, because current builds dropped the command-line switch.

**Bypass**: `bypassDomains` in both spellings plus `directTlds`. Firefox does not take CIDR ranges.

## Error Handling

- An empty or missing executable refuses the creation — `CreateRefusesAMissingExecutable`,
  `CreateRefusesAnEmptyExecutable`.
- An unreadable `Preferences` is left as it is — `ChromiumSeedLeavesAnUnreadablePreferencesFileUntouched`.

## Invariants

- `user.js` is the single source of Firefox's proxy truth and is rewritten only when its content
  changed — `FirefoxCreateDoesNotRewriteAnUnchangedUserJs`.
- Existing keys of a Chromium profile survive — `ChromiumSeedKeepsTheKeysOfAnExistingProfile`; an
  existing `prefs.js` is never rewritten — `FirefoxSeedNeverRewritesAnExistingPrefsJs`.
- Values from the config cannot break out of `user.js` or of the shortcut's command line —
  `FirefoxUserJsEscapesTheInjectedValues`, `ShortcutCommandLineEscapesATrailingBackslashAndEmbeddedQuotes`.
- Creation is idempotent and never deletes a profile elsewhere.
- The shortcut lands exactly where the user pointed — `CreateHonorsACustomShortcutPathAndCreatesItsFolder`.
- A Chromium shortcut carries the proxy on its command line, so an application launch rewrites the two
  proxy switches of the configured shortcut that starts our profile, and nothing else of it; a deleted
  shortcut is not re-created — `AChromiumLaunchBringsTheShortcutOfTheProfileToTheCurrentEgress`.

## Related Specs

- [Browser profile](README.md) — phases and egress modes
- [Launch](launch.md) — the other half
- [Proxied apps](../../contracts/proxied-apps.md) — bypass-list spellings shared with the apps
