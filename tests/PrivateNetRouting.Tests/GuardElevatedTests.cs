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
    // ----- elevated helper: order of ban layers -----

    [Fact]
    public void ElevatedBanAppliesHostsThenNrptThenFirewallThenFlush()
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-elev");
        File.WriteAllText(config.Guard.HostsFile, "127.0.0.1 localhost\r\n");
        config.Guard.BanProbes = ["probe.invalid"];
        var ops = new FakeBanSystemOps();
        using var log = new FileLog(Path.Combine(_tempDir, "elev.log"));

        var detail = GuardElevatedCommands.ApplyBanLayers(config, log, ops, enable: true);

        Assert.Equal(["nrpt-on", "fw-on", "flush"], ops.Calls); // hosts is applied directly via the file
        var hosts = HostsFileBlock.Read(config.Guard.HostsFile, config.Guard.HostsBeginMarker, config.Guard.HostsEndMarker, config.Guard.HostsComment, config.BanHosts);
        Assert.True(hosts.Present);
        Assert.Equal(config.BanHosts.Count, hosts.EntryCount);
        Assert.Contains("NRPT rule on", detail);

        var removeDetail = GuardElevatedCommands.ApplyBanLayers(config, log, ops, enable: false);
        Assert.Equal(["nrpt-on", "fw-on", "flush", "nrpt-off", "fw-off", "flush"], ops.Calls);
        Assert.DoesNotContain(">>", File.ReadAllText(config.Guard.HostsFile));
        Assert.Contains("removed", removeDetail);
    }

    [Fact]
    public void ElevatedBanOffWithAnUnterminatedHostsBlockStillRemovesTheOtherLayers()
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-unterminated");
        var hosts = $"127.0.0.1 localhost\r\n{config.Guard.HostsBeginMarker}\r\n0.0.0.0 a.example\r\n192.0.2.7 kept.example\r\n";
        File.WriteAllText(config.Guard.HostsFile, hosts);
        config.ForwardProxy.Listen = "127.0.0.1:18082";
        using var log = new FileLog(Path.Combine(_tempDir, "elev-unterminated.log"));

        var ops = new FakeBanSystemOps();
        var ban = Assert.ThrowsAny<IOException>(() => GuardElevatedCommands.ApplyBanLayers(config, log, ops, enable: false));
        Assert.Equal(["nrpt-off", "fw-off", "flush"], ops.Calls);
        Assert.Contains("hosts block was NOT removed", ban.Message);
        Assert.Contains("no matching end marker", ban.Message);
        Assert.Equal(hosts, File.ReadAllText(config.Guard.HostsFile)); // still refused to rewrite

        // "disable all": the policy goes too, the hosts failure is reported after it
        var allOps = new FakeBanSystemOps();
        var policy = new FakeEgressPolicyStore();
        var requirements = new FakeCodexRequirementsStore();
        var all = Assert.ThrowsAny<IOException>(() => GuardElevatedCommands.ApplyAll(config, log, allOps, policy, requirements, enable: false));
        Assert.Equal(["nrpt-off", "fw-off", "flush"], allOps.Calls);
        Assert.True(policy.Removed);
        Assert.True(requirements.Removed);
        Assert.Contains("egressProxyUrl, disableWslSessions and disableAutoUpdates removed", all.Message);
        Assert.Contains("hosts block was NOT removed", all.Message);
        Assert.Equal(hosts, File.ReadAllText(config.Guard.HostsFile));
    }

    [Fact]
    public void ElevatedBanOffWithAFailingNrptRemovalStillRemovesTheFirewallAndThePolicy()
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-nrpt-fail");
        File.WriteAllText(config.Guard.HostsFile, $"127.0.0.1 localhost\r\n{config.Guard.HostsBeginMarker}\r\n0.0.0.0 a.example\r\n{config.Guard.HostsEndMarker}\r\n");
        config.ForwardProxy.Listen = "127.0.0.1:18082";
        using var log = new FileLog(Path.Combine(_tempDir, "elev-nrpt-fail.log"));

        var ops = new FakeBanSystemOps { Failing = { "nrpt-off" } };
        var ban = Assert.ThrowsAny<IOException>(() => GuardElevatedCommands.ApplyBanLayers(config, log, ops, enable: false));
        Assert.Equal(["nrpt-off", "fw-off", "flush"], ops.Calls);
        Assert.Contains("hosts block and firewall rules removed", ban.Message);
        Assert.Contains("the NRPT rule was NOT removed: nrpt-off failed", ban.Message);
        Assert.DoesNotContain(config.Guard.HostsBeginMarker, File.ReadAllText(config.Guard.HostsFile));

        var allOps = new FakeBanSystemOps { Failing = { "nrpt-off" } };
        var policy = new FakeEgressPolicyStore();
        var requirements = new FakeCodexRequirementsStore();
        var all = Assert.ThrowsAny<IOException>(() => GuardElevatedCommands.ApplyAll(config, log, allOps, policy, requirements, enable: false));
        Assert.Equal(["nrpt-off", "fw-off", "flush"], allOps.Calls);
        Assert.True(policy.Removed);
        Assert.True(requirements.Removed);
        Assert.Contains("the NRPT rule was NOT removed", all.Message);
    }

    [Fact]
    public void ElevatedProbeTimeoutIsNotEstablishedRatherThanBlocked()
    {
        using var release = new ManualResetEventSlim();
        Assert.Null(GuardElevatedCommands.ProbeBlocked("probe.invalid", _ =>
        {
            release.Wait(TimeSpan.FromSeconds(5));
            return [];
        }, TimeSpan.FromMilliseconds(50)));
        release.Set();

        Assert.True(GuardElevatedCommands.ProbeBlocked("probe.invalid", _ => throw new SocketException((int)SocketError.HostNotFound), TimeSpan.FromSeconds(5)));
        Assert.Null(GuardElevatedCommands.ProbeBlocked("probe.invalid", _ => throw new SocketException((int)SocketError.TryAgain), TimeSpan.FromSeconds(5)));
        Assert.False(GuardElevatedCommands.ProbeBlocked("probe.invalid", _ => [IPAddress.Parse("192.0.2.1")], TimeSpan.FromSeconds(5)));
        Assert.True(GuardElevatedCommands.ProbeBlocked("probe.invalid", _ => [], TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void ARepeatedBanProbeNameDoesNotFailAnAppliedBan()
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-repeated-probe");
        File.WriteAllText(config.Guard.HostsFile, "127.0.0.1 localhost\r\n");
        config.Guard.BanProbes = ["probe.invalid", "probe.invalid", "PROBE.invalid"];
        using var log = new FileLog(Path.Combine(_tempDir, "elev-probe.log"));

        var detail = GuardElevatedCommands.ApplyBanLayers(config, log, new FakeBanSystemOps(), enable: true);

        Assert.Contains("probes probe.invalid ", detail);
        Assert.DoesNotContain("PROBE.invalid", detail);
    }

    /// <summary>"Enable all" with a failing ban still sets the policy, and says which half failed.</summary>
    [Fact]
    public void ElevatedAllOnWithAFailingBanStillSetsThePolicy()
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-all-fail");
        File.WriteAllText(config.Guard.HostsFile, "127.0.0.1 localhost\r\n");
        config.Guard.BanProbes = [];
        var ops = new FakeBanSystemOps();
        ops.Failing.Add("nrpt-on");
        var policy = new FakeEgressPolicyStore();
        using var log = new FileLog(Path.Combine(_tempDir, "elev-all-fail.log"));

        var error = Assert.Throws<IOException>(
            () => GuardElevatedCommands.ApplyAll(config, log, ops, policy, new FakeCodexRequirementsStore(), enable: true));

        Assert.NotNull(policy.AppliedUrl);
        Assert.Contains("egressProxyUrl=", error.Message);
        Assert.Contains("the ban was NOT applied: nrpt-on failed", error.Message);
    }

    /// <summary>The combined action: ban layers first, then the policy — one helper run, one UAC.</summary>
    [Fact]
    public void ElevatedAllAppliesBanLayersThenPolicy()
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-all-elev");
        File.WriteAllText(config.Guard.HostsFile, "127.0.0.1 localhost\r\n");
        config.Guard.BanProbes = ["probe.invalid"];
        config.ForwardProxy.Listen = "127.0.0.1:18082";
        var ops = new FakeBanSystemOps();
        var policy = new FakeEgressPolicyStore();
        var requirements = new FakeCodexRequirementsStore();
        using var log = new FileLog(Path.Combine(_tempDir, "elev-all.log"));

        var onDetail = GuardElevatedCommands.ApplyAll(config, log, ops, policy, requirements, enable: true);

        Assert.Equal(["nrpt-on", "fw-on", "flush"], ops.Calls);
        Assert.Equal("http://127.0.0.1:18082", policy.AppliedUrl);
        Assert.False(policy.Removed);
        Assert.True(requirements.Applied);
        Assert.Contains("egressProxyUrl=http://127.0.0.1:18082, disableWslSessions=0, disableAutoUpdates=1", onDetail);
        Assert.Contains("codex requirements: in_app_updates=false, daemon_updates=false", onDetail);

        var offDetail = GuardElevatedCommands.ApplyAll(config, log, ops, policy, requirements, enable: false);

        Assert.Equal(["nrpt-on", "fw-on", "flush", "nrpt-off", "fw-off", "flush"], ops.Calls);
        Assert.True(policy.Removed);
        Assert.True(requirements.Removed);
        Assert.Contains("egressProxyUrl, disableWslSessions and disableAutoUpdates removed", offDetail);
        Assert.Contains("codex requirements keys removed", offDetail);
    }

    /// <summary>
    /// The same combined action in a profile that does not manage the policy: the ban still runs,
    /// the machine-wide value is neither written nor removed (the other profile owns it).
    /// </summary>
    [Fact]
    public void ElevatedAllSkipsThePolicyWhenTheProfileDoesNotManageIt()
    {
        var config = new AppConfig();
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-all-elev-skip");
        File.WriteAllText(config.Guard.HostsFile, "127.0.0.1 localhost\r\n");
        config.Guard.BanProbes = ["probe.invalid"];
        config.Guard.ManagePolicy = false;
        var ops = new FakeBanSystemOps();
        var policy = new FakeEgressPolicyStore();
        var requirements = new FakeCodexRequirementsStore();
        using var log = new FileLog(Path.Combine(_tempDir, "elev-all-skip.log"));

        var onDetail = GuardElevatedCommands.ApplyAll(config, log, ops, policy, requirements, enable: true);

        Assert.Equal(["nrpt-on", "fw-on", "flush"], ops.Calls);
        Assert.Null(policy.AppliedUrl);
        Assert.False(requirements.Applied);
        Assert.Contains("policy skipped", onDetail);

        var offDetail = GuardElevatedCommands.ApplyAll(config, log, ops, policy, requirements, enable: false);

        Assert.False(policy.Removed);
        Assert.False(requirements.Removed);
        Assert.Contains("policy skipped", offDetail);
    }

    [Fact]
    public void CodexRequirementsShapeIsAppliedSurgicallyAndRemoved()
    {
        var fresh = CodexSettingsGuard.ApplyRequirements(null);
        Assert.Contains("[features]\nin_app_updates = false\ndaemon_updates = false", fresh);
        Assert.Contains("[feedback]\nenabled = false", fresh);
        Assert.Contains("check_for_update_on_startup = false", fresh);
        Assert.True(CodexSettingsGuard.ReadRequirements(fresh).UpToDate);
        Assert.Equal(fresh, CodexSettingsGuard.ApplyRequirements(fresh)); // idempotent

        // foreign keys, comments and the CRLF newline style survive; inline/dotted shapes are refused
        const string foreign =
            "check_for_update_on_startup = true\r\nkeep_root = 1\r\n\r\n"
            + "[features]\r\nin_app_updates = true\r\ndaemon_updates = true\r\nkeep = 1\r\n\r\n"
            + "[feedback]\r\nenabled = true\r\nkeep = 2\r\n\r\n"
            + "[other]\r\nk = \"v\"\r\n";
        var applied = CodexSettingsGuard.ApplyRequirements(foreign);
        Assert.DoesNotContain("\n", applied.Replace("\r\n", ""));
        Assert.Contains("check_for_update_on_startup = false", applied);
        Assert.Contains("in_app_updates = false", applied);
        Assert.Contains("daemon_updates = false", applied);
        Assert.Contains("enabled = false", applied);
        Assert.Contains("keep_root = 1", applied);
        Assert.Contains("keep = 1", applied);
        Assert.Contains("keep = 2", applied);
        Assert.Contains("[other]", applied);
        Assert.True(CodexSettingsGuard.ReadRequirements(applied).UpToDate);

        var removed = CodexSettingsGuard.RemoveRequirements(applied);
        Assert.NotNull(removed);
        Assert.DoesNotContain("in_app_updates", removed);
        Assert.DoesNotContain("daemon_updates", removed);
        Assert.DoesNotContain("check_for_update_on_startup", removed);
        Assert.DoesNotContain("= false", removed);
        Assert.Contains("keep_root = 1", removed);
        Assert.Contains("keep = 1", removed);
        Assert.Contains("keep = 2", removed);
        Assert.Contains("[other]", removed);

        // a file of only the maintained shape is deleted on removal
        Assert.Null(CodexSettingsGuard.RemoveRequirements(fresh));

        // a comment of the owner is content: the machine-wide file has no backup copy
        foreach (var commented in new[] { "# managed by the owner\n" + fresh, fresh.Replace("[feedback]", "[feedback] # why", StringComparison.Ordinal) })
        {
            var left = CodexSettingsGuard.RemoveRequirements(commented);
            Assert.NotNull(left);
            Assert.Contains("#", left);
            Assert.DoesNotContain("enabled = false", left);
        }

        // the analytics table is not maintained in requirements.toml: any shape of it is fine
        foreach (var analytics in new[] { "analytics = { enabled = true }\n", "analytics.enabled = true\n" })
        {
            Assert.Contains(analytics, CodexSettingsGuard.ApplyRequirements(analytics));
        }
        Assert.Throws<InvalidDataException>(() => CodexSettingsGuard.ApplyRequirements("feedback = { enabled = true }\n[features]\nin_app_updates = true\n"));
    }

    [Fact]
    public void FileCodexRequirementsStoreAppliesRemovesAndPreservesForeignKeys()
    {
        var path = Path.Combine(_tempDir, "codex-req", "requirements.toml");
        var store = new FileCodexRequirementsStore(path);

        Assert.False(store.Read().FileExists);
        Assert.False(store.Read().UpToDate);

        store.Apply();
        Assert.True(store.Read().FileExists);
        Assert.True(store.Read().UpToDate);
        Assert.Contains("in_app_updates = false", File.ReadAllText(path));
        Assert.Contains("daemon_updates = false", File.ReadAllText(path));

        File.WriteAllText(path, "keep = 1\n\n[features]\nin_app_updates = true\ndaemon_updates = true\n\n[other]\nk = \"v\"\n");
        store.Apply();
        Assert.True(store.Read().UpToDate);
        Assert.Contains("keep = 1", File.ReadAllText(path));
        Assert.Contains("[other]", File.ReadAllText(path));

        store.Remove();
        Assert.True(store.Read().FileExists); // foreign keys remain
        Assert.False(store.Read().UpToDate);
        Assert.DoesNotContain("in_app_updates", File.ReadAllText(path));
        Assert.DoesNotContain("daemon_updates", File.ReadAllText(path));
        Assert.Contains("keep = 1", File.ReadAllText(path));
        Assert.Contains("[other]", File.ReadAllText(path));

        File.Delete(path);
        store.Remove(); // absent file is a no-op
        store.Apply();
        store.Remove();
        Assert.False(File.Exists(path)); // only the maintained shape was there: the file goes away
    }

    [Fact]
    public void PolicyOffRemovesTheCodexRequirementsWhenTheClaudeHalfFails()
    {
        var policy = new FakeEgressPolicyStore { RemoveError = new InvalidOperationException("the key has subkeys") };
        var requirements = new FakeCodexRequirementsStore();

        var error = Assert.ThrowsAny<IOException>(() => GuardElevatedCommands.ApplyPolicy(new AppConfig(), policy, requirements, enable: false));

        Assert.True(requirements.Removed);
        Assert.Contains("the key has subkeys", error.Message);
        Assert.Contains("codex requirements keys removed", error.Message);
    }
}
