using System.Net;
using System.Net.Sockets;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Core.Guard;

/// <summary>
/// Elevated guard commands: hosts/NRPT/firewall and the HKLM policy require administrator.
/// They run in a runas copy of the application (like the chain commands), the result is a nonce file.
/// </summary>
public static class GuardElevatedCommands
{
    public const string BanOn = "--elevated-guard-ban-on";
    public const string BanOff = "--elevated-guard-ban-off";
    public const string PolicyOn = "--elevated-guard-policy-on";
    public const string PolicyOff = "--elevated-guard-policy-off";
    // the combined action of the collapsed guards card: ban + policy in one elevation (one UAC)
    public const string AllOn = "--elevated-guard-all-on";
    public const string AllOff = "--elevated-guard-all-off";

    public static bool IsCommand(string argument) =>
        argument is BanOn or BanOff or PolicyOn or PolicyOff or AllOn or AllOff;

    /// <summary>Runs in an already elevated process (App or pnr); returns the exit code.</summary>
    public static int Execute(string command, string resultFile, string? configPath = null, IReadOnlyList<string>? profileEnvironment = null) =>
        ElevatedHelperHost.Execute(
            command,
            resultFile,
            configPath,
            profileEnvironment,
            "guard-elevated.log",
            // the config is writable by any process of the user; what runs and is overwritten as
            // administrator is pinned to the system locations instead of read from it
            PinSystemLocations,
            (config, log) =>
            {
                var powershell = new PowerShellRunner(config.PowerShellPath);
                var registryPolicy = new RegistryEgressPolicyStore();
                var codexRequirements = new FileCodexRequirementsStore(config.Codex.RequirementsPath);
                return command switch
                {
                    BanOn => ApplyBanLayers(config, log, new PowerShellBanSystemOps(config, powershell), enable: true),
                    BanOff => ApplyBanLayers(config, log, new PowerShellBanSystemOps(config, powershell), enable: false),
                    PolicyOn => ApplyPolicy(config, registryPolicy, codexRequirements, enable: true),
                    PolicyOff => ApplyPolicy(config, registryPolicy, codexRequirements, enable: false),
                    AllOn => ApplyAll(config, log, new PowerShellBanSystemOps(config, powershell), registryPolicy, codexRequirements, enable: true),
                    AllOff => ApplyAll(config, log, new PowerShellBanSystemOps(config, powershell), registryPolicy, codexRequirements, enable: false),
                    _ => $"unknown command: {command}",
                };
            });

    /// <summary>Overrides the config's PowerShell and hosts file with the system ones (logged when they differed).</summary>
    internal static void PinSystemLocations(AppConfig config, FileLog log)
    {
        var powershell = ElevatedHelperTrust.SystemPowerShell();
        if (!string.Equals(Path.GetFullPath(config.PowerShellPath), powershell, StringComparison.OrdinalIgnoreCase))
        {
            log.Warn($"elevated helper: powerShellPath '{config.PowerShellPath}' ignored, using the system PowerShell");
        }

        var hosts = ElevatedHelperTrust.SystemHostsFile();
        if (!string.Equals(Path.GetFullPath(config.Guard.HostsFile), hosts, StringComparison.OrdinalIgnoreCase))
        {
            log.Warn($"elevated helper: guard.hostsFile '{config.Guard.HostsFile}' ignored, using the system hosts file");
        }

        var codexRequirements = ElevatedHelperTrust.SystemCodexRequirementsFile();
        if (!string.Equals(Path.GetFullPath(config.Codex.RequirementsPath), codexRequirements, StringComparison.OrdinalIgnoreCase))
        {
            log.Warn($"elevated helper: codex.requirementsPath '{config.Codex.RequirementsPath}' ignored, using the system requirements file");
        }

        config.PowerShellPath = powershell;
        config.Guard.HostsFile = hosts;
        config.Codex.RequirementsPath = codexRequirements;
    }

