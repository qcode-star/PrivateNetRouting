using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Guard;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Watchdog;

namespace PrivateNetRouting.Tests;

public partial class GuardTests
{
    // ----- NRPT/firewall PowerShell scripts -----

    [Fact]
    public void NrptScriptCoversBothFormsAndEscapesQuotes()
    {
        var config = new AppConfig();
        config.Guard.NrptRuleName = "ai'direct";
        config.Claude.BanTrees = ["claude.ai"];
        config.Codex.BanTrees = ["openai.com"];
        var ops = new PowerShellBanSystemOps(config, new StubPowerShell());

        var script = ops.BuildNrptScript(apply: true);
        Assert.StartsWith("$ErrorActionPreference = 'Stop'", script); // a failing statement must not be masked by a succeeding last one
        Assert.Contains("Remove-DnsClientNrptRule", script); // idempotence: remove first
        Assert.Contains("-Namespace @('claude.ai','.claude.ai','openai.com','.openai.com')", script);
        Assert.Contains("-NameServers @('127.0.0.1')", script);
        Assert.Contains("-DisplayName 'ai''direct'", script);
        var remove = ops.BuildNrptScript(apply: false);
        Assert.StartsWith("$ErrorActionPreference = 'Stop'", remove);
        Assert.DoesNotContain("Add-DnsClientNrptRule", remove);
    }

    [Fact]
    public void BanScriptsEscapeTypographicSingleQuotes()
    {
        var config = new AppConfig();
        config.Guard.NrptRuleName = "ai\u2019direct";
        config.Guard.NrptComment = "it\u2019s";
        config.Guard.FirewallGroup = "grp\u2019x";
        config.Claude.BanTrees = ["claude.ai"];
        config.Claude.FirewallSubnets = ["192.0.2.0/24"];
        var ops = new PowerShellBanSystemOps(config, new StubPowerShell());

        var nrpt = ops.BuildNrptScript(apply: true);
        Assert.Contains("-DisplayName 'ai\u2019\u2019direct'", nrpt);
        Assert.Contains("-Comment 'it\u2019\u2019s'", nrpt);

        var firewall = ops.BuildFirewallScript(apply: true);
        Assert.Contains("-DisplayName 'ai\u2019\u2019direct: IPv4' -Group 'grp\u2019\u2019x'", firewall);
        var remove = ops.BuildFirewallScript(apply: false);
        Assert.Contains("-Group 'grp\u2019\u2019x'", remove);
    }

    [Fact]
    public void FirewallScriptSplitsFamiliesAndUsesGroup()
    {
        var config = new AppConfig();
        config.Claude.FirewallSubnets = ["160.79.104.0/21", "2607:6bc0::/48", "2607:6bc0:11::/48"];
        var ops = new PowerShellBanSystemOps(config, new StubPowerShell());

        var script = ops.BuildFirewallScript(apply: true);
        Assert.StartsWith("$ErrorActionPreference = 'Stop'", script); // a failing IPv4 rule must not be masked by a succeeding IPv6 one
        Assert.Contains("Remove-NetFirewallRule", script);
        Assert.Contains("-DisplayName 'ai-direct-ban: IPv4' -Group 'ai-direct-ban'", script);
        Assert.Contains("-RemoteAddress @('160.79.104.0/21')", script);
        Assert.Contains("-DisplayName 'ai-direct-ban: IPv6'", script);
        Assert.Contains("-RemoteAddress @('2607:6bc0::/48','2607:6bc0:11::/48')", script);
        var remove = ops.BuildFirewallScript(apply: false);
        Assert.StartsWith("$ErrorActionPreference = 'Stop'", remove);
        // the rule lookup is silent about its own failure: an unreachable firewall must fail first
        var probe = remove.IndexOf("Get-NetFirewallProfile | Out-Null", StringComparison.Ordinal);
        Assert.InRange(probe, 0, remove.IndexOf("Get-NetFirewallRule", StringComparison.Ordinal) - 1);
    }

    [Fact]
    public void LayersStateParsesSingleAndArrayJson()
    {
        var single = PowerShellBanSystemOps.ParseLayersState("""{"nrptCount":1,"ns":"claude.ai","fwCount":0,"subnets":null}""");
        Assert.Equal(1, single.NrptRules);
        Assert.Equal(["claude.ai"], single.NrptNamespaces);
        Assert.Empty(single.FirewallSubnets);

        var array = PowerShellBanSystemOps.ParseLayersState("""{"nrptCount":1,"ns":[".claude.ai","claude.ai"],"fwCount":2,"subnets":["160.79.104.0/21","2607:6bc0::/48"]}""");
        Assert.Equal(2, array.NrptNamespaces.Count);
        Assert.Equal(2, array.FirewallRules);
    }

