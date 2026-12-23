using System.Diagnostics;
using PrivateNetRouting.Core;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Guard;

namespace PrivateNetRouting.Cli;

internal static partial class Program
{
    /// <summary>
    /// Direct-access guards: status (read-only), local ban of hosts/NRPT/firewall
    /// and the managed policy (both — UAC), env in Claude Code settings.json and the system-proxy
    /// flag in Codex config.toml (Windows; WSL separately), WinINET system proxy.
    /// After ban on/off — live checks (DNS/direct/proxied).
    /// </summary>
    private static async Task<int> RunGuardAsync(List<string> rest)
    {
        var action = rest.FirstOrDefault() ?? "status";
        rest = rest.Skip(1).ToList();
        var extra = action switch
        {
            "status" => rest.Where(a => a != "--live").ToList(),
            "settings" or "wsl" or "ban" or "policy" or "sysproxy" => rest.Skip(1).ToList(),
            _ => [],
        };
        if (extra.Count > 0)
        {
            Console.Error.WriteLine($"unexpected argument: {extra[0]} (pnr guard {action}{(action == "status" ? " [--live]" : "")})");
            return 1;
        }

        // validate the action shape before LoadConfig: bad input must not create a missing config
        switch (action)
        {
            case "status":
                break;
            case "settings" or "wsl":
                if (rest.FirstOrDefault() is not ("sync" or "off"))
                {
                    Console.Error.WriteLine($"unknown action: pnr guard {action} sync|off");
                    return 1;
                }

                break;
            case "ban" or "policy" or "sysproxy":
                if (rest.FirstOrDefault() is not ("on" or "off"))
                {
                    Console.Error.WriteLine($"unknown action: pnr guard {action} on|off");
                    return 1;
                }

                break;
            default:
                Console.Error.WriteLine($"unknown action: {action} (status [--live] | ban on|off | policy on|off | settings sync|off | wsl sync|off | sysproxy on|off)");
                return 1;
        }

        var config = LoadConfig();
        await using var runtime = ProxyRuntime.FromConfig(config, profile: _profile);

        switch (action)
        {
            case "status":
                var live = rest.Contains("--live");
                var snapshot = await runtime.Guard.GetStatusAsync(Interrupt.Token);
                foreach (var item in snapshot.Items.Where(item => item.Kind != GuardKind.SystemProxy))
                {
                    Console.WriteLine($"{Name(item.Kind),-15} {State(item.State)}  {item.Detail}");
                }

                Console.WriteLine($"{"sysproxy",-15} {State(snapshot[GuardKind.SystemProxy].State)}  {snapshot[GuardKind.SystemProxy].Detail}");
                if (!live)
                {
                    return 0;
                }

                Console.WriteLine();
                var checks = await runtime.Guard.LiveChecksAsync(Interrupt.Token);
                Console.WriteLine(checks.DnsDetail);
                Console.WriteLine(checks.DirectDetail);
                Console.WriteLine(checks.ProxiedDetail);
                // the verdict follows the ban's own state: with the ban on, 0 only when the DNS layer is
                // proven blocked and the direct probe found no open path (an unestablished verdict —
                // offline, no probes — is not "blocked"); with the ban intentionally off there is
                // nothing to hold against the probes
                return snapshot[GuardKind.LocalBan].State != GuardState.On || BanHolds(checks) ? 0 : 1;

            case "ban":
                var banOn = rest.FirstOrDefault() == "on";
                var ban = await ElevatedAsync(() => runtime.Guard.BanAsync(banOn, Interrupt.Token));
                Console.WriteLine(ban.Detail);
                Console.WriteLine(ban.Live.DnsDetail);
                Console.WriteLine(ban.Live.DirectDetail);
                Console.WriteLine(ban.Live.ProxiedDetail);
                // switching it on must leave the direct path closed, and the probes say whether it did
                return banOn && !BanHolds(ban.Live) ? 1 : 0;

            case "policy":
                var policyOn = rest.FirstOrDefault() == "on";
                Console.WriteLine(await ElevatedAsync(() => runtime.Guard.PolicyAsync(policyOn, Interrupt.Token)));
                return 0;

            case "settings":
                if (rest.FirstOrDefault() == "off")
                {
                    return PrintSettingsRemoval(await runtime.Guard.RemoveSettingsAsync(CancellationToken.None));
                }

                var settings = await runtime.Guard.SyncSettingsAsync(CancellationToken.None);
                if (settings.ClaudeSkipped)
                {
                    Console.WriteLine("settings.json: skipped (claude.enabled=false)");
                }
                else if (settings.ClaudeError is not null)
                {
                    Console.Error.WriteLine($"settings.json: FAILED: {settings.ClaudeError}");
                }
                else
                {
                    Console.WriteLine(settings.Written
                        ? $"settings.json: written — proxy {settings.ProxyUrl}, NO_PROXY, privacy and attribution keys (backup: {settings.BackupPath ?? "none"})"
                        : $"settings.json: already up to date (proxy {settings.ProxyUrl})");
                }

                if (settings.CodexSkipped)
                {
                    Console.WriteLine("the Codex layer: skipped (codex.enabled=false)");
                }
                else if (settings.CodexError is not null)
                {
                    Console.Error.WriteLine($"the Codex layer: FAILED: {settings.CodexError}");
                }
                else
                {
                    Console.WriteLine(settings.CodexWritten
                        ? $"config.toml: respect_system_proxy = false, the network_proxy block and the privacy switches written (backup: {settings.CodexBackupPath ?? "none"})"
                        : "config.toml: respect_system_proxy = false, the network_proxy block and the privacy switches already in place");
                    Console.WriteLine(settings.CodexEnvWritten
                        ? $".env: proxy env written to {settings.CodexEnvPath} (backup: {settings.CodexEnvBackupPath ?? "none"}) — the file the Codex core loads itself"
                        : $".env: proxy env already in place ({settings.CodexEnvPath})");
                }

                return settings.ClaudeError is null && settings.CodexError is null ? 0 : 1;

            case "wsl":
                if (rest.FirstOrDefault() == "off")
                {
                    return PrintWslRemoval(await runtime.Guard.RemoveWslAsync(Interrupt.Token));
                }

                var wsl = await runtime.Guard.SyncWslAsync(Interrupt.Token);
                if (wsl.LayerDisabled)
                {
                    Console.WriteLine($"wsl sync skipped: {wsl.Reason}");
                    return 0;
                }

                foreach (var distro in wsl.Distros)
                {
                    if (distro.Failed)
                    {
                        Console.Error.WriteLine($"{distro.Distro}: {distro.Reason}");
                        continue;
                    }

                    if (distro.Skipped)
                    {
                        Console.WriteLine($"{distro.Distro}: skipped ({distro.Reason})");
                        continue;
                    }

                    var written = new List<string>();
                    if (distro.SettingsWritten)
                    {
                        written.Add("settings.json");
                    }

                    if (distro.ScriptWritten)
                    {
                        written.Add("startup script");
                    }

                    if (distro.BootRunnerWritten || distro.UserCommandWritten)
                    {
                        written.Add("boot layer");
                    }

                    if (distro.WslConfWritten)
                    {
                        written.Add("/etc/wsl.conf");
                    }

                    if (distro.ProxyEnvWritten)
                    {
                        written.Add("codex env");
                    }

                    if (distro.CodexConfigWritten)
                    {
                        written.Add("codex config");
                    }

                    Console.WriteLine(written.Count > 0
                        ? $"{distro.Distro}: proxy {distro.ProxyUrl}, written: {string.Join(", ", written)}"
                        : $"{distro.Distro}: proxy {distro.ProxyUrl}, already up to date");
                    if (distro.ClaudeDirChowned)
                    {
                        Console.WriteLine($"{distro.Distro}: ~/.claude belonged to root, handed back to the user");
                    }
                }

                return wsl.Distros.Any(d => d.Failed) ? 1 : 0;

            case "sysproxy":
                var sysOn = rest.FirstOrDefault() == "on";
                Console.WriteLine(await runtime.Guard.SetSystemProxyAsync(sysOn, CancellationToken.None));
                return 0;

            default:
                throw new UnreachableException($"guard action not validated: {action}");
        }

        // the elevated helper, once started, finishes on its own: cancelling only stops the wait
        static async Task<T> ElevatedAsync<T>(Func<Task<T>> operation)
        {
            try
            {
                return await operation();
            }
            catch (OperationCanceledException) when (Interrupt.IsCancellationRequested)
            {
                Console.Error.WriteLine("the change may still have been applied — check with: pnr guard status");
                throw;
            }
        }

        static int PrintSettingsRemoval(SettingsSyncResult result)
        {
            static void Line(string file, bool removed, string? backup) =>
                Console.WriteLine(removed
                    ? $"{file}: proxy entries removed (backup: {backup ?? "none"})"
                    : $"{file}: no proxy entries of this application");

            if (result.ClaudeSkipped)
            {
                Console.WriteLine("settings.json: skipped (claude.enabled=false)");
            }
            else if (result.ClaudeError is not null)
            {
                Console.Error.WriteLine($"settings.json: FAILED: {result.ClaudeError}");
            }
            else
            {
                Line("settings.json", result.Written, result.BackupPath);
            }

            if (result.CodexSkipped)
            {
                Console.WriteLine("the Codex layer: skipped (codex.enabled=false)");
            }
            else if (result.CodexError is not null)
            {
                Console.Error.WriteLine($"the Codex layer: FAILED: {result.CodexError}");
            }
            else
            {
                Line("config.toml", result.CodexWritten, result.CodexBackupPath);
                Line(".env", result.CodexEnvWritten, result.CodexEnvBackupPath);
            }

            return result.ClaudeError is null && result.CodexError is null ? 0 : 1;
        }

        static int PrintWslRemoval(WslRemoveResult result)
        {
            if (result.SkippedReason is not null)
            {
                Console.WriteLine($"wsl off skipped: {result.SkippedReason}");
                return 0;
            }

            foreach (var distro in result.Distros)
            {
                if (distro.Failed)
                {
                    Console.Error.WriteLine($"{distro.Distro}: {distro.Reason}");
                    continue;
                }

                Console.WriteLine(distro.Skipped
                    ? $"{distro.Distro}: skipped ({distro.Reason})"
                    : distro.Removed.Count > 0
                        ? $"{distro.Distro}: removed: {string.Join(", ", distro.Removed)}"
                        : $"{distro.Distro}: nothing of this application found");
                foreach (var note in distro.Notes)
                {
                    Console.WriteLine($"{distro.Distro}: {note}");
                }
            }

            // a skipped or a partly left distro still has a way to the proxy
            return result.Distros.Any(d => d.Failed || d.Skipped) ? 1 : 0;
        }

        static string Name(GuardKind kind) => kind switch
        {
            GuardKind.LocalBan => "local ban",
            GuardKind.EgressPolicy => "egress policy",
            GuardKind.ClaudeSettings => "settings.json",
            GuardKind.CodexSettings => "codex config",
            GuardKind.WslConfig => "wsl config",
            GuardKind.SystemProxy => "sysproxy",
            _ => kind.ToString().ToLowerInvariant(),
        };

        static string State(GuardState state) => state switch
        {
            GuardState.On => "on     ",
            GuardState.Off => "off    ",
            GuardState.Partial => "partial",
            _ => "unknown",
        };
    }

    /// <summary>True when the live probes show the ban working: DNS proven blocked and no open direct path.</summary>
    private static bool BanHolds(BanLiveChecks checks) => checks.DnsBlocked == true && checks.DirectBlocked != false;
}