    /// <summary>
    /// Three layers of the ban: the hosts block is rebuilt from the union of the app lists,
    /// the NRPT rule and the firewall group are removed and re-created (idempotent), the DNS cache is
    /// flushed. After applying, the live probes are a diagnostic: a probe that still resolves or
    /// gets no resolver answer is logged as a warning, while the applied layers stay in place.
    /// </summary>
    internal static string ApplyBanLayers(AppConfig config, FileLog log, IBanSystemOps ops, bool enable)
    {
        var guard = config.Guard;
        if (enable)
        {
            HostsFileBlock.Apply(guard.HostsFile, guard.HostsBeginMarker, guard.HostsEndMarker, guard.HostsComment, config.BanHosts);
            ops.ApplyNrptAsync(CancellationToken.None).GetAwaiter().GetResult();
            ops.ApplyFirewallAsync(CancellationToken.None).GetAwaiter().GetResult();
            FlushTolerantly(ops, log);
            var probes = guard.BanProbes.Distinct(StringComparer.OrdinalIgnoreCase);
            var blocked = probes.ToDictionary(probe => probe, probe => ProbeBlocked(probe));
            if (blocked.Any(pair => pair.Value == false))
            {
                var offenders = string.Join(", ", blocked.Where(pair => pair.Value == false).Select(pair => pair.Key));
                log.Warn($"elevated ban: probes still resolve ({offenders}) — subtrees are not closed");
            }

            if (blocked.Any(pair => pair.Value is null))
            {
                var unknown = string.Join(", ", blocked.Where(pair => pair.Value is null).Select(pair => pair.Key));
                log.Warn($"elevated ban: the resolver gave no answer for {unknown} — the block is not established");
            }

            var probeDetail = blocked.Count == 0
                ? "probes skipped (guard.banProbes is empty)"
                : "probes " + string.Join(", ", blocked.Select(pair => $"{pair.Key} {ProbeVerdict(pair.Value)}"));
            return $"hosts {config.BanHosts.Count} names, NRPT rule on {config.BanTrees.Count * 2} namespaces, "
                + $"firewall {config.FirewallSubnets.Count} subnets; {probeDetail}";
        }
        else
        {
            // every layer is removed independently: a hosts file the block cannot be cut out of (a
            // begin marker without its end) or a failing NRPT/firewall cmdlet must not keep the
            // other layers in place — they are removed anyway and the failures are reported afterwards
            var removed = new List<string>();
            var failures = new List<(string Layer, Exception Error)>();
            RemoveLayer("hosts block", () => HostsFileBlock.Remove(guard.HostsFile, guard.HostsBeginMarker, guard.HostsEndMarker));
            RemoveLayer("NRPT rule", () => ops.RemoveNrptAsync(CancellationToken.None).GetAwaiter().GetResult());
            RemoveLayer("firewall rules", () => ops.RemoveFirewallAsync(CancellationToken.None).GetAwaiter().GetResult());
            FlushTolerantly(ops, log);
            if (failures.Count > 0)
            {
                var done = removed.Count > 0 ? string.Join(" and ", removed) + " removed" : "nothing removed";
                var left = string.Join("; ", failures.Select(failure => $"the {failure.Layer} was NOT removed: {failure.Error.Message}"));
                throw new BanPartiallyRemovedException($"{done}; {left}", failures[0].Error);
            }

            void RemoveLayer(string layer, Action remove)
            {
                try
                {
                    remove();
                    removed.Add(layer);
                }
                catch (Exception ex)
                {
                    failures.Add((layer, ex));
                    log.Error($"elevated ban off: {layer} left in place: {ex.Message}");
                }
            }

            return "ban removed: hosts block, NRPT rule, firewall rules; DNS cache flushed";
        }
    }

    /// <summary>The ban removal reached every layer it could, but at least one of them stayed in place.</summary>
    internal sealed class BanPartiallyRemovedException(string message, Exception inner) : IOException(message, inner);

    /// <summary>
    /// The DNS cache flush is the last, cosmetic step: its failure must not report the whole
    /// operation failed after every layer was applied — a warning is enough.
    /// </summary>
    private static void FlushTolerantly(IBanSystemOps ops, FileLog log)
    {
        try
        {
            ops.FlushDnsCacheAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            log.Warn($"elevated ban: the DNS cache flush failed (the layers are applied): {ex.Message}");
        }
    }

