# Running Claude through the proxy (Windows and WSL)

How to point every Claude component at a local forward proxy: Claude Desktop on Windows, Claude
Code on Windows, and Claude Code inside a WSL distro. These are the mechanics this application
implements; everything environment-specific (bypass zones, distro and user names, upstream
addresses) is a placeholder here — the application keeps the real values in its user config, and
so should you.

The guide uses the application's default proxy address `http://127.0.0.1:18081` — substitute your
own. The proxy itself is assumed to be a local CONNECT proxy that resolves names on its own and
dials through an upstream — except for the configured bypass zones, which it lets out directly;
what follows is the client side.

## Claude Desktop on Windows

Claude Desktop is an Electron/Chromium application. Two layers point it at the proxy, and under
the managed policy the policy is the one that holds.

**The managed policy — the primary path.** `HKLM\SOFTWARE\Policies\Claude` (writing it needs
admin rights):

| Value | Type | Effect |
|---|---|---|
| `egressProxyUrl` | string | The proxy URL. The app pins itself to it and ignores the OS proxy settings; only an HTTP proxy is accepted (no SOCKS, no `user:pass@`), and a request is not sent until the proxy is really in effect. The app sets Chromium's proxy switches itself, and they replace whatever the launch carried — including its own bypass list, which is loopback and `*.local`. |
| `disableWslSessions` | DWORD `0` (or the string `false`) | Any value under the policy key puts the app into managed mode, where Code sessions inside WSL are disabled by default; an explicit `0` at the machine level brings them back. |
| `disableAutoUpdates` | DWORD `1` | The built-in updater stops asking for updates altogether. Its update downloads are among the requests the pinned proxy does not carry, so they would go straight to hosts under the direct-access ban; Claude is updated through the application's own updater instead. The Claude Code engines the app downloads for its Code sessions are a separate mechanism - the key does not touch them. |

The vendor's configuration reference also lists `disableNonessentialTelemetry`,
`disableEssentialTelemetry`, `disableNonessentialServices`, `modelCatalogEnabled` and
`skipWebFetchPreflight`. In current Claude Desktop builds those keys have scope `3p` (the
third-party inference deployment only): a standard Claude.ai sign-in ignores them. The guard
therefore writes only the three keys above, which apply in both modes; the Claude Code engine's
telemetry inside Desktop is covered by the `settings.json` env switches below, while the Desktop
shell's own analytics in the standard mode are not controlled by these registry keys.

The pinned proxy does not carry everything, whatever the config says: the Linux VM of the app,
EDR sensors, credential helper scripts, update downloads, the OS identity broker and the system
browser keep their own paths. A launch that finds the policy missing or pointing elsewhere is
warned about in the log, never blocked.

**The command-line flags** — what the launcher passes, and what a launch without the policy has:

```text
claude-desktop.exe --proxy-server=http://127.0.0.1:18081 --proxy-bypass-list=<list>
```

The MSIX execution alias `%LOCALAPPDATA%\Microsoft\WindowsApps\claude-desktop.exe` passes the
flags through; a desktop shortcut with the flags in its target works the same way.

**The bypass list.** Entries are separated by `;`. In Chromium, `dom.com` matches only the domain
itself and `*.dom.com` matches only subdomains, so every zone that must go direct goes in **both**
spellings. The base entries that are always worth having:

```text
<local>;localhost;127.0.0.1;[::1];10.0.0.0/8;172.16.0.0/12;192.168.0.0/16;169.254.0.0/16;100.64.0.0/10;*.local
```

plus `zone;*.zone` for each bypass zone of the environment (corporate zones, internal services).
`100.64.0.0/10` is the CGNAT range — keep it bypassed when a tailscale-style overlay network is
part of the picture, or the overlay's own addresses would try to ride the proxy.

