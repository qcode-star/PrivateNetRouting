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
    // ----- live ban verdicts -----

    [Fact]
    public async Task LiveChecksWithoutProbeNamesAreNotChecked()
    {
        var config = new AppConfig();
        config.Guard.BanProbes = [];
        var service = MakeService(config, new FakeEgressPolicyStore(), new FakeBanSystemOps(), new FakeSystemProxyStore(), new FakeElevatedRunner(), out _);

        var live = await service.LiveChecksAsync(CancellationToken.None);

        Assert.Null(live.DnsBlocked); // not a vacuous "blocked"
        Assert.Null(live.DirectBlocked);
        Assert.Contains("not checked", live.DnsDetail);
    }

    [Fact]
    public void ProbeVerdictsCombineAnyOpenProbeMakesItOpen()
    {
        Assert.True(GuardService.CombineVerdicts([true, true]));
        Assert.False(GuardService.CombineVerdicts([true, false]));
        Assert.Null(GuardService.CombineVerdicts([true, null]));
        Assert.False(GuardService.CombineVerdicts([null, false]));
        Assert.Null(GuardService.CombineVerdicts([]));
    }

    // ----- the collapsed Guards card: summary state and "all on" -----

    private static GuardSnapshot Snapshot(
        GuardState ban, GuardState policy, GuardState claude, GuardState codex, WslConfigStatus wsl) => new(
        new LocalBanStatus(ban, 0, true, 0, [], 0, []),
        new EgressPolicyStatus(policy, null, "", null, null),
        new ClaudeSettingsStatus(claude, null, null, "", "", false),
        new CodexSettingsStatus(codex, null, false, true),
        wsl,
        new SystemProxyStatus(false, null, null),
        []);

    private static WslDistroStatus Distro(GuardState state, bool inactive = false) =>
        new("d", true, state, null, null, "", Inactive: inactive);

    [Fact]
    public void GuardsCardReachesAllOnWithTheWslLayerOffByConfig()
    {
        // the default config has no WSL: its "off" must not keep the card from "all on"
        var snapshot = Snapshot(GuardState.On, GuardState.On, GuardState.On, GuardState.On, WslConfigStatus.LayerOff("no distros configured"));

        Assert.Null(GuardAggregate.WslLayer(snapshot.Wsl));
        Assert.True(GuardAggregate.AllOn(snapshot));
        Assert.Equal(GuardState.On, GuardAggregate.Summary(snapshot));
    }

    [Fact]
    public void AStoppedOrAbsentDistroDoesNotVote()
    {
        var wsl = new WslConfigStatus(GuardState.Unknown, [Distro(GuardState.Unknown, inactive: true)], 18081, null, "");
        var snapshot = Snapshot(GuardState.On, GuardState.On, GuardState.On, GuardState.On, wsl);

        Assert.True(GuardAggregate.AllOn(snapshot));
        Assert.Equal(GuardState.On, GuardAggregate.Summary(snapshot));
    }

    [Fact]
    public void ARunningDistroThatIsNotInSyncKeepsTheCardFromAllOn()
    {
        var wsl = new WslConfigStatus(GuardState.Partial, [Distro(GuardState.On), Distro(GuardState.Partial)], 18081, null, "");
        var snapshot = Snapshot(GuardState.On, GuardState.On, GuardState.On, GuardState.On, wsl);

        Assert.False(GuardAggregate.AllOn(snapshot));
        Assert.Equal(GuardState.Partial, GuardAggregate.Summary(snapshot));
    }

    [Fact]
    public void ThePolicyAnotherProfileOwnsHasNoState()
    {
        var on = Snapshot(GuardState.On, GuardState.Off, GuardState.On, GuardState.On, WslConfigStatus.LayerOff("off"));
        var foreign = on with { Policy = on.Policy with { Managed = false } };

        Assert.Equal(GuardState.Off, GuardAggregate.PolicyLayer(on));
        Assert.Null(GuardAggregate.PolicyLayer(foreign)); // the card shows "managed elsewhere", not "off"
        Assert.Null(GuardAggregate.PolicyLayer(on with { ClaudeEnabled = false, CodexEnabled = false }));
        Assert.True(GuardAggregate.AllOn(foreign));
    }

    [Fact]
    public void SummaryFoldsLayersUnknownDominatesAndMixesArePartial()
    {
        var off = WslConfigStatus.LayerOff("off");

        Assert.Equal(GuardState.Off, GuardAggregate.Summary(Snapshot(GuardState.Off, GuardState.Off, GuardState.Off, GuardState.Off, off)));
        Assert.Equal(GuardState.Partial, GuardAggregate.Summary(Snapshot(GuardState.On, GuardState.Off, GuardState.On, GuardState.On, off)));
        Assert.Equal(GuardState.Unknown, GuardAggregate.Summary(Snapshot(GuardState.On, GuardState.Off, GuardState.Unknown, GuardState.On, off)));
        // Claude Code and Codex settings are one layer: one on and one off is a mix, not "all on"
        Assert.False(GuardAggregate.AllOn(Snapshot(GuardState.On, GuardState.On, GuardState.On, GuardState.Off, off)));
    }

    /// <summary>A policy another profile owns has no vote: the card is not kept "partial" by it.</summary>
    [Fact]
    public void AnUnmanagedPolicyDoesNotVote()
    {
        var snapshot = new GuardSnapshot(
            new LocalBanStatus(GuardState.On, 0, true, 0, [], 0, []),
            new EgressPolicyStatus(GuardState.Partial, null, "", null, null) { Managed = false },
            new ClaudeSettingsStatus(GuardState.On, null, null, "", "", false),
            new CodexSettingsStatus(GuardState.On, null, false, true),
            WslConfigStatus.LayerOff("no distros configured"),
            new SystemProxyStatus(false, null, null),
            []);

        Assert.True(GuardAggregate.AllOn(snapshot));
        Assert.Equal(GuardState.On, GuardAggregate.Summary(snapshot));
    }

    [Fact]
    public async Task WslWriteScriptsVerifyEveryWriteAndNeverOverwriteAfterAFailedBackup()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => "SCRIPT=missing\nPROXYENV=missing\nRUNNER=missing\nWSLCONF=missing\nSETTINGS=missing\n",
            WriteOutput = "RUNNER=written\nWSLCONF=written\nSETTINGS=written\nSCRIPT=written\nENVFILE=written\nPNR=ok\n",
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        await guard.SyncAsync(CancellationToken.None);

        Assert.Equal(6, runner.Scripts.Count);
        foreach (var (_, _, script) in runner.Scripts.Where(s => !s.Script.Contains("CLAUDEDIR=chowned")))
        {
            Assert.Contains("pnr_put()", script);
            Assert.DoesNotContain("cat \"$NEW\" >", script); // no unverified truncate-and-write
            Assert.All(
                script.Split('\n').Where(l => l.Contains("base64 -d")),
                l => Assert.Contains("|| { echo \"FAILED: cannot write the payload to /tmp\"; exit 1; }", l));
            Assert.All(
                script.Split('\n').Where(l => l.Contains("then pnr_bak ")),
                l => Assert.Contains("|| { echo \"FAILED: backup of", l));
            Assert.Equal(
                script.Split('\n').Count(l => l.Trim().StartsWith("pnr_put \"$NEW\"", StringComparison.Ordinal)),
                script.Split('\n').Count(l => l.Contains("pnr_put \"$NEW\"") && l.Contains("|| exit 1")));
        }

        // the user's settings directory is created by the script itself
        Assert.Contains(runner.Scripts, s => s.Script.Contains("mkdir -p \"$HOME/.claude\" ||"));
        Assert.Contains(runner.Scripts, s => s.Script.Contains("mkdir -p \"$HOME/.codex\" ||"));
    }

    [Fact]
    public async Task WslSyncHandsARootOwnedClaudeDirectoryBackBeforeTheSettingsWrite()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => "SCRIPT=missing\nPROXYENV=missing\nRUNNER=missing\nWSLCONF=missing\nSETTINGS=missing\n",
            WriteOutput = "CLAUDEDIR=chowned\nSETTINGS=written\nSCRIPT=written\nPNR=ok\n",
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        // the root step runs right before the user-side settings write
        var owner = runner.Scripts.FindIndex(s => s.Script.Contains("CLAUDEDIR=chowned"));
        var settings = runner.Scripts.FindIndex(s => s.Script.Contains("SETTINGS=\"$HOME/.claude/settings.json\""));
        Assert.True(owner >= 0 && settings == owner + 1);
        Assert.Equal("root", runner.Scripts[owner].User);
        Assert.Contains("USER_NAME='u1'", runner.Scripts[owner].Script);
        Assert.True(result.Distros.Single().ClaudeDirChowned);
    }

    [Fact]
    public void ClaudeDirectoryRepairTouchesOnlyARootOwnedDirectoryOfAnOrdinaryUser()
    {
        var script = WslConfigGuard.BuildClaudeDirOwnerScript("o'neil");
        Assert.DoesNotContain('\r', script);
        Assert.Contains("USER_NAME='o'\\''neil'", script);
        Assert.Contains("[ \"$USER_NAME\" != \"root\" ]", script);
        Assert.Contains("[ ! -L \"$USER_HOME/.claude\" ]", script);
        Assert.Contains("[ \"$(stat -c %u \"$USER_HOME/.claude\")\" = \"0\" ]", script);
        Assert.DoesNotContain("chown -R", script); // the directory only, its files keep their owners
        Assert.Contains("exit 1", script); // a failed chown fails the sync step
        Assert.EndsWith("echo PNR=ok", script.TrimEnd());

        // the boot-time startup script repairs too, but a failed chown must not stop its proxy write
        var startup = WslConfigGuard.BuildStartupScript("u1", 18081);
        var repair = startup[startup.IndexOf("stat -c %u", StringComparison.Ordinal)..startup.IndexOf("python3 - ", StringComparison.Ordinal)];
        Assert.Contains("echo CLAUDEDIR=chowned", repair);
        Assert.DoesNotContain("exit 1", repair);
    }

    [Fact]
    public void WslPutFallsBackToAVerifiedInPlaceWriteInANonWritableDirectory()
    {
        // an older boot script created ~/.claude as root: the user can write the file but cannot
        // create the temp file next to it — the write goes in place and is compared afterwards
        var put = WslConfigGuard.PnrBakFn[WslConfigGuard.PnrBakFn.IndexOf("pnr_put()", StringComparison.Ordinal)..];
        Assert.Contains("[ -f \"$dest\" ] && [ -w \"$dest\" ] && [ ! -w \"$(dirname \"$dest\")\" ]", put);
        Assert.Contains("if cat \"$new\" > \"$dest\" && cmp -s \"$new\" \"$dest\"; then", put);
        Assert.Contains("FAILED: in-place write of $dest", put);
        // the backup reuses a writable slot file there instead of creating one, or fails honestly
        var bak = WslConfigGuard.PnrBakFn[..WslConfigGuard.PnrBakFn.IndexOf("pnr_put()", StringComparison.Ordinal)];
        Assert.Contains("if [ -w \"$(dirname \"$f\")\" ]; then", bak);
        Assert.Contains("FAILED: no backup slot for $f", bak);
        Assert.DoesNotContain('\r', WslConfigGuard.NormalizeLf(WslConfigGuard.PnrBakFn));
    }

    [Fact]
    public async Task WslProbeResolvesTheUsersRealHome()
    {
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"], ProbeOutput = _ => WslProbeInSync("root") };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "root")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        await guard.ReadAsync(CancellationToken.None);

        var probe = Assert.Single(runner.Probes).Script;
        Assert.Contains("getent passwd 'root'", probe);
        Assert.Contains("\"$PNR_HOME/.claude/settings.json\"", probe);
        Assert.DoesNotContain("/home/root/.claude", probe); // root's home is /root
        Assert.Contains("USER_HOME=$(getent passwd \"$USER_NAME\"", WslConfigGuard.BuildStartupScript("root", 18081));
    }

    [Fact]
    public async Task WslUserNameWithAQuoteStaysOneBashWord()
    {
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"], ProbeOutput = _ => WslProbeInSync("o'neil") };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "o'neil")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        await guard.ReadAsync(CancellationToken.None);

        var probe = Assert.Single(runner.Probes).Script;
        Assert.Contains("getent passwd 'o'\\''neil' | cut", probe);
        Assert.Contains("PNR_HOME='/home/o'\\''neil'", probe);
        var script = WslConfigGuard.BuildStartupScript("o'neil", 18081);
        Assert.Contains("USER_NAME='o'\\''neil'\n", script);
        // the status reads the name back unescaped
        Assert.Equal("o'neil", WslConfigGuard.ParseRead("SCRIPT=present\nUSER_NAME='o'\\''neil'\n").ScriptUser);
    }

    [Theory]
    [InlineData("""{"env":"http://old:1"}""")]
    [InlineData("""{"env":null}""")]
    [InlineData("""[1]""")]
    public async Task WslSyncRefusesADistroSettingsFileWhoseRootOrEnvIsNotAnObject(string json)
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => $"SCRIPT=missing\nPROXYENV=missing\nRUNNER=missing\nWSLCONF=missing\nSETTINGS=present\n{json}\nSETTINGS=END\n",
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        var d1 = Assert.Single(result.Distros);
        Assert.True(d1.Failed);
        Assert.Contains("not a JSON object", d1.Reason);
        OnlyTheCodexHalfWrote(runner); // the boot script refuses the same file
    }

    [Fact]
    public async Task WslProbeOmitsTheProxyEnvBlockForAnEmptyPath()
    {
        // `[ -f  ]` is true and a file-less `grep -E` reads the rest of the probe from stdin
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => WslProbeInSync("u1"),
        };
        var config = WslConfig("on", ("d1", "u1"));
        config.Wsl.ProxyEnvPath = "";
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        await guard.ReadAsync(CancellationToken.None);

        var probe = Assert.Single(runner.Probes).Script;
        Assert.DoesNotContain("PNR_CODEX_PROXY_PORT", probe);
        Assert.DoesNotContain("[ -f  ]", probe);
        Assert.Contains("PROXYENV=missing", probe);
    }

    [Fact]
    public async Task AnEmptyProxyEnvPathIsNotADriftOfTheCodexSync()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => WslProbeInSync("u1")
                .Replace("PROXYENV=present\nPNR_CODEX_PROXY_PORT=18082\n" + CodexNoProxyLine, "PROXYENV=missing\n", StringComparison.Ordinal),
        };
        var config = WslConfig("on", ("d1", "u1"));
        config.Wsl.ProxyEnvPath = "";
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var status = await guard.ReadAsync(CancellationToken.None);

        var distro = Assert.Single(status.Distros);
        Assert.Equal("", distro.Reason);
        Assert.Equal(GuardState.On, distro.State);
    }

    [Fact]
    public async Task WslProbeOmitsTheStartupScriptBlockForAnEmptyPath()
    {
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"], ProbeOutput = _ => WslProbeInSync("u1") };
        var config = WslConfig("on", ("d1", "u1"));
        config.Wsl.StartupScriptPath = "";
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        await guard.ReadAsync(CancellationToken.None);

        var probe = Assert.Single(runner.Probes).Script;
        Assert.DoesNotContain("'^PORT='", probe);
        Assert.DoesNotContain("[ -f  ]", probe);
        Assert.DoesNotContain("[ -f '' ]", probe);
        Assert.Contains("echo SCRIPT=missing", probe);
    }

    [Fact]
    public async Task WslScriptsQuoteConfiguredPaths()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => "SCRIPT=missing\nPROXYENV=missing\nRUNNER=missing\nWSLCONF=missing\nSETTINGS=missing\n",
            WriteOutput = "RUNNER=written\nWSLCONF=written\nSETTINGS=written\nSCRIPT=written\nENVFILE=written\nPNR=ok\n",
        };
        var config = WslConfig("on", ("d1", "u1"));
        config.Wsl.StartupScriptPath = "/etc/wsl d/startup/10 it's.sh";
        config.Wsl.ProxyEnvPath = "/etc/profile.d/20 pnr.sh";
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        await guard.SyncAsync(CancellationToken.None);

        var probe = runner.Probes[0].Script;
        Assert.Contains("if [ -f '/etc/wsl d/startup/10 it'\\''s.sh' ]; then", probe);
        Assert.Contains("grep -E '^PORT=' '/etc/wsl d/startup/10 it'\\''s.sh'", probe);
        Assert.Contains("if [ -f '/etc/profile.d/20 pnr.sh' ]; then", probe);
        Assert.Contains("if [ -f '/etc/wsl d/startup.sh' ]; then", probe);
        Assert.Contains(runner.Scripts, s => s.Script.Contains("SCRIPT='/etc/wsl d/startup/10 it'\\''s.sh'"));
        Assert.Contains(runner.Scripts, s => s.Script.Contains("pnr_prune \"$SCRIPT\""));
        Assert.Contains(runner.Scripts, s => s.Script.Contains("ENVFILE='/etc/profile.d/20 pnr.sh'"));
        Assert.Contains(runner.Scripts, s => s.Script.Contains("pnr_prune \"$ENVFILE\""));
        Assert.Contains(runner.Scripts, s => s.Script.Contains("RUNNER='/etc/wsl d/startup.sh'"));
        Assert.All(runner.Scripts, s => Assert.DoesNotContain('\r', s.Script));
        Assert.DoesNotContain('\r', probe);
    }

    [Theory]
    [InlineData("/etc/wsl.d/startup/10-claude-proxy.sh", true)]
    [InlineData("/opt/wsl/startup/pnr.sh", true)]
    [InlineData("/usr/local/bin/pnr-proxy.sh", false)]
    [InlineData("/opt/x.sh", false)]
    [InlineData("/startup/x.sh", false)]
    [InlineData("startup/x.sh", false)]
    [InlineData("/etc/wsl.d/startup/", false)]
    [InlineData("", false)]
    public void StartupScriptPathMustLiveInADedicatedStartupDirectory(string path, bool expected)
        => Assert.Equal(expected, WslConfigGuard.IsDedicatedStartupScriptPath(path));

    [Fact]
    public async Task WslSyncRefusesAStartupScriptOutsideADedicatedDirectory()
    {
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"], ProbeOutput = _ => "SCRIPT=missing\nPROXYENV=missing\nRUNNER=missing\nWSLCONF=missing\nSETTINGS=missing\n" };
        var config = WslConfig("on", ("d1", "u1"));
        config.Wsl.StartupScriptPath = "/usr/local/bin/pnr-proxy.sh";
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        var d1 = Assert.Single(result.Distros);
        Assert.True(d1.Failed);
        Assert.Contains("dedicated directory", d1.Reason);
        OnlyTheCodexHalfWrote(runner);
    }

    [Fact]
    public async Task WslSyncInstallsBootRunnerWhenCommandIsEmpty()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => "SCRIPT=missing\nPROXYENV=missing\nRUNNER=missing\nWSLCONF=missing\nSETTINGS=missing\n",
            WriteOutput = "RUNNER=written\nWSLCONF=written\nSETTINGS=written\nSCRIPT=written\nENVFILE=written\nPNR=ok\n",
        };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        var d1 = Assert.Single(result.Distros);
        Assert.True(d1.BootRunnerWritten);
        Assert.False(d1.UserCommandWritten);
        Assert.True(d1.WslConfWritten);

        var boot = Assert.Single(runner.Scripts, s => s.User == "root" && s.Script.Contains("RUNNER="));
        Assert.DoesNotContain("USERCMD=", boot.Script);
        Assert.Contains("pnr_bak \"$RUNNER\" BACKUP_RUNNER", boot.Script); // the deduplicating backup helper
        Assert.Contains("pnr_bak \"$WSLCONF\" BACKUP_WSLCONF", boot.Script);
        var runnerPayload = ExtractBase64Payload(boot.Script, "RUNNER='/etc/wsl.d/startup.sh'");
        var runnerFile = Encoding.UTF8.GetString(Convert.FromBase64String(runnerPayload));
        Assert.StartsWith("#!/bin/bash", runnerFile);
        Assert.Contains(WslConfigGuard.BootRunnerMarker, runnerFile);
        Assert.Contains("SCRIPT_DIR='/etc/wsl.d/startup'", runnerFile);
        Assert.Contains("for script in \"${files[@]}\"; do", runnerFile);
        Assert.Contains("*.pnr-bak-*|*.bak-*)", runnerFile); // backups in the startup dir never run
        Assert.DoesNotContain("\r", runnerFile); // the distro runs bash: LF only
        var confPayload = ExtractBase64Payload(boot.Script, "WSLCONF=\"/etc/wsl.conf\"");
        Assert.Equal(
            "[boot]\ncommand=\"/etc/wsl.d/startup.sh\"\n",
            Encoding.UTF8.GetString(Convert.FromBase64String(confPayload)));
    }

    [Fact]
    public void WslBuildersEmitLfOnlyScripts()
    {
        // Raw multiline literals take the line endings of the checkout; the builders must
        // normalize at the boundary (a CRLF checkout once put \r into every distro script,
        // and bash dies on the first line while wsl.exe still exits 0).
        Assert.DoesNotContain("\r", WslConfigGuard.BuildBootRunner("/etc/wsl.d/startup"));
        Assert.DoesNotContain("\r", WslConfigGuard.BuildUserCommandScript("docker start things"));
        Assert.DoesNotContain("\r", WslConfigGuard.BuildStartupScript("u1", 18081));
        Assert.DoesNotContain("\r", WslConfigGuard.BuildCodexProxyEnvScript(18081, "localhost,.corp.example.com"));
    }

    [Fact]
    public void WslLfBoundaryStripsCarriageReturnsFromAnyInput()
    {
        // The \r here are escapes: the mechanism itself is checked independently of the checkout.
        Assert.Equal("a\nb\nc", WslConfigGuard.NormalizeLf("a\r\nb\rc"));
        Assert.Equal("a\nb", Decode(WslConfigGuard.DistroPayload("a\r\nb")));
        Assert.Equal("a\nb", Decode(WslConfigGuard.DistroPayload("a\nb"))); // LF passes through unchanged
    }

    [Fact]
    public async Task WslSyncSendsLfOnlyScriptsAndPayloads()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => "SCRIPT=missing\nPROXYENV=missing\nRUNNER=missing\nWSLCONF=missing\nSETTINGS=missing\n",
            WriteOutput = "RUNNER=written\nWSLCONF=written\nSETTINGS=written\nSCRIPT=written\nENVFILE=written\nPNR=ok\n",
        };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        await guard.SyncAsync(CancellationToken.None);

        // every script piped to bash -s (boot, ~/.claude owner, settings, startup, codex env), and
        // every base64 payload it embeds, is LF only — whatever the checkout the sources were compiled from
        Assert.Equal(6, runner.Scripts.Count);
        foreach (var (_, _, script) in runner.Scripts)
        {
            Assert.DoesNotContain("\r", script);
            Assert.Contains("set -euo pipefail", script);
            foreach (var line in script.Split('\n'))
            {
                if (!line.Contains("base64 -d", StringComparison.Ordinal))
                {
                    continue;
                }

                var quote = line.IndexOf('\'');
                Assert.DoesNotContain("\r", Decode(line[(quote + 1)..line.IndexOf('\'', quote + 1)]));
            }
        }
    }

    private static string Decode(string base64) => Encoding.UTF8.GetString(Convert.FromBase64String(base64));

    [Fact]
    public async Task WslSyncPreservesForeignBootCommandAsTheFirstStartupScript()
    {
        var conf = "[boot]\nsystemd=true\ncommand=\"docker start things\"\n\n[user]\ndefault=u1\n";
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => "SCRIPT=missing\nPROXYENV=missing\nRUNNER=missing\nWSLCONF=present\n"
                + conf + "\nWSLCONF=END\nSETTINGS=missing\n",
            WriteOutput = "RUNNER=written\nUSERCMD=written\nBACKUP_WSLCONF=/etc/wsl.conf.pnr-bak-20261014-120000\n"
                + "WSLCONF=written\nPNR=ok\n",
        };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        var d1 = Assert.Single(result.Distros);
        Assert.True(d1.BootRunnerWritten);
        Assert.True(d1.UserCommandWritten);
        Assert.True(d1.WslConfWritten);
        Assert.Equal("/etc/wsl.conf.pnr-bak-20261014-120000", Assert.Single(d1.BootBackups ?? []));

        var boot = Assert.Single(runner.Scripts, s => s.User == "root" && s.Script.Contains("USERCMD="));
        var userPayload = ExtractBase64Payload(boot.Script, "USERCMD='/etc/wsl.d/startup/00-user-boot-command.sh'");
        var userScript = Encoding.UTF8.GetString(Convert.FromBase64String(userPayload));
        Assert.EndsWith("docker start things", userScript); // the user's command, verbatim
        Assert.Equal("755", GetChmodTarget(boot.Script, "USERCMD="));

        var confPayload = ExtractBase64Payload(boot.Script, "WSLCONF=\"/etc/wsl.conf\"");
        var newConf = Encoding.UTF8.GetString(Convert.FromBase64String(confPayload));
        Assert.Equal(
            "[boot]\nsystemd=true\ncommand=\"/etc/wsl.d/startup.sh\"\n\n[user]\ndefault=u1\n",
            newConf); // the user's own lines survive byte for byte, only the command changes
    }

    [Fact]
    public async Task WslSyncRecognizesItsOwnBootLayerAndSkipsIt()
    {
        var conf = "[boot]\nsystemd=true\ncommand=\"/etc/wsl.d/startup.sh\"\n";
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => "SCRIPT=present\nPORT=18082\nUSER_NAME='u1'\nPROXYENV=missing\nRUNNER=ours\n"
                + "WSLCONF=present\n" + conf + "\nWSLCONF=END\nSETTINGS=missing\n",
            WriteOutput = "SETTINGS=written\nSCRIPT=written\nPNR=ok\n",
        };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        var d1 = Assert.Single(result.Distros);
        Assert.False(d1.BootRunnerWritten);
        Assert.False(d1.UserCommandWritten);
        Assert.False(d1.WslConfWritten);
        Assert.Empty(d1.BootBackups ?? []);
        // the wiring is not redone, but the runner file itself is still ensured (cmp → no-op here):
        // a boot pass runs, with the runner block only
        var boot = Assert.Single(runner.Scripts, s => s.User == "root" && s.Script.Contains("RUNNER="));
        Assert.DoesNotContain("USERCMD=", boot.Script);
        Assert.DoesNotContain("WSLCONF=", boot.Script);
    }

    [Fact]
    public async Task WslSyncTakesOverAForeignFileAtTheRunnerPath()
    {
        // the pre-application scheme: the command already points at the runner path,
        // but the file there is a foreign wrapper without the marker — replaced, not wrapped
        var conf = "[boot]\ncommand=\"/etc/wsl.d/startup.sh\"\n";
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => "SCRIPT=missing\nPROXYENV=missing\nRUNNER=foreign\nWSLCONF=present\n"
                + conf + "\nWSLCONF=END\nSETTINGS=missing\n",
            WriteOutput = "RUNNER=written\nPNR=ok\n",
        };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        var d1 = Assert.Single(result.Distros);
        Assert.True(d1.BootRunnerWritten);
        Assert.False(d1.UserCommandWritten);
        Assert.False(d1.WslConfWritten);
        var boot = Assert.Single(runner.Scripts, s => s.User == "root" && s.Script.Contains("RUNNER="));
        Assert.DoesNotContain("USERCMD=", boot.Script);
        Assert.DoesNotContain("WSLCONF=", boot.Script);
    }

    [Fact]
    public void BashBackupHelpersImplementTheSharedSlotContract()
    {
        Assert.Contains($"for n in {string.Join(' ', BackupSlots.Numbers)}", WslConfigGuard.PnrBakFn);
        Assert.Contains($"[{string.Concat(BackupSlots.Numbers)}]", WslConfigGuard.PnrBakFn);
        Assert.Contains($"tail -n +{BackupSlots.Count + 1}", WslConfigGuard.PnrBakFn);
        Assert.Contains(BackupSlots.LegacyBashPattern, WslConfigGuard.PnrBakFn);

        var bash = FindBash();
        if (bash is null)
        {
            return; // Git Bash is not on PATH on this machine
        }

        var dir = Directory.CreateTempSubdirectory("pnr-bash-backup-").FullName;
        try
        {
            var script = WslConfigGuard.PnrBakFn + "\n" + """
                set -euo pipefail
                f=target.txt
                printf v1 > "$f"
                b1=$(pnr_bak "$f" BACKUP | cut -d= -f2)
                printf v2 > "$f"
                b2=$(pnr_bak "$f" BACKUP | cut -d= -f2)
                printf v1 > "$f"
                dedupe=$(pnr_bak "$f" BACKUP | cut -d= -f2)
                printf v3 > "$f"
                b3=$(pnr_bak "$f" BACKUP | cut -d= -f2)
                printf v4 > "$f"
                b4=$(pnr_bak "$f" BACKUP | cut -d= -f2)
                printf 'legacy' > "$f.bak-20260101-000000"
                printf 'old' > "$f.pnr-bak-4"
                touch -t 202001010000 "$f.pnr-bak-4"
                pnr_prune "$f"
                echo "B1=$b1"
                echo "B2=$b2"
                echo "B3=$b3"
                echo "B4=$b4"
                echo "DEDUPE=[$dedupe]"
                echo "SLOT2=$(cat "$f.pnr-bak-2")"
                echo "SLOTS=$(ls "$f".pnr-bak-* | wc -l)"
                [ ! -e "$f.pnr-bak-4" ] && echo "EXTRA=removed"
                [ ! -e "$f.bak-20260101-000000" ] && echo "LEGACY=removed"
                """;

            var result = RunBash(bash, dir, script);

            Assert.True(result.ExitCode == 0, result.Output);
            Assert.Contains("B1=target.txt.pnr-bak-1", result.Output);
            Assert.Contains("B2=target.txt.pnr-bak-2", result.Output);
            Assert.Contains("B3=target.txt.pnr-bak-3", result.Output);
            Assert.Contains("B4=target.txt.pnr-bak-2", result.Output); // the oldest slot is reused
            Assert.Contains("DEDUPE=[]", result.Output);
            Assert.Contains("SLOT2=v4", result.Output);
            Assert.Contains("SLOTS=3", result.Output);
            Assert.Contains("EXTRA=removed", result.Output);
            Assert.Contains("LEGACY=removed", result.Output);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BashUrlHostHelperMatchesTheCSharpUrlHost()
    {
        var bash = FindBash();
        if (bash is null)
        {
            return; // Git Bash is not on PATH on this machine
        }

        var dir = Directory.CreateTempSubdirectory("pnr-bash-host-").FullName;
        try
        {
            var script = WslConfigGuard.BashUrlHostFn + "\n" + """
                echo "V4=$(pnr_url_host 192.0.2.1)"
                echo "V6=$(pnr_url_host 2001:db8::1)"
                echo "BRACKETED=$(pnr_url_host '[2001:db8::1]')"
                """;

            var result = RunBash(bash, dir, script);

            Assert.Equal(0, result.ExitCode);
            Assert.Contains("V4=192.0.2.1", result.Output);
            Assert.Contains("V6=[2001:db8::1]", result.Output);
            Assert.Contains("BRACKETED=[2001:db8::1]", result.Output);
            Assert.Equal("192.0.2.1", ClaudeEnvValues.UrlHost("192.0.2.1"));
            Assert.Equal("[2001:db8::1]", ClaudeEnvValues.UrlHost("2001:db8::1"));
            Assert.Equal("[2001:db8::1]", ClaudeEnvValues.UrlHost("[2001:db8::1]"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string? FindBash()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, "bash.exe");
            if (File.Exists(candidate) && !candidate.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    private static (int ExitCode, string Output) RunBash(string bash, string workingDirectory, string script)
    {
        var info = new System.Diagnostics.ProcessStartInfo(bash)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add("-s");
        using var process = System.Diagnostics.Process.Start(info) ?? throw new InvalidOperationException("cannot start bash");
        process.StandardInput.Write(script);
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    /// <summary>The path chmod is applied to in a boot-layer write block (by its echo marker).</summary>
    private static string GetChmodTarget(string script, string marker)
    {
        var index = script.IndexOf(marker, StringComparison.Ordinal);
        var line = script[index..].Split('\n').First(l => l.TrimStart().StartsWith("chmod", StringComparison.Ordinal));
        return line.Trim().Split(' ')[1];
    }

    private static string ExtractBase64Payload(string script, string afterMarker)
    {
        // echo '<b64>' | base64 -d > <path>
        var index = script.IndexOf(afterMarker, StringComparison.Ordinal);
        Assert.True(index >= 0, $"marker {afterMarker} not found");
        var line = script[index..].Split('\n').First(l => l.Contains("base64 -d"));
        var quote = line.IndexOf('\'');
        return line[(quote + 1)..line.IndexOf('\'', quote + 1)];
    }
}
