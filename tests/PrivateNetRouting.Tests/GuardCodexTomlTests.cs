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
    // ----- config.toml of Codex -----

    private AppConfig CodexConfig()
    {
        var config = new AppConfig();
        config.Codex.SettingsPath = Path.Combine(_tempDir, "codex-config.toml");
        config.Codex.EnvPath = Path.Combine(_tempDir, "codex-env");
        return config;
    }

    [Fact]
    public void CodexSettingsSyncAddsSectionAndKeepsEveryOtherLine()
    {
        var config = CodexConfig();
        File.WriteAllText(config.Codex.SettingsPath, """
            notify = [ "C:\\tools\\codex-computer-use.exe", "turn-ended" ]

            [desktop]
            followUpQueueMode = "steer"

            [mcp_servers.node_repl]
            args = []
            command = 'C:\tools\node_repl.exe'
            """);
        var guard = new CodexSettingsGuard(config);
        Assert.Equal(GuardState.Partial, guard.Read().State); // the flag is not set yet

        var result = guard.Sync();

        Assert.True(result.Written);
        Assert.NotNull(result.BackupPath);
        Assert.True(File.Exists(result.BackupPath));
        Assert.Equal(GuardState.On, guard.Read().State);

        var lines = File.ReadAllLines(config.Codex.SettingsPath);
        Assert.Contains("[features]", lines);
        Assert.Contains("respect_system_proxy = false", lines);
        Assert.Contains("system_proxy_fallback = false", lines);
        Assert.Contains("[features.network_proxy]", lines);
        Assert.Contains("allow_upstream_proxy = true", lines);
        Assert.Contains("[features.network_proxy.domains]", lines);
        Assert.Contains("\"*\" = \"allow\"", lines);
        Assert.Contains("[analytics]", lines);
        Assert.Contains("[feedback]", lines);
        Assert.Contains("check_for_update_on_startup = false", lines);
        var before = File.ReadAllLines(result.BackupPath!);
        Assert.All(before, line => Assert.Contains(line, lines)); // every original line survived byte for byte
        Assert.Equal(before.Length + 20, lines.Length); // flags block (4) + network block (8) + privacy (6) + update check with its blank (2)

        // the second sync finds the flag already correct: no rewrite, no backup
        var again = guard.Sync();
        Assert.False(again.Written);
        Assert.Null(again.BackupPath);
    }

    [Fact]
    public void CodexSettingsSyncInsertsIntoTheExistingSection()
    {
        var config = CodexConfig();
        File.WriteAllText(config.Codex.SettingsPath, "[features]\nfoo = \"bar\"\n\n[other]\nkey = 1\n");

        var result = new CodexSettingsGuard(config).Sync();

        Assert.True(result.Written);
        Assert.Equal(
            "check_for_update_on_startup = false\n\n[features]\nrespect_system_proxy = false\nsystem_proxy_fallback = false\nfoo = \"bar\"\n\n[other]\nkey = 1\n\n[features.network_proxy]\nenabled = true\nallow_upstream_proxy = true\nenable_socks5 = false\n\n[features.network_proxy.domains]\n\"*\" = \"allow\"\n\n[analytics]\nenabled = false\n\n[feedback]\nenabled = false\n",
            File.ReadAllText(config.Codex.SettingsPath));
    }

    [Fact]
    public void CodexSettingsSyncUpdatesTheFlagInPlaceKeepingStyle()
    {
        var config = CodexConfig();
        File.WriteAllText(config.Codex.SettingsPath, "[features]\r\nrespect_system_proxy = true  # let the app decide\r\nother = 1\r\n");
        var guard = new CodexSettingsGuard(config);
        Assert.Equal(GuardState.Partial, guard.Read().State);

        var result = guard.Sync();

        Assert.True(result.Written);
        Assert.Equal(
            "check_for_update_on_startup = false\r\n\r\n[features]\r\nsystem_proxy_fallback = false\r\nrespect_system_proxy = false  # let the app decide\r\nother = 1\r\n\r\n[features.network_proxy]\r\nenabled = true\r\nallow_upstream_proxy = true\r\nenable_socks5 = false\r\n\r\n[features.network_proxy.domains]\r\n\"*\" = \"allow\"\r\n\r\n[analytics]\r\nenabled = false\r\n\r\n[feedback]\r\nenabled = false\r\n",
            File.ReadAllText(config.Codex.SettingsPath)); // the inline comment and the CRLF style survive
        Assert.Equal(GuardState.On, guard.Read().State);
    }

    [Fact]
    public void CodexSettingsSyncRewritesTheDottedFlagAndIgnoresStrings()
    {
        var config = CodexConfig();
        var toml = "instructions = \"\"\"\n[features]\nrespect_system_proxy = true\n\"\"\"\nfeatures.respect_system_proxy = true\n";
        File.WriteAllText(config.Codex.SettingsPath, toml);
        var guard = new CodexSettingsGuard(config);

        // the lines inside the multi-line string are not structure: the effective value is the dotted key's true
        Assert.Equal(GuardState.Partial, guard.Read().State);

        var result = guard.Sync();

        Assert.True(result.Written);
        Assert.Equal(
            "instructions = \"\"\"\n[features]\nrespect_system_proxy = true\n\"\"\"\nfeatures.respect_system_proxy = false\nfeatures.system_proxy_fallback = false\n\ncheck_for_update_on_startup = false\n\n[features.network_proxy]\nenabled = true\nallow_upstream_proxy = true\nenable_socks5 = false\n\n[features.network_proxy.domains]\n\"*\" = \"allow\"\n\n[analytics]\nenabled = false\n\n[feedback]\nenabled = false\n",
            File.ReadAllText(config.Codex.SettingsPath)); // the dotted keys, the string is untouched
        Assert.Equal(GuardState.On, guard.Read().State);
    }

    [Theory]
    // a trailing comment on the table header
    [InlineData("[features] # tweaks\nother = 1\n", "[features] # tweaks\nrespect_system_proxy = false\nsystem_proxy_fallback = false\nother = 1\n")]
    // the flag already there keeps its place: the missing one goes right after the header
    [InlineData("[features]# tweaks\nrespect_system_proxy = true\n", "[features]# tweaks\nsystem_proxy_fallback = false\nrespect_system_proxy = false\n")]
    // the table as an inline table
    [InlineData("features = { other = 1 }\n", "features = { respect_system_proxy = false, system_proxy_fallback = false, other = 1 }\n")]
    [InlineData("features = {}\n", "features = { respect_system_proxy = false, system_proxy_fallback = false }\n")]
    [InlineData("features = { respect_system_proxy = true, other = 1 }\n", "features = { system_proxy_fallback = false, respect_system_proxy = false, other = 1 }\n")]
    // the table defined by top-level dotted keys: the second flag joins as a dotted key too —
    // a [features] header would define the table a second time
    [InlineData("features.other = true\n[desktop]\nx = 1\n", "features.other = true\nfeatures.respect_system_proxy = false\nfeatures.system_proxy_fallback = false\n[desktop]\nx = 1\n")]
    [InlineData("features.respect_system_proxy = true\n", "features.respect_system_proxy = false\nfeatures.system_proxy_fallback = false\n")]
    [InlineData("features.system_proxy_fallback = true\n", "features.system_proxy_fallback = false\nfeatures.respect_system_proxy = false\n")]
    // a multi-line value of the dotted sibling is not split: the flags go after its last line
    [InlineData("features.list = [\n  \"a\",\n  \"b]\",\n]\n\n[desktop]\nx = 1\n", "features.list = [\n  \"a\",\n  \"b]\",\n]\nfeatures.respect_system_proxy = false\nfeatures.system_proxy_fallback = false\n\n[desktop]\nx = 1\n")]
    [InlineData("features.nested = [[1, 2],\n  [3]] # done\nother = 2\n", "features.nested = [[1, 2],\n  [3]] # done\nfeatures.respect_system_proxy = false\nfeatures.system_proxy_fallback = false\nother = 2\n")]
    [InlineData("features.text = \"\"\"\nline [\n\"\"\"\n", "features.text = \"\"\"\nline [\n\"\"\"\nfeatures.respect_system_proxy = false\nfeatures.system_proxy_fallback = false\n")]
    // a key-like line inside another key's multi-line array is not a sibling
    [InlineData("x = [\n  \"features.y = 1\",\n]\n", "x = [\n  \"features.y = 1\",\n]\n\n[features]\nrespect_system_proxy = false\nsystem_proxy_fallback = false\n")]
    // a longer key ending in the flag's name is not the flag
    [InlineData("features = { no_respect_system_proxy = false }\n", "features = { respect_system_proxy = false, system_proxy_fallback = false, no_respect_system_proxy = false }\n")]
    [InlineData("features = { a.respect_system_proxy = false }\n", "features = { respect_system_proxy = false, system_proxy_fallback = false, a.respect_system_proxy = false }\n")]
    [InlineData("features = { \"respect_system_proxy\" = false }\n", "features = { system_proxy_fallback = false, respect_system_proxy = false }\n")]
    // the fallback flag alone: the first flag is already right, the wrong one is rewritten in place
    [InlineData("[features]\nrespect_system_proxy = false\nsystem_proxy_fallback = true  # keep\n", "[features]\nrespect_system_proxy = false\nsystem_proxy_fallback = false  # keep\n")]
    // a """ inside a comment opens no string, so the real header after it is still seen
    [InlineData("# a \"\"\" b\n[features]\nother = 1\n", "# a \"\"\" b\n[features]\nrespect_system_proxy = false\nsystem_proxy_fallback = false\nother = 1\n")]
    public void CodexSettingsApplyRecognizesEveryFormOfTheFeaturesTable(string existing, string expected)
    {
        var applied = CodexSettingsGuard.Apply(existing);

        Assert.Equal(expected, applied);
        Assert.Equal(false, CodexSettingsGuard.FindValue(applied));
        Assert.Equal(false, CodexSettingsGuard.FindFallbackValue(applied));
        Assert.Equal(applied, CodexSettingsGuard.Apply(applied)); // idempotent
    }

    /// <summary>Only the first line of a multi-line value could be rewritten, leaving invalid TOML.</summary>
    [Theory]
    [InlineData("[features]\nrespect_system_proxy = [\n  true,\n]\n")]
    [InlineData("features.respect_system_proxy = \"\"\"\ntrue\n\"\"\"\n")]
    [InlineData("check_for_update_on_startup = [\n  true,\n]\n")]
    [InlineData("[analytics]\nenabled = '''\ntrue\n'''\n")]
    [InlineData("[features.network_proxy]\nenabled = [\n]\n")]
    public void CodexEditorsRefuseToRewriteAMultiLineValue(string text)
    {
        var error = Assert.Throws<InvalidDataException>(
            () => CodexSettingsGuard.ApplyPrivacy(CodexSettingsGuard.ApplyNetworkProxy(CodexSettingsGuard.Apply(text))));

        Assert.Contains("by hand", error.Message);
    }

    /// <summary>A flag spelled inside another entry's string is that string, not the flag.</summary>
    [Fact]
    public void AFlagInsideAStringOfTheInlineTableIsLeftAlone()
    {
        const string existing = "features = { note = \"x respect_system_proxy = true\", other = 1 } # mine\n";

        var applied = CodexSettingsGuard.Apply(existing);

        Assert.Equal(
            "features = { respect_system_proxy = false, system_proxy_fallback = false, note = \"x respect_system_proxy = true\", other = 1 } # mine\n",
            applied);
        Assert.Equal(applied, CodexSettingsGuard.Apply(applied));
    }

    [Fact]
    public void CodexSettingsReadSeesTheFlagInsideAnInlineTable()
    {
        Assert.Equal(false, CodexSettingsGuard.FindValue("features = { respect_system_proxy = false }\n"));
        Assert.Null(CodexSettingsGuard.FindValue("features = { other = 1 }\n"));
        Assert.Null(CodexSettingsGuard.FindValue("features = { no_respect_system_proxy = false }\n"));
        Assert.Null(CodexSettingsGuard.FindValue("features = { note = \"respect_system_proxy = true\" }\n"));

        // the fallback flag is read on its own, whatever the first one says
        Assert.Null(CodexSettingsGuard.FindFallbackValue("[features]\nrespect_system_proxy = false\n"));
        Assert.Equal(true, CodexSettingsGuard.FindFallbackValue("[features]\nsystem_proxy_fallback = true\n"));
        Assert.Equal(false, CodexSettingsGuard.FindFallbackValue("features = { system_proxy_fallback = false }\n"));
        Assert.Null(CodexSettingsGuard.FindFallbackValue("features = { no_system_proxy_fallback = false }\n"));
    }

    // ----- the managed network proxy block of config.toml -----

    [Theory]
    [InlineData("features = 1\n")]
    [InlineData("features = []\n")]
    [InlineData("features = \"x\"\n")]
    public void CodexEditorsRefuseANonTableFeaturesValue(string text)
    {
        Assert.Throws<InvalidDataException>(() => CodexSettingsGuard.Apply(text));
        Assert.Throws<InvalidDataException>(() => CodexSettingsGuard.ApplyNetworkProxy(text));
        Assert.Throws<InvalidDataException>(() => CodexSettingsGuard.ApplyRequirements(text));
    }

    [Fact]
    public void CodexNetworkProxyQuotedBooleansAreNotUpToDateAndAreRewritten()
    {
        var existing =
            "[features.network_proxy]\nenabled = \"true\"\nallow_upstream_proxy = true\nenable_socks5 = \"false\"\n\n"
            + "[features.network_proxy.domains]\n\"*\" = \"allow\"\n";

        Assert.False(CodexSettingsGuard.NetworkProxyUpToDate(existing)); // quoted strings are not TOML booleans
        var applied = CodexSettingsGuard.ApplyNetworkProxy(existing);

        Assert.Contains("\nenabled = true\n", applied);
        Assert.Contains("\nallow_upstream_proxy = true\n", applied);
        Assert.Contains("\nenable_socks5 = false\n", applied);
        Assert.True(CodexSettingsGuard.NetworkProxyUpToDate(applied));
    }

    [Fact]
    public void CodexRequirementsInlineFeaturesRoundTripRemovesTheKeys()
    {
        const string existing = "keep = 1\nfeatures = { in_app_updates = false, daemon_updates = false, other = \"x\" }\n";

        var applied = CodexSettingsGuard.ApplyRequirements(existing);
        Assert.True(CodexSettingsGuard.ReadRequirements(applied).UpToDate);

        var removed = CodexSettingsGuard.RemoveRequirements(applied);
        Assert.NotNull(removed);
        Assert.DoesNotContain("in_app_updates", removed);
        Assert.DoesNotContain("daemon_updates", removed);
        Assert.Contains("other = \"x\"", removed);
        Assert.Contains("keep = 1", removed);
        Assert.Null(CodexSettingsGuard.RemoveRequirements("features = { in_app_updates = false, daemon_updates = false }\n"));
    }

    [Fact]
    public void WslReadTreatsANonStringProxyValueAsAbsentAndReportsTheCanonicalEncoder()
    {
        var read = WslConfigGuard.ParseRead("SETTINGS=present\n{\"env\":{\"HTTPS_PROXY\":123}}\nSETTINGS=END\n");

        Assert.Null(read.SettingsProxy);

        var root = new JsonObject { ["env"] = new JsonObject { ["K"] = "Привет <&>" } };
        var json = root.ToJsonString(WslConfigGuard.SettingsJsonOptions);
        Assert.Contains("Привет <&>", json);
        Assert.Contains("ensure_ascii=False", WslConfigGuard.BuildStartupScript("u1", 18082));
    }

    [Fact]
    public async Task WslWithoutPython3IsReportedAndSyncRefuses()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => WslProbeInSync("u1").Replace("SCRIPT=present", "PYTHON3=missing\nSCRIPT=present", StringComparison.Ordinal),
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var status = await guard.ReadAsync(CancellationToken.None);

        var distro = Assert.Single(status.Distros);
        Assert.Equal(GuardState.Partial, distro.State);
        Assert.Contains("python3", distro.Reason);

        var sync = await guard.SyncAsync(CancellationToken.None);
        var failed = Assert.Single(sync.Distros);
        Assert.True(failed.Failed);
        Assert.Contains("python3", failed.Reason);
        OnlyTheCodexHalfWrote(runner);
    }

    [Fact]
    public void ElevatedPolicySkipsTheClaudeHalfWhenClaudeIsOff()
    {
        var config = new AppConfig { Claude = new ClaudeConfig { Enabled = false } };
        var policy = new FakeEgressPolicyStore();
        var requirements = new FakeCodexRequirementsStore();
        using var log = new FileLog(Path.Combine(_tempDir, "policy-claude-off.log"));

        var on = GuardElevatedCommands.ApplyPolicy(config, policy, requirements, enable: true);
        Assert.Null(policy.AppliedUrl);
        Assert.True(requirements.Applied);
        Assert.Contains("claude policy skipped (claude.enabled=false)", on);

        var off = GuardElevatedCommands.ApplyPolicy(config, policy, requirements, enable: false);
        Assert.False(policy.Removed);
        Assert.True(requirements.Removed);
        Assert.Contains("claude policy skipped (claude.enabled=false)", off);
    }

    [Fact]
    public async Task StatusReportsActiveCodexRequirementsWhenTheClaudeRegistryValueIsAbsent()
    {
        var config = new AppConfig
        {
            Guard = new GuardConfig { HostsFile = Path.Combine(_tempDir, "hosts-codex-only-policy") },
        };
        var service = MakeService(
            config,
            new FakeEgressPolicyStore(), // no HKLM Claude values at all
            new FakeBanSystemOps(),
            new FakeSystemProxyStore(),
            new FakeElevatedRunner(),
            out _);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);

        Assert.Equal(GuardState.Partial, snapshot.Policy.State);
        Assert.Contains("Codex requirements up to date", snapshot[GuardKind.EgressPolicy].Detail);
    }

    [Fact]
    public async Task StatusOfAPolicyWithClaudeOffJudgesOnlyCodexRequirements()
    {
        var config = new AppConfig
        {
            Claude = new ClaudeConfig { Enabled = false },
            Guard = new GuardConfig { HostsFile = Path.Combine(_tempDir, "hosts-claude-off-policy") },
        };
        var policyStore = new FakeEgressPolicyStore(); // no HKLM Claude values at all
        var service = MakeService(config, policyStore, new FakeBanSystemOps(), new FakeSystemProxyStore(), new FakeElevatedRunner(), out _);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);

        Assert.Equal(GuardState.On, snapshot.Policy.State); // Codex requirements are up to date
        Assert.Contains("claude policy skipped (claude.enabled=false)", snapshot[GuardKind.EgressPolicy].Detail);
    }

    [Fact]
    public void HostsReadFailureIsNotReportedAsAbsent()
    {
        var path = Path.Combine(_tempDir, "hosts-locked");
        File.WriteAllText(path, "127.0.0.1 localhost\r\n");

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() =>
                HostsFileBlock.Read(path, "# >>> b", "# <<< b", "# c", ["claude.ai"]));
        }

        Assert.False(HostsFileBlock.Read(Path.Combine(_tempDir, "hosts-absent"), "# >>> b", "# <<< b", "# c", []).Present);
    }

    [Fact]
    public async Task WslSyncScriptsUsePrivateUniqueTempFilesAndCleanThemUp()
    {
        var settings = WslConfigGuard.BuildStartupScript("u1", 18082);
        Assert.Contains("pnr-tmp.%d", settings);
        // the sync passes: mktemp, umask 077, cleanup trap and no fixed-name /tmp path
        const string existing = "SCRIPT=missing\nPROXYENV=missing\nRUNNER=missing\nWSLCONF=missing\nSETTINGS=missing\n";
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => existing,
            WriteOutput = "RUNNER=written\nWSLCONF=written\nSETTINGS=written\nSCRIPT=written\nENVFILE=written\nCODEXCFG=written\nPNR=ok\n",
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));
        await guard.SyncAsync(CancellationToken.None);

        var scripts = runner.Scripts.Where(s => !s.Script.Contains("CLAUDEDIR=chowned")).Select(s => s.Script).ToList();
        Assert.NotEmpty(scripts);
        foreach (var script in scripts)
        {
            Assert.Contains("umask 077", script);
            Assert.Contains("mktemp /tmp/.pnr-", script);
            Assert.Contains("trap '[ -n \"$NEW\" ] && rm -f -- \"$NEW\"' EXIT", script);
            Assert.DoesNotContain("NEW=\"/tmp/", script); // no fixed /tmp name, only mktemp templates
        }
    }

    [Fact]
    public void CodexNetworkProxyBlockIsAddedAndIdempotent()
    {
        var applied = CodexSettingsGuard.ApplyNetworkProxy(
            "[features]\nrespect_system_proxy = false\nforeign = 1\n");

        Assert.Equal(
            "[features]\nrespect_system_proxy = false\nforeign = 1\n\n[features.network_proxy]\nenabled = true\nallow_upstream_proxy = true\nenable_socks5 = false\n\n[features.network_proxy.domains]\n\"*\" = \"allow\"\n",
            applied);
        Assert.True(CodexSettingsGuard.NetworkProxyUpToDate(applied));
        Assert.Equal(applied, CodexSettingsGuard.ApplyNetworkProxy(applied)); // idempotent
    }

    [Fact]
    public void CodexNetworkProxyUpdatesWrongValuesAndKeepsForeignKeys()
    {
        var existing =
            "[features.network_proxy]\nenabled = false  # off\nforeign = \"keep\"\nallow_upstream_proxy = false\nenable_socks5 = true\n\n"
            + "[features.network_proxy.domains]\n\"*.openai.com\" = \"allow\"\n\"*\" = \"deny\"\n";

        var applied = CodexSettingsGuard.ApplyNetworkProxy(existing);

        Assert.Contains("enabled = true  # off", applied); // the inline comment survives
        Assert.Contains("foreign = \"keep\"", applied); // a foreign key of the section survives
        Assert.Contains("allow_upstream_proxy = true", applied);
        Assert.Contains("enable_socks5 = false", applied);
        Assert.Contains("\"*\" = \"allow\"", applied);
        Assert.Contains("\"*.openai.com\" = \"allow\"", applied);
        Assert.True(CodexSettingsGuard.NetworkProxyUpToDate(applied));
    }

    [Fact]
    public void CodexNetworkProxyInsertsTheParentBeforeAnExistingDomainsSection()
    {
        // [features.network_proxy.domains] implicitly defines the parent: the parent header and its
        // keys must land before it, not after it at the end of the file
        var applied = CodexSettingsGuard.ApplyNetworkProxy("[features.network_proxy.domains]\n\"*\" = \"allow\"\n");

        var parent = applied.IndexOf("[features.network_proxy]", StringComparison.Ordinal);
        var domains = applied.IndexOf("[features.network_proxy.domains]", StringComparison.Ordinal);
        Assert.True(parent >= 0 && parent < domains);
        Assert.True(CodexSettingsGuard.NetworkProxyUpToDate(applied));
    }

    [Fact]
    public void CodexNetworkProxyRefusesShapesItCannotEditSurgically()
    {
        // the flag editor supports these shapes; the network block cannot be added to them without
        // rewriting the table — refuse instead of producing invalid TOML
        Assert.Throws<InvalidDataException>(() =>
            CodexSettingsGuard.ApplyNetworkProxy("features = { respect_system_proxy = true }\n"));
        Assert.Throws<InvalidDataException>(() =>
            CodexSettingsGuard.ApplyNetworkProxy("features.network_proxy.enabled = true\n"));
    }

    [Theory]
    [InlineData("[features]\nnetwork_proxy = true\n\n[features.network_proxy]\nenabled = true\nallow_upstream_proxy = true\nenable_socks5 = false\n\n[features.network_proxy.domains]\n\"*\" = \"allow\"\n")]
    [InlineData("[features]\nnetwork_proxy = { enabled = true }\n\n[features.network_proxy]\nenabled = true\nallow_upstream_proxy = true\nenable_socks5 = false\n\n[features.network_proxy.domains]\n\"*\" = \"allow\"\n")]
    [InlineData("[features]\nnetwork_proxy.enabled = true\n\n[features.network_proxy]\nenabled = true\nallow_upstream_proxy = true\nenable_socks5 = false\n\n[features.network_proxy.domains]\n\"*\" = \"allow\"\n")]
    [InlineData("[features.network_proxy]\nenabled = true\nallow_upstream_proxy = true\nenable_socks5 = false\ndomains = { \"*\" = \"allow\" }\n\n[features.network_proxy.domains]\n\"*\" = \"allow\"\n")]
    [InlineData("[features.network_proxy]\nenabled = true\nallow_upstream_proxy = true\nenable_socks5 = false\ndomains.\"*\" = \"allow\"\n\n[features.network_proxy.domains]\n\"*\" = \"allow\"\n")]
    public void CodexNetworkProxyRefusesConflictingShapesAndLeavesTheFileUntouched(string conflicting)
    {
        Assert.False(CodexSettingsGuard.NetworkProxyUpToDate(conflicting));
        Assert.Throws<InvalidDataException>(() => CodexSettingsGuard.ApplyNetworkProxy(conflicting));

        var config = CodexConfig();
        var before = Encoding.UTF8.GetBytes(conflicting);
        File.WriteAllBytes(config.Codex.SettingsPath, before);
        Assert.Throws<InvalidDataException>(() => new CodexSettingsGuard(config).Sync());
        Assert.Equal(before, File.ReadAllBytes(config.Codex.SettingsPath));
    }

    [Fact]
    public void CodexStatusRequiresTheNetworkBlock()
    {
        var config = CodexConfig();
        File.WriteAllText(config.Codex.SettingsPath, "[features]\nrespect_system_proxy = false\n");
        CodexEnvFile.Write(config);
        var guard = new CodexSettingsGuard(config);

        var partial = guard.Read();

        Assert.Equal(GuardState.Partial, partial.State);
        Assert.False(partial.NetworkProxyUpToDate);
        Assert.Contains("features.network_proxy", partial.Detail);
        Assert.DoesNotContain("respect_system_proxy", partial.Detail); // the flag itself is fine

        guard.Sync();
        var on = guard.Read();
        Assert.Equal(GuardState.On, on.State);
        Assert.True(on.NetworkProxyUpToDate);
    }

    [Fact]
    public void CodexPrivacySwitchesAreAddedAndIdempotent()
    {
        var applied = CodexSettingsGuard.ApplyPrivacy("[features]\nrespect_system_proxy = false\n");

        Assert.Equal(
            "check_for_update_on_startup = false\n\n[features]\nrespect_system_proxy = false\n\n[analytics]\nenabled = false\n\n[feedback]\nenabled = false\n",
            applied);
        Assert.True(CodexSettingsGuard.PrivacyUpToDate(applied));
        Assert.Equal(applied, CodexSettingsGuard.ApplyPrivacy(applied)); // idempotent
    }

    [Fact]
    public void CodexPrivacyUpdatesWrongValuesAndKeepsForeignKeys()
    {
        var applied = CodexSettingsGuard.ApplyPrivacy(
            "check_for_update_on_startup = true\n\n[analytics]\nenabled = true  # telemetry\nforeign = \"keep\"\n\n[feedback]\nenabled = \"false\"\n");

        Assert.Contains("check_for_update_on_startup = false", applied);
        Assert.Contains("enabled = false  # telemetry", applied); // the inline comment survives
        Assert.Contains("foreign = \"keep\"", applied); // a foreign key of the section survives
        Assert.Contains("[feedback]\nenabled = false", applied); // the quoted "false" is a wrong type
        Assert.True(CodexSettingsGuard.PrivacyUpToDate(applied));
        Assert.Equal(applied, CodexSettingsGuard.ApplyPrivacy(applied)); // idempotent
    }

    [Fact]
    public void CodexPrivacyPutsTheUpdateCheckBeforeTheFirstTable()
    {
        // after a table header the key would belong to that table, so it is inserted before it
        var applied = CodexSettingsGuard.ApplyPrivacy("[desktop]\nx = 1\n");

        Assert.StartsWith("check_for_update_on_startup = false\n\n[desktop]", applied, StringComparison.Ordinal);
        Assert.Contains("[analytics]\nenabled = false", applied);
        Assert.Contains("[feedback]\nenabled = false", applied);
        Assert.True(CodexSettingsGuard.PrivacyUpToDate(applied));
    }

    [Fact]
    public void CodexPrivacyRefusesShapesItCannotEditSurgically()
    {
        Assert.Throws<InvalidDataException>(() =>
            CodexSettingsGuard.ApplyPrivacy("analytics = { enabled = true }\n"));
        Assert.Throws<InvalidDataException>(() =>
            CodexSettingsGuard.ApplyPrivacy("feedback.enabled = true\n"));
    }

    [Fact]
    public void CodexStatusRequiresThePrivacySwitches()
    {
        var config = CodexConfig();
        var maintained = CodexSettingsGuard.ApplyNetworkProxy(
            CodexSettingsGuard.Apply("[features]\nrespect_system_proxy = false\n"));
        File.WriteAllText(config.Codex.SettingsPath, maintained);
        CodexEnvFile.Write(config);
        var guard = new CodexSettingsGuard(config);

        var partial = guard.Read();

        Assert.Equal(GuardState.Partial, partial.State);
        Assert.False(partial.PrivacyUpToDate);
        Assert.Contains("privacy switches", partial.Detail);

        guard.Sync();
        var on = guard.Read();
        Assert.Equal(GuardState.On, on.State);
        Assert.True(on.PrivacyUpToDate);
    }

    [Fact]
    public void CodexStatusRequiresTheSystemProxyFallbackFlag()
    {
        // the first flag is off, but the fallback is on: the transport keeps a second path
        var config = CodexConfig();
        File.WriteAllText(config.Codex.SettingsPath, CodexSettingsGuard.ApplyPrivacy(CodexSettingsGuard.ApplyNetworkProxy(
            "[features]\nrespect_system_proxy = false\nsystem_proxy_fallback = true  # keep\n")));
        CodexEnvFile.Write(config);
        var guard = new CodexSettingsGuard(config);

        var partial = guard.Read();

        Assert.Equal(GuardState.Partial, partial.State);
        Assert.True(partial.NetworkProxyUpToDate); // everything else is in place
        Assert.True(partial.PrivacyUpToDate);
        Assert.True(partial.SystemProxyFallback);
        Assert.Equal("system_proxy_fallback = true (expected false)", partial.Detail); // the one thing that lags
        Assert.False(CodexSettingsGuard.ConfigUpToDate(File.ReadAllText(config.Codex.SettingsPath)));

        guard.Sync();
        var on = guard.Read();
        Assert.Equal(GuardState.On, on.State);
        Assert.False(on.SystemProxyFallback);
        Assert.Contains("system_proxy_fallback = false  # keep", File.ReadAllText(config.Codex.SettingsPath));
    }

    [Fact]
    public void CodexSettingsSyncCreatesTheFileAndStatusDetectsStates()
    {
        var config = CodexConfig();
        var guard = new CodexSettingsGuard(config);

        var missing = guard.Read();
        Assert.True(missing.FileMissing);
        Assert.Equal(GuardState.Off, missing.State);

        var created = guard.Sync();
        Assert.True(created.Written);
        Assert.Equal(
            new[]
            {
                "check_for_update_on_startup = false",
                "",
                "[features]",
                "respect_system_proxy = false",
                "system_proxy_fallback = false",
                "",
                "[features.network_proxy]",
                "enabled = true",
                "allow_upstream_proxy = true",
                "enable_socks5 = false",
                "",
                "[features.network_proxy.domains]",
                "\"*\" = \"allow\"",
                "",
                "[analytics]",
                "enabled = false",
                "",
                "[feedback]",
                "enabled = false",
            },
            File.ReadAllLines(config.Codex.SettingsPath));
        Assert.Equal(GuardState.On, guard.Read().State);

        File.WriteAllText(config.Codex.SettingsPath, "[desktop]\nfollowUpQueueMode = \"steer\"\n");
        var unset = guard.Read();
        Assert.Equal(GuardState.Partial, unset.State); // the file exists, the flag does not
        Assert.Null(unset.Enabled);
        Assert.False(unset.FileMissing);
    }

    // ----- .env of Codex (the file the embedded core loads itself) -----

    [Fact]
    public void CodexEnvApplyMergesKeysAndKeepsForeignLines()
    {
        var values = new Dictionary<string, string>
        {
            ["HTTP_PROXY"] = "http://127.0.0.1:18081",
            ["HTTPS_PROXY"] = "http://127.0.0.1:18081",
            ["ALL_PROXY"] = "http://127.0.0.1:18081",
            ["NO_PROXY"] = "localhost,127.0.0.1",
        };

        // a fresh file: just our keys
        Assert.Equal(
            "HTTP_PROXY=http://127.0.0.1:18081\nHTTPS_PROXY=http://127.0.0.1:18081\nALL_PROXY=http://127.0.0.1:18081\nNO_PROXY=localhost,127.0.0.1\n",
            CodexEnvFile.Apply(null, values));

        // existing keys are rewritten in place (the export form too), foreign lines and CRLF survive
        Assert.Equal(
            "# user comment\r\nHTTP_PROXY=http://127.0.0.1:18081\r\nMY_VAR=keep\r\nNO_PROXY=localhost,127.0.0.1\r\nHTTPS_PROXY=http://127.0.0.1:18081\r\nALL_PROXY=http://127.0.0.1:18081\r\n",
            CodexEnvFile.Apply("# user comment\r\nexport HTTP_PROXY=http://old:1\r\nMY_VAR=keep\r\nNO_PROXY=stale\r\n", values));

        // missing keys are appended, not duplicated
        var merged = CodexEnvFile.Apply("HTTP_PROXY=http://127.0.0.1:18081\n", values);
        Assert.Single(merged.Split('\n'), line => line.StartsWith("HTTP_PROXY=", StringComparison.Ordinal));
        Assert.Contains("\nALL_PROXY=http://127.0.0.1:18081\n", merged);

        // the status check: every key with the expected value
        Assert.True(CodexEnvFile.UpToDate(CodexEnvFile.Apply(null, values), values));
        Assert.False(CodexEnvFile.UpToDate("HTTP_PROXY=http://127.0.0.1:18081\n", values));
        Assert.False(CodexEnvFile.UpToDate(null, values));

        // a duplicate: the last occurrence wins (a stale copy after the good line is not up to date)
        var duplicate = CodexEnvFile.Apply(null, values)
            + "HTTP_PROXY=http://127.0.0.1:9999\n";
        Assert.False(CodexEnvFile.UpToDate(duplicate, values));
    }

    [Fact]
    public void CodexEnvRecognizesLowercaseSpellings()
    {
        var values = new Dictionary<string, string>
        {
            ["HTTP_PROXY"] = "http://127.0.0.1:18081",
            ["HTTPS_PROXY"] = "http://127.0.0.1:18081",
            ["ALL_PROXY"] = "http://127.0.0.1:18081",
            ["NO_PROXY"] = "localhost,127.0.0.1",
        };

        // a lowercase line is rewritten in place to the canonical spelling — no duplicate appended
        var merged = CodexEnvFile.Apply("http_proxy=http://old:1\nMY_VAR=keep\n", values);
        Assert.Equal(
            "HTTP_PROXY=http://127.0.0.1:18081\nMY_VAR=keep\nHTTPS_PROXY=http://127.0.0.1:18081\nALL_PROXY=http://127.0.0.1:18081\nNO_PROXY=localhost,127.0.0.1\n",
            merged);

        // a lowercase file with the right values is already up to date (the export form too)
        Assert.True(CodexEnvFile.UpToDate(
            "http_proxy=http://127.0.0.1:18081\nhttps_proxy=http://127.0.0.1:18081\nall_proxy=http://127.0.0.1:18081\nno_proxy=localhost,127.0.0.1\n",
            values));
        Assert.True(CodexEnvFile.UpToDate(
            "export http_proxy=http://127.0.0.1:18081\nexport https_proxy=http://127.0.0.1:18081\nexport all_proxy=http://127.0.0.1:18081\nexport no_proxy=localhost,127.0.0.1\n",
            values));
        Assert.False(CodexEnvFile.UpToDate("http_proxy=http://127.0.0.1:18081\n", values)); // incomplete stays not-up-to-date
    }

    [Fact]
    public void CodexEnvUpToDateAcceptsTheWslGatewayForm()
    {
        var values = new Dictionary<string, string>
        {
            ["HTTP_PROXY"] = "http://127.0.0.1:18081",
            ["HTTPS_PROXY"] = "http://127.0.0.1:18081",
            ["ALL_PROXY"] = "http://127.0.0.1:18081",
            ["NO_PROXY"] = "localhost,127.0.0.1",
        };

        static string GatewayEnv(string host, string noProxy = "localhost,127.0.0.1", int port = 18081) =>
            $"HTTP_PROXY=http://{host}:{port}\nHTTPS_PROXY=http://{host}:{port}\nALL_PROXY=http://{host}:{port}\nNO_PROXY={noProxy}\n";

        // what a WSL codex shell leaves behind: the NAT gateway form — the file rests, not stale
        Assert.True(CodexEnvFile.UpToDate(GatewayEnv("172.20.0.1"), values));

        // a foreign port, a public host or a drifted NO_PROXY is still a mismatch
        Assert.False(CodexEnvFile.UpToDate(GatewayEnv("172.20.0.1", port: 2081), values));
        Assert.False(CodexEnvFile.UpToDate(GatewayEnv("192.0.2.1"), values));
        Assert.False(CodexEnvFile.UpToDate(GatewayEnv("172.20.0.1", noProxy: "localhost"), values));

        // the form stands in only for "this machine": with another expected host it is a stale address
        Dictionary<string, string> Expecting(string host) => values.ToDictionary(
            pair => pair.Key, pair => pair.Value.Replace("http://127.0.0.1", $"http://{host}", StringComparison.Ordinal));
        Assert.True(CodexEnvFile.UpToDate(GatewayEnv("172.20.0.1"), Expecting("0.0.0.0")));
        Assert.False(CodexEnvFile.UpToDate(GatewayEnv("172.20.0.1"), Expecting("192.0.2.10")));
    }

    [Fact]
    public void CodexSettingsSyncWritesTheEnvFileWithBackupAndIdempotence()
    {
        var config = CodexConfig();
        File.WriteAllText(config.Codex.EnvPath, "HTTP_PROXY=http://elsewhere:3\nMY_VAR=keep\n");
        var guard = new CodexSettingsGuard(config);
        var before = guard.Read();
        Assert.Equal(GuardState.Partial, before.State);
        Assert.False(before.EnvUpToDate);
        Assert.Contains("config.toml not found", before.Detail);
        Assert.Contains("features.network_proxy", before.Detail);
        Assert.Contains(".env proxy env stale", before.Detail);

        var result = guard.Sync();

        Assert.True(result.EnvWritten);
        Assert.NotNull(result.EnvBackupPath);
        Assert.True(File.Exists(result.EnvBackupPath));
        var text = File.ReadAllText(config.Codex.EnvPath);
        Assert.Contains("HTTP_PROXY=http://127.0.0.1:18081\n", text);
        Assert.Contains("MY_VAR=keep\n", text); // the foreign line survives
        var after = guard.Read();
        Assert.True(after.EnvUpToDate);

        // the second sync finds the file already correct: no rewrite, no backup
        var again = guard.Sync();
        Assert.False(again.EnvWritten);
        Assert.Null(again.EnvBackupPath);
    }

    [Fact]
    public void CodexEnvWriteRefreshesAStaleFileForTheLauncher()
    {
        var config = CodexConfig();
        // what a WSL codex shell leaves behind: the NAT gateway address
        File.WriteAllText(config.Codex.EnvPath, "HTTP_PROXY=http://192.0.2.1:18081\nHTTPS_PROXY=http://192.0.2.1:18081\nALL_PROXY=http://192.0.2.1:18081\nNO_PROXY=localhost\n");

        var (written, backup) = CodexEnvFile.Write(config);

        Assert.True(written);
        Assert.NotNull(backup);
        Assert.Equal(
            "HTTP_PROXY=http://127.0.0.1:18081\nHTTPS_PROXY=http://127.0.0.1:18081\nALL_PROXY=http://127.0.0.1:18081\nNO_PROXY=localhost,127.0.0.1,::1,.local\nNODE_USE_ENV_PROXY=1\n",
            File.ReadAllText(config.Codex.EnvPath));
        var (again, noBackup) = CodexEnvFile.Write(config);
        Assert.False(again);
        Assert.Null(noBackup);
    }

    [Fact]
    public void CodexSyncWritesTheEnvFileEvenWhenTheConfigCannotBeExtended()
    {
        var config = CodexConfig();
        File.WriteAllText(config.Codex.SettingsPath, "features = 1\n[features.network_proxy]\ndomains = { \"*\" = \"allow\" }\n");

        Assert.Throws<InvalidDataException>(() => new CodexSettingsGuard(config).Sync());

        Assert.True(File.Exists(config.Codex.EnvPath));
    }

    [Fact]
    public void CodexSyncNamesBothFailuresWhenNeitherHalfCanBeWritten()
    {
        var config = CodexConfig();
        File.WriteAllText(config.Codex.SettingsPath, "features = 1\n[features.network_proxy]\ndomains = { \"*\" = \"allow\" }\n");
        Directory.CreateDirectory(config.Codex.EnvPath); // a directory where the file belongs

        var error = Assert.Throws<IOException>(() => new CodexSettingsGuard(config).Sync());

        Assert.Contains("features", error.Message);
        Assert.Contains("codex-env", error.Message);
    }
}
