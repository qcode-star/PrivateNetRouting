using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Guard;

namespace PrivateNetRouting.Tests;

/// <summary>`guard settings off` / `guard wsl off`: the proxy half of a sync taken back.</summary>
public sealed partial class GuardTests
{
    private static readonly string[] Privacy =
    [
        "[analytics]", "enabled = false", "", "[feedback]", "enabled = false",
    ];

    [Fact]
    public void RemovingTheCodexProxyPartRestoresTheOwnersConfig()
    {
        var original = string.Join('\n', ["check_for_update_on_startup = false", "model = \"mine\"", "", .. Privacy]) + "\n";
        var synced = CodexSettingsGuard.ApplyPrivacy(CodexSettingsGuard.ApplyNetworkProxy(CodexSettingsGuard.Apply(original)));
        Assert.NotEqual(original, synced);

        Assert.Equal(original, CodexSettingsGuard.RemoveProxy(synced));
        Assert.Equal(original, CodexSettingsGuard.RemoveProxy(original));
    }

    [Theory]
    [InlineData("features = { respect_system_proxy = false, other = 1 }\n", "features = { other = 1 }\n")]
    [InlineData("features.respect_system_proxy = false\nfeatures.other = 1\n", "features.other = 1\n")]
    [InlineData("[features]\nrespect_system_proxy = true\nsystem_proxy_fallback = false\n", "[features]\nrespect_system_proxy = true\n")]
    [InlineData("[features.network_proxy]\nenabled = true\nmine = 1\n", "[features.network_proxy]\nmine = 1\n")]
    public void RemovingTheCodexProxyPartKeepsForeignKeysAndForeignValues(string before, string after) =>
        Assert.Equal(after, CodexSettingsGuard.RemoveProxy(before));

    [Fact]
    public void RemovingTheEnvProxyTakesOnlyTheValuesPointingAtUs()
    {
        var values = CodexEnvFile.Values(new AppConfig());
        var original = "# mine\nFOO=1\n";
        Assert.Equal(original, CodexEnvFile.Remove(CodexEnvFile.Apply(original, values), values));

        // the gateway form the snippet leaves behind is ours as well
        var port = new Uri(values["HTTPS_PROXY"]).Port;
        Assert.Equal("", CodexEnvFile.Remove($"HTTPS_PROXY=http://10.0.0.1:{port}\nNODE_USE_ENV_PROXY=1\n", values));

        // a foreign proxy stays, and with it what belongs to a proxy
        var foreign = $"HTTP_PROXY=http://192.0.2.7:8080\nHTTPS_PROXY={values["HTTPS_PROXY"]}\nNO_PROXY={values["NO_PROXY"]}\n";
        Assert.Equal($"HTTP_PROXY=http://192.0.2.7:8080\nNO_PROXY={values["NO_PROXY"]}\n", CodexEnvFile.Remove(foreign, values));
    }

    [Fact]
    public void RemovingTheClaudeProxyEnvKeepsPrivacyAttributionAndForeignKeys()
    {
        var root = JsonNode.Parse("{\"model\":\"mine\",\"env\":{\"FOO\":\"1\"}}")!.AsObject();
        ClaudeSettingsShape.Apply(root, "http://127.0.0.1:1", "localhost,127.0.0.1,::1,.local");

        Assert.True(ClaudeSettingsShape.RemoveProxy(root, "http://127.0.0.1:1", "localhost,127.0.0.1,::1,.local"));

        var env = root["env"]!.AsObject();
        Assert.DoesNotContain(env, pair => ClaudeSettingsShape.ProxyEnvKeys.Contains(pair.Key)
            || ClaudeSettingsShape.NoProxyEnvKeys.Contains(pair.Key) || ClaudeSettingsShape.ProxyFixedEnv.ContainsKey(pair.Key));
        Assert.Equal("1", (string?)env["FOO"]);
        Assert.Equal("1", (string?)env["DISABLE_TELEMETRY"]);
        Assert.Equal("mine", (string?)root["model"]);
        Assert.False((bool)root["includeCoAuthoredBy"]!);
        Assert.False(ClaudeSettingsShape.RemoveProxy(root, "http://127.0.0.1:1", "localhost,127.0.0.1,::1,.local"));
    }

