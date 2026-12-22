# Changelog

All notable changes to this project are documented in this file.

## [Unreleased]

### Security

- Hardened configuration validation, privileged helper file trust, the WSL guard synchronization,
  log sanitization and repository hygiene.

### Fixed

- Fixed WSL process listing failures being treated as an empty list, UTF-8 script transfer into
  WSL, stale MSIX cache handling, guard policy and WSL settings edge cases, updater, watchdog, CLI
  and UI edge cases.

### Added

- Live regions for operation results and hints, accessible names for status indicators and
  localized window titles.
- `SECURITY.md`, `CONTRIBUTING.md` and this changelog; `appsettings.json` is ignored by git.

## [1.3.0]

### Added

- Profile icon variants, manual app stop, configuration profiles and the single idle-stop toggle.
- Codex privacy switches, the managed network-proxy block in the WSL layer and Codex WSL runtime
  updates.
- Auto-update policy, the Codex network-proxy fallback flag and direct routing for bypass zones.

### Fixed

- Proxy PID reporting in the diagnostics summary, session-link handling and IPv6 loopback bypass,
  and Codex daemon updates.
