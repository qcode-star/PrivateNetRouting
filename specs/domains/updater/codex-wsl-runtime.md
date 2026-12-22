# Codex WSL Runtime

## Role

The Codex Linux CLI inside the WSL distros. The desktop app provisions it once (its own
`desktop-cli` cache) and never refreshes it, while the model catalog the CLI receives is gated
by its version — a stale runtime misses newly offered models. The application compares the
distro runtime with the Windows CLI bundled with the installed app package, announces a stale
runtime at startup and runs the update after a Store pass: the Linux package comes from
OpenAI's release CDN through the application proxy (the host is under the direct-access ban).

## Key Files

- `src/PrivateNetRouting.Core/Updater/CodexWslUpdater.cs` — `CodexWslUpdater`, `CodexWslStatus`,
  `CodexWslDistroStatus`, `CodexWslUpdateResult`, `IWindowsCodexCli`, `WindowsCodexCli`
- `src/PrivateNetRouting.App/CodexUpdateWindow.xaml.cs` — the WSL step after the Store pass
- `src/PrivateNetRouting.App/App.xaml.cs` — the startup check (`RunStartupCodexUpdateCheckAsync`)
- `src/PrivateNetRouting.Cli/Program.cs` — `pnr codex wsl status|update`

## Behavior

**Status** (`CheckAsync`): the Windows CLI version is
`<InstallLocation>\<codex.wsl.windowsCliPath> --version` (a bounded 10 s probe; the app package
version is a different numbering); the distro side is
`$HOME/<codex.wsl.runtimeRoot>/current/codex --version` for every configured distro from
`wsl.distros` that is **running** (`wsl --list --running --quiet`). A stopped distro is reported
as such and never started just for a check; a running distro without the runtime is a stale one
(the install is the update). A probe that exits non-zero, names no version or times out carries
its reason in the distro status: such a distro is neither up to date nor stale, raises no badge
and no offer, and the window and `pnr codex wsl status` show the reason. Each
question to WSL (the listing, a runtime version) has 30 s: a hung distro fails its own probe, a
hung listing fails the check, and a cancellation by the caller stays a cancellation.

**Update** (`UpdateAsync`): check -> the chain is raised when the proxy is down (the same live
CONNECT roundtrip and idempotent bring-up as the Claude updater; UAC only in the tailscale
mode) -> the release manifest `<releaseBaseUrl>/<version>/release.json` must name the tag
`rust-v<version>` and the asset `codex-package-<target>.tar.gz` with its sha256 (`target` from
`uname -m`: `x86_64-unknown-linux-musl` / `aarch64-unknown-linux-musl`) -> the package is
downloaded through the proxied client with progress and its sha256 is verified -> only the
runtime entries are unpacked (`bin/codex`, `bin/codex-code-mode-host`,
`bin/codex-exec-server`, `codex-resources/bwrap`, `codex-path/rg`, `codex-package.json` — the
version and target inside must match) -> per distro an install script runs as the configured
user: a fresh `runtime-<uuid>` directory (0700) with the five files (755), the new `codex` answering `--version` before an atomic `current`
symlink switch (`ln -s` + `mv -Tf`), the runtimes beyond the previous one removed, `PNR-OK` as
the success marker -> the version is re-read and must equal the Windows CLI's. Each run unpacks
into its own staging directory, removed after the install and on a failed unpack; one left by a
killed run is removed by a later run once it is a day old (older than
`codex.wsl.timeoutSeconds` when that is longer). The tarball stays in `codex.wsl.cacheDir` for reuse. A
cache hit trusts a `<file>.sha256` sidecar matching the manifest digest; a missing or different
sidecar re-hashes the file, and a mismatch discards the cached file and downloads it again.
Concurrent downloads of the same target serialise on `<file>.lock` (removed once released); the
download uses a unique
temp file and writes the digest sidecar atomically.

**Distro set**: every configured running distro (or the one named by `--distro`); a stopped
distro is left alone and the run says so. A distro whose version cannot be read is skipped (the
run fails with the reason when nothing else is left to update) unless `--distro` names it, which
reinstalls its runtime. Distros of different architectures are grouped by
target, each target downloaded once.

**Startup**: the background check (`ui.checkUpdatesOnStart`) runs `CheckAsync` read-only; a
stale runtime sets the Codex update badge (the same dot as a Store update) with the WSL
wording, and the tray balloon names both halves when they coincide. The install itself runs
only from the window's confirmation.

**After a Store pass**: the window shows the Store result first and reads the WSL runtime after
it; on an up-to-date Store or a finished install it offers the WSL update (Yes/No, the versions
named), drives the same progress bar, and clears the badge when it succeeds. A refusal or a
failure is a hint — the Store result stays as it is.

## Error Handling

- The app package/Windows CLI missing or unreadable -> the status carries the reason; the
  update throws.
- A release manifest without the version's tag/digest (a non-object manifest or a non-string
  tag/asset/digest field counts as missing) -> `IOException` (a misdirected page is not
  trusted).
- A package that fails the sha256 or describes another version/target -> `IOException`, nothing
  is installed.
- A distro that was to be updated and is not running at the final re-read -> `IOException`.
- A distro script failure -> `IOException` with the script output tail; the script's trap
  removes the fresh runtime directory and `current` stays on the previous runtime.
- A stopped distro -> skipped with a reason, never booted.
- One hard deadline (`codex.wsl.timeoutSeconds`) covers the download and the installs.
- A chain raise failure -> `ChainException`; the download never starts through a dead proxy.

## Invariants

- A check is read-only: no chain, no UAC, no distro start.
- The version to match is the Windows CLI bundled with the installed app package, never the
  app package version.
- Only running configured distros are touched; the already running WSL session keeps its old
  binary until it reconnects (the files are replaced atomically, never edited in place).
- The downloaded package is verified against the release manifest before anything reaches a
  distro.
- The install is atomic: a failure leaves `current` pointing at the previous runtime.
- No autostart: the check runs at startup and after a Store pass; the install runs only on the
  owner's explicit confirmation.

## Configuration

| Key | Default | Notes |
|---|---|---|
| `codex.wsl.enabled` | true | startup check + the offer after a Store update |
| `codex.wsl.windowsCliPath` | `app\resources\codex.exe` | relative to the package InstallLocation |
| `codex.wsl.releaseBaseUrl` | `https://releases.openai.com/codex/releases` | public vendor CDN |
| `codex.wsl.runtimeRoot` | `.local/share/codex/desktop-cli/public` | relative to the distro user's home |
| `codex.wsl.cacheDir` | `%LOCALAPPDATA%\PrivateNetRouting\update-cache\codex-wsl` | one file per version/target (+ `.sha256` sidecar) |
| `codex.wsl.timeoutSeconds` | 1800 | download + install deadline |
| `wsl.distros` | empty | the app's distros; an empty list turns the feature off |

## Related Specs

- [Updater](README.md) — the shared skeleton
- [Codex Store update](codex-store.md) — the Windows half
- [WSL layer](../guard/wsl-layer.md) — the distro scripts and the proxy env
