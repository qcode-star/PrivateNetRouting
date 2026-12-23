using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using System.Net;

namespace PrivateNetRouting.Tests;

public class AppConfigTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"pnr-test-{Guid.NewGuid():N}.json");

    [Fact]
    public void ValidatorRejectsNullStringsNullListElementsAndAnOverlongProfileName()
    {
        var config = new AppConfig();
        config.PowerShellPath = null!;
        config.Logging.Directory = null!;
        config.Guard.HostsBeginMarker = null!;
        config.Wsl.Distros = [null!, new WslDistroConfig { Name = "d1", User = "u1" }];
        config.Claude.BanHosts = [null!];
        config.Profile.Name = new string('x', 65);

        var errors = AppConfigValidator.Validate(config);

        Assert.Contains(errors, e => e.StartsWith("powerShellPath:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("logging.directory:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("guard.hostsBeginMarker:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("wsl.distros[0]:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("claude.banHosts[0]:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("profile.name:", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.Contains("wsl.distros[1]", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidatorRejectsMalformedBanListsAndUnsafeWslPathsAndNames()
    {
        var config = new AppConfig();
        config.Claude.BanHosts = ["ok.example", "bad host"];
        config.Codex.BanTrees = ["line\nbreak"];
        config.Claude.FirewallSubnets = ["not-a-subnet", "192.0.2.0/33"];
        config.Guard.BanProbes = ["probe?bad"];
        config.Guard.HostsComment = "# line\n0.0.0.0 evil.example";
        config.Wsl.StartupScriptPath = "/usr/local/bin/x.sh";
        config.Wsl.ProxyEnvPath = "/etc/sudoers";
        config.Wsl.Distros = [new WslDistroConfig { Name = "-rf", User = "bad user" }];

        var errors = AppConfigValidator.Validate(config);

        Assert.Contains(errors, e => e.StartsWith("claude.banHosts[1]:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("codex.banTrees[0]:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("claude.firewallSubnets[0]:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("claude.firewallSubnets[1]:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("guard.banProbes[0]:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("guard.hostsComment:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("wsl.startupScriptPath:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("wsl.proxyEnvPath:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("wsl.distros[0].name:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("wsl.distros[0].user:", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidatorRejectsUnsafeGuardIdentifiersAndFirewallGroupWildcards()
    {
        var config = new AppConfig();
        config.Guard.NrptRuleName = "line\nbreak";
        config.Guard.NrptComment = "comment\rline";
        config.Guard.FirewallGroup = "*";

        var errors = AppConfigValidator.Validate(config);
        Assert.Contains(errors, e => e.StartsWith("guard.nrptRuleName:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("guard.nrptComment:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("guard.firewallGroup:", StringComparison.Ordinal));

        config.Guard.NrptRuleName = "";
        config.Guard.NrptComment = "";
        foreach (var group in new[] { "", "?", "a*b", "[x]", "@grp", "line\nbreak" })
        {
            config.Guard.FirewallGroup = group;
            var groupErrors = AppConfigValidator.Validate(config);
            Assert.Contains(groupErrors, e => e.StartsWith("guard.nrptRuleName:", StringComparison.Ordinal));
            Assert.Contains(groupErrors, e => e.StartsWith("guard.firewallGroup:", StringComparison.Ordinal));
        }

        config.Guard.NrptRuleName = "ai'direct";
        config.Guard.FirewallGroup = "ai'direct";
        Assert.Empty(AppConfigValidator.Validate(config));
    }

    [Fact]
    public void ValidatorRejectsAnIncompleteOrOverlongSocks5CredentialPair()
    {
        var config = new AppConfig();
        config.Chain.Mode = "socks5";
        config.Chain.Socks5.User = "alice";
        config.Chain.Socks5.Password = "";
        Assert.Contains(AppConfigValidator.Validate(config), e => e.StartsWith("chain.socks5:", StringComparison.Ordinal));

        config.Chain.Socks5.Password = new string('p', 256);
        Assert.Contains(AppConfigValidator.Validate(config), e => e.Contains("1..255 UTF-8 bytes", StringComparison.Ordinal));

        config.Chain.Socks5.Password = "secret";
        Assert.DoesNotContain(AppConfigValidator.Validate(config), e => e.StartsWith("chain.socks5:", StringComparison.Ordinal));
    }

    [Fact]
    public void DerivedBanListsFollowInPlaceChanges()
    {
        var config = new AppConfig();
        config.Claude.BanHosts.Clear();
        config.Codex.BanHosts.Clear();
        config.Claude.BanTrees.Clear();
        config.Codex.BanTrees.Clear();
        Assert.Empty(config.BanHosts);
        config.Claude.BanHosts.Add("one.example");
        Assert.Contains("one.example", config.BanHosts);
        config.Codex.BanTrees.Add("two.example");
        Assert.Contains("two.example", config.BanTrees);
        Assert.Contains("two.example", config.AllBanNames);
    }

    [Fact]
    public void LoadOrCreateCreatesFileWithDefaults()
    {
        Assert.False(File.Exists(_path));
        var config = AppConfigStore.LoadOrCreate(_path);
        Assert.True(File.Exists(_path));
        Assert.Equal(AppLanguage.Auto, config.Ui.Language);
        Assert.Equal("127.0.0.1:18081", config.ForwardProxy.Listen);
        Assert.Equal("127.0.0.1:18083", config.Chain.Socks5.Upstream);
        Assert.Equal("127.0.0.1:18082", config.Chain.Tailscale.HttpListen);
        Assert.Equal(@"\\.\pipe\pnr-sidecar", config.Chain.Tailscale.Socket);
        Assert.True(config.ForwardProxy.BindWslGateway);
        Assert.True(config.ForwardProxy.DohDiscovery.Enabled); // the netmap fills the pool for a new user
        Assert.Empty(config.ForwardProxy.DohSeed); // optional; discovery is the source
        Assert.True(config.Ui.CheckUpdatesOnStart);
        Assert.False(config.Browser.IsConfigured); // the profile is created through the dialog, not by default
        Assert.Equal("", config.Profile.Name); // display only; the identity comes from --profile
        Assert.True(config.Guard.ManagePolicy); // one profile owns the machine-wide values
        Assert.True(config.Guard.ManageSystemProxy);
    }

    [Fact]
    public void UpdatePatchesOnlyTheChangedKeyAndKeepsTheRestOfTheFile()
    {
        File.WriteAllText(_path, """
            {
              // the owner's note
              "ui": { "language": "auto" },
              "myCustomKey": { "keep": "Привет <&>" },
              "forwardProxy": { "listen": "127.0.0.1:19999" }
            }
            """);

        AppConfigStore.Update(config => config.Ui.Language = "ru", _path);

        var written = File.ReadAllText(_path);
        Assert.Contains("// the owner's note", written); // the comment survives the edit
        var root = ParseWithComments(written);
        Assert.Equal("ru", (string?)root["ui"]!["language"]);
        Assert.Equal("Привет <&>", (string?)root["myCustomKey"]!["keep"]); // unknown key kept, not escaped
        Assert.Equal("127.0.0.1:19999", (string?)root["forwardProxy"]!["listen"]);
        // no defaults were pinned into the file: sections the user never wrote stay absent
        Assert.Null(root["chain"]);
        Assert.Null(root["guard"]);
        Assert.Null(root["forwardProxy"]!["bindWslGateway"]);
        Assert.Equal(["ui", "myCustomKey", "forwardProxy"], root.Select(p => p.Key).ToArray());
    }

    private static System.Text.Json.Nodes.JsonObject ParseWithComments(string json) =>
        System.Text.Json.Nodes.JsonNode.Parse(
            json,
            documentOptions: new System.Text.Json.JsonDocumentOptions
            {
                CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            })!.AsObject();

    /// <summary>A config copied from the commented template keeps every comment and its layout through a UI write.</summary>
    [Fact]
    public void UpdateEditsOnlyTheValueSpanAndKeepsCommentsAndFormatting()
    {
        const string original = """
            {
              // Interface.
              "ui": {
                // auto | en | ru
                "language":   "auto", /* spacing kept */
                "chainCardExpanded": true,
              },
              "watchdog": { "checkSeconds": 300 }, // inline section
              "forwardProxy": {
                "listen": "127.0.0.1:18081"
              }
            }
            """;
        File.WriteAllText(_path, original);

        AppConfigStore.Update(config => config.Ui.Language = "ru", _path);

        Assert.Equal(original.Replace("\"language\":   \"auto\"", "\"language\":   \"ru\""), File.ReadAllText(_path));
    }

    [Fact]
    public void UpdateEditsANestedKeyInPlace()
    {
        const string original = "{\r\n  // c\r\n  \"claude\": {\r\n    \"update\": {\r\n      \"chunkRetries\": 3 // retries\r\n    }\r\n  }\r\n}\r\n";
        File.WriteAllText(_path, original);

        AppConfigStore.Update(config => config.Claude.Update.ChunkRetries = 7, _path);

        Assert.Equal(original.Replace("\"chunkRetries\": 3", "\"chunkRetries\": 7"), File.ReadAllText(_path));
    }

    [Fact]
    public void UpdateAddsAMissingKeyMinimally()
    {
        const string original = """
            {
              // keep
              "ui": {
                "language": "en"
              },
              "watchdog": { "checkSeconds": 300 }
            }
            """;
        File.WriteAllText(_path, original);
        var defaults = new AppConfig();

        AppConfigStore.Update(
            config =>
            {
                config.Ui.ChainCardExpanded = !defaults.Ui.ChainCardExpanded; // a missing key of a multi-line object
                config.Watchdog.AutoStart = !defaults.Watchdog.AutoStart; // a missing key of an inline object
                config.Claude.Update.ChunkRetries = 9; // a whole missing section
            },
            _path);

        var written = File.ReadAllText(_path);
        Assert.Contains("// keep", written);
        Assert.Contains("\"language\": \"en\",\n    \"chainCardExpanded\": " + (!defaults.Ui.ChainCardExpanded).ToString().ToLowerInvariant(), written.Replace("\r\n", "\n"));
        Assert.Contains("{ \"checkSeconds\": 300, \"autoStart\": " + (!defaults.Watchdog.AutoStart).ToString().ToLowerInvariant() + " }", written);
        var root = ParseWithComments(written);
        Assert.Equal(9, (int)root["claude"]!["update"]!["chunkRetries"]!);
        Assert.Single(root["claude"]!.AsObject()); // only the changed leaf, no defaults pinned
        var reloaded = AppConfigStore.LoadOrCreate(_path);
        Assert.Equal(!defaults.Ui.ChainCardExpanded, reloaded.Ui.ChainCardExpanded);
        Assert.Equal(!defaults.Watchdog.AutoStart, reloaded.Watchdog.AutoStart);
        Assert.Equal(9, reloaded.Claude.Update.ChunkRetries);
    }

    /// <summary>A path the text cannot hold surgically is refused, so Update falls back to the full rewrite.</summary>
    [Fact]
    public void TextPatchRefusesAPathThroughANonObject()
    {
        Assert.Throws<InvalidDataException>(() => JsonTextPatch.Apply(
            "{ \"a\": 1 }", [new JsonTextPatch.Edit(["a", "b"], System.Text.Json.Nodes.JsonValue.Create(2))]));
        Assert.Equal(
            "{ \"A\": 2 /* c */ }",
            JsonTextPatch.Apply("{ \"A\": 1 /* c */ }", [new JsonTextPatch.Edit(["a"], System.Text.Json.Nodes.JsonValue.Create(2))]));
        Assert.Equal(
            "{ \"a\": 1, \"a\": 3 }", // of duplicates the last one is what the loader keeps
            JsonTextPatch.Apply("{ \"a\": 1, \"a\": 2 }", [new JsonTextPatch.Edit(["a"], System.Text.Json.Nodes.JsonValue.Create(3))]));
    }

    /// <summary>
    /// The text patch follows the file's own layout: a CRLF file stays CRLF (an edited value and
    /// an inserted member alike — no bare LF leaks in), the first member of an empty object lands
    /// on an indented line, and an object whose last member ends with a trailing comma takes the
    /// new member after it without losing the comma.
    /// </summary>
    [Fact]
    public void TextPatchKeepsCrLfInsertsIntoAnEmptyObjectAndKeepsATrailingComma()
    {
        System.Text.Json.Nodes.JsonNode Value(int value) => System.Text.Json.Nodes.JsonValue.Create(value);

        Assert.Equal(
            "{\r\n  \"a\": 2\r\n}\r\n",
            JsonTextPatch.Apply("{\r\n  \"a\": 1\r\n}\r\n", [new JsonTextPatch.Edit(["a"], Value(2))]));
        Assert.Equal(
            "{\r\n  \"a\": 1,\r\n  \"b\": 2\r\n}\r\n",
            JsonTextPatch.Apply("{\r\n  \"a\": 1\r\n}\r\n", [new JsonTextPatch.Edit(["b"], Value(2))]));

        Assert.Equal(
            "{\n  \"ui\": {\n    \"language\": \"ru\"\n  }\n}\n",
            JsonTextPatch.Apply("{\n  \"ui\": {\n  }\n}\n", [new JsonTextPatch.Edit(["ui", "language"], System.Text.Json.Nodes.JsonValue.Create("ru"))]));

        Assert.Equal(
            "{ \"a\": 1, \"b\": 2, }",
            JsonTextPatch.Apply("{ \"a\": 1, }", [new JsonTextPatch.Edit(["b"], Value(2))]));
        Assert.Equal(
            "{\n  \"a\": 1,\n  \"b\": 2,\n}\n",
            JsonTextPatch.Apply("{\n  \"a\": 1,\n}\n", [new JsonTextPatch.Edit(["b"], Value(2))]));
    }

    /// <summary>A comment on the last line belongs to that line, not to the key inserted after it.</summary>
    [Theory]
    [InlineData("{\n  \"a\": 1 // one\n}\n", "{\n  \"a\": 1, // one\n  \"b\": 2\n}\n")]
    [InlineData("{\n  \"a\": 1 /* one */\n}\n", "{\n  \"a\": 1, /* one */\n  \"b\": 2\n}\n")]
    [InlineData("{\n  \"a\": 1, // one\n}\n", "{\n  \"a\": 1, // one\n  \"b\": 2,\n}\n")]
    [InlineData("{\r\n  \"a\": 1 // one\r\n}\r\n", "{\r\n  \"a\": 1, // one\r\n  \"b\": 2\r\n}\r\n")]
    [InlineData("{\n  \"a\": \"x//y\"\n}\n", "{\n  \"a\": \"x//y\",\n  \"b\": 2\n}\n")]
    [InlineData("{\n  \"a\": 1 /* one\n  two */\n}\n", "{\n  \"a\": 1,\n  \"b\": 2 /* one\n  two */\n}\n")]
    public void AnInsertedKeyLeavesTheTrailingCommentOnItsLine(string original, string expected)
    {
        var patched = JsonTextPatch.Apply(original, [new JsonTextPatch.Edit(["b"], System.Text.Json.Nodes.JsonValue.Create(2))]);

        Assert.Equal(expected, patched);
        using var document = System.Text.Json.JsonDocument.Parse(
            patched,
            new System.Text.Json.JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = System.Text.Json.JsonCommentHandling.Skip });
        Assert.Equal(2, document.RootElement.GetProperty("b").GetInt32());
    }

    [Fact]
    public void UpdateThatChangesNothingDoesNotTouchTheFile()
    {
        const string original = "{\n  // keep me\n  \"ui\": { \"language\": \"ru\" }\n}\n";
        File.WriteAllText(_path, original);

        AppConfigStore.Update(config => config.Ui.Language = "ru", _path);

        Assert.Equal(original, File.ReadAllText(_path)); // the comment survives a no-op
    }

    [Fact]
    public void UpdateWritesAKeyThatWasOnlyADefaultBefore()
    {
        File.WriteAllText(_path, "{ \"ui\": { } }");

        AppConfigStore.Update(config => config.Ui.ChainCardExpanded = !config.Ui.ChainCardExpanded, _path);

        var reloaded = AppConfigStore.LoadOrCreate(_path);
        Assert.Equal(!new AppConfig().Ui.ChainCardExpanded, reloaded.Ui.ChainCardExpanded);
        Assert.Null(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(_path))!["chain"]);
    }

    // ----- validation: per-key messages instead of a crash deep in the composition -----

    private string LoadError(string json)
    {
        File.WriteAllText(_path, json);
        return Assert.Throws<InvalidDataException>(() => AppConfigStore.LoadOrCreate(_path)).Message;
    }

    [Fact]
    public void ValidationNamesTheKeyOfAHostNameWherePortAndIpAreParsed()
    {
        var message = LoadError("""{ "forwardProxy": { "listen": "localhost:18081" } }""");

        Assert.Contains("forwardProxy.listen", message);
        Assert.Contains("IP:port", message);
    }

    [Fact]
    public void ValidationRejectsPortsOutOfRangeAndTheEmptyHttpUpstreamOfTheHttpMode()
    {
        Assert.Contains("chain.socks5.upstream", LoadError("""{ "chain": { "mode": "socks5", "socks5": { "upstream": "127.0.0.1:99999" } } }"""));
        var http = LoadError("""{ "chain": { "mode": "http" } }""");
        Assert.Contains("chain.http.upstream", http);
        Assert.DoesNotContain("socks5", http); // the error is about the http mode, not "socks5: upstream must be an IP"
    }

    [Fact]
    public void ValidationChecksOnlyTheEndpointsOfTheModeInUse()
    {
        // the template's empty HTTP upstream does not matter to a socks5 setup
        File.WriteAllText(_path, """{ "chain": { "mode": "socks5" } }""");

        Assert.Equal(ChainMode.Socks5, AppConfigStore.LoadOrCreate(_path).Chain.EffectiveMode);
    }

    [Fact]
    public void ValidationRejectsNullSectionsAndListsAndNonsenseTimings()
    {
        Assert.Contains("ui: must not be null", LoadError("""{ "ui": null }"""));
        Assert.Contains("bypassDomains: must not be null", LoadError("""{ "bypassDomains": null }"""));
        Assert.Contains("forwardProxy.dohSeed: must not be null", LoadError("""{ "forwardProxy": { "dohSeed": null } }"""));

        var timings = LoadError("""{ "watchdog": { "checkSeconds": 0 }, "claude": { "update": { "chunkBytes": 0 } }, "restartGraceSeconds": 0 }""");
        Assert.Contains("watchdog.checkSeconds", timings);
        Assert.Contains("claude.update.chunkBytes", timings);
        Assert.Contains("restartGraceSeconds", timings); // every problem at once, not one per start
    }

    [Fact]
    public void ValidationRejectsNonsenseDohTimings()
    {
        var timings = LoadError(
            """{ "forwardProxy": { "dohRefreshSeconds": 0, "dohProbeTimeoutSeconds": -1, "dohDeadCooldownSeconds": 0, "cacheTtlMinSeconds": 0 } }""");

        Assert.Contains("forwardProxy.dohRefreshSeconds", timings);
        Assert.Contains("forwardProxy.dohProbeTimeoutSeconds", timings);
        Assert.Contains("forwardProxy.dohDeadCooldownSeconds", timings);
        Assert.Contains("forwardProxy.cacheTtlMinSeconds", timings);
    }

    public static IEnumerable<object[]> TimingKeys()
    {
        yield return ["forwardProxy.dohTimeoutSeconds"];
        yield return ["forwardProxy.workerStartWaitSeconds"];
        yield return ["forwardProxy.workerStopWaitSeconds"];
        yield return ["forwardProxy.handoverLockWaitSeconds"];
        yield return ["forwardProxy.activityTouchIntervalSeconds"];
        yield return ["watchdog.workerStartWaitSeconds"];
        yield return ["watchdog.workerStopWaitSeconds"];
        yield return ["claude.update.retryDelaySeconds"];
        yield return ["claude.update.journalMaxEvents"];
        yield return ["chain.tailscale.daemonWaitSeconds"];
        yield return ["chain.tailscale.keeperCheckSeconds"];
        yield return ["chain.tailscale.upTimeoutSeconds"];
        yield return ["chain.tailscale.loginWaitSeconds"];
        yield return ["chain.tailscale.cliTimeoutSeconds"];
        yield return ["chain.tailscale.uacWaitSeconds"];
    }

    [Theory]
    [MemberData(nameof(TimingKeys))]
    public void ValidationRejectsNonPositiveAndOverlongTimings(string key)
    {
        var upper = key == "claude.update.journalMaxEvents" ? 100_001 : 86_401;
        foreach (var value in new[] { 0, -1, upper })
        {
            var config = new AppConfig();
            SetTiming(config, key, value);
            var errors = AppConfigValidator.Validate(config);

            Assert.Contains(errors, e => e.StartsWith(key + ":", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ValidationSkipsTailscaleWaitsInAnExternalMode()
    {
        var config = new AppConfig { Chain = { Mode = "socks5" } };
        config.Chain.Socks5.Upstream = "192.0.2.10:1080";
        config.Chain.Tailscale.DaemonWaitSeconds = 0;
        config.Chain.Tailscale.UacWaitSeconds = 0;

        Assert.Empty(AppConfigValidator.Validate(config));
    }

    [Fact]
    public void ValidationStillAllowsZeroWhereZeroHasMeaning()
    {
        var config = new AppConfig();
        config.CloseWaitSeconds = 0;
        config.KillSettleSeconds = 0;
        config.Claude.Update.ChunkRetries = 0;

        Assert.Empty(AppConfigValidator.Validate(config));
    }

    private static void SetTiming(AppConfig config, string key, int value)
    {
        switch (key)
        {
            case "forwardProxy.dohTimeoutSeconds":
                config.ForwardProxy.DohTimeoutSeconds = value;
                break;
            case "forwardProxy.workerStartWaitSeconds":
                config.ForwardProxy.WorkerStartWaitSeconds = value;
                break;
            case "forwardProxy.workerStopWaitSeconds":
                config.ForwardProxy.WorkerStopWaitSeconds = value;
                break;
            case "forwardProxy.handoverLockWaitSeconds":
                config.ForwardProxy.HandoverLockWaitSeconds = value;
                break;
            case "forwardProxy.activityTouchIntervalSeconds":
                config.ForwardProxy.ActivityTouchIntervalSeconds = value;
                break;
            case "watchdog.workerStartWaitSeconds":
                config.Watchdog.WorkerStartWaitSeconds = value;
                break;
            case "watchdog.workerStopWaitSeconds":
                config.Watchdog.WorkerStopWaitSeconds = value;
                break;
            case "claude.update.retryDelaySeconds":
                config.Claude.Update.RetryDelaySeconds = value;
                break;
            case "claude.update.journalMaxEvents":
                config.Claude.Update.JournalMaxEvents = value;
                break;
            case "chain.tailscale.daemonWaitSeconds":
                config.Chain.Tailscale.DaemonWaitSeconds = value;
                break;
            case "chain.tailscale.keeperCheckSeconds":
                config.Chain.Tailscale.KeeperCheckSeconds = value;
                break;
            case "chain.tailscale.upTimeoutSeconds":
                config.Chain.Tailscale.UpTimeoutSeconds = value;
                break;
            case "chain.tailscale.loginWaitSeconds":
                config.Chain.Tailscale.LoginWaitSeconds = value;
                break;
            case "chain.tailscale.cliTimeoutSeconds":
                config.Chain.Tailscale.CliTimeoutSeconds = value;
                break;
            case "chain.tailscale.uacWaitSeconds":
                config.Chain.Tailscale.UacWaitSeconds = value;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(key), key, null);
        }
    }

    [Fact]
    public void ValidationRejectsInvertedCacheTtlBounds()
    {
        var message = LoadError("""{ "forwardProxy": { "cacheTtlMinSeconds": 600, "cacheTtlMaxSeconds": 60 } }""");

        Assert.Contains("forwardProxy.cacheTtlMaxSeconds", message);
        Assert.Contains("cacheTtlMinSeconds", message); // the error names both keys
    }

    [Fact]
    public void ValidationRejectsAZeroKeepWindow()
    {
        // keep=0 would leave the shifted .1 forever: the age chain is never deleted, "beyond
        // keep — deleted" would be a lie
        Assert.Contains("logging.keep", LoadError("""{ "logging": { "keep": 0 } }"""));
    }

    [Fact]
    public void ValidationRejectsAChainSocketThatWouldChangeTheCommandLine()
    {
        var config = new AppConfig();
        config.Chain.Tailscale.Socket = @"\\.\pipe\x"" & echo pwned";

        var errors = AppConfigValidator.Validate(config);

        Assert.Contains(errors, error => error.StartsWith("chain.tailscale.socket", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidationRejectsChainPathsThatAreRelativeOrCarryCmdMetacharacters()
    {
        var config = new AppConfig();
        config.Chain.Tailscale.StateDir = @"relative\sidecar";
        config.Chain.Tailscale.TailscaledPath = @"C:\tools\tailscaled.exe & calc";
        config.Chain.Tailscale.CliPath = @"""C:\tools\tailscale.exe""";

        var errors = AppConfigValidator.Validate(config);

        Assert.Contains(
            errors,
            error => error.StartsWith("chain.tailscale.stateDir", StringComparison.Ordinal) && error.Contains("absolute"));
        Assert.Contains(
            errors,
            error => error.StartsWith("chain.tailscale.tailscaledPath", StringComparison.Ordinal) && error.Contains("metacharacter"));
        Assert.Contains(errors, error => error.StartsWith("chain.tailscale.cliPath", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidationSkipsTheUnusedTailscalePathsInAnExternalMode()
    {
        var config = new AppConfig { Chain = { Mode = "socks5" } };
        config.Chain.Tailscale.Socket = "";
        config.Chain.Tailscale.StateDir = "";
        config.Chain.Socks5.Upstream = "192.0.2.10:1080";

        Assert.Empty(AppConfigValidator.Validate(config));
    }

    [Fact]
    public void AMaliciousSocketIsAConfigErrorNamingTheKey()
    {
        var message = LoadError("""{ "chain": { "tailscale": { "socket": "\\\\.\\pipe\\x\" & echo pwned" } } }""");

        Assert.Contains("chain.tailscale.socket", message);
        Assert.Contains("named-pipe", message);
    }

    [Fact]
    public void ReloadKeepsTheRunningProxyAndChainButCopiesTheWatchdogInPlace()
    {
        var running = AppConfigStore.LoadOrCreate(_path);
        var watchdog = running.Watchdog;
        var forwardProxy = running.ForwardProxy;
        var chain = running.Chain;
        File.WriteAllText(_path, """
            { "forwardProxy": { "listen": "127.0.0.1:19999" },
              "chain": { "mode": "socks5" },
              "watchdog": { "autoStart": false, "checkSeconds": 77 },
              "ui": { "language": "ru" } }
            """);

        var restartRequired = AppConfigStore.ReloadInto(running, _path);

        Assert.True(restartRequired);
        Assert.Same(forwardProxy, running.ForwardProxy);
        Assert.Same(chain, running.Chain);
        Assert.Equal("127.0.0.1:18081", running.ForwardProxy.Listen);
        Assert.Same(watchdog, running.Watchdog); // the stopper supervisor holds this very object
        Assert.False(running.Watchdog.AutoStart);
        Assert.Equal(77, running.Watchdog.CheckSeconds);
        Assert.Equal("ru", running.Ui.Language);
    }

    [Fact]
    public void ReloadAppliesTheUpdaterSectionsInPlaceForCapturedReferences()
    {
        var running = AppConfigStore.LoadOrCreate(_path);
        var capturedClaudeUpdate = running.Claude.Update;
        var capturedCodexUpdate = running.Codex.Update;
        var capturedCodexWsl = running.Codex.Wsl;
        File.WriteAllText(_path, """
            { "claude": { "update": { "chunkBytes": 1048576, "parallelChunks": 7 } },
              "codex": { "update": { "updateTimeoutSeconds": 555 }, "wsl": { "windowsCliPath": "bin\\codex.exe" } } }
            """);

        var restartRequired = AppConfigStore.ReloadInto(running, _path);

        Assert.False(restartRequired);
        Assert.Same(capturedClaudeUpdate, running.Claude.Update); // the helpers hold this very instance
        Assert.Same(capturedCodexUpdate, running.Codex.Update);
        Assert.Equal(1048576, capturedClaudeUpdate.ChunkBytes);
        Assert.Equal(7, capturedClaudeUpdate.ParallelChunks);
        Assert.Equal(555, capturedCodexUpdate.UpdateTimeoutSeconds);
        Assert.Same(capturedCodexWsl, running.Codex.Wsl); // the Windows CLI probe holds this very instance
        Assert.Equal(@"bin\codex.exe", capturedCodexWsl.WindowsCliPath);
    }

    /// <summary>
    /// The composition hands some values to its components as copies (the log files, the
    /// PowerShell runners, the application markers, the WSL distro list): a reload that changes
    /// them asks for a restart instead of claiming they apply.
    /// </summary>
    [Theory]
    [InlineData("""{ "logging": { "level": "debug" } }""")]
    [InlineData("""{ "powerShellPath": "C:\\Tools\\pwsh.exe" }""")]
    [InlineData("""{ "claude": { "aliasPath": "C:\\Tools\\claude.exe" } }""")]
    [InlineData("""{ "codex": { "processName": "codex-renamed" } }""")]
    [InlineData("""{ "codex": { "requirementsPath": "C:\\Sample\\requirements.toml" } }""")]
    [InlineData("""{ "wsl": { "distros": [ { "name": "Sample", "user": "user" } ] } }""")]
    [InlineData("""{ "profile": { "name": "work" } }""")]
    public void ReloadOfAValueCapturedAtCompositionNeedsARestart(string json)
    {
        var running = AppConfigStore.LoadOrCreate(_path);
        File.WriteAllText(_path, json);

        Assert.True(AppConfigStore.ReloadInto(running, _path));
        if (json.Contains("\"profile\"", StringComparison.Ordinal))
        {
            Assert.Equal("work", running.Profile.Name); // the reloaded profile section is copied too
        }
    }

    [Fact]
    public void ReloadOfAChangedDistroUserNeedsARestart()
    {
        File.WriteAllText(_path, """{ "wsl": { "distros": [ { "name": "Sample", "user": "first" } ] } }""");
        var running = AppConfigStore.LoadOrCreate(_path);
        File.WriteAllText(_path, """{ "wsl": { "distros": [ { "name": "Sample", "user": "second" } ] } }""");

        Assert.True(AppConfigStore.ReloadInto(running, _path));
    }

    [Theory]
    [InlineData("claude.update.feedTimeoutSeconds")]
    [InlineData("codex.update.updateTimeoutSeconds")]
    [InlineData("codex.wsl.timeoutSeconds")]
    [InlineData("browser.probeTimeoutSeconds")]
    public void ValidationBoundsTheClampedTimeoutsFromAboveOnly(string key)
    {
        foreach (var (value, rejected) in new[] { (-1, false), (0, false), (2_073_600, false), (2_073_601, true) })
        {
            var config = new AppConfig();
            switch (key)
            {
                case "claude.update.feedTimeoutSeconds":
                    config.Claude.Update.FeedTimeoutSeconds = value;
                    break;
                case "codex.update.updateTimeoutSeconds":
                    config.Codex.Update.UpdateTimeoutSeconds = value;
                    break;
                case "codex.wsl.timeoutSeconds":
                    config.Codex.Wsl.TimeoutSeconds = value;
                    break;
                default:
                    config.Browser.ProbeTimeoutSeconds = value;
                    break;
            }

            var errors = AppConfigValidator.Validate(config);

            Assert.Equal(rejected, errors.Any(e => e.StartsWith(key + ":", StringComparison.Ordinal)));
        }
    }

    [Fact]
    public void ReloadOfAnUnchangedProxyAndChainNeedsNoRestart()
    {
        var running = AppConfigStore.LoadOrCreate(_path);

        Assert.False(AppConfigStore.ReloadInto(running, _path));
    }

    [Fact]
    public void ConsecutiveReloadsAgainstTheCompositionSnapshotBothNeedARestartUntilTheValueIsRestored()
    {
        var running = AppConfigStore.LoadOrCreate(_path);
        var captured = AppConfigStore.CapturedAtComposition(running);
        File.WriteAllText(_path, """{ "logging": { "level": "debug" } }""");

        // the first reload copies the fresh logging section into the running config; the restart
        // verdict still compares against the snapshot the application was composed with
        Assert.True(AppConfigStore.ReloadInto(running, _path, captured));
        Assert.True(AppConfigStore.ReloadInto(running, _path, captured));

        File.WriteAllText(_path, """{ "logging": { "level": "info" } }""");
        Assert.False(AppConfigStore.ReloadInto(running, _path, captured));
    }

    [Fact]
    public async Task UpdateWithoutCreateMissingFailsOnAMissingFile()
    {
        File.Delete(_path);

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => AppConfigStore.UpdateAsync(config => config.Ui.Language = "ru", _path, createMissing: false));

        Assert.False(File.Exists(_path));
    }

    [Fact]
    public async Task UpdateAsyncAppliesTheMutationOffTheCallerThread()
    {
        File.WriteAllText(_path, """{ "ui": { "language": "en" } }""");

        await AppConfigStore.UpdateAsync(config => config.Ui.Language = "ru", _path);

        Assert.Equal("ru", AppConfigStore.LoadOrCreate(_path).Ui.Language);
    }

    /// <summary>
    /// A quick on→off (or a run of language picks) must land on disk in the order it was asked
    /// for: the asynchronous writes are queued, never raced on the thread pool and the write lock.
    /// </summary>
    [Fact]
    public async Task UpdateAsyncWritesInTheOrderTheyWereAskedFor()
    {
        AppConfigStore.LoadOrCreate(_path);
        using var release = new ManualResetEventSlim();
        var applied = new List<int>();
        var first = AppConfigStore.UpdateAsync(
            config =>
            {
                release.Wait(TimeSpan.FromSeconds(10)); // holds the write lock while the rest queue up
                applied.Add(0);
                config.Watchdog.CheckSeconds = 1000;
            },
            _path);
        var rest = Enumerable.Range(1, 20)
            .Select(i => AppConfigStore.UpdateAsync(
                config =>
                {
                    lock (applied)
                    {
                        applied.Add(i);
                    }

                    config.Watchdog.CheckSeconds = 1000 + i;
                },
                _path))
            .ToList();
        await Task.Delay(200);
        release.Set();

        await Task.WhenAll(rest.Prepend(first));

        Assert.Equal(Enumerable.Range(0, 21), applied);
        Assert.Equal(1020, AppConfigStore.LoadOrCreate(_path).Watchdog.CheckSeconds);
    }

    /// <summary>Back-to-back writes from one caller (a quick on→off): the last asked-for value wins every time.</summary>
    [Fact]
    public async Task BackToBackUpdatesLeaveTheLastValue()
    {
        AppConfigStore.LoadOrCreate(_path);
        for (var round = 0; round < 100; round++)
        {
            var on = AppConfigStore.UpdateAsync(config => config.Watchdog.AutoStart = true, _path);
            var off = AppConfigStore.UpdateAsync(config => config.Watchdog.AutoStart = false, _path);
            await Task.WhenAll(on, off);

            Assert.False(AppConfigStore.LoadOrCreate(_path).Watchdog.AutoStart, $"round {round}");
        }
    }

    [Fact]
    public async Task AFailedQueuedUpdateDoesNotStopTheNextOne()
    {
        AppConfigStore.LoadOrCreate(_path);

        var failing = AppConfigStore.UpdateAsync(_ => throw new InvalidOperationException("broken mutation"), _path);
        var next = AppConfigStore.UpdateAsync(config => config.Ui.Language = "ru", _path);

        await Assert.ThrowsAsync<InvalidOperationException>(() => failing);
        await next;
        Assert.Equal("ru", AppConfigStore.LoadOrCreate(_path).Ui.Language);
    }

    [Fact]
    public void TheDefaultConfigIsValid()
        => Assert.Empty(AppConfigValidator.Validate(new AppConfig()));

    [Theory]
    [InlineData("0.0.0.0:18081")]
    [InlineData("[::]:18081")]
    [InlineData("[::ffff:0.0.0.0]:18081")]
    [InlineData("::1:18081")] // without brackets the port is ambiguous and the client URL invalid
    public void ListenAddressesThatOpenTheNetworkOrLackBracketsAreRejected(string listen)
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = listen;
        config.Chain.Tailscale.SocksListen = listen;
        config.Chain.Tailscale.HttpListen = listen;

        var errors = AppConfigValidator.Validate(config);

        Assert.Contains(errors, error => error.StartsWith("forwardProxy.listen", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.StartsWith("chain.tailscale.socksListen", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.StartsWith("chain.tailscale.httpListen", StringComparison.Ordinal));
    }

    [Fact]
    public void ABracketedIpv6LoopbackListenIsAccepted()
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = "[::1]:18081";

        Assert.Empty(AppConfigValidator.Validate(config));
    }

    [Fact]
    public void ForwardProxyListenIsValidatedOnlyWhereTheLocalProxyRuns()
    {
        static AppConfig With(string mode, bool enabled, string listen)
        {
            var config = new AppConfig();
            config.Chain.Mode = mode;
            config.Chain.Socks5.Upstream = "192.0.2.10:1080";
            config.Chain.Http.Upstream = "192.0.2.10:3128";
            config.ForwardProxy.Enabled = enabled;
            config.ForwardProxy.Listen = listen;
            return config;
        }

        static bool ListenFlagged(AppConfig config) =>
            AppConfigValidator.Validate(config).Any(error => error.StartsWith("forwardProxy.listen", StringComparison.Ordinal));

        // the local proxy runs: a bad value or port 0 (clients could not connect to it) is rejected
        Assert.True(ListenFlagged(With("tailscale", true, "localhost:18081")));
        Assert.True(ListenFlagged(With("socks5", true, "127.0.0.1:0")));
        Assert.True(ListenFlagged(With("tailscale", true, "")));

        // the skipped shapes never read it
        Assert.False(ListenFlagged(With("http", true, "")));
        Assert.False(ListenFlagged(With("http", false, "not-an-endpoint")));
        Assert.False(ListenFlagged(With("socks5", false, "127.0.0.1:0")));

        // the upstream clients point at instead keeps its port check
        var httpZero = With("http", true, "");
        httpZero.Chain.Http.Upstream = "192.0.2.10:0";
        Assert.Contains(AppConfigValidator.Validate(httpZero), error => error.StartsWith("chain.http.upstream", StringComparison.Ordinal));
    }

    [Fact]
    public void TheHeadTimeoutHasItsOwnSettingAndMustBePositive()
    {
        var config = new AppConfig();
        Assert.Equal(30, config.Claude.Update.HeadTimeoutSeconds);

        config.Claude.Update.HeadTimeoutSeconds = 0;

        Assert.Contains(AppConfigValidator.Validate(config), error => error.Contains("claude.update.headTimeoutSeconds"));
    }

    [Fact]
    public void SaveReplacesTheFileInOneStepAndLeavesNoTempFile()
    {
        AppConfigStore.LoadOrCreate(_path);
        var config = AppConfigStore.LoadOrCreate(_path);
        config.Ui.Language = "ru";

        AppConfigStore.Save(config, _path);

        Assert.Equal("ru", AppConfigStore.LoadOrCreate(_path).Ui.Language);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_path)!, Path.GetFileName(_path) + ".*.tmp"));
    }

    [Fact]
    public async Task ConcurrentUpdatesNeitherCollideNorLoseAChange()
    {
        AppConfigStore.LoadOrCreate(_path);

        await Task.WhenAll(
            Task.Run(() => AppConfigStore.Update(config => config.Ui.Language = "ru", _path)),
            Task.Run(() => AppConfigStore.Update(config => config.Ui.ChainCardExpanded = !new AppConfig().Ui.ChainCardExpanded, _path)),
            Task.Run(() => AppConfigStore.Update(config => config.Ui.GuardsCardExpanded = !new AppConfig().Ui.GuardsCardExpanded, _path)),
            Task.Run(() => AppConfigStore.Update(config => config.Watchdog.AutoStart = !new AppConfig().Watchdog.AutoStart, _path)));

        var reloaded = AppConfigStore.LoadOrCreate(_path);
        Assert.Equal("ru", reloaded.Ui.Language);
        Assert.Equal(!new AppConfig().Ui.ChainCardExpanded, reloaded.Ui.ChainCardExpanded);
        Assert.Equal(!new AppConfig().Ui.GuardsCardExpanded, reloaded.Ui.GuardsCardExpanded);
        Assert.Equal(!new AppConfig().Watchdog.AutoStart, reloaded.Watchdog.AutoStart);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_path)!, Path.GetFileName(_path) + ".*.tmp"));
    }

    /// <summary>The existing file is replaced in place (File.Replace): its attributes survive the save.</summary>
    [Fact]
    public void SaveKeepsTheAttributesOfTheExistingFile()
    {
        AppConfigStore.LoadOrCreate(_path);
        File.SetAttributes(_path, File.GetAttributes(_path) | FileAttributes.Hidden);
        try
        {
            AppConfigStore.Update(config => config.Ui.Language = "ru", _path);

            Assert.True(File.GetAttributes(_path).HasFlag(FileAttributes.Hidden));
            Assert.Equal("ru", AppConfigStore.LoadOrCreate(_path).Ui.Language);
        }
        finally
        {
            File.SetAttributes(_path, FileAttributes.Normal);
        }
    }

    /// <summary>A symlinked config is written through to its target; the link stays a link.</summary>
    [Fact]
    public void SaveWritesThroughASymlinkedConfig()
    {
        var dir = Directory.CreateTempSubdirectory("pnr-config-link-").FullName;
        try
        {
            var target = Path.Combine(dir, "real.json");
            var link = Path.Combine(dir, "appsettings.json");
            AppConfigStore.LoadOrCreate(target);
            try
            {
                File.CreateSymbolicLink(link, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return; // creating symlinks needs the privilege (developer mode or admin): nothing to check here
            }

            AppConfigStore.Update(config => config.Ui.Language = "ru", link);

            Assert.NotNull(new FileInfo(link).LinkTarget);
            Assert.Equal("ru", AppConfigStore.LoadOrCreate(target).Ui.Language);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AFailedSaveKeepsThePreviousConfigIntact()
    {
        AppConfigStore.LoadOrCreate(_path);
        var before = File.ReadAllText(_path);
        var tempPattern = Path.GetFileName(_path) + ".*.tmp";

        // the config itself is held open without write or delete sharing (an editor, a scanner):
        // the temp file is written, then the replace over the real target fails
        using (var holder = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Record.Exception(() => AppConfigStore.Update(config => config.Ui.Language = "ru", _path));

            Assert.True(error is IOException or UnauthorizedAccessException, $"unexpected: {error}");
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_path)!, tempPattern));
            Assert.Equal(before, File.ReadAllText(_path));
        }

        Assert.Equal(before, File.ReadAllText(_path));
        Assert.Equal(AppLanguage.Auto, AppConfigStore.LoadOrCreate(_path).Ui.Language);

        // the same for a full save
        using (new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Record.Exception(() => AppConfigStore.Save(new AppConfig { Ui = { Language = "ru" } }, _path));

            Assert.True(error is IOException or UnauthorizedAccessException, $"unexpected: {error}");
        }

        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_path)!, tempPattern));
        Assert.Equal(before, File.ReadAllText(_path));
    }

    [Fact]
    public void LoadWaitsOutAShortSharingViolation()
    {
        AppConfigStore.LoadOrCreate(_path);

        // a reader-hostile holder (no sharing at all) that lets go after a moment — from a thread
        // of its own: under the load of a full run a pool thread can come later than the
        // loader's retry window, and the test would fail for the scheduler, not for the loader
        var holder = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.None);
        var release = new Thread(() =>
        {
            Thread.Sleep(150);
            holder.Dispose();
        });
        release.Start();

        var config = AppConfigStore.LoadOrCreate(_path);

        Assert.NotNull(config);
        release.Join();
    }

    [Fact]
    public void FirstRunFileKeepsEnvironmentVariablesUnexpanded()
    {
        var config = AppConfigStore.LoadOrCreate(_path);

        var text = File.ReadAllText(_path);
        Assert.Contains("%LOCALAPPDATA%", text);
        Assert.DoesNotContain(Environment.ExpandEnvironmentVariables("%LOCALAPPDATA%").Replace("\\", "\\\\"), text);
        Assert.DoesNotContain("%", config.Claude.Update.CacheDir); // the returned copy is expanded
    }

    [Fact]
    public void RoundTripsChangedValues()
    {
        var config = AppConfigStore.LoadOrCreate(_path);
        config.ForwardProxy.Listen = "127.0.0.1:9999";
        config.ForwardProxy.DohSeed = ["http://203.0.113.10:8480/dns-query"];
        AppConfigStore.Save(config, _path);

        var loaded = AppConfigStore.LoadOrCreate(_path);
        Assert.Equal("127.0.0.1:9999", loaded.ForwardProxy.Listen);
        Assert.Equal(["http://203.0.113.10:8480/dns-query"], loaded.ForwardProxy.DohSeed);
    }

    [Fact]
    public void ExpandsEnvironmentVariablesInPaths()
    {
        File.WriteAllText(_path, """
            {
              "forwardProxy": {
                "listen": "127.0.0.1:18082",
                "activityMarkerPath": "%TEMP%\\marker-file"
              },
              "chain": {
                "tailscale": {
                  "stateDir": "%TEMP%\\sidecar",
                  "tailscaledPath": "%TEMP%\\tailscaled.exe",
                  "cliPath": "%TEMP%\\tailscale.exe"
                }
              }
            }
            """);

        var config = AppConfigStore.LoadOrCreate(_path);

        // The expectation goes through the same %VAR% expansion as the code: on some machines
        // %TEMP% is the 8.3 short form (CI runners) and Path.GetTempPath() returns the long one.
        var temp = Environment.ExpandEnvironmentVariables("%TEMP%");
        Assert.Equal(Path.Combine(temp, "marker-file"), config.ForwardProxy.ActivityMarkerPath);
        Assert.Equal(Path.Combine(temp, "sidecar"), config.Chain.Tailscale.StateDir);
        Assert.Equal(Path.Combine(temp, "tailscaled.exe"), config.Chain.Tailscale.TailscaledPath);
        Assert.Equal(Path.Combine(temp, "tailscale.exe"), config.Chain.Tailscale.CliPath);
        var expectedLogDir = Path.Combine(
            Environment.ExpandEnvironmentVariables("%LOCALAPPDATA%"), "PrivateNetRouting", "logs");
        Assert.Equal(expectedLogDir, config.Logging.Directory);
    }

    [Fact]
    public void TailscalePathsAreNotExpandedInAnExternalMode()
    {
        File.WriteAllText(_path, """
            {
              "chain": {
                "mode": "socks5",
                "socks5": { "upstream": "127.0.0.1:11055" },
                "tailscale": {
                  "stateDir": "%TEMP%\\sidecar",
                  "tailscaledPath": "%TEMP%\\tailscaled.exe",
                  "cliPath": "%TEMP%\\tailscale.exe"
                }
              }
            }
            """);

        var config = AppConfigStore.LoadOrCreate(_path);

        Assert.Equal(@"%TEMP%\sidecar", config.Chain.Tailscale.StateDir);
        Assert.Equal(@"%TEMP%\tailscaled.exe", config.Chain.Tailscale.TailscaledPath);
        Assert.Equal(@"%TEMP%\tailscale.exe", config.Chain.Tailscale.CliPath);
    }

    [Fact]
    public void AcceptsCommentsAndCamelCase()
    {
        File.WriteAllText(_path, """
            {
              // user config
              "forwardProxy": { "enabled": false },
              "chain": { "socks5": { "upstream": "127.0.0.1:11055", } }
            }
            """);

        var config = AppConfigStore.LoadOrCreate(_path);

        Assert.False(config.ForwardProxy.Enabled);
        Assert.Equal("127.0.0.1:11055", config.Chain.Socks5.Upstream);
    }

    [Fact]
    public void LoggingLevelDefaultsToInfoAndParses()
    {
        var config = AppConfigStore.LoadOrCreate(_path);
        Assert.Equal("info", config.Logging.Level);
        Assert.Equal(LogLevel.Info, config.Logging.EffectiveLevel);

        File.WriteAllText(_path, """
            {
              "logging": { "level": "debug" }
            }
            """);

        var loaded = AppConfigStore.LoadOrCreate(_path);
        Assert.Equal(LogLevel.Debug, loaded.Logging.EffectiveLevel);
    }

    [Fact]
    public void BrowserSectionDefaultsRoundTripAndExpand()
    {
        var config = AppConfigStore.LoadOrCreate(_path);
        Assert.Null(config.Browser.Kind); // not created yet: no family, no paths
        Assert.False(config.Browser.IsConfigured);
        Assert.Equal(5, config.Browser.ProbeTimeoutSeconds);
        Assert.Empty(config.DirectTlds); // environment-specific: filled by the user config only
        Assert.Equal("forward-proxy", config.Browser.Egress); // the application proxy by default
        Assert.Equal(BrowserEgressMode.ForwardProxy, config.Browser.EgressMode);

        config.Browser.Type = "chromium";
        config.Browser.Egress = "chain";
        config.Browser.ExecutablePath = @"%ProgramFiles%\Google\Chrome\Application\chrome.exe";
        config.Browser.ProfileDir = @"%TEMP%\chrome-profile";
        config.Browser.ShortcutPath = @"%TEMP%\PrivateNetRouting Chrome.lnk";
        AppConfigStore.Save(config, _path);

        var loaded = AppConfigStore.LoadOrCreate(_path);
        Assert.Equal(BrowserKind.Chrome, loaded.Browser.Kind);
        Assert.Equal("chain", loaded.Browser.Egress);
        Assert.Equal(BrowserEgressMode.Chain, loaded.Browser.EgressMode);
        Assert.True(loaded.Browser.IsConfigured);
        Assert.Equal(
            Environment.ExpandEnvironmentVariables(@"%ProgramFiles%\Google\Chrome\Application\chrome.exe"),
            loaded.Browser.ExecutablePath);
        Assert.Equal(
            Path.Combine(Environment.ExpandEnvironmentVariables("%TEMP%"), "chrome-profile"),
            loaded.Browser.ProfileDir);
        Assert.Equal(
            Path.Combine(Environment.ExpandEnvironmentVariables("%TEMP%"), "PrivateNetRouting Chrome.lnk"),
            loaded.Browser.ShortcutPath);
    }

    [Fact]
    public void BrowserFamilyParserAcceptsBothSpellingsAndRefusesUnknown()
    {
        Assert.Equal(BrowserKind.Firefox, BrowserKindParser.ParseOrNull("Firefox"));
        Assert.Equal(BrowserKind.Chrome, BrowserKindParser.ParseOrNull("chrome"));
        Assert.Equal(BrowserKind.Chrome, BrowserKindParser.ParseOrNull("chromium"));
        Assert.Null(BrowserKindParser.ParseOrNull("netscape"));
        Assert.Null(BrowserKindParser.ParseOrNull(""));
        Assert.Null(BrowserKindParser.ParseOrNull(null));
    }

    [Fact]
    public void BrowserEgressParserTakesChainAndDefaultsToForwardProxy()
    {
        Assert.Equal(BrowserEgressMode.ForwardProxy, BrowserEgressModeParser.Parse("forward-proxy"));
        Assert.Equal(BrowserEgressMode.ForwardProxy, BrowserEgressModeParser.Parse(""));
        Assert.Equal(BrowserEgressMode.ForwardProxy, BrowserEgressModeParser.Parse(null));
        Assert.Equal(BrowserEgressMode.ForwardProxy, BrowserEgressModeParser.Parse("sing-box")); // unknown -> default
        Assert.Equal(BrowserEgressMode.Chain, BrowserEgressModeParser.Parse("chain"));
        Assert.Equal(BrowserEgressMode.Chain, BrowserEgressModeParser.Parse(" Chain "));
        Assert.Equal("forward-proxy", BrowserEgressModeParser.ToConfigValue(BrowserEgressMode.ForwardProxy));
        Assert.Equal("chain", BrowserEgressModeParser.ToConfigValue(BrowserEgressMode.Chain));
    }

    [Fact]
    public void ANewNamedProfileGetsItsOwnResources()
    {
        var profile = new ProfileContext("work", _path);

        AppConfigStore.CreateProfile(profile);

        var written = File.ReadAllText(_path);
        Assert.Contains("%LOCALAPPDATA%", written); // no user name leaks into the file
        var config = AppConfigStore.LoadOrCreate(_path);
        var defaults = new AppConfig();
        Assert.EndsWith(@"logs\work", config.Logging.Directory);
        Assert.EndsWith("proxy-activity-work", config.ForwardProxy.ActivityMarkerPath);
        Assert.EndsWith("sidecar-work", config.Chain.Tailscale.StateDir);
        Assert.EndsWith("pnr-sidecar-work", config.Chain.Tailscale.Socket);
        Assert.Equal(defaults.ForwardProxy.Listen, config.ForwardProxy.Listen); // ports are not guessed
    }

    [Fact]
    public void CreatingAProfileLeavesAnExistingFileAlone()
    {
        const string content = """{ "browser": { "type": "firefox" } }""";
        File.WriteAllText(_path, content);

        AppConfigStore.CreateProfile(new ProfileContext("work", _path));

        Assert.Equal(content, File.ReadAllText(_path));
    }

    [Fact]
    public void TheDefaultProfileIsCreatedWithThePlainDefaults()
    {
        var config = AppConfigStore.CreateProfile(new ProfileContext(AppProfile.DefaultName, _path));

        Assert.EndsWith(@"PrivateNetRouting\logs", config.Logging.Directory);
    }

    [Fact]
    public void BrowserProfileWithoutPathsIsNotConfigured()
    {
        // A hand-edited config that names a family but no paths: the launcher must offer the
        // profile dialog instead of starting something undefined.
        File.WriteAllText(_path, """
            {
              "browser": { "type": "firefox" }
            }
            """);

        var config = AppConfigStore.LoadOrCreate(_path);

        Assert.Equal(BrowserKind.Firefox, config.Browser.Kind);
        Assert.False(config.Browser.IsConfigured);
    }

    [Fact]
    public void ChainModeDefaultsToTailscaleAndParsesSocks5()
    {
        var config = AppConfigStore.LoadOrCreate(_path);
        Assert.Equal(ChainMode.Tailscale, config.Chain.EffectiveMode);

        File.WriteAllText(_path, """
            {
              "chain": { "mode": "socks5" }
            }
            """);
        Assert.Equal(ChainMode.Socks5, AppConfigStore.LoadOrCreate(_path).Chain.EffectiveMode);

        File.WriteAllText(_path, """
            {
              "chain": { "mode": "http", "http": { "upstream": "192.0.2.10:3128" } }
            }
            """);
        Assert.Equal(ChainMode.Http, AppConfigStore.LoadOrCreate(_path).Chain.EffectiveMode);

        File.WriteAllText(_path, """
            {
              "chain": { "mode": "wireguard" }
            }
            """);
        Assert.Equal(ChainMode.Tailscale, AppConfigStore.LoadOrCreate(_path).Chain.EffectiveMode);
    }

    [Fact]
    public void AppsDefaultOnAndOneCanBeTurnedOff()
    {
        var config = AppConfigStore.LoadOrCreate(_path);
        Assert.True(config.Claude.Enabled); // both apps on for a new user
        Assert.True(config.Codex.Enabled);

        File.WriteAllText(_path, """
            {
              "claude": { "enabled": false }
            }
            """);

        var loaded = AppConfigStore.LoadOrCreate(_path);
        Assert.False(loaded.Claude.Enabled); // only Claude hides; Codex stays
        Assert.True(loaded.Codex.Enabled);
    }

    [Fact]
    public void ForwardProxyEnabledDefaultsTrue()
    {
        var config = AppConfigStore.LoadOrCreate(_path);
        Assert.True(config.ForwardProxy.Enabled); // the local proxy runs by default

        File.WriteAllText(_path, """
            {
              "forwardProxy": {
                "enabled": false
              }
            }
            """);

        var loaded = AppConfigStore.LoadOrCreate(_path);
        Assert.False(loaded.ForwardProxy.Enabled);
    }

    [Fact]
    public void BanListsAreTheUnionOfBothApps()
    {
        var config = AppConfigStore.LoadOrCreate(_path);
        Assert.Contains("claude.ai", config.BanHosts);
        Assert.Contains("chatgpt.com", config.BanHosts);
        Assert.Contains("anthropic.com", config.Claude.BanTrees);
        Assert.Contains("openai.com", config.Codex.BanTrees);
        Assert.DoesNotContain("www.openai.com", config.Codex.BanHosts);
        Assert.Equal(config.Claude.BanHosts.Count + config.Codex.BanHosts.Count, config.BanHosts.Count);
        Assert.NotEmpty(config.Claude.FirewallSubnets);
        Assert.Empty(config.Codex.FirewallSubnets); // OpenAI rides on shared clouds
        // every probe is a live NRPT check: under a ban tree, absent from the hosts lists
        Assert.All(config.Guard.BanProbes, probe =>
        {
            Assert.Contains(probe[(probe.IndexOf('.') + 1)..], config.BanTrees);
            Assert.DoesNotContain(probe, config.BanHosts);
        });
    }

    [Fact]
    public void BanListsNameTheFirstPartyDomainsOfTheInstalledApps()
    {
        var config = new AppConfig();
        // the desktop bundles' own domain lists and the Codex core's endpoint hosts: each one
        // is a whole NRPT tree, and its apex sits in the hosts layer like every other apex
        Assert.Contains("claude.app", config.Claude.BanTrees);
        Assert.Contains("claude.site", config.Claude.BanTrees);
        Assert.Contains("claudestudio.com", config.Claude.BanTrees);
        Assert.Contains("antspace.dev", config.Claude.BanTrees);
        Assert.Contains("openai.org", config.Codex.BanTrees);
        Assert.Contains("chatgpt-openai.com", config.Codex.BanTrees);
        Assert.Contains("codex.com", config.Codex.BanTrees);
        Assert.Contains("chatgpt-team.site", config.Codex.BanTrees);

        foreach (var (trees, hosts) in new[] { (config.Claude.BanTrees, config.Claude.BanHosts), (config.Codex.BanTrees, config.Codex.BanHosts) })
        {
            Assert.All(trees, apex => Assert.Contains(apex, hosts));
        }

        // Anthropic's published inbound ranges: the first IPv4 one sits inside the listed /21,
        // the second is listed by itself
        Assert.Contains("160.79.104.0/21", config.Claude.FirewallSubnets);
        Assert.Contains("153.61.224.0/22", config.Claude.FirewallSubnets);
        Assert.Contains("2607:6bc0::/48", config.Claude.FirewallSubnets);
    }

    [Fact]
    public void AppProxyEndpointMatrix()
    {
        // default shape: every client is pointed at the local listener
        var tailscale = new AppConfig();
        Assert.Equal(ChainMode.Tailscale, tailscale.Chain.EffectiveMode);
        Assert.Equal(tailscale.ForwardProxy.Listen, AppProxyEndpoint.Address(tailscale));
        Assert.Equal("http://127.0.0.1:18081", AppProxyEndpoint.Url(tailscale));
        Assert.Equal(18081, AppProxyEndpoint.Port(tailscale));
        Assert.False(AppProxyEndpoint.IsSkipped(tailscale));

        // the proxy off in the tailscale mode is a config error (the bring-up refuses), but the
        // endpoint math stays honest: IsSkipped stays false there
        tailscale.ForwardProxy.Enabled = false;
        Assert.False(AppProxyEndpoint.IsSkipped(tailscale));
        Assert.Equal(tailscale.ForwardProxy.Listen, AppProxyEndpoint.Address(tailscale));

        // socks5 with the proxy on — the local proxy still runs
        var socks5 = new AppConfig { Chain = { Mode = "socks5" } };
        Assert.False(AppProxyEndpoint.IsSkipped(socks5));
        Assert.Equal(socks5.ForwardProxy.Listen, AppProxyEndpoint.Address(socks5));

        // the skipped shape (socks5 + forwardProxy.enabled=false): everything points at
        // chain.socks5.upstream itself — the mixed inbound
        socks5.ForwardProxy.Enabled = false;
        socks5.Chain.Socks5.Upstream = "192.0.2.10:7080";
        Assert.True(AppProxyEndpoint.IsSkipped(socks5));
        Assert.Equal("192.0.2.10:7080", AppProxyEndpoint.Address(socks5));
        Assert.Equal("http://192.0.2.10:7080", AppProxyEndpoint.Url(socks5));
        Assert.Equal(7080, AppProxyEndpoint.Port(socks5));
        Assert.Equal(IPAddress.Parse("192.0.2.10"), AppProxyEndpoint.EndPoint(socks5).Address);

        // the http mode always runs no local proxy — forwardProxy.enabled is ignored there,
        // everything points at the provided HTTP proxy
        var http = new AppConfig { Chain = { Mode = "http" } };
        http.Chain.Http.Upstream = "192.0.2.20:3128";
        Assert.True(AppProxyEndpoint.IsSkipped(http));
        http.ForwardProxy.Enabled = true; // the flag does not bring the local proxy back
        Assert.True(AppProxyEndpoint.IsSkipped(http));
        Assert.Equal("192.0.2.20:3128", AppProxyEndpoint.Address(http));
        Assert.Equal("http://192.0.2.20:3128", AppProxyEndpoint.Url(http));
        Assert.Equal(3128, AppProxyEndpoint.Port(http));
        Assert.Equal(IPAddress.Parse("192.0.2.20"), AppProxyEndpoint.EndPoint(http).Address);
    }

    [Fact]
    public void UpdateChangesUiLanguageWithoutExpandingVariables()
    {
        File.WriteAllText(_path, """
            {
              "forwardProxy": {
                "activityMarkerPath": "%TEMP%\\marker-file"
              }
            }
            """);

        AppConfigStore.Update(config => config.Ui.Language = "ru", _path);

        Assert.Contains("\"language\": \"ru\"", File.ReadAllText(_path));
        Assert.Contains("%TEMP%", File.ReadAllText(_path)); // %VAR% is stored unexpanded
        var loaded = AppConfigStore.LoadOrCreate(_path);
        Assert.Equal("ru", loaded.Ui.Language);
        Assert.Equal(
            Path.Combine(Environment.ExpandEnvironmentVariables("%TEMP%"), "marker-file"),
            loaded.ForwardProxy.ActivityMarkerPath);
    }

    [Fact]
    public void RepositoryTemplateParsesIntoTheExpectedDefaults()
    {
        // walk up from the test output to the repository root: the template is the contract
        // between the config schema and the users
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "config", "appsettings.example.json")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var config = AppConfigStore.LoadOrCreate(Path.Combine(directory!.FullName, "config", "appsettings.example.json"));
        Assert.Equal(ChainMode.Tailscale, config.Chain.EffectiveMode);
        Assert.True(config.Claude.Enabled);
        Assert.True(config.Codex.Enabled);
        Assert.True(config.ForwardProxy.Enabled);
        Assert.Empty(config.BypassDomains);
        Assert.Empty(config.DirectTlds);
        Assert.Equal(["probe.claudeusercontent.com", "www.openai.com"], config.Guard.BanProbes);
        Assert.Equal("api.anthropic.com", config.ForwardProxy.HealthCheckHost);

        // every key of the template must land in the model: a misplaced key is silently ignored
        // by the default deserialization and its tuning would never take effect
        var strict = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        };
        var text = File.ReadAllText(Path.Combine(directory.FullName, "config", "appsettings.example.json"));
        var strictConfig = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(text, strict);
        Assert.NotNull(strictConfig);
        Assert.Equal(25, strictConfig.CloseWaitSeconds);

        // the template mirrors the coded defaults apart from the documented public vendor constants
        // (both sides carry those): no undocumented drift between example and code
        Assert.Equal(
            System.Text.Json.JsonSerializer.Serialize(new AppConfig(), strict),
            System.Text.Json.JsonSerializer.Serialize(strictConfig, strict));
    }

    public void Dispose()
    {
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }

    /// <summary>A period past the timer range must be a config error, not an exception of a timer at run time.</summary>
    [Theory]
    [InlineData("""{ "watchdog": { "checkSeconds": 5000000 } }""", "watchdog.checkSeconds")]
    [InlineData("""{ "chain": { "healthWaitSeconds": 5000000 } }""", "chain.healthWaitSeconds")]
    [InlineData("""{ "forwardProxy": { "dohRefreshSeconds": 5000000 } }""", "forwardProxy.dohRefreshSeconds")]
    public void ValidationRejectsPeriodsBeyondTheTimerRange(string json, string key)
    {
        File.WriteAllText(_path, json);

        var error = Assert.ThrowsAny<Exception>(() => AppConfigStore.LoadOrCreate(_path));

        Assert.Contains(key, error.Message);
    }
}
