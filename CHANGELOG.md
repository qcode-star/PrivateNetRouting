# Changelog

All notable changes to this project are documented in this file.

## [Unreleased]

### Changed

- After a successful Claude or Codex launch the main window hides to the tray and the application keeps
  the focus. A launch from an update window closes that window and goes on in the main one.

## [1.4.0]

### Added

- `pnr guard settings off` and `pnr guard wsl off` take the proxy entries back out of the Claude and
  Codex settings on Windows and in the running WSL distros.
- `chain.tailscale.nodeWaitSeconds` (180 s by default) replaces `chain.tailscale.upTimeoutSeconds`.
- `SECURITY.md`, `CONTRIBUTING.md` and this changelog; license and third-party notices in every package.
- Accessible names and live regions for screen readers, Enter and Esc in the windows.

### Changed

- The health check ends with the TLS answer of the target, not with the CONNECT status.
- A listener on every interface (`0.0.0.0`, `[::]`) and an IPv6 address without brackets are refused by
  the config validation.
- A port held by another program fails the bring-up in the default profile too.
- A new named profile gets its own logs, activity marker, tailscale state directory and pipe.
- The idle stopper keeps the chain while the Windows system proxy points at it.

### Security

- The node login address is no longer written to the application log.
- Hardened configuration validation, privileged helper file trust and the WSL guard synchronization.

### Fixed

- A needless tailnet login when the coordination server answers slowly.
- A cancelled bring-up or launch leaving its links up, or stopping links it did not raise.
- Update windows: Stop during the check, broken cached packages, leftovers of interrupted downloads.
- Guard and WSL sync: the text and line endings of `settings.json` and the comments of
  `requirements.toml` are kept, one failed distro or policy half no longer stops the others.

## [1.3.0]

### Added

- Profile icon variants, manual app stop, configuration profiles and the single idle-stop toggle.
- Codex privacy switches, the managed network-proxy block in the WSL layer and Codex WSL runtime
  updates.
- Auto-update policy, the Codex network-proxy fallback flag and direct routing for bypass zones.

### Fixed

- Proxy PID reporting in the diagnostics summary, session-link handling and IPv6 loopback bypass,
  and Codex daemon updates.
