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
    // ----- WSL layer -----

    private AppConfig WslConfig(string mode, params (string Name, string User)[] distros)
        => WslConfig(mode, syncClaude: true, syncCodex: true, distros);

    private AppConfig WslConfig(string mode, bool syncClaude, bool syncCodex, params (string Name, string User)[] distros)
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = "127.0.0.1:18082"; // the assertions expect the documented port, not the moving default
        config.Wsl.Mode = mode;
        config.Wsl.SyncClaude = syncClaude;
        config.Wsl.SyncCodex = syncCodex;
        config.Wsl.Distros = distros
            .Select(d => new WslDistroConfig { Name = d.Name, User = d.User })
            .ToList();
        return config;
    }

    /// <summary>The settings.json body of a distro in sync: the proxy env plus the maintained privacy/attribution keys.</summary>
    private static string FullSettingsJson(string proxy)
    {
        var root = new JsonObject();
        ClaudeSettingsShape.Apply(root, proxy, "localhost,127.0.0.1,::1,.local");
        return root.ToJsonString();
    }

    /// <summary>Canned probe answer of a distro whose layers match the config (port 18082).</summary>
    private static string WslProbeInSync(string user, string proxy = "http://192.0.2.1:18082") =>
        $"SCRIPT=present\nPORT=18082\nUSER_NAME='{user}'\n"
        + "PROXYENV=present\nPNR_CODEX_PROXY_PORT=18082\n" + CodexNoProxyLine
        + WslBootWired
        + $"SETTINGS=present\n{FullSettingsJson(proxy)}\nSETTINGS=END\n"
        + CodexConfigInSync;

    /// <summary>The flags, managed-proxy block and privacy switches of the distro config.toml as the probe reads it back.</summary>
    private const string CodexConfigInSync =
        "CODEXCFG=present\ncheck_for_update_on_startup = false\n\n[features]\nrespect_system_proxy = false\nsystem_proxy_fallback = false\n\n[features.network_proxy]\nenabled = true\nallow_upstream_proxy = true\nenable_socks5 = false\n\n[features.network_proxy.domains]\n\"*\" = \"allow\"\n\n[analytics]\nenabled = false\n\n[feedback]\nenabled = false\nCODEXCFG=END\n";

    /// <summary>The NO_PROXY export of the Codex snippet as the probe reads it back (no bypass domains configured).</summary>
    private const string CodexNoProxyLine = "    export NO_PROXY='localhost,127.0.0.1,::1,.local'\n";

    /// <summary>The boot layer as the sync leaves it: the marked runner, wsl.conf pointing at it.</summary>
    private static readonly string WslBootWired =
        "RUNNER=ours\nWSLCONF=present\n[boot]\ncommand=\""
        + WslConfigGuard.BootRunnerPath(new WslConfig().StartupScriptPath) + "\"\nWSLCONF=END\n";

    /// <summary>A refused Claude half writes none of its files — every script sent belongs to the Codex half.</summary>
    private static void OnlyTheCodexHalfWrote(FakeWslRunner runner) => Assert.All(
        runner.Scripts,
        s => Assert.True(
            s.Script.Contains("ENVFILE=written", StringComparison.Ordinal) || s.Script.Contains("CODEXCFG=written", StringComparison.Ordinal),
            s.Script));

    [Fact]
    public void WslWritersUseUniqueTempNames()
    {
        // a sync pass and a boot-script pass writing one settings.json at once must not tear
        // each other's temp file: every temp name carries the writer's pid
        Assert.Contains("pnr-tmp.$$", WslConfigGuard.PnrBakFn, StringComparison.Ordinal);
        Assert.Contains("pnr-tmp.%d", WslConfigGuard.BuildStartupScript("user", 18082), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownWslGatewayReportsTheDistroAsPartialNotOn()
    {
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"], ProbeOutput = _ => WslProbeInSync("u1") };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, () => null);

        var status = await guard.ReadAsync(CancellationToken.None);

        var distro = Assert.Single(status.Distros);
        Assert.Equal(GuardState.Partial, distro.State); // the proxy state is uncheckable, not "on"
        Assert.Contains("the WSL gateway is unknown", distro.Reason);
    }

    [Fact]
    public async Task AForcedOnWslLayerOnAMachineWithoutWslIsUnknownNotAFailure()
    {
        var runner = new FakeWslRunner
        {
            ListError = new System.ComponentModel.Win32Exception(2, "The system cannot find the file specified"),
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, () => IPAddress.Parse("192.0.2.1"));

        var status = await guard.ReadAsync(CancellationToken.None);

        Assert.Equal(GuardState.Unknown, status.State);
        Assert.Contains("wsl is not available", status.Reason);
    }

    [Fact]
    public async Task AWslSyncOnAMachineWithoutWslIsSkippedWithAReason()
    {
        var runner = new FakeWslRunner
        {
            ListError = new System.ComponentModel.Win32Exception(2, "The system cannot find the file specified"),
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        Assert.True(result.LayerDisabled);
        Assert.Contains("wsl is not available", result.Reason);
        Assert.Empty(result.Distros);
    }

    [Fact]
    public async Task WslLayerModes()
    {
        var off = new WslConfigGuard(WslConfig("off", ("d1", "u1")), new FakeWslRunner());
        var (enabled, reason) = await off.EvaluateLayerAsync(CancellationToken.None);
        Assert.False(enabled);
        Assert.Contains("mode=off", reason);

        var empty = new WslConfigGuard(WslConfig("on"), new FakeWslRunner());
        Assert.False((await empty.EvaluateLayerAsync(CancellationToken.None)).Enabled);

        var runner = new FakeWslRunner { Installed = ["d1", "d2"], Running = ["d1"] };
        var on = new WslConfigGuard(WslConfig("on", ("d9", "u9")), runner);
        Assert.True((await on.EvaluateLayerAsync(CancellationToken.None)).Enabled); // on does not look at installation

        var auto = new WslConfigGuard(WslConfig("auto", ("d9", "u9")), runner);
        Assert.False((await auto.EvaluateLayerAsync(CancellationToken.None)).Enabled); // d9 is not installed

        var autoMatch = new WslConfigGuard(WslConfig("auto", ("d1", "u1")), runner);
        Assert.True((await autoMatch.EvaluateLayerAsync(CancellationToken.None)).Enabled);

        // both syncs off — there is nothing to maintain, the layer reports off
        var bothOff = new WslConfigGuard(
            WslConfig("on", syncClaude: false, syncCodex: false, ("d1", "u1")), runner);
        var (enabledBoth, reasonBoth) = await bothOff.EvaluateLayerAsync(CancellationToken.None);
        Assert.False(enabledBoth);
        Assert.Contains("nothing to sync", reasonBoth);
    }

    [Fact]
    public async Task WslStatusAggregatesPerDistro()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1", "d2"],
            Running = ["d1"], // d2 is not running; not started just for status
            ProbeOutput = distro => distro == "d1" ? WslProbeInSync("u1") : "",
        };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1"), ("d2", "u2")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var status = await guard.ReadAsync(CancellationToken.None);
        Assert.Equal(GuardState.Unknown, status.State); // d2 is not running, so unknown
        Assert.Equal(2, status.Distros.Count);
        Assert.Equal(GuardState.On, status.Distros[0].State);
        Assert.Equal(18082, status.Distros[0].ScriptPort);
        Assert.Equal("http://192.0.2.1:18082", status.Distros[0].CurrentProxy);
        Assert.True(status.Distros[0].ProxyEnvPresent);
        Assert.Equal(18082, status.Distros[0].ProxyEnvPort);
        Assert.Equal(GuardState.Unknown, status.Distros[1].State);
        Assert.Contains("not running", status.Distros[1].Reason);
    }

    /// <summary>A WSL config in a skipped shape: the http mode, the applications endpoint is the upstream itself.</summary>
    private AppConfig WslSkippedShapeConfig(string upstream)
    {
        var config = WslConfig("on", ("d1", "u1"));
        config.Chain.Mode = "http";
        config.Chain.Http.Upstream = upstream;
        return config;
    }

    [Fact]
    public async Task WslSkippedShapeSyncsTheUpstreamAddressNotTheGateway()
    {
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"] };
        var guard = new WslConfigGuard(
            WslSkippedShapeConfig("192.0.2.50:3128"),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        var d1 = Assert.Single(result.Distros);
        Assert.Equal("http://192.0.2.50:3128", d1.ProxyUrl); // not http://<gateway>:3128
        var startup = Assert.Single(runner.Scripts, s => s.Script.Contains("10-claude-proxy.sh"));
        var script = Encoding.UTF8.GetString(Convert.FromBase64String(
            ExtractBase64Payload(startup.Script, "SCRIPT='/etc/wsl.d/startup/10-claude-proxy.sh'")));
        Assert.Contains("PORT=3128", script);
        Assert.Contains("PNR_PROXY_HOST='192.0.2.50'", script);
        var envPass = Assert.Single(runner.Scripts, s => s.Script.Contains("ENVFILE="));
        var env = Encoding.UTF8.GetString(Convert.FromBase64String(
            ExtractBase64Payload(envPass.Script, "ENVFILE='/etc/profile.d/20-pnr-codex-proxy.sh'")));
        Assert.Contains("PNR_CODEX_PROXY_PORT=3128", env);
        Assert.Contains("PNR_CODEX_PROXY_HOST='192.0.2.50'", env);
        var settings = Assert.Single(runner.Scripts, s => s.User == "u1" && s.Script.Contains("SETTINGS="));
        var settingsJson = Encoding.UTF8.GetString(Convert.FromBase64String(
            ExtractBase64Payload(settings.Script, "SETTINGS=\"$HOME/.claude/settings.json\"")));
        Assert.Contains("\"HTTPS_PROXY\": \"http://192.0.2.50:3128\"", settingsJson);
    }

    [Fact]
    public async Task WslSkippedShapeBracketsAnIpv6UpstreamInEveryUrl()
    {
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"] };
        var config = WslSkippedShapeConfig("[2001:db8::1]:1080");
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        Assert.Equal("2001:db8::1", ClaudeEnvValues.WslFixedHost(config)); // bare: the status compares it
        Assert.Equal("http://[2001:db8::1]:1080", ClaudeEnvValues.WslProxyUrl(null, config));
        var result = await guard.SyncAsync(CancellationToken.None);

        Assert.Equal("http://[2001:db8::1]:1080", Assert.Single(result.Distros).ProxyUrl);
        var settings = Assert.Single(runner.Scripts, s => s.User == "u1" && s.Script.Contains("SETTINGS="));
        var settingsJson = Encoding.UTF8.GetString(Convert.FromBase64String(
            ExtractBase64Payload(settings.Script, "SETTINGS=\"$HOME/.claude/settings.json\"")));
        Assert.Contains("\"HTTPS_PROXY\": \"http://[2001:db8::1]:1080\"", settingsJson);

        // the scripts bake the bare address (bash /dev/tcp takes it so) and bracket it in the URL
        var startup = Assert.Single(runner.Scripts, s => s.Script.Contains("10-claude-proxy.sh"));
        var script = Encoding.UTF8.GetString(Convert.FromBase64String(
            ExtractBase64Payload(startup.Script, "SCRIPT='/etc/wsl.d/startup/10-claude-proxy.sh'")));
        Assert.Contains("PNR_PROXY_HOST='2001:db8::1'", script);
        Assert.Contains("pnr_url_host()", script);
        Assert.Contains("URL_HOST=$(pnr_url_host \"$HOST_IP\")", script);
        Assert.Contains("PROXY=\"http://$URL_HOST:$PORT\"", script);
        Assert.Contains("</dev/tcp/$HOST_IP/$PORT", script);
        var envPass = Assert.Single(runner.Scripts, s => s.Script.Contains("ENVFILE="));
        var env = Encoding.UTF8.GetString(Convert.FromBase64String(
            ExtractBase64Payload(envPass.Script, "ENVFILE='/etc/profile.d/20-pnr-codex-proxy.sh'")));
        Assert.Contains("PNR_CODEX_PROXY_HOST='2001:db8::1'", env);
        Assert.Contains("pnr_url_host()", env);
        Assert.Contains("_pnr_url_host=$(pnr_url_host \"$_pnr_host_ip\")", env);
        // brackets are a character class to a grep regex: the .env check is a fixed-string match
        Assert.Contains("grep -qxF \"HTTP_PROXY=$HTTP_PROXY\"", env);
        Assert.DoesNotContain('\r', script);
        Assert.DoesNotContain('\r', env);

        // the status reads the bare address back and finds the distro in sync
        runner.ProbeOutput = _ => "SCRIPT=present\nPORT=1080\nPNR_PROXY_HOST='2001:db8::1'\nUSER_NAME='u1'\n"
            + "PROXYENV=present\nPNR_CODEX_PROXY_PORT=1080\nPNR_CODEX_PROXY_HOST='2001:db8::1'\n" + CodexNoProxyLine + WslBootWired
            + $"SETTINGS=present\n{FullSettingsJson("http://[2001:db8::1]:1080")}\nSETTINGS=END\n"
            + CodexConfigInSync;
        var status = await guard.ReadAsync(CancellationToken.None);
        Assert.Equal(GuardState.On, status.Distros[0].State);
    }

    [Fact]
    public async Task WslLocalShapeKeepsTheGatewayAndBakesNoHost()
    {
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"] };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        await guard.SyncAsync(CancellationToken.None);

        var startup = Assert.Single(runner.Scripts, s => s.Script.Contains("10-claude-proxy.sh"));
        var script = Encoding.UTF8.GetString(Convert.FromBase64String(
            ExtractBase64Payload(startup.Script, "SCRIPT='/etc/wsl.d/startup/10-claude-proxy.sh'")));
        Assert.DoesNotContain("PNR_PROXY_HOST='", script);
        Assert.Contains("ip route show default", script);
    }

    [Fact]
    public void WslSkippedLoopbackUpstreamStillUsesTheGateway()
    {
        // a loopback upstream lives on the Windows host: the distros reach it through the gateway
        // (the status warns separately that a loopback-only listener is unreachable from WSL)
        Assert.Null(ClaudeEnvValues.WslFixedHost(WslSkippedShapeConfig("127.0.0.1:3128")));
        Assert.Equal("http://192.0.2.1:3128", ClaudeEnvValues.WslProxyUrl(IPAddress.Parse("192.0.2.1"), WslSkippedShapeConfig("127.0.0.1:3128")));
    }

    [Fact]
    public async Task WslSkippedShapeStatusComparesTheUpstreamHost()
    {
        var config = WslSkippedShapeConfig("192.0.2.50:3128");
        var inSync = "SCRIPT=present\nPORT=3128\nPNR_PROXY_HOST='192.0.2.50'\nUSER_NAME='u1'\n"
            + "PROXYENV=present\nPNR_CODEX_PROXY_PORT=3128\nPNR_CODEX_PROXY_HOST='192.0.2.50'\n" + CodexNoProxyLine + WslBootWired
            + $"SETTINGS=present\n{FullSettingsJson("http://192.0.2.50:3128")}\nSETTINGS=END\n"
            + CodexConfigInSync;
        // what the gateway-form scripts of an earlier sync look like: right port, no baked host
        var gatewayForm = "SCRIPT=present\nPORT=3128\nUSER_NAME='u1'\n"
            + "PROXYENV=present\nPNR_CODEX_PROXY_PORT=3128\n"
            + $"SETTINGS=present\n{FullSettingsJson("http://192.0.2.1:3128")}\nSETTINGS=END\n";
        var probe = inSync;
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"], ProbeOutput = _ => probe };
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var ok = await guard.ReadAsync(CancellationToken.None);
        Assert.Equal(GuardState.On, ok.Distros[0].State);
        Assert.Equal("http://192.0.2.50:3128", ok.ExpectedProxy);

        probe = gatewayForm;
        var stale = await guard.ReadAsync(CancellationToken.None);
        Assert.Equal(GuardState.Partial, stale.Distros[0].State);
        Assert.Contains("host", stale.Distros[0].Reason);
    }

    [Fact]
    public async Task WslStatusReportsCodexProxyEnvState()
    {
        // d1 carries the codex env file, d2 has none (the layer is on for both)
        var runner = new FakeWslRunner
        {
            Installed = ["d1", "d2"],
            Running = ["d1", "d2"],
            ProbeOutput = distro => distro == "d1"
                ? WslProbeInSync("u1")
                : "SCRIPT=present\nPORT=18082\nUSER_NAME='u2'\nPROXYENV=missing\n"
                  + $"SETTINGS=present\n{FullSettingsJson("http://192.0.2.1:18082")}\nSETTINGS=END\n",
        };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1"), ("d2", "u2")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var status = await guard.ReadAsync(CancellationToken.None);

        Assert.Equal(GuardState.Partial, status.State);
        Assert.Equal(GuardState.On, status.Distros[0].State);
        Assert.Equal("", status.Distros[0].Reason);
        Assert.Equal(GuardState.Partial, status.Distros[1].State);
        Assert.Contains("codex proxy env file not found", status.Distros[1].Reason);
    }

    [Fact]
    public async Task ACodexOnlyWslSyncNeedsNoGateway()
    {
        // mirrored networking (no vEthernet) or a WSL adapter gone for a moment: the Codex snippet
        // computes the address itself at every shell start, so its sync still goes through
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"] };
        var config = WslConfig("on", syncClaude: false, syncCodex: true, ("d1", "u1"));
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => null);

        var result = await guard.SyncAsync(CancellationToken.None);

        var distro = Assert.Single(result.Distros);
        Assert.False(distro.Failed, distro.Reason);
        Assert.True(distro.ProxyEnvWritten);

        // the Claude pass does bake the address: without a gateway it still fails with the reason
        var claude = new WslConfigGuard(WslConfig("on", syncClaude: true, syncCodex: false, ("d1", "u1")), runner, gatewayProvider: () => null);
        var failed = Assert.Single((await claude.SyncAsync(CancellationToken.None)).Distros);
        Assert.True(failed.Failed);
        Assert.Contains("gateway", failed.Reason);
    }

    [Fact]
    public async Task WslStatusIgnoresCodexProxyEnvWhenSyncCodexIsOff()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => "SCRIPT=present\nPORT=18082\nUSER_NAME='u1'\nPROXYENV=missing\n" + WslBootWired
                + $"SETTINGS=present\n{FullSettingsJson("http://192.0.2.1:18082")}\nSETTINGS=END\n",
        };
        var config = WslConfig("on", syncClaude: true, syncCodex: false, ("d1", "u1"));
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var status = await guard.ReadAsync(CancellationToken.None);

        Assert.Equal(GuardState.On, status.Distros[0].State);
    }

    [Fact]
    public async Task WslStatusRequiresTheCodexNetworkProxyBlockInTheDistroConfig()
    {
        var foreign = "CODEXCFG=present\n[projects.\"/work\"]\ntrust_level = \"trusted\"\nCODEXCFG=END\n";
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => WslProbeInSync("u1").Replace(CodexConfigInSync, foreign),
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var status = await guard.ReadAsync(CancellationToken.None);

        Assert.Equal(GuardState.Partial, status.Distros[0].State);
        Assert.Contains("codex config.toml does not set respect_system_proxy = false", status.Distros[0].Reason);
        Assert.Contains("codex config.toml has no network_proxy block", status.Distros[0].Reason);
    }

    [Fact]
    public async Task WslStatusRequiresTheSystemProxyFallbackFlagInTheDistroConfig()
    {
        // the fallback left on in the distro: the transport there keeps a second path too
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => WslProbeInSync("u1").Replace("system_proxy_fallback = false", "system_proxy_fallback = true"),
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var status = await guard.ReadAsync(CancellationToken.None);

        Assert.Equal(GuardState.Partial, status.Distros[0].State);
        Assert.Contains("codex config.toml sets system_proxy_fallback = true (expected false)", status.Distros[0].Reason);
    }

    [Fact]
    public async Task WslSyncWritesTheCodexNetworkProxyBlockAndKeepsForeignLines()
    {
        var foreign = "CODEXCFG=present\n[projects.\"/work\"]\ntrust_level = \"trusted\"\nCODEXCFG=END\n";
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => WslProbeInSync("u1").Replace(CodexConfigInSync, foreign),
            WriteOutput = "CODEXCFG=written\nPNR=ok\n",
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        var distro = Assert.Single(result.Distros);
        Assert.True(distro.CodexConfigWritten);
        var script = Assert.Single(runner.Scripts, s => s.User == "u1" && s.Script.Contains("CFG=\"$HOME/.codex/config.toml\""));
        var body = Encoding.UTF8.GetString(Convert.FromBase64String(
            ExtractBase64Payload(script.Script, "CFG=\"$HOME/.codex/config.toml\"")));
        Assert.Contains("trust_level = \"trusted\"", body); // the foreign project entry survives
        Assert.Contains("respect_system_proxy = false", body);
        Assert.Contains("[features.network_proxy]", body);
        Assert.Contains("allow_upstream_proxy = true", body);
        Assert.Contains("\"*\" = \"allow\"", body);

        // the next sync finds the block already in place: no config write, no backup
        runner.ProbeOutput = _ => WslProbeInSync("u1");
        runner.Scripts.Clear();
        var again = await guard.SyncAsync(CancellationToken.None);
        Assert.False(Assert.Single(again.Distros).CodexConfigWritten);
        Assert.DoesNotContain(runner.Scripts, s => s.Script.Contains("CFG=\"$HOME/.codex/config.toml\""));
    }

    [Fact]
    public async Task WslSyncRefusesAnInlineFeaturesTableInTheDistroConfig()
    {
        var inline = "CODEXCFG=present\nfeatures = { other = 1 }\nCODEXCFG=END\n";
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => WslProbeInSync("u1").Replace(CodexConfigInSync, inline),
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        var distro = Assert.Single(result.Distros);
        Assert.True(distro.Failed);
        Assert.Contains("inline table", distro.Reason);
    }

    [Theory]
    [InlineData("CODEXCFG=present\n[features]\nnetwork_proxy = true\nCODEXCFG=END\n")]
    [InlineData("CODEXCFG=present\n[features]\nnetwork_proxy = { enabled = true }\nCODEXCFG=END\n")]
    [InlineData("CODEXCFG=present\n[features]\nnetwork_proxy.enabled = true\nCODEXCFG=END\n")]
    [InlineData("CODEXCFG=present\n[features.network_proxy]\ndomains = { \"*\" = \"allow\" }\nCODEXCFG=END\n")]
    [InlineData("CODEXCFG=present\n[features.network_proxy]\ndomains.\"*\" = \"allow\"\nCODEXCFG=END\n")]
    public async Task WslSyncRefusesConflictingCodexNetworkShapesInTheDistroConfig(string configFile)
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => WslProbeInSync("u1").Replace(CodexConfigInSync, configFile),
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        var distro = Assert.Single(result.Distros);
        Assert.True(distro.Failed);
        Assert.Contains("config.toml", distro.Reason);
        Assert.DoesNotContain(runner.Scripts, s => s.Script.Contains("CFG=\"$HOME/.codex/config.toml\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WslSettingsSyncCarriesThePrivacyAndAttributionKeys()
    {
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"] };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        await guard.SyncAsync(CancellationToken.None);

        var settings = Assert.Single(runner.Scripts, s => s.User == "u1" && s.Script.Contains("SETTINGS="));
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(
            ExtractBase64Payload(settings.Script, "SETTINGS=\"$HOME/.claude/settings.json\"")));
        var root = JsonNode.Parse(json)!;
        Assert.Equal("1", (string?)root["env"]!["DISABLE_TELEMETRY"]);
        Assert.Equal("1", (string?)root["env"]!["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"]);
        Assert.False((bool)root["includeCoAuthoredBy"]!);
        Assert.Equal("", (string?)root["attribution"]!["commit"]);
        Assert.Equal("", (string?)root["attribution"]!["pr"]);
        Assert.False((bool)root["attribution"]!["sessionUrl"]!);
    }

    /// <summary>The window picks its words by the code: the English text may be reworded freely.</summary>
    [Fact]
    public async Task EveryWslReasonTheWindowTranslatesCarriesItsCode()
    {
        async Task<WslReason> LayerCode(AppConfig config) =>
            (await new WslConfigGuard(config, new FakeWslRunner { Installed = ["d1"] }).ReadAsync(CancellationToken.None)).Code;

        Assert.Equal(WslReason.LayerModeOff, await LayerCode(WslConfig("off", ("d1", "u1"))));
        Assert.Equal(WslReason.NothingToSync, await LayerCode(WslConfig("on", syncClaude: false, syncCodex: false, ("d1", "u1"))));
        Assert.Equal(WslReason.NoDistrosConfigured, await LayerCode(WslConfig("on")));
        Assert.Equal(WslReason.AutoNoneInstalled, await LayerCode(WslConfig("auto", ("d9", "u1"))));

        var runner = new FakeWslRunner { Installed = ["d1", "d2"], Running = ["d1"] };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1"), ("d2", "u1"), ("d3", "u1")), runner);

        var status = await guard.ReadAsync(CancellationToken.None);
        Assert.Equal(
            [WslReason.ScriptNotFound, WslReason.DistroNotRunning, WslReason.DistroNotInstalled],
            status.Distros.Select(d => d.Code));

        runner.WriteOutput = ""; // no completion marker: the sync of d1 fails
        var sync = await guard.SyncAsync(CancellationToken.None);
        Assert.True(sync.Distros[0].Failed);
        Assert.NotEmpty(sync.Distros[0].Error!);
        Assert.DoesNotContain("sync failed", sync.Distros[0].Error);
        Assert.Equal(WslReason.DistroNotRunning, sync.Distros[1].Code);
        Assert.Equal(WslReason.DistroNotInstalled, sync.Distros[2].Code);
    }

    [Fact]
    public void ThePolicyIsStaleOnlyWhenTheUrlMatchesButTheRequirementsAreNotOn()
    {
        EgressPolicyStatus Status(GuardState state, string current) => new(state, current, "http://127.0.0.1:1", null, null) { CodexRequirementsError = "behind" };

        Assert.True(Status(GuardState.Partial, "http://127.0.0.1:1").RequirementsStale);
        Assert.False(Status(GuardState.Partial, "http://127.0.0.1:2").RequirementsStale);
        Assert.False(Status(GuardState.On, "http://127.0.0.1:1").RequirementsStale);
    }

    /// <summary>The merged files are written only over the content the merge was made from.</summary>
    [Fact]
    public async Task WslSyncRefusesToOverwriteAFileThatChangedSinceItWasRead()
    {
        var settings = "{\n  \"model\": \"mine\"\n}\n"u8.ToArray();
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => "SCRIPT=missing\nPROXYENV=missing\nRUNNER=missing\nWSLCONF=missing\n"
                + $"SETTINGS=present\nSETTINGS=base64\n{Convert.ToBase64String(settings)}\nSETTINGS=END\nCODEXCFG=missing\n",
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        await guard.SyncAsync(CancellationToken.None);

        string ScriptOf(string marker) => Assert.Single(runner.Scripts, s => s.Script.Contains($"echo {marker}=written")).Script;
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(settings));
        Assert.Contains($"[ \"$pnr_now\" = '{hash}' ] || {{ echo \"FAILED:", ScriptOf("SETTINGS"));
        // absent at the read: it must still be absent at the write
        Assert.Contains("[ \"$pnr_now\" = '' ] || { echo \"FAILED:", ScriptOf("CODEXCFG"));
        Assert.Contains("[ \"$pnr_now\" = '' ] || { echo \"FAILED:", ScriptOf("WSLCONF"));
        // the generated files are ours to overwrite
        Assert.DoesNotContain("pnr_now", ScriptOf("SCRIPT"));
    }

    [Fact]
    public async Task WslStatusComparesEveryMaintainedValueWithTheConfig()
    {
        var probe = WslProbeInSync("u1");
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"], ProbeOutput = _ => probe };
        var config = WslConfig("on", ("d1", "u1"));
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));
        Assert.Equal(GuardState.On, (await guard.ReadAsync(CancellationToken.None)).Distros[0].State);

        async Task<WslDistroStatus> ReadWith(string changed)
        {
            probe = changed;
            return (await guard.ReadAsync(CancellationToken.None)).Distros[0];
        }

        // a bypass domain added to the config since the sync: both NO_PROXY copies are stale
        config.BypassDomains = ["corp.example"];
        var stale = await ReadWith(WslProbeInSync("u1"));
        Assert.Equal(GuardState.Partial, stale.State);
        Assert.Contains("settings NO_PROXY differs", stale.Reason);
        Assert.DoesNotContain("proxy env not in sync", stale.Reason); // NO_PROXY is reported once
        config.BypassDomains = [];

        // the Codex snippet's NO_PROXY alone
        stale = await ReadWith(WslProbeInSync("u1").Replace(CodexNoProxyLine, "    export NO_PROXY=\"localhost\"\n"));
        Assert.Equal(GuardState.Partial, stale.State);
        Assert.Contains("codex proxy env NO_PROXY", stale.Reason);

        // HTTP_PROXY of settings.json lagging behind HTTPS_PROXY
        var json = FullSettingsJson("http://192.0.2.1:18082");
        stale = await ReadWith(WslProbeInSync("u1").Replace(json, json.Replace("\"HTTP_PROXY\":\"http://192.0.2.1:18082\"", "\"HTTP_PROXY\":\"http://192.0.2.9:1\"")));
        Assert.Equal(GuardState.Partial, stale.State);
        Assert.Contains("settings HTTP_PROXY=http://192.0.2.9:1", stale.Reason);

        // the startup script serves another user
        stale = await ReadWith(WslProbeInSync("u1").Replace("USER_NAME='u1'", "USER_NAME='other'"));
        Assert.Equal(GuardState.Partial, stale.State);
        Assert.Contains("script USER_NAME=other", stale.Reason);

        // the [boot] command was removed: the startup script never runs
        stale = await ReadWith(WslProbeInSync("u1").Replace(WslBootWired, "RUNNER=ours\nWSLCONF=missing\n"));
        Assert.Equal(GuardState.Partial, stale.State);
        Assert.Contains("[boot] command", stale.Reason);
    }

    [Fact]
    public void Base64ProbeBodiesCannotForgeTheEndMarker()
    {
        var conf = "[boot]\ncommand=\"docker start things\"\nWSLCONF=END\n";
        var body = Convert.ToBase64String(Encoding.UTF8.GetBytes(conf));
        var output = $"WSLCONF=present\nWSLCONF=base64\n{body}\nWSLCONF=END\nSETTINGS=missing\n";

        var read = WslConfigGuard.ParseRead(output);

        Assert.Equal(conf, read.WslConfText);
    }

    [Fact]
    public async Task StatusOfACodexOnlyProfileDoesNotReportClaudeSettingsDrift()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => WslProbeInSync("u1").Replace(
                CodexConfigInSync,
                "CODEXCFG=present\n[features]\nrespect_system_proxy = false\nCODEXCFG=END\n"),
        };
        var guard = new WslConfigGuard(
            WslConfig("on", syncClaude: false, syncCodex: true, ("d1", "u1")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var status = await guard.ReadAsync(CancellationToken.None);

        var distro = Assert.Single(status.Distros);
        Assert.Equal(GuardState.Partial, distro.State);
        Assert.Contains("codex config.toml", distro.Reason);
        Assert.DoesNotContain("settings", distro.Reason);
    }

    [Fact]
    public async Task ADistroSettingsFileWithABomIsReadAndJudged()
    {
        // a settings.json saved with a UTF-8 BOM (an editor on the Windows side): cat keeps it
        Assert.NotNull(WslConfigGuard.ParseRead("SETTINGS=present\n\uFEFF{\"env\":{}}\nSETTINGS=END\n").SettingsRoot);

        var json = FullSettingsJson("http://192.0.2.1:18082");
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ => WslProbeInSync("u1").Replace(json, "\uFEFF" + json),
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        Assert.Equal(GuardState.On, (await guard.ReadAsync(CancellationToken.None)).Distros[0].State);
        Assert.False(Assert.Single((await guard.SyncAsync(CancellationToken.None)).Distros).Failed);
    }

    /// <summary>The same leniency as on the Windows side: Claude accepts comments and trailing commas.</summary>
    [Fact]
    public void ADistroSettingsFileWithCommentsAndTrailingCommasIsRead()
    {
        var read = WslConfigGuard.ParseRead(
            "SETTINGS=present\n{\n// mine\n\"env\":{\"HTTPS_PROXY\":\"http://192.0.2.1:18082\",},\n}\nSETTINGS=END\n");

        Assert.Equal("http://192.0.2.1:18082", read.SettingsProxy);
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("{\"env\":\"x\"}")]
    public async Task ASettingsFileThatIsNotAnObjectIsNamedAsTheReason(string json)
    {
        var probe = WslProbeInSync("u1").Replace(FullSettingsJson("http://192.0.2.1:18082"), json);
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"], ProbeOutput = _ => probe };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var distro = Assert.Single((await guard.ReadAsync(CancellationToken.None)).Distros);

        Assert.Equal(GuardState.Unknown, distro.State);
        Assert.Equal(WslReason.SettingsNotObject, distro.Code);
        Assert.Contains("is not a JSON object", distro.Reason);
    }

    [Fact]
    public async Task ACodexOnlyProfileDoesNotJudgeTheSettingsFile()
    {
        var probe = WslProbeInSync("u1").Replace(FullSettingsJson("http://192.0.2.1:18082"), "[1]");
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"], ProbeOutput = _ => probe };
        var guard = new WslConfigGuard(
            WslConfig("on", syncClaude: false, syncCodex: true, ("d1", "u1")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        Assert.NotEqual(WslReason.SettingsNotObject, Assert.Single((await guard.ReadAsync(CancellationToken.None)).Distros).Code);
    }

    [Fact]
    public async Task WslStatusReportsSettingsKeysNotSet()
    {
        // the proxy env is right but the maintained privacy/attribution keys are missing
        var probe = "SCRIPT=present\nPORT=18082\nUSER_NAME='u1'\nPROXYENV=present\nPNR_CODEX_PROXY_PORT=18082\n"
            + "SETTINGS=present\n{\"env\":{\"HTTPS_PROXY\":\"http://192.0.2.1:18082\"},\"includeCoAuthoredBy\":true}\nSETTINGS=END\n";
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"], ProbeOutput = _ => probe };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var status = await guard.ReadAsync(CancellationToken.None);

        Assert.Equal(GuardState.Partial, status.Distros[0].State);
        Assert.Contains("keys not set", status.Distros[0].Reason);
        Assert.Contains("DISABLE_TELEMETRY", status.Distros[0].Reason);
        Assert.Contains("attribution", status.Distros[0].Reason);
    }

    [Fact]
    public void CodexProxyEnvScriptExportsTheProxyToCodexShellsOnly()
    {
        var script = WslConfigGuard.BuildCodexProxyEnvScript(18082, "localhost,127.0.0.1,::1,.local,corp.example.com,.corp.example.com");

        // the marker the desktop app always passes into the distro for its own processes
        Assert.Contains("if [ -n \"${CODEX_HOME:-}\" ]; then", script);
        // the fallback: a shell started by hand to run codex
        Assert.Contains("case \"${BASH_EXECUTION_STRING:-}\" in", script);
        Assert.Contains("*codex*|*Codex*)", script);
        // the address is the WSL NAT gateway recomputed at every shell start, not 127.0.0.1
        Assert.Contains("ip route show default", script);
        Assert.Contains("export HTTP_PROXY=\"http://$_pnr_url_host:$PNR_CODEX_PROXY_PORT\"", script);
        Assert.Contains("export NODE_USE_ENV_PROXY=1", script);
        Assert.Contains("export NO_PROXY='localhost,127.0.0.1,::1,.local,corp.example.com,.corp.example.com'", script);
        // the port line is what `pnr guard status` reads back
        Assert.Contains("PNR_CODEX_PROXY_PORT=18082", script);
        Assert.DoesNotContain("127.0.0.1:18082", script);
        // the .env of CODEX_HOME is rewritten to the gateway address: the Codex core loads it over
        // the inherited environment, so the exports alone would be overridden by the loopback form
        Assert.Contains("_pnr_env=\"$CODEX_HOME/.env\"", script);
        // any of the five lines may be the stale one (a changed bypass list moves only NO_PROXY)
        foreach (var line in new[]
        {
            "HTTP_PROXY=$HTTP_PROXY", "HTTPS_PROXY=$HTTP_PROXY", "ALL_PROXY=$HTTP_PROXY",
            "NO_PROXY=$NO_PROXY", "NODE_USE_ENV_PROXY=1",
        })
        {
            Assert.Contains($"printf '%s\\n' \"$_pnr_lf\" | grep -qxF \"{line}\"", script);
        }

        Assert.Contains("print \"HTTP_PROXY=\" _proxy", script);
        Assert.Contains("print \"NO_PROXY=\" _no_proxy", script);
        Assert.Contains("print \"NODE_USE_ENV_PROXY=1\"", script);
        Assert.Contains("mv -f \"$_pnr_tmp\" \"$_pnr_dst\"", script);
    }

    [Fact]
    public void ConfigValuesInTheDistroScriptsAreShellQuoted()
    {
        // a bypass domain or a path with a quote or a dollar must stay one literal word
        var script = WslConfigGuard.BuildCodexProxyEnvScript(18082, "localhost,we\"ird$x'd.example");
        Assert.Contains("export NO_PROXY='localhost,we\"ird$x'\\''d.example'", script);
        Assert.Contains("-v _no_proxy=\"$NO_PROXY\"", script); // the .env rewrite takes the exported value
        Assert.DoesNotContain("_no_proxy='", script);

        var runner = WslConfigGuard.BuildBootRunner("/etc/wsl.d/start'up");
        Assert.Contains("SCRIPT_DIR='/etc/wsl.d/start'\\''up'", runner);
    }

    [Fact]
    public void CodexEnvRewriteIgnoresCrlfAndReplacesTheFileInOneRename()
    {
        var script = WslConfigGuard.BuildCodexProxyEnvScript(18082, "localhost");

        // a CRLF .env from the Windows side: the check ignores the CR and the rewrite drops it,
        // so a login shell does not rewrite the file again and again
        Assert.Contains("_pnr_lf=$(tr -d '\\r' < \"$_pnr_env\")", script);
        Assert.Contains("{ sub(/\\r$/, \"\") }", script);
        // parallel shells: a rename next to the target, not an in-place truncate-and-write
        Assert.Contains("mv -f \"$_pnr_tmp\" \"$_pnr_dst\"", script);
        Assert.Contains("chmod --reference=\"$_pnr_dst\" \"$_pnr_tmp\"", script);
        Assert.DoesNotContain('\r', script);
    }

    [Fact]
    public async Task WslStatusDetectsPortMismatchAndMissingScript()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1", "d3"],
            Running = ["d1", "d3"],
            ProbeOutput = distro => distro == "d1"
                ? "SCRIPT=present\nPORT=8082\nSETTINGS=missing\n"
                : "SCRIPT=missing\nSETTINGS=missing\n",
        };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1"), ("d3", "u3")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var status = await guard.ReadAsync(CancellationToken.None);
        Assert.Equal(GuardState.Partial, status.State);
        Assert.Equal(GuardState.Partial, status.Distros[0].State);
        Assert.Contains("script PORT=8082", status.Distros[0].Reason);
        Assert.Equal(GuardState.Off, status.Distros[1].State); // no script
    }

    [Fact]
    public async Task WslSyncVisitsEveryConfiguredDistroAndSkipsTheNotRunning()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1", "d2", "d3"],
            Running = ["d1", "d3"], // d2 is not running, skip without bringing it up
            ProbeOutput = _ => "SCRIPT=present\nPORT=8082\nSETTINGS=present\n{}\nSETTINGS=END\n",
        };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1"), ("d2", "u2"), ("d3", "u3")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        Assert.False(result.LayerDisabled);
        Assert.Equal(3, result.Distros.Count); // every configured distro is visited; not-running ones are skipped without being started
        var d1 = Assert.Single(result.Distros, d => d.Distro == "d1");
        var d2 = Assert.Single(result.Distros, d => d.Distro == "d2");
        Assert.False(d1.Skipped);
        Assert.Equal("http://192.0.2.1:18082", d1.ProxyUrl);
        Assert.True(d2.Skipped);
        Assert.Contains("not running", d2.Reason);

        // d1: two passes as the user (settings + codex config) and two as root (startup script + codex proxy env)
        var settings = Assert.Single(runner.Scripts, s => s.Distro == "d1" && s.User == "u1" && s.Script.Contains("SETTINGS="));
        Assert.Contains("SETTINGS=\"$HOME/.claude/settings.json\"", settings.Script);
        Assert.Contains("pnr-bak", settings.Script);
        Assert.Contains("pnr_bak \"$SETTINGS\" BACKUP", settings.Script); // the deduplicating backup helper
        Assert.DoesNotContain("cp -p \"$SETTINGS\"", settings.Script);
        var configScript = Assert.Single(runner.Scripts, s => s.Distro == "d1" && s.User == "u1" && s.Script.Contains("CFG=\"$HOME/.codex/config.toml\""));
        var configBody = Encoding.UTF8.GetString(Convert.FromBase64String(
            ExtractBase64Payload(configScript.Script, "CFG=\"$HOME/.codex/config.toml\"")));
        Assert.Contains("[features.network_proxy]", configBody);
        Assert.Contains("allow_upstream_proxy = true", configBody);
        Assert.Contains("\"*\" = \"allow\"", configBody);
        var root = Assert.Single(runner.Scripts, s => s.Distro == "d1" && s.User == "root" && s.Script.Contains("10-claude-proxy.sh"));
        Assert.Contains("/etc/wsl.d/startup/10-claude-proxy.sh", root.Script);
        Assert.Contains("pnr_bak \"$SCRIPT\" BACKUP", root.Script);
        Assert.Contains("chmod 755 \"$SCRIPT\" ||", root.Script);
        // a run cut short between the write and the chmod leaves equal bytes without the bit
        Assert.Contains("[ -x \"$SCRIPT\" ] || chmod 755 \"$SCRIPT\" ||", root.Script);
        Assert.DoesNotContain("chmod 755", settings.Script);
        Assert.DoesNotContain("[ -x", settings.Script);
        Assert.DoesNotContain("[ -x", configScript.Script);
        Assert.True(d1.SettingsWritten);
        Assert.True(d1.ScriptWritten);
        Assert.True(d1.ProxyEnvWritten);
        Assert.True(d1.CodexConfigWritten);

        // startup script contents: the app port and the distro user
        var payload = ExtractBase64Payload(root.Script, "SCRIPT='/etc/wsl.d/startup/10-claude-proxy.sh'");
        var script = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
        Assert.Contains("USER_NAME='u1'", script);
        Assert.Contains("PORT=18082", script);
        Assert.Contains("for key in proxy_keys:", script);
        Assert.Contains("env[key] = proxy", script);
        foreach (var key in ClaudeSettingsShape.ProxyEnvKeys)
        {
            Assert.Contains($"'{key}'", script);
        }

        Assert.DoesNotContain("env['NO_PROXY']", script); // the startup script does not touch NO_PROXY (mentioned only in a comment)

        // the boot-time writer must never wipe an unparseable settings.json: it reads with a
        // BOM-tolerant codec, refuses on a parse error (non-zero exit, file untouched) and
        // replaces the file through a temp file
        Assert.Contains("encoding='utf-8-sig'", script);
        Assert.Contains("sys.exit(3)", script);
        Assert.Contains("os.replace(tmp, real)", script);
        Assert.DoesNotContain("data = {}\n            except", script);

        // the script runs as root: ~/.claude is created for the user with the primary group
        // looked up, not assumed to be named like the user
        Assert.Contains("USER_GROUP=$(id -gn \"$USER_NAME\"", script);
        Assert.Contains("install -d -o \"$USER_NAME\" -g \"$USER_GROUP\"", script);
        Assert.Contains("chown \"$USER_NAME:$USER_GROUP\" \"$SETTINGS\"", script);
        Assert.DoesNotContain("mkdir -p \"$USER_HOME/.claude\"", script);

        // codex proxy env contents: the marker, the port and the bypass zones of the config
        var envPass = Assert.Single(runner.Scripts, s => s.Distro == "d1" && s.User == "root" && s.Script.Contains("ENVFILE="));
        Assert.Contains("pnr_bak \"$ENVFILE\" BACKUP", envPass.Script);
        var envPayload = ExtractBase64Payload(envPass.Script, "ENVFILE='/etc/profile.d/20-pnr-codex-proxy.sh'");
        var envScript = Encoding.UTF8.GetString(Convert.FromBase64String(envPayload));
        Assert.Contains("wsl.proxyEnvPath", envScript);
        Assert.Contains("PNR_CODEX_PROXY_PORT=18082", envScript);
        Assert.Contains("${CODEX_HOME:-}", envScript);
        Assert.Contains("export NO_PROXY=", envScript);
        // d3 is running: it is visited and written like d1
        var d3 = Assert.Single(result.Distros, d => d.Distro == "d3");
        Assert.False(d3.Skipped);
        Assert.True(d3.SettingsWritten);
    }

    [Fact]
    public async Task WslSyncLeavesCodexProxyEnvAloneWhenSyncCodexIsOff()
    {
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"] };
        var config = WslConfig("on", syncClaude: true, syncCodex: false, ("d1", "u1"));
        var guard = new WslConfigGuard(config, runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        var d1 = Assert.Single(result.Distros);
        Assert.False(d1.ProxyEnvWritten);
        Assert.DoesNotContain(runner.Scripts, s => s.Script.Contains("ENVFILE="));
    }

    [Fact]
    public async Task WslSyncReadsTheCodexProxyEnvBackupFromDistroOutput()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            WriteOutput = """
                SETTINGS=unchanged
                SCRIPT=unchanged
                BACKUP=/etc/profile.d/20-pnr-codex-proxy.sh.pnr-bak-20261013-120000
                ENVFILE=written
                PNR=ok
                """,
        };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        var d1 = Assert.Single(result.Distros);
        Assert.False(d1.SettingsWritten);
        Assert.False(d1.ScriptWritten);
        Assert.True(d1.ProxyEnvWritten);
        Assert.Equal("/etc/profile.d/20-pnr-codex-proxy.sh.pnr-bak-20261013-120000", d1.ProxyEnvBackup);
    }

    [Fact]
    public async Task WslSyncSkipsWholeLayerWhenDisabled()
    {
        var runner = new FakeWslRunner { Installed = ["d1"], Running = ["d1"] };
        var guard = new WslConfigGuard(WslConfig("off", ("d1", "u1")), runner);

        var result = await guard.SyncAsync(CancellationToken.None);
        Assert.True(result.LayerDisabled);
        Assert.Empty(runner.Scripts);
    }

    [Fact]
    public async Task WslSyncReadsBackupsAndUnchangedFlagsFromDistroOutput()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            WriteOutput = """
                SETTINGS=written
                BACKUP=settings.json.pnr-bak-20261012-190000
                SCRIPT=unchanged
                PNR=ok
                """,
        };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        var d1 = Assert.Single(result.Distros);
        Assert.False(d1.Skipped);
        Assert.True(d1.SettingsWritten);
        Assert.Equal("settings.json.pnr-bak-20261012-190000", d1.SettingsBackup);
        Assert.False(d1.ScriptWritten); // the distro confirmed the script was already current
        Assert.Null(d1.ScriptBackup);
    }

    [Fact]
    public async Task WslSyncReportsUnchangedWhenDistroConfirmsNoChange()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            WriteOutput = "SETTINGS=unchanged\nSCRIPT=unchanged\nPNR=ok\n",
        };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        var d1 = Assert.Single(result.Distros);
        Assert.False(d1.SettingsWritten);
        Assert.False(d1.ScriptWritten);
        Assert.Null(d1.SettingsBackup);
        Assert.Null(d1.ScriptBackup);
    }

    [Fact]
    public async Task WslSyncReportsADistroWhoseScriptDidNotRunAndKeepsGoing()
    {
        // a bash syntax error inside the distro does not change the wsl.exe exit code
        var runner = new FakeWslRunner
        {
            Installed = ["d1", "d2"],
            Running = ["d1", "d2"],
            WriteOutput = "bash: line 3: syntax error near unexpected token\n",
        };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1"), ("d2", "u2")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        // the failure is the distro's own result, and the next distro is still attempted
        Assert.Equal(2, result.Distros.Count);
        Assert.All(result.Distros, d => Assert.True(d.Failed));
        Assert.Contains("did not run to the end", result.Distros[0].Reason);
        Assert.Contains("syntax error", result.Distros[0].Reason);
        Assert.Contains(runner.Scripts, s => s.Distro == "d2");
    }

    [Fact]
    public async Task WslDistroWithARepeatedJsonKeyDoesNotStopTheOthers()
    {
        var runner = new FakeWslRunner
        {
            Installed = ["d1", "d2"],
            Running = ["d1", "d2"],
            ProbeOutput = distro => distro == "d1"
                ? "SCRIPT=present\nPORT=18082\nSETTINGS=present\n{\"model\":\"a\",\"model\":\"b\"}\nSETTINGS=END\n"
                : "SCRIPT=missing\nSETTINGS=missing\n",
        };
        var guard = new WslConfigGuard(
            WslConfig("on", ("d1", "u1"), ("d2", "u2")),
            runner,
            gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        var status = await guard.ReadAsync(CancellationToken.None);
        var result = await guard.SyncAsync(CancellationToken.None);

        Assert.Equal(GuardState.Unknown, status.Distros[0].State);
        Assert.Contains("failed to read", status.Distros[0].Reason);
        Assert.Equal(GuardState.Off, status.Distros[1].State);
        Assert.True(result.Distros[0].Failed);
        Assert.DoesNotContain(runner.Scripts, s => s.Distro == "d1");
        Assert.False(result.Distros[1].Failed);
        Assert.Contains(runner.Scripts, s => s.Distro == "d2");
    }

    [Fact]
    public async Task WslCallerCancellationIsNotReportedAsADistroFailure()
    {
        using var cts = new CancellationTokenSource();
        var runner = new FakeWslRunner
        {
            Installed = ["d1"],
            Running = ["d1"],
            ProbeOutput = _ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            },
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, gatewayProvider: () => IPAddress.Parse("192.0.2.1"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => guard.ReadAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => guard.SyncAsync(cts.Token));
    }

    // ----- WSL boot layer (wsl.conf [boot] command → the marked runner) -----


    [Fact]
    public void BootRunnerRefusesToReenterItself()
    {
        // a [boot] command shape the planner does not recognize ends up in 00-user-boot-command.sh
        // and calls the runner from inside the runner
        var runner = WslConfigGuard.BuildBootRunner("/etc/wsl.d/startup");

        var guardAt = runner.IndexOf("if [ -n \"${PNR_BOOT_RUNNER_ACTIVE:-}\" ]; then", StringComparison.Ordinal);
        var exportAt = runner.IndexOf("export PNR_BOOT_RUNNER_ACTIVE=1", StringComparison.Ordinal);
        var loopAt = runner.IndexOf("for script in", StringComparison.Ordinal);
        Assert.True(guardAt >= 0 && exportAt > guardAt && loopAt > exportAt, runner);
    }

    [Theory]
    [InlineData("docker start things")]
    [InlineData("sh -c \"echo ready > /tmp/x\"")]
    [InlineData("printf 'a\\n' # not a comment")]
    [InlineData("echo \\\"quoted\\\"")]
    [InlineData("echo one\n\techo two\b.")]
    public void BootCommandSurvivesAWslConfRoundTrip(string command)
    {
        var conf = WslConfigGuard.SetBootCommand("[boot]\nsystemd=true\n", command);

        Assert.Equal(command, WslConfigGuard.ExtractBootCommand(conf));
    }

    [Theory]
    [InlineData("command=service docker start # at boot", "service docker start")]
    [InlineData("command=\"echo #1\" # at boot", "echo #1")]
    [InlineData("command=sh -c \"a b\"", "sh -c a b")]
    [InlineData("command=echo \\\"a\\\"", "echo \"a\"")]
    [InlineData("command='echo a'", "'echo a'")]
    [InlineData("command=a\\qb", "a\\qb")]
    public void BootCommandIsReadTheWayWslConfParsesIt(string line, string expected) =>
        Assert.Equal(expected, WslConfigGuard.ExtractBootCommand($"[boot]\n{line}\n"));

    [Fact]
    public void WslBootLayerPlanAndWslConfEdits()
    {
        var runnerPath = "/etc/wsl.d/startup.sh";

        // the plan: recognize the already-done state, take over a foreign runner file,
        // preserve a foreign command, install on an empty slot
        Assert.Equal(WslBootPlan.AlreadyOurs, WslConfigGuard.PlanBootLayer(runnerPath, runnerPath, WslBootRunnerState.Ours));
        Assert.Equal(WslBootPlan.TakeoverRunner, WslConfigGuard.PlanBootLayer(runnerPath, runnerPath, WslBootRunnerState.Foreign));
        Assert.Equal(WslBootPlan.TakeoverRunner, WslConfigGuard.PlanBootLayer(runnerPath, runnerPath, WslBootRunnerState.Missing));
        Assert.Equal(WslBootPlan.InstallRunner, WslConfigGuard.PlanBootLayer(runnerPath, null, WslBootRunnerState.Missing));
        Assert.Equal(WslBootPlan.InstallRunner, WslConfigGuard.PlanBootLayer(runnerPath, "", WslBootRunnerState.Ours));
        Assert.Equal(WslBootPlan.AdoptForeignCommand, WslConfigGuard.PlanBootLayer(runnerPath, "docker start things", WslBootRunnerState.Missing));
        Assert.Equal(WslBootPlan.AdoptForeignCommand, WslConfigGuard.PlanBootLayer(runnerPath, "docker start things", WslBootRunnerState.Ours));

        // a command that only references the runner (a wrapper, a background or redirected
        // form) already runs it: adopting it as 00-user-boot-command.sh would make the runner
        // call itself at every boot
        foreach (var command in new[]
        {
            $"bash {runnerPath}",
            $"sh {runnerPath}",
            $"{runnerPath} &",
            $"{runnerPath} >/dev/null 2>&1",
            $"\"{runnerPath}\"",
            $"docker start things; {runnerPath}",
            $"/bin/bash {runnerPath}",
            $"/usr/bin/sh {runnerPath}",
            $"bash -l {runnerPath}",
            $"bash -e -o pipefail {runnerPath}",
            $"bash --norc -- {runnerPath}",
            $"exec {runnerPath}",
            $"exec -a boot /bin/bash -l {runnerPath}",
            $"docker start things & {runnerPath}",
            $"{runnerPath}& docker start things",
        })
        {
            Assert.Equal(WslBootPlan.AlreadyOurs, WslConfigGuard.PlanBootLayer(runnerPath, command, WslBootRunnerState.Ours));
            Assert.Equal(WslBootPlan.TakeoverRunner, WslConfigGuard.PlanBootLayer(runnerPath, command, WslBootRunnerState.Foreign));
            Assert.Equal(WslBootPlan.TakeoverRunner, WslConfigGuard.PlanBootLayer(runnerPath, command, WslBootRunnerState.Missing));
        }

        // a mere mention of the path is not execution: it is a foreign command and gets adopted
        foreach (var command in new[]
        {
            $"echo {runnerPath}",
            $"rm -f {runnerPath}",
            $"{runnerPath}.disabled",
            $"cat {runnerPath} > /dev/null",
            $"bash -n {runnerPath}",
            $"bash -lc true {runnerPath}",
            $"echo x >& {runnerPath}",
            $"echo x 2>&1 {runnerPath}",
            $"echo x &> {runnerPath}",
        })
        {
            Assert.Equal(WslBootPlan.AdoptForeignCommand, WslConfigGuard.PlanBootLayer(runnerPath, command, WslBootRunnerState.Ours));
            Assert.Equal(WslBootPlan.AdoptForeignCommand, WslConfigGuard.PlanBootLayer(runnerPath, command, WslBootRunnerState.Missing));
        }

        // extraction: quoted and unquoted, case-insensitive; wrong section and comments ignored
        Assert.Equal(runnerPath, WslConfigGuard.ExtractBootCommand("[boot]\ncommand=\"/etc/wsl.d/startup.sh\"\n"));
        Assert.Equal(runnerPath, WslConfigGuard.ExtractBootCommand("[BOOT]\nCOMMAND = /etc/wsl.d/startup.sh\n"));
        Assert.Null(WslConfigGuard.ExtractBootCommand("[user]\ncommand=\"x\"\n"));
        Assert.Null(WslConfigGuard.ExtractBootCommand("[boot]\n# command=\"x\"\n"));
        Assert.Null(WslConfigGuard.ExtractBootCommand(null));

        // edit: surgical — the command line is replaced, everything else byte for byte
        var conf = "[boot]\nsystemd=true\ncommand=\"docker start things\"\n\n[user]\ndefault=u1\n";
        Assert.Equal(
            "[boot]\nsystemd=true\ncommand=\"/etc/wsl.d/startup.sh\"\n\n[user]\ndefault=u1\n",
            WslConfigGuard.SetBootCommand(conf, runnerPath));

        // edit: the key is inserted after [boot] when missing, the section appended when missing
        Assert.Equal(
            "[boot]\ncommand=\"/etc/wsl.d/startup.sh\"\nsystemd=true\n",
            WslConfigGuard.SetBootCommand("[boot]\nsystemd=true\n", runnerPath));
        Assert.EndsWith(
            "\n\n[boot]\ncommand=\"/etc/wsl.d/startup.sh\"\n",
            WslConfigGuard.SetBootCommand("[user]\ndefault=u1\n", runnerPath));
        Assert.Equal("[boot]\ncommand=\"/etc/wsl.d/startup.sh\"\n", WslConfigGuard.SetBootCommand(null, runnerPath));

        // paths are Linux-side: no separator rewriting
        Assert.Equal("/etc/wsl.d/startup.sh", WslConfigGuard.BootRunnerPath("/etc/wsl.d/startup/10-claude-proxy.sh"));
        Assert.Equal("/etc/wsl.d/startup/00-user-boot-command.sh", WslConfigGuard.UserCommandPath("/etc/wsl.d/startup/10-claude-proxy.sh"));
    }

    /// <summary>
    /// The helper (an administrator) writes a result file only of its own shape and only inside
    /// the pinned elevated directory — the same file name anywhere else is refused, including the
    /// user-chosen paths a crafted config could name.
    /// </summary>
    [Fact]
    public void ElevatedHelperWritesTheResultFileOnlyInThePinnedDirectory()
    {
        ElevatedHelperTrust.PinnedRootOverride = Path.Combine(Path.GetTempPath(), $"pnr-guard-{Guid.NewGuid():N}");
        try
        {
            var pinned = Path.Combine(ElevatedHelperTrust.PinnedRootOverride, "PrivateNetRouting", "elevated");
            Assert.True(ElevatedHelperTrust.IsValidResultFile(Path.Combine(pinned, "elevated-guard-ban-on=0a1b2c3d.result")));
            // a side-by-side directory (the old statedir spelling) is outside, ".." or not
            Assert.False(ElevatedHelperTrust.IsValidResultFile(Path.Combine(pinned, "..", "sidecar", "elevated-guard-ban-on=0a1b2c3d.result")));
            Assert.False(ElevatedHelperTrust.IsValidResultFile(@"\\server\share\elevated-guard-ban-on=0a1b2c3d.result"));
            Assert.False(ElevatedHelperTrust.IsValidResultFile(@"C:\Windows\System32\drivers\etc\hosts"));
            Assert.False(ElevatedHelperTrust.IsValidResultFile(@"C:\x\elevated-guard-ban-on=0a1b2c3d.txt"));
            Assert.False(ElevatedHelperTrust.IsValidResultFile(@"C:\x\result"));
            Assert.False(ElevatedHelperTrust.IsValidResultFile(@"C:\x\=0a1b2c3d.result"));
            Assert.False(ElevatedHelperTrust.IsValidResultFile(@"..\elevated-guard-ban-on=0a1b2c3d.result"));
            Assert.False(ElevatedHelperTrust.IsValidResultFile(""));
        }
        finally
        {
            ElevatedHelperTrust.PinnedRootOverride = null;
        }
    }

    [Fact]
    public void ElevatedGuardHelperRefusesAForeignResultFileWithoutTouchingIt()
    {
        var target = Path.Combine(Path.GetTempPath(), $"pnr-victim-{Guid.NewGuid():N}.txt");
        File.WriteAllText(target, "precious");
        try
        {
            var code = GuardElevatedCommands.Execute(GuardElevatedCommands.BanOn, target);

            Assert.Equal(1, code);
            Assert.Equal("precious", File.ReadAllText(target));
        }
        finally
        {
            File.Delete(target);
        }
    }

    [Fact]
    public void ElevatedHelperPinsPowerShellAndHostsToTheSystem()
    {
        var config = new AppConfig { PowerShellPath = @"C:\Users\u\evil\powershell.exe" };
        config.Guard.HostsFile = @"C:\Users\u\anywhere\hosts";
        config.Codex.RequirementsPath = @"C:\Users\u\anywhere\requirements.toml";
        var logPath = Path.Combine(Path.GetTempPath(), $"pnr-pin-{Guid.NewGuid():N}.log");
        using (var log = new FileLog(logPath))
        {
            GuardElevatedCommands.PinSystemLocations(config, log);
        }

        File.Delete(logPath);
        Assert.Equal(ElevatedHelperTrust.SystemPowerShell(), config.PowerShellPath);
        Assert.Equal(ElevatedHelperTrust.SystemHostsFile(), config.Guard.HostsFile);
        Assert.Equal(ElevatedHelperTrust.SystemCodexRequirementsFile(), config.Codex.RequirementsPath);
        Assert.EndsWith(@"WindowsPowerShell\v1.0\powershell.exe", config.PowerShellPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(@"drivers\etc\hosts", config.Guard.HostsFile, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(@"OpenAI\Codex\requirements.toml", config.Codex.RequirementsPath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The scripts end with PNR=ok only when every write was verified: a failed decode, an empty
    /// payload, a failed backup or a failed replacement stops them with a FAILED line instead of
    /// truncating a settings file and reporting success.
    /// </summary>

    [Fact]
    public async Task WslSyncRunsTheCodexHalfWhenTheClaudeHalfFails()
    {
        var runner = new FakeWslRunner
        {
            Running = ["d1"],
            Installed = ["d1"],
            ProbeOutput = _ => "PYTHON3=missing\nSCRIPT=missing\nSETTINGS=missing\n",
        };
        var guard = new WslConfigGuard(WslConfig("on", ("d1", "u1")), runner, () => IPAddress.Parse("192.0.2.1"));

        var result = await guard.SyncAsync(CancellationToken.None);

        var distro = Assert.Single(result.Distros);
        Assert.True(distro.Failed);
        Assert.Contains("python3", distro.Reason);
        Assert.Contains(runner.Scripts, s => s.Script.Contains("ENVFILE=written", StringComparison.Ordinal));
        Assert.Contains(runner.Scripts, s => s.Script.Contains("CODEXCFG=written", StringComparison.Ordinal));
        Assert.DoesNotContain(runner.Scripts, s => s.Script.Contains("SETTINGS=written", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, "", null, "")]
    [InlineData(false, "", "warn", "warn")]
    [InlineData(false, "why", null, "why")]
    [InlineData(false, "why", "warn", "why; warn")]
    [InlineData(true, "why", null, "d1: {0}")]
    [InlineData(true, "why", "warn", "d1: {0}; warn")]
    public void WslDescribeKeepsTheWarningApartFromTheRest(bool distro, string reason, string? warning, string expected)
    {
        IReadOnlyList<WslDistroStatus> distros = distro ? [new("d1", true, GuardState.Off, null, null, "")] : [];
        var status = new WslConfigStatus(GuardState.Off, distros, 18082, null, reason, warning);

        var line = $"{GuardText.State(GuardState.Off)} (claude script -, codex proxy env missing)";
        Assert.Equal(expected.Replace("{0}", line, StringComparison.Ordinal), status.Describe());
    }

    [Fact]
    public void BootRunnerDoesNotWaitForTheOwnersCommand()
    {
        var runner = WslConfigGuard.BuildBootRunner("/etc/wsl.d/startup");

        // a foreground command (dockerd) would hold back every script after it, the proxy refresh included
        Assert.Contains($"USER_COMMAND='{Path.GetFileName(WslConfigGuard.UserCommandPath("/etc/wsl.d/startup/10-x.sh"))}'", runner);
        Assert.Contains("if [ \"$name\" = \"$USER_COMMAND\" ]; then\n        ( trap '' HUP; run_script \"$script\" \"$name\" ) < /dev/null &\n        continue", runner);
        Assert.DoesNotContain("\r", runner);
    }
}
