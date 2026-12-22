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
    // ----- settings.json (Windows) -----

    private AppConfig SettingsConfig()
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = "127.0.0.1:18082"; // the assertions expect the documented port, not the moving default
        config.BypassDomains = ["corp.example.com"];
        config.Claude.SettingsPath = Path.Combine(_tempDir, "settings.json");
        return config;
    }

    [Theory]
    [InlineData("""{ "env": "http://old:1", "other": 1 }""")]
    [InlineData("""{ "env": null }""")]
    [InlineData("""{ "env": [1, 2] }""")]
    [InlineData("""[ { "env": {} } ]""")]
    public void SettingsSyncRefusesANonObjectRootOrEnvAndLeavesTheFileUntouched(string content)
    {
        // the distro boot script refuses such a file; the Windows side must not replace it either
        var config = SettingsConfig();
        File.WriteAllText(config.Claude.SettingsPath, content);
        var guard = new ClaudeSettingsGuard(config);

        Assert.Throws<InvalidDataException>(() => guard.Sync());

        Assert.Equal(content, File.ReadAllText(config.Claude.SettingsPath));
        Assert.Empty(Directory.GetFiles(_tempDir, "settings.json.pnr-bak-*"));
    }

    [Theory]
    [InlineData("""{ "env": "http://old:1", "other": 1 }""")]
    [InlineData("""{ "env": null }""")]
    [InlineData("""{ "env": [1, 2] }""")]
    public void SettingsReadReportsANonObjectEnvAsUnknown(string content)
    {
        var config = SettingsConfig();
        File.WriteAllText(config.Claude.SettingsPath, content);
        var guard = new ClaudeSettingsGuard(config);

        var status = guard.Read();

        Assert.Equal(GuardState.Unknown, status.State);
        Assert.Contains("not a JSON object", status.Detail);
        Assert.Equal(content, File.ReadAllText(config.Claude.SettingsPath));
    }

    [Fact]
    public void SettingsSyncPreservesKeysAndBackups()
    {
        var config = SettingsConfig();
        File.WriteAllText(config.Claude.SettingsPath, """
            {
              "other": 1,
              "env": { "HTTPS_PROXY": "http://old:1", "FOO": "bar" }
            }
            """);

        var guard = new ClaudeSettingsGuard(config);
        var result = guard.Sync();

        Assert.True(result.Written);
        Assert.NotNull(result.BackupPath);
        Assert.Contains(".pnr-bak-", result.BackupPath);
        Assert.True(File.Exists(result.BackupPath));
        var status = guard.Read();
        Assert.Equal(GuardState.On, status.State);

        var json = JsonNode.Parse(File.ReadAllText(config.Claude.SettingsPath))!;
        Assert.Equal(1, (int)json["other"]!);
        Assert.Equal("bar", (string?)json["env"]!["FOO"]);
        Assert.Equal("http://127.0.0.1:18082", (string?)json["env"]!["HTTPS_PROXY"]);
        Assert.Equal("http://127.0.0.1:18082", (string?)json["env"]!["HTTP_PROXY"]);
        Assert.Equal("localhost,127.0.0.1,::1,.local,corp.example.com,.corp.example.com", (string?)json["env"]!["NO_PROXY"]);

        // the second sync finds the env already correct: no rewrite, no backup
        var again = guard.Sync();
        Assert.False(again.Written);
        Assert.Null(again.BackupPath);
    }

    /// <summary>The skipped socks5 shape: the synced env carries chain.socks5.upstream, not the local listener.</summary>
    [Fact]
    public void SettingsSyncPointsAtTheUpstreamWhenSkipped()
    {
        var config = SettingsConfig();
        config.Chain.Mode = "socks5";
        config.ForwardProxy.Enabled = false;
        config.Chain.Socks5.Upstream = "192.0.2.10:7080";
        config.Codex.EnvPath = Path.Combine(_tempDir, "codex.env");

        var guard = new ClaudeSettingsGuard(config);
        guard.Sync();
        var status = guard.Read();
        Assert.Equal(GuardState.On, status.State);
        Assert.Equal("http://192.0.2.10:7080", status.ExpectedProxy);

        var json = JsonNode.Parse(File.ReadAllText(config.Claude.SettingsPath))!;
        Assert.Equal("http://192.0.2.10:7080", (string?)json["env"]!["HTTPS_PROXY"]);

        CodexEnvFile.Write(config);
        var env = File.ReadAllText(config.Codex.EnvPath);
        Assert.Contains("HTTP_PROXY=http://192.0.2.10:7080", env);
        Assert.Contains("ALL_PROXY=http://192.0.2.10:7080", env);
    }

    [Fact]
    public void SettingsSyncPrunesBackupsAndLegacyNaming()
    {
        var config = SettingsConfig();
        File.WriteAllText(config.Claude.SettingsPath, """{ "env": { "HTTPS_PROXY": "http://old:1" } }""");
        var dir = Path.GetDirectoryName(config.Claude.SettingsPath)!;
        var name = Path.GetFileName(config.Claude.SettingsPath);
        for (var i = 1; i <= 5; i++)
        {
            var stale = Path.Combine(dir, $"{name}.pnr-bak-2026010{i}-000000");
            File.WriteAllText(stale, "old");
            if (i <= 3)
            {
                File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-2)); // preserved longest ago
            }
        }

        var legacy = Path.Combine(dir, $"{name}.bak-20260101-000000");
        File.WriteAllText(legacy, "previous naming");
        var owners = new[] { ".bak-2", ".bak-2026-before-refactor", ".bak-20260101-000000.keep" }
            .Select(suffix => Path.Combine(dir, name + suffix))
            .ToList();
        owners.ForEach(path => File.WriteAllText(path, "the owner's copy"));

        var guard = new ClaudeSettingsGuard(config);
        var result = guard.Sync();

        Assert.True(result.Written);
        var backups = Directory.GetFiles(dir, $"{name}.pnr-bak-*").ToList();
        Assert.Equal(3, backups.Count); // the fresh one plus the two most recently preserved — no more
        Assert.Contains(result.BackupPath, backups);
        Assert.True(File.Exists(Path.Combine(dir, $"{name}.pnr-bak-20260104-000000"))); // kept by mtime, not by name
        Assert.True(File.Exists(Path.Combine(dir, $"{name}.pnr-bak-20260105-000000")));
        Assert.False(File.Exists(legacy));
        Assert.All(owners, path => Assert.True(File.Exists(path), path)); // only the exact timestamp naming is ours
    }

    [Fact]
    public void SettingsBackupDeduplicatesAndReusesSlots()
    {
        var path = Path.Combine(_tempDir, "settings.json");
        const string v1 = """{ "env": { "HTTPS_PROXY": "http://old:1" } }""";
        File.WriteAllText(path, v1);

        var first = ClaudeSettingsGuard.Backup(path);
        Assert.Equal($"{path}.pnr-bak-1", first); // numbered slots instead of timestamped names
        File.WriteAllText(path, "v2");
        Assert.Equal($"{path}.pnr-bak-2", ClaudeSettingsGuard.Backup(path));

        // a state already preserved is not copied again — the matching copy is touched
        File.WriteAllText(path, v1);
        File.SetLastWriteTimeUtc(first!, DateTime.UtcNow.AddDays(-2));
        Assert.Null(ClaudeSettingsGuard.Backup(path));
        Assert.Equal(2, Directory.GetFiles(_tempDir, "*.pnr-bak-*").Length); // nothing new created
        Assert.True(File.GetLastWriteTimeUtc(first!) > DateTime.UtcNow.AddMinutes(-1)); // touched

        // all three slots taken: the one preserved longest ago is reused
        File.WriteAllText(path, "v3");
        Assert.Equal($"{path}.pnr-bak-3", ClaudeSettingsGuard.Backup(path));
        File.SetLastWriteTimeUtc(first!, DateTime.UtcNow.AddDays(-2));
        File.WriteAllText(path, "v4");
        Assert.Equal(first, ClaudeSettingsGuard.Backup(path));
        Assert.Equal("v4", File.ReadAllText(first!));
    }

    [Fact]
    public void SettingsStatusDetectsMissingMismatchAndAbsent()
    {
        var config = SettingsConfig();
        var guard = new ClaudeSettingsGuard(config);

        Assert.True(guard.Read().FileMissing); // the file is missing
        guard.Sync();
        Assert.Equal(GuardState.On, guard.Read().State);

        File.WriteAllText(config.Claude.SettingsPath, """{ "env": { "HTTPS_PROXY": "http://other:2" } }""");
        var mismatch = guard.Read();
        Assert.Equal(GuardState.Partial, mismatch.State);
        Assert.Equal("http://other:2", mismatch.CurrentProxy);
    }

    [Fact]
    public void SettingsSyncMaintainsPrivacySwitchesAndNoCoAuthorKeys()
    {
        var config = SettingsConfig();
        File.WriteAllText(config.Claude.SettingsPath, """
            { "env": { "FOO": "bar" }, "model": "opus" }
            """);

        var guard = new ClaudeSettingsGuard(config);
        Assert.True(guard.Sync().Written);

        var json = JsonNode.Parse(File.ReadAllText(config.Claude.SettingsPath))!;
        var env = json["env"]!;
        Assert.Equal("bar", (string?)env["FOO"]); // foreign keys survive
        Assert.Equal("opus", (string?)json["model"]);
        // the proxy env in every spelling the engine reads (documented and binary-seen)
        foreach (var key in ClaudeSettingsShape.ProxyEnvKeys)
        {
            Assert.Equal("http://127.0.0.1:18082", (string?)env[key]);
        }

        foreach (var key in ClaudeSettingsShape.NoProxyEnvKeys)
        {
            Assert.Equal("localhost,127.0.0.1,::1,.local,corp.example.com,.corp.example.com", (string?)env[key]);
        }

        Assert.Equal("1", (string?)env["CLAUDE_CODE_PROXY_RESOLVES_HOSTS"]);
        Assert.Equal("1", (string?)env["DISABLE_TELEMETRY"]);
        Assert.Equal("1", (string?)env["DISABLE_ERROR_REPORTING"]);
        Assert.Equal("1", (string?)env["DISABLE_BUG_COMMAND"]);
        Assert.Equal("1", (string?)env["DISABLE_FEEDBACK_COMMAND"]);
        Assert.Equal("1", (string?)env["DISABLE_AUTOUPDATER"]);
        Assert.Equal("1", (string?)env["CLAUDE_CODE_DISABLE_FEATURE_FLAGS"]);
        Assert.Equal("1", (string?)env["DISABLE_GROWTHBOOK"]);
        Assert.Equal("1", (string?)env["DO_NOT_TRACK"]);
        Assert.Equal("1", (string?)env["CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL"]);
        Assert.Equal("1", (string?)env["CLAUDE_CODE_DISABLE_FEEDBACK_SURVEY"]);
        Assert.Equal("1", (string?)env["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"]);
        Assert.False((bool)json["includeCoAuthoredBy"]!);
        Assert.Equal("", (string?)json["attribution"]!["commit"]);
        Assert.Equal("", (string?)json["attribution"]!["pr"]);
        Assert.False((bool)json["attribution"]!["sessionUrl"]!);
        Assert.Equal(GuardState.On, guard.Read().State);

        // the second sync finds the file already in the maintained shape: no rewrite
        Assert.False(guard.Sync().Written);
    }

    [Fact]
    public void SettingsStatusNamesEveryOutOfSyncProxyKey()
    {
        var config = SettingsConfig();
        var guard = new ClaudeSettingsGuard(config);
        guard.Sync();

        // one belt-and-braces key removed: the status stays partial and names it
        var root = JsonNode.Parse(File.ReadAllText(config.Claude.SettingsPath))!.AsObject();
        ((JsonObject)root["env"]!).Remove("https_proxy");
        File.WriteAllText(config.Claude.SettingsPath, root.ToJsonString());

        var status = guard.Read();
        Assert.Equal(GuardState.Partial, status.State);
        Assert.Contains("https_proxy", status.Drift!);
        Assert.DoesNotContain("HTTPS_PROXY", status.Drift!);
    }

    [Fact]
    public void SettingsSyncFillsAttributionAndLeavesAnUnmaintainedShapeAsWritten()
    {
        var config = SettingsConfig();
        var path = config.Claude.SettingsPath;
        var guard = new ClaudeSettingsGuard(config);
        guard.Sync(); // the full maintained shape

        // attribution: false hides everything — nothing to add
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        root["attribution"] = false;
        File.WriteAllText(path, root.ToJsonString());
        Assert.False(guard.Sync().Written);
        Assert.False((bool)JsonNode.Parse(File.ReadAllText(path))!["attribution"]!);

        // a foreign sub-key survives; the hidden commit, PR and session-link parts are filled
        root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        root["attribution"] = new JsonObject { ["sessionUrl"] = true, ["foreign"] = "keep" };
        File.WriteAllText(path, root.ToJsonString());
        Assert.Contains("attribution.sessionUrl", guard.Read().Drift!);
        Assert.True(guard.Sync().Written);
        var attribution = JsonNode.Parse(File.ReadAllText(path))!["attribution"]!;
        Assert.Equal("", (string?)attribution["commit"]);
        Assert.Equal("", (string?)attribution["pr"]);
        Assert.False((bool)attribution["sessionUrl"]!);
        Assert.Equal("keep", (string?)attribution["foreign"]);

        // an attribution shape we do not maintain is left as written and reported as drift
        root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        root["attribution"] = 42;
        File.WriteAllText(path, root.ToJsonString());
        Assert.False(guard.Sync().Written);
        Assert.Equal(42, (int)JsonNode.Parse(File.ReadAllText(path))!["attribution"]!);
        Assert.Contains("attribution", guard.Read().Drift!);

        // includeCoAuthoredBy is maintained off even when the file says on
        root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        root["includeCoAuthoredBy"] = true;
        File.WriteAllText(path, root.ToJsonString());
        Assert.True(guard.Sync().Written);
        Assert.False((bool)JsonNode.Parse(File.ReadAllText(path))!["includeCoAuthoredBy"]!);
    }

    [Fact]
    public void SettingsStatusReportsUnsetKeysByName()
    {
        var config = SettingsConfig();
        var guard = new ClaudeSettingsGuard(config);
        guard.Sync();

        // the belt-and-braces proxy keys are stale and the maintained keys are missing or wrong
        File.WriteAllText(config.Claude.SettingsPath, """
            {
              "env": {
                "HTTPS_PROXY": "http://127.0.0.1:18082",
                "HTTP_PROXY": "http://127.0.0.1:18082",
                "NO_PROXY": "localhost,127.0.0.1,::1,.local,corp.example.com,.corp.example.com",
                "DISABLE_TELEMETRY": true
              },
              "includeCoAuthoredBy": true,
              "attribution": { "commit": "", "pr": "", "sessionUrl": true }
            }
            """);

        var status = guard.Read();

        Assert.Equal(GuardState.Partial, status.State);
        Assert.Equal("http://127.0.0.1:18082", status.CurrentProxy); // the env part is fine
        Assert.Contains("DISABLE_TELEMETRY", status.Drift!); // a wrong value counts as not set
        Assert.Contains("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", status.Drift!);
        Assert.Contains("includeCoAuthoredBy", status.Drift!);
        Assert.Contains("attribution.sessionUrl", status.Drift!);
    }

    [Fact]
    public void SettingsStatusReportsMissingAttributionObjectAsDrift()
    {
        var config = SettingsConfig();
        var guard = new ClaudeSettingsGuard(config);
        guard.Sync();

        var root = JsonNode.Parse(File.ReadAllText(config.Claude.SettingsPath))!.AsObject();
        root.Remove("attribution");
        File.WriteAllText(config.Claude.SettingsPath, root.ToJsonString());

        var status = guard.Read();
        Assert.Equal(GuardState.Partial, status.State);
        Assert.Contains("attribution", status.Drift!);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void SettingsSyncKeepsTheOwnersTextReadableAndItsLineEndings(string newline)
    {
        var config = SettingsConfig();
        File.WriteAllText(config.Claude.SettingsPath, "{" + newline + "  \"note\": \"caf\u00e9 <a> & 'b'\"" + newline + "}" + newline);

        new ClaudeSettingsGuard(config).Sync();

        var text = File.ReadAllText(config.Claude.SettingsPath);
        Assert.Contains("caf\u00e9 <a> & 'b'", text);
        Assert.Equal(newline == "\r\n", text.Contains('\r'));
    }
}
