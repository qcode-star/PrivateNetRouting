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

[Collection(nameof(ElevatedHelperPinnedRoot))]
public partial class GuardTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("pnr-guard-").FullName;

    private readonly List<FileLog> _logs = [];

    // ----- hosts block -----

    [Fact]
    public void HostsBlockAppliesAndReads()
    {
        var path = Path.Combine(_tempDir, "hosts");
        File.WriteAllLines(path, ["127.0.0.1 localhost", "10.0.0.1 corp.internal", "", ""]);
        var domains = new List<string> { "claude.ai", "openai.com" };

        HostsFileBlock.Apply(path, "# >>> ban", "# <<< ban", "# comment", domains);

        var state = HostsFileBlock.Read(path, "# >>> ban", "# <<< ban", "# comment", domains);
        Assert.True(state.Present);
        Assert.Equal(2, state.EntryCount);
        Assert.True(state.Current);

        var text = File.ReadAllText(path);
        Assert.Contains("10.0.0.1 corp.internal", text); // foreign lines untouched
        Assert.Contains("\r\n\r\n# >>> ban\r\n# comment\r\n0.0.0.0 claude.ai\r\n0.0.0.0 openai.com\r\n# <<< ban\r\n", text); // trailing blank lines are trimmed, the block is at the end
    }

    [Fact]
    public void HostsBlockCanBeAppliedAndRemovedWhenTheFileDoesNotExistYet()
    {
        var path = Path.Combine(_tempDir, "hosts-absent-apply");

        HostsFileBlock.Apply(path, "# >>> b", "# <<< b", "# c", ["claude.ai"]);

        Assert.True(File.Exists(path));
        Assert.Contains("0.0.0.0 claude.ai", File.ReadAllText(path));
        Assert.True(HostsFileBlock.Read(path, "# >>> b", "# <<< b", "# c", ["claude.ai"]).Current);

        HostsFileBlock.Remove(path, "# >>> b", "# <<< b");
        Assert.False(HostsFileBlock.Read(path, "# >>> b", "# <<< b", "# c", []).Present);
    }

    [Fact]
    public void HostsBlockWithoutEndMarkerIsNeverRewritten()
    {
        var path = Path.Combine(_tempDir, "hosts");
        var original = "127.0.0.1 localhost\n# >>> ban\n0.0.0.0 old.example\n# docker section\n10.0.0.5 host.docker.internal\n";
        File.WriteAllText(path, original);
        var domains = new List<string> { "claude.ai" };

        Assert.Throws<IOException>(() => HostsFileBlock.Apply(path, "# >>> ban", "# <<< ban", "# comment", domains));
        Assert.Throws<IOException>(() => HostsFileBlock.Remove(path, "# >>> ban", "# <<< ban"));

        Assert.Equal(original, File.ReadAllText(path));
        var state = HostsFileBlock.Read(path, "# >>> ban", "# <<< ban", "# comment", domains);
        Assert.True(state.Present);
        Assert.False(state.Current);
        Assert.Equal(0, state.EntryCount);
    }

    [Fact]
    public void HostsBlockReapplyIsNoop()
    {
        var path = Path.Combine(_tempDir, "hosts");
        File.WriteAllText(path, "127.0.0.1 localhost\r\n");
        var domains = new List<string> { "claude.ai" };
        HostsFileBlock.Apply(path, "# >>> b", "# <<< b", "# c", domains);

        // reapplying an already current block does not touch the file (readonly does not interfere)
        var attr = File.GetAttributes(path);
        File.SetAttributes(path, attr | FileAttributes.ReadOnly);
        try
        {
            HostsFileBlock.Apply(path, "# >>> b", "# <<< b", "# c", domains);
        }
        finally
        {
            File.SetAttributes(path, attr);
        }

        Assert.Equal("127.0.0.1 localhost\r\n\r\n# >>> b\r\n# c\r\n0.0.0.0 claude.ai\r\n# <<< b\r\n\r\n", File.ReadAllText(path));

        HostsFileBlock.Remove(path, "# >>> b", "# <<< b");

        // the block is gone, so removal again is a no-op too (readonly does not interfere)
        File.SetAttributes(path, attr | FileAttributes.ReadOnly);
        try
        {
            HostsFileBlock.Remove(path, "# >>> b", "# <<< b");
        }
        finally
        {
            File.SetAttributes(path, attr);
        }

        Assert.Equal("127.0.0.1 localhost\r\n", File.ReadAllText(path));
    }

    [Fact]
    public void HostsBlockUpdatesListAndRemoves()
    {
        var path = Path.Combine(_tempDir, "hosts");
        File.WriteAllText(path, "127.0.0.1 localhost\r\n");
        HostsFileBlock.Apply(path, "# >>> b", "# <<< b", "# c", ["claude.ai", "old.example"]);

        // the list changed, so the block is rebuilt
        HostsFileBlock.Apply(path, "# >>> b", "# <<< b", "# c", ["claude.ai", "new.example"]);
        var state = HostsFileBlock.Read(path, "# >>> b", "# <<< b", "# c", ["claude.ai", "new.example"]);
        Assert.True(state.Current);
        Assert.DoesNotContain("old.example", File.ReadAllText(path));

        HostsFileBlock.Remove(path, "# >>> b", "# <<< b");
        Assert.Equal("127.0.0.1 localhost\r\n", File.ReadAllText(path));
        Assert.False(HostsFileBlock.Read(path, "# >>> b", "# <<< b", "# c", []).Present);
    }

    /// <summary>
    /// A hosts file with non-ASCII foreign lines is rewritten in its own encoding: the managed
    /// block is added, the foreign bytes survive the round trip (apply and remove), the file
    /// never ends up truncated (the rewrite is temp + File.Replace).
    /// </summary>
    [Fact]
    public void HostsApplyPreservesNonAsciiForeignLines()
    {
        var path = Path.Combine(_tempDir, "hosts-ansi");
        // 0xE9 is not valid UTF-8: the file is Latin-1 and must come back Latin-1
        File.WriteAllBytes(path, [0x23, 0x20, 0x63, 0x61, 0x66, 0xE9, 0x0D, 0x0A]); // "# caf<E9>"

        HostsFileBlock.Apply(path, "# >>> b", "# <<< b", "# c", ["claude.ai"]);
        var afterApply = File.ReadAllBytes(path);
        Assert.Contains((byte)0xE9, afterApply);
        Assert.Equal(
            "# caf\u00e9\r\n\r\n# >>> b\r\n# c\r\n0.0.0.0 claude.ai\r\n# <<< b\r\n\r\n",
            Encoding.Latin1.GetString(afterApply));

        HostsFileBlock.Remove(path, "# >>> b", "# <<< b");
        Assert.Equal("# caf\u00e9\r\n", Encoding.Latin1.GetString(File.ReadAllBytes(path)));
    }

    [Fact]
    public void HostsApplyPreservesUtf8BomAndText()
    {
        var path = Path.Combine(_tempDir, "hosts-utf8");
        File.WriteAllText(path, "# caf\u00e9\r\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        HostsFileBlock.Apply(path, "# >>> b", "# <<< b", "# c", ["claude.ai"]);

        var bytes = File.ReadAllBytes(path);
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]); // the BOM is kept
        var text = File.ReadAllText(path, new UTF8Encoding(false));
        Assert.Contains("# caf\u00e9", text);
        Assert.Contains("0.0.0.0 claude.ai", text);

        HostsFileBlock.Remove(path, "# >>> b", "# <<< b");
        Assert.StartsWith("# caf\u00e9", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    // ----- env values -----

    [Fact]
    public void NoProxyPartsBuildBothFormsPerZone()
    {
        var parts = ClaudeEnvValues.NoProxyParts(["corp.example.com", "", "*.sub.example.org", ".dot.example.net"]);
        Assert.Equal([
            "localhost", "127.0.0.1", "::1", ".local",
            "corp.example.com", ".corp.example.com",
            "sub.example.org", ".sub.example.org",
            "dot.example.net", ".dot.example.net",
        ], parts);
        Assert.Equal("localhost,127.0.0.1,::1,.local,corp.example.com,.corp.example.com", ClaudeEnvValues.BuildNoProxy(["corp.example.com"]));
    }

    [Fact]
    public void ProxyUrls()
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = "127.0.0.1:18082"; // pinned: the test is about URL building, not the default
        Assert.Equal("http://127.0.0.1:18082", ClaudeEnvValues.WindowsProxyUrl(config));
        Assert.Equal(18082, ClaudeEnvValues.Port(config));
        Assert.Null(ClaudeEnvValues.WslProxyUrl(null, config));
        Assert.Equal("http://192.0.2.1:18082", ClaudeEnvValues.WslProxyUrl(IPAddress.Parse("192.0.2.1"), config));

        // the skipped socks5 shape: the guard files carry chain.socks5.upstream instead
        config.Chain.Mode = "socks5";
        config.ForwardProxy.Enabled = false;
        config.Chain.Socks5.Upstream = "192.0.2.10:7080";
        Assert.Equal("http://192.0.2.10:7080", ClaudeEnvValues.WindowsProxyUrl(config));
        Assert.Equal(7080, ClaudeEnvValues.Port(config));
        // WSL dials the upstream's own address: nothing listens on <gateway>:7080
        Assert.Equal("http://192.0.2.10:7080", ClaudeEnvValues.WslProxyUrl(IPAddress.Parse("192.0.2.1"), config));
        Assert.Equal("http://192.0.2.10:7080", ClaudeEnvValues.WslProxyUrl(null, config));
    }

    [Fact]
    public void WslReachabilityWarningOnlyForLoopbackExternalEndpoint()
    {
        // the default shape: our proxy binds the WSL gateway itself — nothing to warn about
        var config = new AppConfig();
        Assert.Null(WslConfigGuard.ReachabilityWarning(config));

        // the skip flag alone (tailscale mode) changes nothing
        config.ForwardProxy.Enabled = false;
        Assert.Null(WslConfigGuard.ReachabilityWarning(config));

        // a skipped shape with a public/LAN upstream is reachable in principle — no warning
        config.Chain.Mode = "socks5";
        config.Chain.Socks5.Upstream = "192.0.2.10:7080";
        Assert.Null(WslConfigGuard.ReachabilityWarning(config));

        // loopback-only upstream: unreachable from the distros — the read-only warning fires
        config.Chain.Socks5.Upstream = "127.0.0.1:7080";
        var warning = WslConfigGuard.ReachabilityWarning(config);
        Assert.NotNull(warning);
        Assert.Contains("127.0.0.1:7080", warning);
        Assert.Contains("loopback", warning);
    }

    [Fact]
    public void SystemProxyBypassBuildsLocalRangesExtrasAndZones()
    {
        var bypass = SystemProxyBypass.Build(["corp.example.com", "*.wild.example.org"], ["*.ru"]);
        Assert.Contains("localhost", bypass);
        Assert.Contains("10.*", bypass);
        Assert.Contains("172.16.*", bypass);
        Assert.Contains("172.31.*", bypass);
        Assert.DoesNotContain("172.32.*", bypass);
        Assert.Contains("*.ru", bypass);
        Assert.Contains("corp.example.com;*.corp.example.com", bypass);
        Assert.Contains("wild.example.org;*.wild.example.org", bypass);
        Assert.DoesNotContain("*.*", bypass);
        Assert.StartsWith("localhost", bypass);
    }


    public void Dispose()
    {
        foreach (var log in _logs)
        {
            log.Dispose();
        }

        Directory.Delete(_tempDir, recursive: true);
    }
}
