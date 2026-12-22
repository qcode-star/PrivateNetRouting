using System.Text.Json;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Core.Guard;

public sealed record BanLayersState(int NrptRules, IReadOnlyList<string> NrptNamespaces, int FirewallRules, IReadOnlyList<string> FirewallSubnets)
{
    public static readonly BanLayersState Empty = new(0, [], 0, []);

    private readonly int? _firewallActiveRules;

    /// <summary>Rules that really block (enabled, outbound, Block); not reported — all of them.</summary>
    public int FirewallActiveRules
    {
        get => _firewallActiveRules ?? FirewallRules;
        init => _firewallActiveRules = value;
    }

    /// <summary>Firewall profiles switched off: no rule does anything there.</summary>
    public IReadOnlyList<string> FirewallProfilesOff { get; init; } = [];
}

/// <summary>
/// System layers of the ban: NRPT (one rule covering all subtrees at once, servers 127.0.0.1 —
/// nobody listens on localhost:53, so subtree names are never resolved) and firewall
/// (outbound Block by subnet). Managed via DnsClient/NetSecurity cmdlets;
/// writing requires administrator rights (elevated helper), reading does not.
/// </summary>
public interface IBanSystemOps
{
    Task<BanLayersState> GetLayersStateAsync(CancellationToken ct);

    Task ApplyNrptAsync(CancellationToken ct);

    Task RemoveNrptAsync(CancellationToken ct);

    Task ApplyFirewallAsync(CancellationToken ct);

    Task RemoveFirewallAsync(CancellationToken ct);

    Task FlushDnsCacheAsync(CancellationToken ct);
}

public sealed class PowerShellBanSystemOps(AppConfig config, IPowerShellExecutor powershell) : IBanSystemOps
{
    public async Task<BanLayersState> GetLayersStateAsync(CancellationToken ct)
    {
        var name = ShellQuoting.PowerShellSingleQuote(config.Guard.NrptRuleName);
        var group = ShellQuoting.PowerShellSingleQuote(config.Guard.FirewallGroup);
        var (code, output) = await powershell.RunScriptAsync($$"""
            $ErrorActionPreference = 'Stop'
            # a dead firewall/DNS service must end in a non-zero exit (the caller reads the layer as
            # unknown), not as an honest "no rules" — the profile read proves the service answers.
            # ActiveStore: the effective profiles, group policy included
            $off = @(Get-NetFirewallProfile -PolicyStore ActiveStore | Where-Object { $_.Enabled -ne 'True' } | ForEach-Object { [string]$_.Name })
            $nrpt = @(Get-DnsClientNrptRule | Where-Object { $_.DisplayName -eq {{name}} })
            $fw = @(Get-NetFirewallRule -Group {{group}} -ErrorAction SilentlyContinue)
            $ns = @($nrpt | ForEach-Object { $_.Namespace })
            $subnets = @($fw | Get-NetFirewallAddressFilter | ForEach-Object { $_.RemoteAddress })
            $active = @($fw | Where-Object { $_.Enabled -eq 'True' -and $_.Action -eq 'Block' -and $_.Direction -eq 'Outbound' })
            ConvertTo-Json -Compress -InputObject @{ nrptCount = $nrpt.Count; ns = $ns; fwCount = $fw.Count; subnets = $subnets; fwActive = $active.Count; profilesOff = $off }
            """, ct);
        ThrowIfFailed("NRPT/firewall status", code, output);
        return ParseLayersState(output);
    }

    public Task ApplyNrptAsync(CancellationToken ct) => RunAsync("NRPT apply", BuildNrptScript(apply: true), ct);

    public Task RemoveNrptAsync(CancellationToken ct) => RunAsync("NRPT remove", BuildNrptScript(apply: false), ct);

    public Task ApplyFirewallAsync(CancellationToken ct) => RunAsync("firewall apply", BuildFirewallScript(apply: true), ct);

    public Task RemoveFirewallAsync(CancellationToken ct) => RunAsync("firewall remove", BuildFirewallScript(apply: false), ct);

    public Task FlushDnsCacheAsync(CancellationToken ct) =>
        RunAsync("DNS cache flush", "Clear-DnsClientCache", ct);

