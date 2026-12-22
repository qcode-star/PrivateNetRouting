using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Guard;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Cli;

internal static partial class Program
{
    private static int Help()
    {
        Console.WriteLine("""
            pnr — PrivateNetRouting headless mode

            Global option (anywhere among the arguments):
              --profile <name>       run with %APPDATA%\PrivateNetRouting\profiles\<name>.json
                                     instead of the default config; the profile must exist
                                     (pnr --profile <name> config init creates it)

            pnr proxy [--detached]
                                 run the forward proxy in this console (Ctrl+C to stop);
                                 --detached starts the detached worker instead and
                                 returns — the worker survives this command
                                 (forwardProxy.detached)
            pnr chain status     chain state; tailscale mode: daemon/keeper/node/proxy/health,
                                 socks5 and http modes: upstream/proxy/health (chain.mode)
            pnr chain up         bring the chain up (tailscale: daemon -> keeper -> node -> proxy;
                                 socks5: egress check -> proxy, or straight to the health check
                                 when forwardProxy.enabled=false; http: egress check -> health
                                 check, no local proxy; UAC only in the tailscale mode and only
                                 when the daemon runs elevated, see chain.tailscale.elevation)
            pnr chain down       stop the chain (tailscale: down -> daemon -> keeper -> proxy, UAC
                                 only for an elevated daemon; in the socks5 mode only the proxy
                                 stops, in the skipped shapes (http, or socks5 with
                                 forwardProxy.enabled=false) nothing of ours is running)
            pnr check            check the chain with a CONNECT-roundtrip
            pnr status           read-only state summary:
                                 chain processes and port owners (pid), WSL bind, proxy
                                 counters, activity age, CONNECT timing, policy and ban,
                                 idle supervisor; a stopped chain is a short notice
            pnr logs list        log files of logging.directory with sizes and dates
            pnr logs show <name> [--tail N]
                                 last N lines of a log (default 50; name with or
                                 without .log, see pnr logs list)
            pnr logs rotate [<name>...]
                                 rotate log files (current -> .1 -> ...); a file held
                                 by the running app is reported as locked
            pnr launch [--check-only] [--no-splash] [--restart]
                                 start Claude with --proxy-server/--proxy-bypass-list,
                                 bringing the chain up if needed (splash is GUI-only);
                                 --check-only only reports whether the chain answers (exit
                                 code 1 when it does not) and raises nothing;
                                 --restart closes a copy already running without our proxy
                                 and starts it again through the proxy
            pnr browser [--check-only] [--private] [--yes] [--url <url>]
                                 start the browser with the profile created once through the
                                 application ("?" -> "Create browser profile..."); the traffic
                                 goes through the egress chosen by browser.egress: forward-proxy
                                 (default, the applications proxy endpoint over HTTP CONNECT) or
                                 chain (the chain's final egress, independent of the application
                                 process); --check-only only reports whether the egress answers
                                 (exit code 1 when it does not), --yes raises the chain / starts
                                 anyway without the console question
            pnr codex launch [--check-only] [--restart]
                                 start the Codex desktop app (OpenAI, Microsoft Store MSIX)
                                 with --proxy-server/--proxy-bypass-list and the proxy env
                                 (package-context launch, codex.* config), bringing the
                                 chain up if needed; --restart closes a copy already running
                                 without our proxy and starts it again; --check-only only
                                 reports whether the chain answers and raises nothing
            pnr codex update [--check]
                                 update the app through the Microsoft Store: the Store catalog
                                 is asked first (no chain, no UAC), a running Codex is closed
                                 before the Store replaces the package
            pnr codex wsl status
            pnr codex wsl update [--distro <name>]
                                 the Linux CLI of the WSL projects: status compares the Windows
                                 CLI version with every configured distro's runtime, update
                                 brings the running ones in step (the Linux package comes from
                                 the release CDN through the proxy chain)
            pnr update [--check] [--download-only] [--force] [--keep-file]
                       [--keep-running] [--url <url>] [--install-from <path>]
                                 update Claude Desktop (MSIX) through the proxy chain:
                                 versions are checked first (no UAC when up to date),
                                 then chain if needed, fragment download, publisher
                                 check and Add-AppxPackage; --install-from installs a
                                 downloaded file and excludes --check/--download-only
            pnr watchdog         idle auto-stop supervisor: check the usage of the enabled apps
                                 (claude.enabled/codex.enabled) every watchdog.checkSeconds, on
                                 idle stop the WSL host and the chain (Ctrl+C to stop; starts
                                 nothing by itself)
            pnr guard status [--live]
                                 guard states, read-only: local ban (hosts/NRPT/firewall),
                                 egress policy, Claude settings.json env, Codex config.toml,
                                 WSL config; --live adds DNS/direct/proxied probes
            pnr guard ban on|off local ban on direct access: hosts + NRPT + firewall (UAC)
            pnr guard policy on|off
                                 managed policy: Claude egressProxyUrl + disableWslSessions=0 +
                                 disableAutoUpdates=1 and the Codex requirements file (UAC)
            pnr guard settings sync
                                 write env (proxy + NO_PROXY) into Claude Code settings.json,
                                 [features] respect_system_proxy = false and
                                 system_proxy_fallback = false, the privacy switches
                                 (analytics/feedback off, update check off) into Codex config.toml
                                 and the proxy env into the .env of CODEX_HOME
            pnr guard settings off
                                 remove the proxy entries pointing at the app from those files;
                                 the privacy and attribution keys stay
            pnr guard wsl sync   update the WSL layer of the distros (wsl.distros): the startup
                                 script, settings.json env, the Codex proxy env snippet, the
                                 flag, network_proxy block and privacy switches in the distro's
                                 config.toml and the boot runner in /etc/wsl.conf
            pnr guard wsl off    remove the proxy entries and the generated files from the running
                                 distros and give the previous [boot] command back
            pnr guard sysproxy on|off
                                 system WinINET proxy on the app's forward proxy (no UAC)
            pnr config path      config path of the profile
            pnr config init      create the config of the profile if missing
            pnr --version        print the version

            exit codes: 0 success or normal no-op, 1 failure or refusal (including watchdog
                        beside a running stopper), 2 check unhealthy or helper usage error,
                        130 cancelled by Ctrl+C
            """);
        return 0;
    }
}