    [Fact]
    public void LayersStateReadsTheRulesThatBlockAndTheProfilesOff()
    {
        var state = PowerShellBanSystemOps.ParseLayersState("""{"nrptCount":0,"ns":[],"fwCount":2,"subnets":[],"fwActive":1,"profilesOff":["Domain","Public"]}""");
        Assert.Equal(1, state.FirewallActiveRules);
        Assert.Equal(["Domain", "Public"], state.FirewallProfilesOff);

        // an answer without the fields: every rule counts, no profile is reported off
        var bare = PowerShellBanSystemOps.ParseLayersState("""{"nrptCount":0,"ns":[],"fwCount":2,"subnets":[]}""");
        Assert.Equal(2, bare.FirewallActiveRules);
        Assert.Empty(bare.FirewallProfilesOff);
    }

    [Fact]
    public async Task TheLayersReadAsksForTheRulesThatBlockAndTheEffectiveProfiles()
    {
        var powershell = new FakePowerShell { Output = """{"nrptCount":0,"ns":[],"fwCount":0,"subnets":[]}""" };

        await new PowerShellBanSystemOps(new AppConfig(), powershell).GetLayersStateAsync(CancellationToken.None);

        Assert.Contains("Get-NetFirewallProfile -PolicyStore ActiveStore", powershell.LastScript);
        Assert.Contains("$_.Enabled -eq 'True' -and $_.Action -eq 'Block' -and $_.Direction -eq 'Outbound'", powershell.LastScript);
        Assert.Contains("fwActive", powershell.LastScript);
        Assert.Contains("profilesOff", powershell.LastScript);
    }

    [Theory]
    [InlineData("""{"ns":[],"fwCount":0}""")] // a field missing
    [InlineData("""{"nrptCount":"one","ns":[],"fwCount":0}""")] // a field of the wrong kind
    public void AnUnexpectedLayersAnswerIsInvalidData(string json) =>
        Assert.Throws<InvalidDataException>(() => PowerShellBanSystemOps.ParseLayersState(json));

    [Fact]
    public async Task AnyFailureOfTheBanReadLeavesOnlyTheBanUnknown()
    {
        Exception[] failures =
        [
            new System.ComponentModel.Win32Exception("powershell did not start"),
            new UnauthorizedAccessException("hosts is not readable"),
            new KeyNotFoundException("nrptCount"),
        ];
        foreach (var failure in failures)
        {
            var config = new AppConfig();
            config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-ban-read-failure");
            var service = MakeService(
                config,
                new FakeEgressPolicyStore(),
                new FakeBanSystemOps { StatusError = failure },
                new FakeSystemProxyStore(),
                new FakeElevatedRunner(),
                out _);

            var snapshot = await service.GetStatusAsync(CancellationToken.None);

            Assert.Equal(GuardState.Unknown, snapshot.Ban.State);
            Assert.Contains(failure.Message, snapshot[GuardKind.LocalBan].Detail);
            // the other layers are still read: the Codex requirements are active while the Claude
            // registry value is absent, so the policy is partial, not "not set"
            Assert.Equal(GuardState.Partial, snapshot.Policy.State);
            Assert.Contains("Codex requirements up to date", snapshot[GuardKind.EgressPolicy].Detail);
        }
    }

    private sealed class StubPowerShell : IPowerShellExecutor
    {
        public Task<(int Code, string Output)> RunScriptAsync(string script, CancellationToken ct) => Task.FromResult((0, ""));
    }

    [Fact]
    public void AnEmptyBanListLeavesOnlyTheRemovalInItsScript()
    {
        var config = new AppConfig();
        config.Claude.BanTrees.Clear();
        config.Codex.BanTrees.Clear();
        config.Claude.FirewallSubnets.Clear();
        config.Codex.FirewallSubnets.Clear();
        var ops = new PowerShellBanSystemOps(config, new StubPowerShell());

        // Add-DnsClientNrptRule refuses an empty namespace list
        Assert.Equal(ops.BuildNrptScript(apply: false), ops.BuildNrptScript(apply: true));
        Assert.Equal(ops.BuildFirewallScript(apply: false), ops.BuildFirewallScript(apply: true));
    }
}