    [Fact]
    public void RemovingTheBootCommandUndoesSettingIt()
    {
        const string original = "[automount]\nenabled=true\n";
        Assert.Equal(original, WslConfigGuard.RemoveBootCommand(WslConfigGuard.SetBootCommand(original, "/etc/wsl.d/startup.sh")));
        const string shared = "[boot]\nsystemd=true\n";
        Assert.Equal(shared, WslConfigGuard.RemoveBootCommand(WslConfigGuard.SetBootCommand(shared, "/etc/wsl.d/startup.sh")));
    }

    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private static string WslOffProbe(AppConfig config, int otherScripts)
    {
        var values = CodexEnvFile.Values(config);
        var settings = new JsonObject();
        ClaudeSettingsShape.Apply(settings, ClaudeEnvValues.WslProxyUrl(IPAddress.Parse("192.168.0.1"), config)!, values["NO_PROXY"]);
        return "PYTHON3=present\nSCRIPT=present\nPROXYENV=present\nRUNNER=ours\n"
            + $"WSLCONF=present\nWSLCONF=base64\n{B64("[boot]\ncommand=\"/etc/wsl.d/startup.sh\"\n")}\nWSLCONF=END\n"
            + $"SETTINGS=present\nSETTINGS=base64\n{B64(settings.ToJsonString())}\nSETTINGS=END\n"
            + "CODEXCFG=missing\n"
            + "SCRIPTOURS=yes\nENVOURS=yes\n"
            + $"OTHERSCRIPTS={otherScripts}\n"
            + $"USERCMD=base64\n{B64(WslConfigGuard.BuildUserCommandScript("service cron start"))}\nUSERCMD=END\n"
            + $"DOTENV=base64\n{B64(CodexEnvFile.Apply("FOO=1\n", values))}\nDOTENV=END\n";
    }

    [Fact]
    public async Task WslOffRemovesOurFilesAndGivesTheOwnersBootCommandBack()
    {
        var config = WslConfig("on", ("d1", "u1"));
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => WslOffProbe(config, otherScripts: 0),
            WriteOutput = "REMOVED=startup script\nPNR=ok\n",
        };
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => IPAddress.Parse("192.168.0.1"));

        var result = await guard.RemoveAsync(CancellationToken.None);

        var distro = Assert.Single(result.Distros);
        Assert.False(distro.Failed, distro.Reason);
        var root = Assert.Single(runner.Scripts, s => s.User == "root" && s.Script.Contains("WSLCONF="));
        Assert.Contains(B64("[boot]\ncommand=\"service cron start\"\n"), root.Script);
        Assert.Contains("REMOVED=boot runner", root.Script);
        Assert.Contains("REMOVED=preserved boot command script", root.Script);
        Assert.Contains("REMOVED=startup script", root.Script);
        Assert.Contains("REMOVED=codex env snippet", root.Script);
        // the wsl.conf rewrite comes first: a refused one leaves the runner it points at
        Assert.True(root.Script.IndexOf("WSLCONF=", StringComparison.Ordinal)
            < root.Script.IndexOf("REMOVED=boot runner", StringComparison.Ordinal));
        var user = Assert.Single(runner.Scripts, s => s.User == "u1");
        Assert.Contains("echo SETTINGS=written", user.Script);
        Assert.Contains("echo DOTENV=written", user.Script);
        Assert.Contains(B64("FOO=1\n"), user.Script);
    }

    /// <summary>Released builds head the generated files with the "guard.wsl." key names.</summary>
    [Theory]
    [InlineData("Managed by PrivateNetRouting (guard.wsl.startupScriptPath)")]
    [InlineData("Managed by PrivateNetRouting (guard.wsl.proxyEnvPath)")]
    public async Task WslOffRecognisesFilesWrittenByReleasedBuilds(string header)
    {
        var config = WslConfig("on", ("d1", "u1"));
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => WslOffProbe(config, otherScripts: 0),
            WriteOutput = "PNR=ok\n",
        };
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => IPAddress.Parse("192.168.0.1"));

        await guard.RemoveAsync(CancellationToken.None);

        var probe = Assert.Single(runner.Probes, s => s.Script.Contains("OTHERSCRIPTS="));
        Assert.Contains($"-e '{header}'", probe.Script);
    }

    [Fact]
    public async Task WslOffKeepsTheBootRunnerWhileTheOwnersScriptsNeedIt()
    {
        var config = WslConfig("on", ("d1", "u1"));
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => WslOffProbe(config, otherScripts: 2),
            WriteOutput = "PNR=ok\n",
        };
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => IPAddress.Parse("192.168.0.1"));

        var distro = Assert.Single((await guard.RemoveAsync(CancellationToken.None)).Distros);

        var root = Assert.Single(runner.Scripts, s => s.User == "root");
        Assert.DoesNotContain("REMOVED=boot runner", root.Script);
        Assert.DoesNotContain("WSLCONF=", root.Script);
        Assert.Contains("REMOVED=startup script", root.Script);
        Assert.Contains(distro.Notes, note => note.Contains("boot runner"));
    }

    /// <summary>Replaces the settings.json of the probe with the given file content.</summary>
    private static string WslOffProbeWithSettings(AppConfig config, string content)
    {
        var probe = WslOffProbe(config, otherScripts: 0);
        var start = probe.IndexOf("SETTINGS=base64\n", StringComparison.Ordinal) + "SETTINGS=base64\n".Length;
        var end = probe.IndexOf("\nSETTINGS=END", start, StringComparison.Ordinal);
        return probe[..start] + B64(content) + probe[end..];
    }

    [Fact]
    public async Task WslOffOverAnEmptySettingsFileRemovesTheRest()
    {
        var config = WslConfig("on", ("d1", "u1"));
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => WslOffProbeWithSettings(config, "\n"),
            WriteOutput = "PNR=ok\n",
        };
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => IPAddress.Parse("192.168.0.1"));

        var distro = Assert.Single((await guard.RemoveAsync(CancellationToken.None)).Distros);

        Assert.False(distro.Failed, distro.Reason);
        Assert.Contains(runner.Scripts, s => s.User == "root" && s.Script.Contains("REMOVED=startup script"));
        Assert.DoesNotContain(runner.Scripts, s => s.Script.Contains("SETTINGS="));
    }

    [Fact]
    public async Task WslOffRefusesASettingsFileThatIsNotAnObject()
    {
        var config = WslConfig("on", ("d1", "u1"));
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"], ProbeOutput = _ => WslOffProbeWithSettings(config, "[1]") };
        var guard = new WslConfigGuard(config, runner);

        var distro = Assert.Single((await guard.RemoveAsync(CancellationToken.None)).Distros);

        Assert.True(distro.Failed);
        Assert.Empty(runner.Scripts);
    }

    /// <summary>The owner pointed [boot] straight at the preserved command script: it stays.</summary>
    [Fact]
    public async Task WslOffKeepsThePreservedScriptThatWslConfRunsItself()
    {
        var config = WslConfig("on", ("d1", "u1"));
        var userCommandPath = WslConfigGuard.UserCommandPath(config.Wsl.StartupScriptPath);
        var direct = B64($"[boot]\ncommand=\"{userCommandPath}\"\n");
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => WslOffProbe(config, 0).Replace(B64("[boot]\ncommand=\"/etc/wsl.d/startup.sh\"\n"), direct),
            WriteOutput = "PNR=ok\n",
        };
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => IPAddress.Parse("192.168.0.1"));

        var distro = Assert.Single((await guard.RemoveAsync(CancellationToken.None)).Distros);

        var root = Assert.Single(runner.Scripts, s => s.User == "root");
        Assert.Contains("REMOVED=boot runner", root.Script);
        Assert.DoesNotContain("REMOVED=preserved boot command script", root.Script);
        Assert.DoesNotContain("WSLCONF=", root.Script);
        Assert.Contains(distro.Notes, note => note.Contains("/etc/wsl.conf"));
    }

    [Fact]
    public async Task WslOffDoesNotStartADistroAndKeepsToItsOwnHalf()
    {
        var config = WslConfig("off", syncClaude: false, syncCodex: true, ("d1", "u1"), ("d2", "u1"));
        var runner = new FakeWslRunner { Installed = ["d1", "d2"], Running = ["d1"], ProbeOutput = _ => WslOffProbe(config, 0), WriteOutput = "PNR=ok\n" };
        var guard = new WslConfigGuard(config, runner);

        var result = await guard.RemoveAsync(CancellationToken.None);

        Assert.True(result.Distros[1].Skipped);
        Assert.DoesNotContain(runner.Scripts, s => s.Distro == "d2");
        Assert.DoesNotContain(runner.Scripts, s => s.Script.Contains("SETTINGS=") || s.Script.Contains("boot runner")
            || s.Script.Contains("REMOVED=startup script"));
    }
}