**Bypass zones under the policy.** With the policy active, the flags' bypass list does not reach
the shell: its requests to a bypass zone arrive at the proxy as ordinary CONNECTs. The forward
proxy lets them out directly — a CONNECT to a name inside a configured bypass zone (and outside
the ban lists) is resolved by the system resolver and dialed from the machine itself, not through
the chain. Nothing has to be configured for that on the client side; the other clients keep their
own lists (`NO_PROXY`, the browser's) and they mean the same zones.

**The single-instance trap.** Claude Desktop is single-instance: a start while a copy is already
running only activates that copy's window — the flags of the new start never reach the running
processes. A copy started outside the launcher keeps its own network path until it is closed. So:
detect the running copy, close it gracefully (a window close request), force-kill what survives
the grace period, then start with the flags.

## Claude Code on Windows

Claude Code reads the standard proxy environment; the persistent place for it is `env` in
`%USERPROFILE%\.claude\settings.json` — it applies both to CLI sessions and to the commands run
inside them, and the engine built into the desktop app reads the same file:

```json
{
  "env": {
    "HTTPS_PROXY": "http://127.0.0.1:18081",
    "HTTP_PROXY": "http://127.0.0.1:18081",
    "https_proxy": "http://127.0.0.1:18081",
    "http_proxy": "http://127.0.0.1:18081",
    "ALL_PROXY": "http://127.0.0.1:18081",
    "all_proxy": "http://127.0.0.1:18081",
    "CLAUDE_CODE_HTTP_PROXY": "http://127.0.0.1:18081",
    "CLAUDE_CODE_HTTPS_PROXY": "http://127.0.0.1:18081",
    "grpc_proxy": "http://127.0.0.1:18081",
    "CLAUDE_CODE_PROXY_RESOLVES_HOSTS": "1",
    "NO_PROXY": "localhost,127.0.0.1,::1,.local,corp.example.com,.corp.example.com",
    "no_proxy": "localhost,127.0.0.1,::1,.local,corp.example.com,.corp.example.com",
    "DISABLE_TELEMETRY": "1",
    "DISABLE_ERROR_REPORTING": "1",
    "DISABLE_BUG_COMMAND": "1",
    "DISABLE_FEEDBACK_COMMAND": "1",
    "DISABLE_AUTOUPDATER": "1",
    "CLAUDE_CODE_DISABLE_FEATURE_FLAGS": "1",
    "DISABLE_GROWTHBOOK": "1",
    "DO_NOT_TRACK": "1",
    "CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL": "1",
    "CLAUDE_CODE_DISABLE_FEEDBACK_SURVEY": "1",
    "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC": "1"
  },
  "includeCoAuthoredBy": false,
  "attribution": {
    "commit": "",
    "pr": "",
    "sessionUrl": false
  }
}
```

The sync maintains this whole shape. `DISABLE_AUTOUPDATER = 1` stops background updates while a
manual `claude update` stays possible through the proxy; set `DISABLE_UPDATES = 1` by hand as
well to block the manual update and install too. The proxy URL goes into every spelling the
engine reads:
the documented pair (the lowercase variants are honored too) plus `ALL_PROXY`, the
`CLAUDE_CODE_HTTP_PROXY`/`CLAUDE_CODE_HTTPS_PROXY` pair and `grpc_proxy` seen in the shipped
binary — every embedded stack (HTTP and gRPC) reads its own key. `CLAUDE_CODE_PROXY_RESOLVES_HOSTS`
hands name resolution to the proxy, so the names ride the CONNECT and the local hosts block stays
out of the path. `NO_PROXY` is curl-style: each zone is two entries — `zone` and `.zone`
(subdomains) — unlike Chromium's `*.zone` spelling. The same file also carries the
nonessential-traffic switches (telemetry, error reporting, the feedback paths, the session
surveys, feature-flag fetching — under both names: `CLAUDE_CODE_DISABLE_FEATURE_FLAGS` for
engines 2.1.319 and newer, `DISABLE_GROWTHBOOK` for the older ones — the auto-updater, the
plugin-marketplace auto-install) and the attribution keys (no `Co-Authored-By` trailer on
commits, no attribution line on pull requests, no claude.ai session link in commits and pull
requests).
Edit
surgically: preserve every other key of the file, and keep a timestamped backup before a rewrite —
the file belongs to Claude, not to the proxy setup.

## Claude Code inside WSL

Two facts shape everything:

1. **`127.0.0.1` inside a distro is the distro itself.** The Windows proxy is not reachable there.
   The distro reaches Windows through the WSL NAT gateway — the address of the `vEthernet (WSL…)`
   adapter on the Windows side. The proxy address for WSL is therefore `http://<gateway>:18081`,
   and the forward proxy must listen **on that address too**: a proxy bound to `127.0.0.1` only is
   invisible from the distro. Read the adapter address at proxy start (with retries until the
   adapter appears) and add the extra bind next to the loopback one.
2. **The NAT gateway address changes with every WSL restart.** A baked address rots silently.
   Recompute it at every shell or startup start, from inside the distro:

   ```bash
   ip route show default | awk '{print $3; exit}'
   ```

   Do not take the address from `/etc/resolv.conf`: with WSL's DNS tunneling enabled that file
   holds the tunnel stubs, not the host address.

The `~/.claude/settings.json` inside the distro has the same shape as on Windows, with the gateway
address in place of the loopback one. Because the address rots, it is not edited by hand: a
startup script at WSL start (`/etc/wsl.d/startup/…`, runs as root) refreshes it. WSL executes
nothing from that directory on its own — the wiring is the sync's job too: it points the `[boot]`
command of `/etc/wsl.conf` at a marked runner (`/etc/wsl.d/startup.sh`) that executes the startup
directory in name order; a foreign `[boot]` command is preserved as `00-user-boot-command.sh`
(runs first), and an already-done state is recognized by the runner marker and not rewritten:

```bash
#!/bin/bash
# Keeps the Claude Code proxy env pointing at the Windows side of the WSL NAT gateway,
# where the forward proxy listens. Safe to run by hand; never fails the WSL start.
USER_NAME='<user>'
USER_HOME="/home/$USER_NAME"
SETTINGS="$USER_HOME/.claude/settings.json"
PORT=18081

# Host address = default route of the WSL NAT (not resolv.conf). The adapter may appear
# later than this script, hence the retries.
HOST_IP=""
for i in 1 2 3 4 5; do
    HOST_IP=$(ip route show default 2>/dev/null | awk '{print $3; exit}')
    [ -n "$HOST_IP" ] && break
    sleep 2
done
[ -z "$HOST_IP" ] && exit 0
PROXY="http://$HOST_IP:$PORT"

# Proxy liveness does not gate the write: the Windows chain may come up later.
if timeout 3 bash -c "</dev/tcp/$HOST_IP/$PORT" 2>/dev/null; then
    echo "proxy $PROXY responds"
else
    echo "proxy $PROXY not responding yet - writing the config anyway"
fi

mkdir -p "$USER_HOME/.claude"
python3 - "$SETTINGS" "$PROXY" <<'PYEOF'
import json, os, sys
path, proxy = sys.argv[1], sys.argv[2]
data = {}
if os.path.exists(path):
    try:
        with open(path, encoding='utf-8') as f:
            data = json.load(f)
    except Exception:
        data = {}
env = data.setdefault('env', {})
env['HTTPS_PROXY'] = proxy
env['HTTP_PROXY'] = proxy
with open(path, 'w', encoding='utf-8') as f:
    json.dump(data, f, indent=2, ensure_ascii=False)
PYEOF
chown "$USER_NAME:$USER_NAME" "$SETTINGS" 2>/dev/null
```

The script is idempotent and preserves the foreign keys of settings.json; `NO_PROXY`, the privacy
switches and the attribution keys are not touched by it — none of them depend on the gateway
address, so they are synced from the Windows side once and left alone.

The Windows Claude Desktop app starts its WSL host in the distro itself; the sessions it runs
there pick this env up, and that is what carries their traffic through the Windows proxy. A
local (Windows) Code session started by the desktop app is another matter: when the app itself
puts a proxy variable into the session's environment, that value gives the `settings.json` one
no chance — the app exports its pinned proxy and a `NO_PROXY` of loopback and `.local` only.

## Verification

Trust a live roundtrip, not "it should work". From Windows:

```text
curl.exe -s -x http://127.0.0.1:18081 -o NUL -w "%{http_code}" https://api.anthropic.com/v1/models
```

Through a working egress this answers `401` — an unauthenticated request to a public API endpoint,
which proves the API was reached; direct access from a machine where it is blocked or region-locked
answers `000` or `403` instead. The exact code is not the point; the difference between through and
around the proxy is. From WSL, the same check with the gateway address:

```bash
curl -s -x "http://$(ip route show default | awk '{print $3}'):18081" \
    -o /dev/null -w "%{http_code}" https://api.anthropic.com/v1/models
```

A bypass zone asked through the proxy takes the direct route and never the chain — the same
path the other clients take to it, whatever the chain behind the proxy can carry.

## Enforcement: catching what the flags miss (optional)

Flags and env cover only the launches that carry them. When direct access must be impossible,
layer the rest — each layer with stable identifiers of its own, so that re-running the setup
maintains the existing rules instead of piling up parallel ones:

- the managed policy of Claude Desktop (`egressProxyUrl`, `disableWslSessions`,
  `disableAutoUpdates`) — applies to any launch method;
- a hosts-file block for the service domains;
- one NRPT rule for their subtrees, pointing them at a resolver address where nothing answers —
  name resolution for them simply fails;
- an outbound firewall block by the service's address space (the provider's published ranges —
  in this application they live in the config template).

After applying or removing the block, probe all paths live: DNS, a direct connect, a proxied
connect.

## What the application automates

`pnr launch` does the desktop part (chain check → flags → restart offer for a running copy);
`pnr guard policy on` writes the three Claude policy values and the machine-wide Codex
requirements file (one elevation, UAC); `pnr guard settings
sync` writes the Windows settings.json (proxy env, `NO_PROXY`, the privacy switches and the
attribution keys); `pnr guard wsl sync` installs the
startup script and the distro settings.json (backups first, files touched only on an actual
change); `pnr check` is the CONNECT roundtrip. `pnr guard settings off` and `pnr guard wsl off`
take the proxy entries back out (the privacy and attribution keys stay).