    /// <summary>
    /// The combined action of the collapsed guards card: the three ban layers and the managed
    /// policy in one elevation — "enable/disable all" costs one UAC prompt. On disable a ban
    /// layer that could not be removed does not keep the policy: it is removed too, and the
    /// failure is reported after it.
    /// </summary>
    internal static string ApplyAll(
        AppConfig config,
        FileLog log,
        IBanSystemOps ops,
        IEgressPolicyStore policy,
        ICodexRequirementsStore codexRequirements,
        bool enable)
    {
        string ban;
        try
        {
            ban = ApplyBanLayers(config, log, ops, enable);
        }
        catch (BanPartiallyRemovedException ex) when (!enable)
        {
            var removed = PolicyPart(config, policy, codexRequirements, enable);
            throw new BanPartiallyRemovedException($"{removed}; {ex.Message}", ex.InnerException ?? ex);
        }
        catch (Exception ex) when (enable)
        {
            // a failing ban does not leave the applications without their proxy policy
            string applied;
            try
            {
                applied = PolicyPart(config, policy, codexRequirements, enable);
            }
            catch (Exception policyError)
            {
                throw new IOException($"the ban was NOT applied: {ex.Message}; the policy failed too: {policyError.Message}", ex);
            }

            throw new IOException($"{applied}; the ban was NOT applied: {ex.Message}", ex);
        }

        return $"{ban}; {PolicyPart(config, policy, codexRequirements, enable)}";
    }

    /// <summary>
    /// The policy half of the combined action: a profile that does not manage the machine-wide
    /// value skips it (the other profile owns it) instead of failing the whole action.
    /// </summary>
    private static string PolicyPart(
        AppConfig config,
        IEgressPolicyStore policy,
        ICodexRequirementsStore codexRequirements,
        bool enable) =>
        config.Guard.ManagePolicy
            ? ApplyPolicy(config, policy, codexRequirements, enable)
            : "policy skipped (guard.managePolicy=false)";

    internal static string ApplyPolicy(
        AppConfig config,
        IEgressPolicyStore policy,
        ICodexRequirementsStore codexRequirements,
        bool enable)
    {
        if (!config.Guard.ManagePolicy)
        {
            // defense in depth: the explicit policy commands never touch a value another profile owns
            throw new InvalidOperationException(GuardText.PolicyNotManagedError);
        }

        // the halves are independent: a failure of one application's policy does not skip the other's
        var parts = new List<string>();
        var failed = false;
        void Half(string app, Action half)
        {
            try
            {
                half();
            }
            catch (Exception ex)
            {
                failed = true;
                parts.Add($"{app} FAILED: {ex.Message}");
            }
        }

        if (config.Claude.Enabled)
        {
            Half("claude policy", () =>
            {
                if (enable)
                {
                    var url = ClaudeEnvValues.WindowsProxyUrl(config);
                    policy.Apply(url);
                    parts.Add($"egressProxyUrl={url}, disableWslSessions=0, disableAutoUpdates=1");
                }
                else
                {
                    policy.Remove();
                    parts.Add("egressProxyUrl, disableWslSessions and disableAutoUpdates removed");
                }
            });
        }
        else
        {
            parts.Add("claude policy skipped (claude.enabled=false)");
        }

        if (config.Codex.Enabled)
        {
            Half("codex requirements", () =>
            {
                if (enable)
                {
                    codexRequirements.Apply();
                    parts.Add("codex requirements: in_app_updates=false, daemon_updates=false, feedback.enabled=false, check_for_update_on_startup=false");
                }
                else
                {
                    codexRequirements.Remove();
                    parts.Add("codex requirements keys removed");
                }
            });
        }
        else
        {
            parts.Add("codex requirements skipped (codex.enabled=false)");
        }

        var line = string.Join("; ", parts);
        return failed ? throw new IOException(line) : line;
    }

    private static string ProbeVerdict(bool? blocked) => blocked switch
    {
        true => "does not resolve",
        false => "STILL RESOLVES",
        null => "not established (the resolver gave no answer)",
    };

    /// <summary>
    /// Whether the probe name is blocked right now (system resolver: hosts + NRPT): true — the
    /// name does not resolve, false — it resolves, null — not established: the resolver timed out
    /// (5 s) or failed otherwise, which proves nothing about the block (as GuardService's live probe).
    /// </summary>
    internal static bool? ProbeBlocked(string probeName) =>
        ProbeBlocked(probeName, name => Dns.GetHostAddresses(name), TimeSpan.FromSeconds(5));

    internal static bool? ProbeBlocked(string probeName, Func<string, IPAddress[]> resolve, TimeSpan timeout)
    {
        var resolved = Task.Run(() => resolve(probeName));
        try
        {
            if (!resolved.Wait(timeout))
            {
                return null;
            }

            return resolved.Result.Length == 0;
        }
        catch (AggregateException ex) when (ex.InnerException is SocketException socket)
        {
            return socket.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData ? true : null;
        }
        catch (AggregateException ex) when (ex.InnerException is ArgumentException)
        {
            // an invalid probe name proves nothing about the block instead of failing the layer
            return null;
        }
    }
}