    private async Task RunAsync(string what, string script, CancellationToken ct)
    {
        var (code, output) = await powershell.RunScriptAsync(script, ct);
        ThrowIfFailed(what, code, output);
    }

    /// <summary>
    /// One NRPT rule for all subtrees: apex + ".apex"; the rule is removed first — applying is
    /// idempotent. The scripts stop at the first cmdlet error: with <c>powershell -Command</c>
    /// the exit code is the last statement's success alone, so an unchecked earlier failure would
    /// be masked by a succeeding final one.
    /// </summary>
    internal string BuildNrptScript(bool apply)
    {
        var name = ShellQuoting.PowerShellSingleQuote(config.Guard.NrptRuleName);
        var remove = $"Get-DnsClientNrptRule | Where-Object {{ $_.DisplayName -eq {name} }} | Remove-DnsClientNrptRule -Force";
        if (!apply || config.BanTrees.Count == 0)
        {
            return $"$ErrorActionPreference = 'Stop'\n{remove}";
        }

        var namespaces = string.Join(",", config.BanTrees.SelectMany(t => new[] { t, "." + t }).Select(ShellQuoting.PowerShellSingleQuote));
        var comment = ShellQuoting.PowerShellSingleQuote(config.Guard.NrptComment);
        return $"""
            $ErrorActionPreference = 'Stop'
            {remove}
            Add-DnsClientNrptRule -Namespace @({namespaces}) -NameServers @('127.0.0.1') -DisplayName {name} -Comment {comment} | Out-Null
            """;
    }

    /// <summary>Outbound Block rules grouped by address family (IPv4/IPv6); the group is removed first — applying is idempotent.</summary>
    internal string BuildFirewallScript(bool apply)
    {
        var group = ShellQuoting.PowerShellSingleQuote(config.Guard.FirewallGroup);
        // "no rules in the group" is an error of the rule lookup, hence its SilentlyContinue — which
        // would hide an unreachable firewall as well, so that is asked for first
        var remove = $"Get-NetFirewallProfile | Out-Null\nGet-NetFirewallRule -Group {group} -ErrorAction SilentlyContinue | Remove-NetFirewallRule";
        if (!apply || config.FirewallSubnets.Count == 0)
        {
            return $"$ErrorActionPreference = 'Stop'\n{remove}";
        }

        var name = config.Guard.NrptRuleName;
        var rules = config.FirewallSubnets
            .GroupBy(subnet => subnet.Contains(':') ? "IPv6" : "IPv4")
            .Select(family => $"""
                New-NetFirewallRule -DisplayName {ShellQuoting.PowerShellSingleQuote($"{name}: {family.Key}")} -Group {group} -Direction Outbound -Action Block -Profile Any -RemoteAddress @({string.Join(",", family.Select(ShellQuoting.PowerShellSingleQuote))}) | Out-Null
                """);
        return $"$ErrorActionPreference = 'Stop'\n{remove}\n{string.Join("\n", rules)}";
    }

    internal static BanLayersState ParseLayersState(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var firewallRules = root.GetProperty("fwCount").GetInt32();
            return new BanLayersState(
                root.GetProperty("nrptCount").GetInt32(),
                ReadStringArray(root, "ns"),
                firewallRules,
                ReadStringArray(root, "subnets"))
            {
                FirewallActiveRules = root.TryGetProperty("fwActive", out var active) ? active.GetInt32() : firewallRules,
                FirewallProfilesOff = ReadStringArray(root, "profilesOff"),
            };
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // malformed JSON, a missing field, or a field of the wrong kind
            throw new InvalidDataException($"unexpected NRPT/firewall status output: {json}", ex);
        }
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        return element.ValueKind == JsonValueKind.Array
            ? element.EnumerateArray().Select(item => item.GetString() ?? "").Where(s => s.Length > 0).ToList()
            : [element.GetString() ?? ""];
    }

    private static void ThrowIfFailed(string what, int code, string output)
    {
        if (code != 0)
        {
            var tail = output.Length > 400 ? output[^400..] : output;
            throw new IOException($"{what} failed (exit {code}): {tail}");
        }
    }
}
