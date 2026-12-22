# Security Policy

## Supported versions

Security fixes are applied to the latest release on `main`; older releases are not maintained.

## Reporting a vulnerability

Do not open a public issue for a vulnerability. Use GitHub's private vulnerability reporting:
open the repository's **Security** tab and choose **Report a vulnerability** (GitHub Security
Advisories).

Include the affected version, the configuration shape with placeholders, reproduction steps and
the expected impact. Sanitize everything before sending: never include real proxy addresses,
credentials, node keys, tokens, host names, user or distro names, or log excerpts containing them.
The repository is public and must stay anonymous.

## Scope and design boundaries

PrivateNetRouting is a local Windows tool. Network routing is solved only through the local proxy
and the application's policy, hosts, NRPT and firewall layers; drivers, kernel components and
process injection are not used and are out of scope. The user config (`%APPDATA%`) belongs to its
owner and is never committed; the repository holds placeholders only.
