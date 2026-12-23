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
    // ----- GuardService orchestration -----

    private GuardService MakeService(
        AppConfig config,
        FakeEgressPolicyStore policy,
        FakeBanSystemOps banOps,
        ISystemProxyStore sysProxy,
        FakeElevatedRunner elevated,
        out FileLog log,
        Func<CancellationToken, Task<bool>>? chainHealth = null,
        FakeCodexRequirementsStore? codexRequirements = null,
        FakeWslRunner? wslRunner = null)
    {
        log = new FileLog(Path.Combine(_tempDir, $"guard-{Guid.NewGuid():N}.log"));
        _logs.Add(log);
        return new GuardService(
            config,
            policy,
            banOps,
            new ClaudeSettingsGuard(config),
            new CodexSettingsGuard(config),
            codexRequirements ?? new FakeCodexRequirementsStore(),
            new WslConfigGuard(config, wslRunner ?? new FakeWslRunner(), () => IPAddress.Parse("192.0.2.1")),
            sysProxy,
            elevated,
            log,
            chainHealth ?? (_ => Task.FromResult(false)));
    }

    /// <summary>Ctrl+C during the proxied check must end the command, not read as a failed check.</summary>
    [Fact]
    public async Task LiveChecksPassTheCallersCancellationOn()
    {
        var config = new AppConfig();
        config.Guard.BanProbes = [];
        using var cts = new CancellationTokenSource();
        var service = MakeService(config, new FakeEgressPolicyStore(), new FakeBanSystemOps(), new FakeSystemProxyStore(), new FakeElevatedRunner(), out _,
            chainHealth: ct =>
            {
                cts.Cancel();
                return Task.FromCanceled<bool>(ct);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.LiveChecksAsync(cts.Token));
    }

    [Fact]
    public async Task ATimedOutProxiedCheckIsAResult()
    {
        var config = new AppConfig();
        config.Guard.BanProbes = [];
        var service = MakeService(config, new FakeEgressPolicyStore(), new FakeBanSystemOps(), new FakeSystemProxyStore(), new FakeElevatedRunner(), out _,
            chainHealth: _ => throw new TaskCanceledException("timed out"));

        var checks = await service.LiveChecksAsync(CancellationToken.None);

        Assert.StartsWith("proxied check failed", checks.ProxiedDetail);
    }

    [Fact]
    public async Task StatusReadsTheDistrosWithoutWaitingForTheCoreLayers()
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-parallel");
        config.Wsl.Mode = "on";
        config.Wsl.Distros = [new WslDistroConfig { Name = "d1", User = "u1" }];
        var distrosAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wsl = new FakeWslRunner
        {
            Running = ["d1"],
            Installed = ["d1"],
            ProbeOutput = _ =>
            {
                distrosAsked.TrySetResult();
                return "SCRIPT=missing\nSETTINGS=missing\n";
            },
        };
        var banOps = new FakeBanSystemOps { StatusGate = distrosAsked.Task.WaitAsync(TimeSpan.FromSeconds(10)) };
        var service = MakeService(config, new FakeEgressPolicyStore(), banOps, new FakeSystemProxyStore(), new FakeElevatedRunner(), out _, wslRunner: wsl);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);

        Assert.NotEqual(GuardState.Unknown, snapshot.Ban.State);
    }

    [Fact]
    public async Task StatusAggregatesLayersAndPolicies()
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = "127.0.0.1:18082"; // pinned: the assertions expect the documented port
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts");
        config.Guard.BanProbes = ["probe.invalid"];
        File.WriteAllText(config.Guard.HostsFile, "127.0.0.1 localhost\r\n");
        var banOps = new FakeBanSystemOps
        {
            // what the cmdlets read back for the configured lists: the IPv4 prefixes in the mask form
            Layers = new BanLayersState(1, AppliedNamespaces(config), 2, ["160.79.104.0/255.255.248.0", "153.61.224.0/255.255.252.0", "2607:6bc0::/48", "2607:6bc0:11::/48"]),
        };
        HostsFileBlock.Apply(config.Guard.HostsFile, config.Guard.HostsBeginMarker, config.Guard.HostsEndMarker, config.Guard.HostsComment, config.BanHosts);
        var service = MakeService(
            config,
            new FakeEgressPolicyStore { Values = new EgressPolicyValues(true, "http://127.0.0.1:18082", 0, 1) },
            banOps,
            new FakeSystemProxyStore { Status = new SystemProxyStatus(true, "127.0.0.1:18082", "localhost") { Ours = true } },
            new FakeElevatedRunner(),
            out _);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GuardState.On, snapshot.Ban.State);
        Assert.Equal(config.BanHosts.Count, snapshot.Ban.HostsEntries);
        Assert.True(snapshot.Ban.HostsCurrent);
        Assert.Equal(GuardState.On, snapshot.Policy.State);
        Assert.Equal(GuardState.On, snapshot[GuardKind.SystemProxy].State);
        Assert.Contains($"NRPT: 1 rule(s) on {config.BanTrees.Count * 2} namespaces;", snapshot[GuardKind.LocalBan].Detail);
        Assert.DoesNotContain("stale", snapshot[GuardKind.LocalBan].Detail);
        Assert.Contains("egressProxyUrl=http://127.0.0.1:18082", snapshot[GuardKind.EgressPolicy].Detail);
        Assert.Contains("disableAutoUpdates=1", snapshot[GuardKind.EgressPolicy].Detail);
    }

    /// <summary>The NRPT namespaces the apply writes for the configured subtrees.</summary>
    private static List<string> AppliedNamespaces(AppConfig config) =>
        config.BanTrees.SelectMany(t => new[] { t, "." + t }).ToList();

    [Theory]
    [InlineData(1, GuardState.Partial)]
    [InlineData(0, GuardState.Partial)]
    [InlineData(2, GuardState.On)]
    public async Task ABanWithFirewallRulesThatDoNotBlockIsPartial(int active, GuardState expected)
    {
        var (service, _) = AppliedBan(layers => layers with { FirewallActiveRules = active });

        var snapshot = await service.GetStatusAsync(CancellationToken.None);

        Assert.Equal(expected, snapshot.Ban.State);
        Assert.Equal(2 - active, snapshot.Ban.FirewallInactiveRules);
        Assert.Equal(active < 2, snapshot[GuardKind.LocalBan].Detail.Contains($"{2 - active} firewall rule(s) not blocking"));
    }

    [Fact]
    public async Task ADisabledFirewallProfileIsAWarningNotAState()
    {
        var (service, _) = AppliedBan(layers => layers with { FirewallProfilesOff = ["Public"] });

        var snapshot = await service.GetStatusAsync(CancellationToken.None);

        Assert.Equal(GuardState.On, snapshot.Ban.State);
        Assert.Equal(["Public"], snapshot.Ban.FirewallProfilesOff);
        Assert.Contains("WARNING: Windows Firewall profile(s) off: Public", snapshot[GuardKind.LocalBan].Detail);
    }

    /// <summary>A service over a fully applied ban, its layers changed by <paramref name="change"/>.</summary>
    private (GuardService Service, AppConfig Config) AppliedBan(Func<BanLayersState, BanLayersState> change)
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-applied");
        File.WriteAllText(config.Guard.HostsFile, "127.0.0.1 localhost" + Environment.NewLine);
        HostsFileBlock.Apply(config.Guard.HostsFile, config.Guard.HostsBeginMarker, config.Guard.HostsEndMarker, config.Guard.HostsComment, config.BanHosts);
        var subnets = new List<string> { "160.79.104.0/255.255.248.0", "153.61.224.0/255.255.252.0", "2607:6bc0::/48", "2607:6bc0:11::/48" };
        var banOps = new FakeBanSystemOps { Layers = change(new BanLayersState(1, AppliedNamespaces(config), 2, subnets)) };
        return (MakeService(config, new FakeEgressPolicyStore(), banOps, new FakeSystemProxyStore(), new FakeElevatedRunner(), out _), config);
    }

    [Fact]
    public async Task ABanLaggingBehindTheConfigIsPartialNotOn()
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-stale-layers");
        File.WriteAllText(config.Guard.HostsFile, "127.0.0.1 localhost" + Environment.NewLine);
        HostsFileBlock.Apply(config.Guard.HostsFile, config.Guard.HostsBeginMarker, config.Guard.HostsEndMarker, config.Guard.HostsComment, config.BanHosts);
        var subnets = new List<string> { "160.79.104.0/255.255.248.0", "153.61.224.0/255.255.252.0", "2607:6bc0::/48", "2607:6bc0:11::/48" };
        var banOps = new FakeBanSystemOps { Layers = new BanLayersState(1, AppliedNamespaces(config), 2, subnets) };
        var service = MakeService(config, new FakeEgressPolicyStore(), banOps, new FakeSystemProxyStore(), new FakeElevatedRunner(), out _);
        Assert.Equal(GuardState.On, (await service.GetStatusAsync(CancellationToken.None)).Ban.State);

        // a subtree added to the config since the ban was applied
        config.Claude.BanTrees.Add("added.example");
        var snapshot = await service.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GuardState.Partial, snapshot.Ban.State);
        Assert.False(snapshot.Ban.NrptCurrent);
        Assert.True(snapshot.Ban.Stale);
        Assert.Contains("namespaces (stale list)", snapshot[GuardKind.LocalBan].Detail);

        // a subnet added to the config
        config.Claude.BanTrees.Remove("added.example");
        config.Claude.FirewallSubnets.Add("198.51.100.0/24");
        snapshot = await service.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GuardState.Partial, snapshot.Ban.State);
        Assert.False(snapshot.Ban.FirewallCurrent);

        // a hosts name added to the config
        config.Claude.FirewallSubnets.Remove("198.51.100.0/24");
        config.Claude.BanHosts.Add("added.example");
        snapshot = await service.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GuardState.Partial, snapshot.Ban.State);
        Assert.False(snapshot.Ban.HostsCurrent);
    }

    [Theory]
    [InlineData("160.79.104.0/255.255.248.0", "160.79.104.0/21")]
    [InlineData("192.0.2.7", "192.0.2.7/32")]
    [InlineData("2001:0db8:0000::/48", "2001:db8::/48")]
    [InlineData("LocalSubnet", "LocalSubnet")]
    public void FirewallSubnetsCompareAcrossSpellings(string applied, string expected) =>
        Assert.Equal(BanLayersMatch.NormalizeSubnet(expected), BanLayersMatch.NormalizeSubnet(applied));

    [Fact]
    public async Task AMalformedSettingsFileIsReportedAsUnknownNotAFailure()
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = "127.0.0.1:18082";
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-malformed");
        config.Claude.SettingsPath = Path.Combine(_tempDir, "settings.json");
        File.WriteAllText(config.Claude.SettingsPath, "[]"); // valid JSON, not an object (Q-02)
        var service = MakeService(
            config,
            new FakeEgressPolicyStore(),
            new FakeBanSystemOps(),
            new FakeSystemProxyStore(),
            new FakeElevatedRunner(),
            out _);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);

        Assert.Equal(GuardState.Unknown, snapshot.Settings.State);
        Assert.Equal(GuardState.Unknown, snapshot[GuardKind.ClaudeSettings].State);
        Assert.Contains("not a JSON object", snapshot.Settings.Detail);
    }

    [Fact]
    public async Task ABrokenBanLayerOutputIsReportedAsUnknown()
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = "127.0.0.1:18082";
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-broken-ban");
        var service = MakeService(
            config,
            new FakeEgressPolicyStore(),
            new FakeBanSystemOps
            {
                StatusError = new InvalidDataException("unexpected NRPT/firewall status output"),
            },
            new FakeSystemProxyStore(),
            new FakeElevatedRunner(),
            out _);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);

        Assert.Equal(GuardState.Unknown, snapshot.Ban.State);
        Assert.Contains("unexpected NRPT/firewall status output", snapshot[GuardKind.LocalBan].Detail);
    }

    [Fact]
    public async Task SettingsSyncIsolatesTheFailingApplication()
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = "127.0.0.1:18082";
        config.Claude.SettingsPath = Path.Combine(_tempDir, "settings-dir"); // a directory: the write throws
        Directory.CreateDirectory(config.Claude.SettingsPath);
        config.Codex.SettingsPath = Path.Combine(_tempDir, $"codex-{Guid.NewGuid():N}.toml");
        config.Codex.EnvPath = Path.Combine(_tempDir, $"codex-{Guid.NewGuid():N}.env");
        var service = MakeService(
            config,
            new FakeEgressPolicyStore(),
            new FakeBanSystemOps(),
            new FakeSystemProxyStore(),
            new FakeElevatedRunner(),
            out _);

        var result = await service.SyncSettingsAsync(CancellationToken.None);

        Assert.NotNull(result.ClaudeError); // the Claude write failed...
        Assert.True(result.CodexWritten); // ...and the Codex files were still written
        Assert.Null(result.CodexError);
    }

    [Fact]
    public async Task SettingsSyncAndStatusSkipAnApplicationOffInTheConfig()
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = "127.0.0.1:18082";
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-app-off");
        config.Claude.SettingsPath = Path.Combine(_tempDir, $"claude-{Guid.NewGuid():N}.json");
        config.Codex.Enabled = false;
        config.Codex.SettingsPath = Path.Combine(_tempDir, $"codex-{Guid.NewGuid():N}.toml");
        config.Codex.EnvPath = Path.Combine(_tempDir, $"codex-{Guid.NewGuid():N}.env");
        var service = MakeService(config, new FakeEgressPolicyStore(), new FakeBanSystemOps(), new FakeSystemProxyStore(), new FakeElevatedRunner(), out _);

        var result = await service.SyncSettingsAsync(CancellationToken.None);

        Assert.True(result.CodexSkipped);
        Assert.False(File.Exists(config.Codex.SettingsPath)); // no files created for an app that is off
        Assert.False(File.Exists(config.Codex.EnvPath));
        Assert.True(result.Written); // Claude is still synced

        var snapshot = await service.GetStatusAsync(CancellationToken.None);

        // the layer is judged by Claude alone: on, not the "partial" of a missing Codex half
        Assert.False(snapshot.CodexEnabled);
        Assert.Equal(GuardState.On, snapshot.Settings.State);
        Assert.Equal(GuardState.On, GuardAggregate.SettingsLayer(snapshot));
        Assert.Contains("codex.enabled=false", snapshot[GuardKind.CodexSettings].Detail);
    }

    [Fact]
    public async Task OneFailingLayerDoesNotTakeTheWholeSnapshotDown()
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = "127.0.0.1:18082";
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-failing-layer");
        var service = MakeService(
            config,
            new FakeEgressPolicyStore(),
            new FakeBanSystemOps(),
            new FakeSystemProxyStore { ReadError = new InvalidOperationException("registry is unreadable") },
            new FakeElevatedRunner(),
            out _);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);

        Assert.Equal(GuardState.Unknown, snapshot[GuardKind.SystemProxy].State);
        Assert.Contains("registry is unreadable", snapshot[GuardKind.SystemProxy].Detail);
        Assert.Equal(GuardState.Off, snapshot.Ban.State); // the other layers are still read
    }

    [Fact]
    public async Task StatusDetectsPartialBanAndWrongPolicy()
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = "127.0.0.1:18082"; // pinned: the assertions expect the documented port
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-empty");
        config.Guard.BanProbes = ["probe.invalid"];
        var service = MakeService(
            config,
            new FakeEgressPolicyStore { Values = new EgressPolicyValues(true, "http://10.0.0.9:1", 0, 1) },
            new FakeBanSystemOps { Layers = new BanLayersState(1, [".claude.ai"], 0, []) }, // no firewall
            new FakeSystemProxyStore(),
            new FakeElevatedRunner(),
            out _);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GuardState.Partial, snapshot.Ban.State);
        Assert.Equal(GuardState.Partial, snapshot.Policy.State);
        Assert.Contains("expected http://127.0.0.1:18082", snapshot[GuardKind.EgressPolicy].Detail);
        Assert.Equal(GuardState.Off, snapshot[GuardKind.SystemProxy].State);
    }

    [Fact]
    public async Task APolicyWithoutTheAutoUpdateSwitchIsPartialAndNamesTheLaggingValue()
    {
        // a policy written before the switch existed, or switched off by hand: the URL is right,
        // the layer is not — and the detail names the value that lags, not the URL
        var config = new AppConfig { Guard = new GuardConfig { HostsFile = Path.Combine(_tempDir, "hosts-policy-updates") } };
        var policyStore = new FakeEgressPolicyStore { Values = new EgressPolicyValues(true, ClaudeEnvValues.WindowsProxyUrl(config), 0, null) };
        var service = MakeService(config, policyStore, new FakeBanSystemOps(), new FakeSystemProxyStore(), new FakeElevatedRunner(), out _);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GuardState.Partial, snapshot.Policy.State);
        Assert.Contains("disableAutoUpdates=<none> (expected 1)", snapshot[GuardKind.EgressPolicy].Detail);

        policyStore.Values = policyStore.Values with { DisableAutoUpdates = 0 };
        snapshot = await service.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GuardState.Partial, snapshot.Policy.State);
        Assert.Contains("disableAutoUpdates=0 (expected 1)", snapshot[GuardKind.EgressPolicy].Detail);

        policyStore.Values = policyStore.Values with { DisableAutoUpdates = 1, DisableWslSessions = 1 };
        snapshot = await service.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GuardState.Partial, snapshot.Policy.State);
        Assert.Contains("disableWslSessions=1 (expected 0)", snapshot[GuardKind.EgressPolicy].Detail);

        policyStore.Values = policyStore.Values with { DisableAutoUpdates = 1, DisableWslSessions = 0 };
        snapshot = await service.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GuardState.On, snapshot.Policy.State);
        Assert.Contains("disableAutoUpdates=1", snapshot[GuardKind.EgressPolicy].Detail);
        Assert.Contains("Codex requirements up to date", snapshot[GuardKind.EgressPolicy].Detail);
    }

    /// <summary>Values left without the URL are leftovers of the layer, not its absence.</summary>
    [Theory]
    [InlineData(0, null)]
    [InlineData(null, 1)]
    public async Task APolicyLeftoverWithoutTheUrlIsPartialNotOff(int? wslSessions, int? autoUpdates)
    {
        var config = new AppConfig { Guard = new GuardConfig { HostsFile = Path.Combine(_tempDir, "hosts-policy-leftover") } };
        config.Codex.Enabled = false;
        var policyStore = new FakeEgressPolicyStore { Values = new EgressPolicyValues(true, null, wslSessions, autoUpdates) };
        var service = MakeService(config, policyStore, new FakeBanSystemOps(), new FakeSystemProxyStore(), new FakeElevatedRunner(), out _);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);

        Assert.Equal(GuardState.Partial, snapshot.Policy.State);
        Assert.Contains("egressProxyUrl=<none>", snapshot[GuardKind.EgressPolicy].Detail);
    }

    [Fact]
    public async Task APolicyWithStaleCodexRequirementsIsPartialUntilTheRequirementsAreOn()
    {
        var config = new AppConfig
        {
            Guard = new GuardConfig { HostsFile = Path.Combine(_tempDir, "hosts-policy-requirements") },
        };
        var policyStore = new FakeEgressPolicyStore { Values = new EgressPolicyValues(true, ClaudeEnvValues.WindowsProxyUrl(config), 0, 1) };
        var requirements = new FakeCodexRequirementsStore
        {
            Values = new CodexRequirementsValues(true, true, false, false, false),
        };
        var service = MakeService(config, policyStore, new FakeBanSystemOps(), new FakeSystemProxyStore(), new FakeElevatedRunner(), out _, codexRequirements: requirements);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GuardState.Partial, snapshot.Policy.State);
        Assert.False(snapshot.Policy.CodexRequirementsOn);
        Assert.Contains("Codex requirements: in_app_updates=true, daemon_updates=false, feedback.enabled=false, check_for_update_on_startup=false (expected false)", snapshot[GuardKind.EgressPolicy].Detail);

        requirements.Values = new CodexRequirementsValues(true, false, false, false, false);
        snapshot = await service.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GuardState.On, snapshot.Policy.State);
        Assert.True(snapshot.Policy.CodexRequirementsOn);
    }

    [Fact]
    public async Task ACodexAppOffInTheConfigDoesNotHoldThePolicyPartial()
    {
        var config = new AppConfig
        {
            Guard = new GuardConfig { HostsFile = Path.Combine(_tempDir, "hosts-policy-codex-off") },
            Codex = new CodexConfig { Enabled = false },
        };
        var policyStore = new FakeEgressPolicyStore { Values = new EgressPolicyValues(true, ClaudeEnvValues.WindowsProxyUrl(config), 0, 1) };
        var requirements = new FakeCodexRequirementsStore { Values = CodexRequirementsValues.Missing };
        var service = MakeService(config, policyStore, new FakeBanSystemOps(), new FakeSystemProxyStore(), new FakeElevatedRunner(), out _, codexRequirements: requirements);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GuardState.On, snapshot.Policy.State);
        Assert.Null(snapshot.Policy.CodexRequirements);
        Assert.True(snapshot.Policy.CodexRequirementsOn);
    }

    [Fact]
    public async Task BanOnRunsElevatedCommandAndLiveChecks()
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-x");
        config.Guard.BanProbes = ["probe.invalid"]; // does not resolve, so the checks are deterministic
        var elevated = new FakeElevatedRunner();
        var healthCalls = 0;
        var service = MakeService(config, new FakeEgressPolicyStore(), new FakeBanSystemOps(), new FakeSystemProxyStore(), elevated,
            out _, _ => { healthCalls++; return Task.FromResult(false); });

        var result = await service.BanAsync(enable: true, CancellationToken.None);

        Assert.Equal(GuardElevatedCommands.BanOn, Assert.Single(elevated.Commands));
        Assert.Equal(1, healthCalls); // live check after applying (rule #6)
        Assert.True(result.Live.DnsBlocked);
        Assert.Null(result.Live.DirectBlocked); // the name is already blocked at DNS: the firewall layer was not exercised
        Assert.Contains("not exercised", result.Live.DirectDetail);
        Assert.Contains("skipped", result.Live.ProxiedDetail); // the chain does not answer, so skipped
    }

    [Fact]
    public async Task BanAndPolicyFailuresSurface()
    {
        var config = new AppConfig
        {
            Guard = new GuardConfig
            {
                HostsFile = Path.Combine(_tempDir, "h"),
                // a name that does not resolve, so the checks are deterministic
                BanProbes = ["probe.invalid"],
            },
        };
        var service = MakeService(config, new FakeEgressPolicyStore(), new FakeBanSystemOps(), new FakeSystemProxyStore(),
            new FakeElevatedRunner(ok: false, detail: "UAC declined"), out _);

        await Assert.ThrowsAsync<IOException>(() => service.BanAsync(true, CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(() => service.PolicyAsync(false, CancellationToken.None));
    }

    /// <summary>
    /// One machine-wide policy value, one owner: a profile that does not manage it refuses the
    /// action (the GUI disables the buttons, the CLI prints the refusal) and never touches HKLM.
    /// </summary>
    [Fact]
    public async Task PolicyAndSystemProxyActionsAreRefusedWhenTheProfileDoesNotManageThem()
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-unmanaged");
        config.Guard.ManagePolicy = false;
        config.Guard.ManageSystemProxy = false;
        var policy = new FakeEgressPolicyStore();
        var sysProxy = new FakeSystemProxyStore();
        var elevated = new FakeElevatedRunner();
        var service = MakeService(config, policy, new FakeBanSystemOps(), sysProxy, elevated, out _);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PolicyAsync(enable: true, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PolicyAsync(enable: false, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetSystemProxyAsync(enable: true, CancellationToken.None));

        Assert.Empty(elevated.Commands);
        Assert.Null(policy.AppliedUrl);
        Assert.False(policy.Removed);
        Assert.Null(sysProxy.EnabledWith);
    }

    [Fact]
    public async Task StatusReportsThePolicyAsNotManaged()
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-status-unmanaged");
        config.Guard.ManagePolicy = false;
        var policy = new FakeEgressPolicyStore { Values = new EgressPolicyValues(true, "http://127.0.0.1:18081", 0, 1) };
        var service = MakeService(config, policy, new FakeBanSystemOps(), new FakeSystemProxyStore(), new FakeElevatedRunner(), out _);

        var (_, policyStatus) = await service.GetCoreStatusAsync(CancellationToken.None);

        Assert.False(policyStatus.Managed);
        Assert.Contains("not managed", policyStatus.Detail);
    }

    [Fact]
    public async Task AllRunsOneCombinedElevatedCommandWithLiveChecks()
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-all");
        config.Guard.BanProbes = ["probe.invalid"];
        var elevated = new FakeElevatedRunner();
        var healthCalls = 0;
        var service = MakeService(config, new FakeEgressPolicyStore(), new FakeBanSystemOps(), new FakeSystemProxyStore(), elevated,
            out _, _ => { healthCalls++; return Task.FromResult(false); });

        await service.AllAsync(enable: true, CancellationToken.None);
        await service.AllAsync(enable: false, CancellationToken.None);

        // one elevation per action, not one per layer — the collapsed card's point
        Assert.Equal([GuardElevatedCommands.AllOn, GuardElevatedCommands.AllOff], elevated.Commands);
        Assert.Equal(2, healthCalls); // live checks after each applying (rule #6)
    }

    [Fact]
    public async Task EnableAllRunsEveryStepPastFailuresAndKeepsTheLiveVerdict()
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-enable-all");
        config.Guard.BanProbes = ["probe.invalid"];
        config.Claude.SettingsPath = Path.Combine(_tempDir, "settings-dir-all"); // a directory: the write throws
        Directory.CreateDirectory(config.Claude.SettingsPath);
        config.Codex.SettingsPath = Path.Combine(_tempDir, $"codex-{Guid.NewGuid():N}.toml");
        config.Codex.EnvPath = Path.Combine(_tempDir, $"codex-{Guid.NewGuid():N}.env");
        var healthCalls = 0;
        var service = MakeService(config, new FakeEgressPolicyStore(), new FakeBanSystemOps(), new FakeSystemProxyStore(),
            new FakeElevatedRunner(ok: false, detail: "UAC declined"), out _, _ => { healthCalls++; return Task.FromResult(false); });

        var result = await service.EnableAllAsync(CancellationToken.None);

        Assert.Equal("UAC declined", result.ElevatedError);
        Assert.Single(result.SettingsErrors); // the Claude write failed...
        Assert.True(result.Settings!.CodexWritten); // ...the Codex files were still written
        Assert.NotNull(result.Wsl); // the WSL step ran after both failures
        Assert.Equal(1, healthCalls); // and the live checks still ran last (rule #6)
        Assert.True(result.Live.DnsBlocked);
    }

    [Fact]
    public async Task SystemProxyBracketsAnIpv6Endpoint()
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = "[::1]:18082";
        var sysProxy = new FakeSystemProxyStore();
        var service = MakeService(config, new FakeEgressPolicyStore(), new FakeBanSystemOps(), sysProxy, new FakeElevatedRunner(), out _);

        await service.SetSystemProxyAsync(true, CancellationToken.None);
        await service.SetSystemProxyAsync(false, CancellationToken.None);

        Assert.Equal("[::1]:18082", sysProxy.EnabledWith?.Server);
        Assert.Equal(["[::1]:18082"], sysProxy.DisabledWith);
    }

    [Fact]
    public async Task SystemProxyOnUsesListenerAddress()
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = "127.0.0.1:18082"; // pinned: the assertion expects the documented port
        var sysProxy = new FakeSystemProxyStore();
        var service = MakeService(config, new FakeEgressPolicyStore(), new FakeBanSystemOps(), sysProxy, new FakeElevatedRunner(), out _);

        await service.SetSystemProxyAsync(true, CancellationToken.None);
        Assert.Equal(("127.0.0.1:18082", SystemProxyBypass.Build([], config.DirectTlds)), sysProxy.EnabledWith);

        await service.SetSystemProxyAsync(false, CancellationToken.None);
        Assert.Equal(["127.0.0.1:18082"], sysProxy.DisabledWith); // the address is passed as the ours-hint
    }

    [Theory]
    [InlineData("hosts")]
    [InlineData("nrpt")]
    [InlineData("firewall")]
    public async Task ALayerWithAnEmptyListIsNotRequiredAndItsLeftoversArePartial(string layer)
    {
        var (service, config) = AppliedBan(state => state);
        var hosts = layer == "hosts";
        if (hosts)
        {
            config.Claude.BanHosts.Clear();
            config.Codex.BanHosts.Clear();
        }
        else if (layer == "nrpt")
        {
            config.Claude.BanTrees.Clear();
            config.Codex.BanTrees.Clear();
        }
        else
        {
            config.Claude.FirewallSubnets.Clear();
            config.Codex.FirewallSubnets.Clear();
        }

        // the old rules of the emptied layer are still there
        Assert.Equal(GuardState.Partial, (await service.GetStatusAsync(CancellationToken.None)).Ban.State);

        var (withoutLeftovers, emptied) = AppliedBan(state => layer switch
        {
            "nrpt" => state with { NrptRules = 0, NrptNamespaces = [] },
            "firewall" => state with { FirewallRules = 0, FirewallSubnets = [] },
            _ => state,
        });
        if (hosts)
        {
            emptied.Claude.BanHosts.Clear();
            emptied.Codex.BanHosts.Clear();
            HostsFileBlock.Apply(emptied.Guard.HostsFile, emptied.Guard.HostsBeginMarker, emptied.Guard.HostsEndMarker, emptied.Guard.HostsComment, emptied.BanHosts);
            Assert.DoesNotContain(emptied.Guard.HostsBeginMarker, File.ReadAllText(emptied.Guard.HostsFile));
        }
        else if (layer == "nrpt")
        {
            emptied.Claude.BanTrees.Clear();
            emptied.Codex.BanTrees.Clear();
        }
        else
        {
            emptied.Claude.FirewallSubnets.Clear();
            emptied.Codex.FirewallSubnets.Clear();
        }

        Assert.Equal(GuardState.On, (await withoutLeftovers.GetStatusAsync(CancellationToken.None)).Ban.State);
    }

    [Fact]
    public async Task ABanWithEveryListEmptyIsOffAndSaysWhy()
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-no-lists");
        foreach (var list in new[]
        {
            config.Claude.BanHosts, config.Codex.BanHosts, config.Claude.BanTrees, config.Codex.BanTrees,
            config.Claude.FirewallSubnets, config.Codex.FirewallSubnets,
        })
        {
            list.Clear();
        }

        var service = MakeService(config, new FakeEgressPolicyStore(), new FakeBanSystemOps(), new FakeSystemProxyStore(), new FakeElevatedRunner(), out _);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);

        Assert.Equal(GuardState.Off, snapshot.Ban.State);
        Assert.True(snapshot.Ban.ListsEmpty);
        Assert.Contains("the ban lists are empty", snapshot[GuardKind.LocalBan].Detail);
    }
}
