# Contributing

PrivateNetRouting is a personal Windows toolkit built with WPF on .NET 10 LTS. Contributions and
well-kept issue reports are welcome.

## Ground rules

- Everything in the repository is in English: code, identifiers, comments, documentation, config
  templates and commit messages. The only exceptions are the UI localization dictionaries
  (`src/PrivateNetRouting.App/Localization/Strings.<code>.xaml`).
- The repository is public and anonymous. Never commit real endpoints, corporate domains, host,
  user or distro names, tokens, secrets, or logs/screenshots containing them. Use placeholders and
  the documentation address ranges; environment-specific values live in the local, git-ignored
  `.secret.agents.md` and in the application's user config (`%APPDATA%`).
- Do not add drivers, kernel components or process injection. Do not register autostart entries
  (scheduled tasks, services, startup keys, background processes outliving the session) on your
  own initiative.
- Documentation describes the current state only. Read `specs/INDEX.md` before structural changes
  and update the affected specs when a contract or behavior changes.

## Build and test

Requires the .NET 10 SDK on Windows (`global.json` pins the version).

```bash
dotnet build
dotnet test
dotnet format --verify-no-changes
```

Run one module's tests with a filter, for example
`dotnet test --filter "FullyQualifiedName~GuardTests"`. The test project references
`PrivateNetRouting.Core` only; keep logic in Core and the UI a thin wrapper. A new setting goes
into `AppConfig` and `config/appsettings.example.json` before any code reads it.

## Making changes

- Keep changes small and focused. Follow the existing conventions; `dotnet format` is the source
  of truth for style, and compiler warnings fail the build.
- UI strings go into the localization dictionaries; Core, CLI output and log records stay in
  English. New UI languages need a dictionary and an entry in `AppLanguage.Supported`.
- Write commit messages in the imperative mood ("Add forward proxy core"), without attribution
  trailers such as `Co-Authored-By` or "Generated with …".
- `Directory.Build.props` carries the version and must match the release tag. A `v*` tag runs the
  tests and packages the portable zip and the per-user installer.

## Reporting security issues

See [SECURITY.md](SECURITY.md).
