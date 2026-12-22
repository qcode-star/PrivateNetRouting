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
    // ----- WinINET system proxy store (a real HKCU test subkey, Q-03: preserve and restore) -----

    private const string SysProxyTestKeyRoot = @"Software\PrivateNetRouting\Tests";

    private static string NewSysProxyKey() => $@"{SysProxyTestKeyRoot}\sysproxy-{Guid.NewGuid():N}";

    private static void SeedUserProxy(string keyPath, string server, string bypass, int proxyEnable = 0)
    {
        using var seed = Registry.CurrentUser.CreateSubKey(keyPath, writable: true);
        seed.SetValue("ProxyServer", server, RegistryValueKind.String);
        seed.SetValue("ProxyOverride", bypass, RegistryValueKind.String);
        seed.SetValue("ProxyEnable", proxyEnable, RegistryValueKind.DWord);
    }

    [Fact]
    public void SysProxyReadSeesAPacScriptAndAutomaticDetection()
    {
        var keyPath = NewSysProxyKey();
        try
        {
            var store = new WinInetSystemProxyStore(keyPath);
            store.Enable("127.0.0.1:18081", "localhost");
            Assert.Null(store.Read().Overridden);

            using (var key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true))
            {
                key.SetValue("AutoConfigURL", "http://pac.example/proxy.pac", RegistryValueKind.String);
            }

            using (var connections = Registry.CurrentUser.CreateSubKey(keyPath + @"\Connections", writable: true))
            {
                // version, counter, flags: direct (0x01) + auto-detect (0x08)
                connections.SetValue("DefaultConnectionSettings", new byte[] { 0x46, 0, 0, 0, 1, 0, 0, 0, 0x09, 0, 0, 0 }, RegistryValueKind.Binary);
            }

            var status = store.Read();
            Assert.True(status.PacScript);
            Assert.True(status.AutoDetect);
            Assert.Contains("PAC script", status.Overridden);

            // the store reads them and never changes them
            store.Disable();
            using var after = Registry.CurrentUser.OpenSubKey(keyPath)!;
            Assert.Equal("http://pac.example/proxy.pac", after.GetValue("AutoConfigURL"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }
    }

    [Fact]
    public async Task OurSystemProxyOverriddenByAPacScriptIsPartialWithAWarning()
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = "127.0.0.1:18082";
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-sysproxy-pac");
        var sysProxy = new FakeSystemProxyStore
        {
            Status = new SystemProxyStatus(true, "127.0.0.1:18082", "localhost") { Ours = true, AutoDetect = true },
        };
        var service = MakeService(config, new FakeEgressPolicyStore(), new FakeBanSystemOps(), sysProxy, new FakeElevatedRunner(), out _);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GuardState.Partial, snapshot[GuardKind.SystemProxy].State);
        Assert.Contains("automatic proxy detection takes priority", snapshot[GuardKind.SystemProxy].Detail);

        var message = await service.SetSystemProxyAsync(true, CancellationToken.None);
        Assert.Contains("warning: automatic proxy detection is set", message);
    }

    [Fact]
    public void SysProxyDisableReportsWhatItDid()
    {
        var keyPath = NewSysProxyKey();
        try
        {
            var store = new WinInetSystemProxyStore(keyPath);
            Assert.Equal(SystemProxyDisableOutcome.NothingOurs, store.Disable("127.0.0.1:18081")); // no key at all

            SeedUserProxy(keyPath, "192.0.2.1:8080", "*.example.com", proxyEnable: 1);
            Assert.Equal(SystemProxyDisableOutcome.LeftForeign, store.Disable("127.0.0.1:18081"));

            store.Enable("127.0.0.1:18081", "localhost");
            Assert.Equal(SystemProxyDisableOutcome.Restored, store.Disable("127.0.0.1:18081"));
            Assert.Equal(SystemProxyDisableOutcome.LeftForeign, store.Disable("127.0.0.1:18081")); // the owner's is back on

            // a legacy leftover: our address without the ownership record, nothing saved
            SeedUserProxy(keyPath, "127.0.0.1:18081", "localhost", proxyEnable: 1);
            Assert.Equal(SystemProxyDisableOutcome.Cleared, store.Disable("127.0.0.1:18081"));
            Assert.Equal(SystemProxyDisableOutcome.NothingOurs, store.Disable("127.0.0.1:18081"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }
    }

    [Fact]
    public async Task SysProxyOffSaysWhatHappenedAndALegacyLeftoverIsOurs()
    {
        var config = new AppConfig();
        config.ForwardProxy.Listen = "127.0.0.1:18082";
        config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-sysproxy-off");
        // our address on the switch, written by a build that predates the ownership record
        var sysProxy = new FakeSystemProxyStore { Status = new SystemProxyStatus(true, "127.0.0.1:18082", "localhost") };
        var service = MakeService(config, new FakeEgressPolicyStore(), new FakeBanSystemOps(), sysProxy, new FakeElevatedRunner(), out _);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GuardState.On, snapshot[GuardKind.SystemProxy].State);
        Assert.DoesNotContain("left alone", snapshot[GuardKind.SystemProxy].Detail);

        sysProxy.Status = new SystemProxyStatus(true, "192.0.2.1:8080", null);
        sysProxy.DisableOutcome = SystemProxyDisableOutcome.LeftForeign;
        Assert.Equal(
            "system proxy: 192.0.2.1:8080 is not this application's proxy - left as it is",
            await service.SetSystemProxyAsync(false, CancellationToken.None));

        sysProxy.DisableOutcome = SystemProxyDisableOutcome.Restored; // the owner's enabled proxy came back
        Assert.Contains("the previous settings are back - 192.0.2.1:8080, enabled", await service.SetSystemProxyAsync(false, CancellationToken.None));

        sysProxy.DisableOutcome = SystemProxyDisableOutcome.NothingOurs;
        Assert.Contains("nothing to turn off", await service.SetSystemProxyAsync(false, CancellationToken.None));
    }

    [Fact]
    public async Task SysProxyStatusDoesNotClaimOurAddressOverAnotherRecord()
    {
        var keyPath = NewSysProxyKey();
        try
        {
            var config = new AppConfig();
            config.ForwardProxy.Listen = "127.0.0.1:18082";
            config.Guard.HostsFile = Path.Combine(_tempDir, "hosts-sysproxy-record");
            var store = new WinInetSystemProxyStore(keyPath);
            store.Enable("127.0.0.1:18081", "localhost");
            using (var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: true))
            {
                key!.SetValue("ProxyServer", "127.0.0.1:18082");
            }

            var service = MakeService(config, new FakeEgressPolicyStore(), new FakeBanSystemOps(), store, new FakeElevatedRunner(), out _);
            var snapshot = await service.GetStatusAsync(CancellationToken.None);

            Assert.False(snapshot.SystemProxy.Ours);
            Assert.Equal(SystemProxyDisableOutcome.LeftForeign, store.Disable("127.0.0.1:18082"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }
    }

    [Fact]
    public void SysProxyEnablePreservesTheUserSettingsAndDisableRestoresThem()
    {
        var keyPath = NewSysProxyKey();
        try
        {
            SeedUserProxy(keyPath, "http://192.0.2.1:8080", "*.example.com");
            var store = new WinInetSystemProxyStore(keyPath);

            store.Enable("http://127.0.0.1:18081", "localhost;<local>");
            var on = store.Read();
            Assert.True(on.Enabled);
            Assert.Equal("http://127.0.0.1:18081", on.Server);

            store.Disable("http://127.0.0.1:18081");
            var off = store.Read();
            Assert.False(off.Enabled);
            Assert.Equal("http://192.0.2.1:8080", off.Server); // the user's own settings came back
            Assert.Equal("*.example.com", off.Override);
            using var key = Registry.CurrentUser.OpenSubKey(keyPath);
            Assert.Null(key!.GetValue("ProxyServer.pnr-saved")); // the save is consumed
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }
    }

    [Fact]
    public void SysProxyDoubleDisableKeepsTheRestoredUserSettings()
    {
        var keyPath = NewSysProxyKey();
        try
        {
            SeedUserProxy(keyPath, "http://192.0.2.1:8080", "*.example.com");
            var store = new WinInetSystemProxyStore(keyPath);

            store.Enable("http://127.0.0.1:18081", "localhost");
            store.Disable("http://127.0.0.1:18081");
            store.Disable("http://127.0.0.1:18081"); // the second off finds no save and no match

            var off = store.Read();
            Assert.False(off.Enabled);
            Assert.Equal("http://192.0.2.1:8080", off.Server); // not wiped by the second off
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }
    }

    [Fact]
    public void SysProxyDisableWithoutASaveClearsOurValues()
    {
        var keyPath = NewSysProxyKey();
        try
        {
            var store = new WinInetSystemProxyStore(keyPath); // the user had no proxy of their own

            store.Enable("http://127.0.0.1:18081", "localhost");
            store.Disable("http://127.0.0.1:18081");

            using var key = Registry.CurrentUser.OpenSubKey(keyPath);
            Assert.Null(key!.GetValue("ProxyServer")); // ours leave with the switch
            Assert.Null(key!.GetValue("ProxyOverride"));
            Assert.Equal(0, key!.GetValue("ProxyEnable"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }
    }

    [Fact]
    public void SysProxyReEnableRefreshesTheSaveWhenTheOwnerChangesBypassOrState()
    {
        var keyPath = NewSysProxyKey();
        try
        {
            SeedUserProxy(keyPath, "http://192.0.2.1:8080", "*.example.com", proxyEnable: 0);
            var store = new WinInetSystemProxyStore(keyPath);

            store.Enable("http://127.0.0.1:18081", "localhost"); // saves the owner's original state
            using (var crashed = Registry.CurrentUser.OpenSubKey(keyPath, writable: true))
            {
                // a crashed cycle left the record and our save behind, while the owner switched
                // back to their own server and changed the bypass and the switch state
                crashed!.SetValue("ProxyServer", "http://192.0.2.1:8080", RegistryValueKind.String);
                crashed.SetValue("ProxyOverride", "*.new.example", RegistryValueKind.String);
                crashed.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
            }

            store.Enable("http://127.0.0.1:18081", "localhost");
            store.Disable("http://127.0.0.1:18081");

            var off = store.Read();
            Assert.Equal("http://192.0.2.1:8080", off.Server);
            Assert.Equal("*.new.example", off.Override);
            Assert.True(off.Enabled);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }
    }

    [Fact]
    public void SysProxyReEnableKeepsTheOriginalSave()
    {
        var keyPath = NewSysProxyKey();
        try
        {
            SeedUserProxy(keyPath, "http://192.0.2.1:8080", "*.example.com");
            var store = new WinInetSystemProxyStore(keyPath);

            store.Enable("http://127.0.0.1:18081", "localhost");
            store.Enable("http://127.0.0.1:18083", "localhost"); // an address change, not a fresh enable

            store.Disable("http://127.0.0.1:18083");
            Assert.Equal("http://192.0.2.1:8080", store.Read().Server); // the user's, not the first address
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }
    }

    [Fact]
    public void SysProxyReEnableOverALegacySaveWithoutTheRecordKeepsTheOwnersProxy()
    {
        var keyPath = NewSysProxyKey();
        try
        {
            // the state a build that saved but did not record ownership leaves while on (the same
            // a crash between the server write and the record write would leave)
            SeedUserProxy(keyPath, "http://127.0.0.1:18081", "localhost", proxyEnable: 1);
            using (var legacy = Registry.CurrentUser.OpenSubKey(keyPath, writable: true))
            {
                legacy!.SetValue("ProxyServer.pnr-saved", "http://192.0.2.1:8080", RegistryValueKind.String);
                legacy.SetValue("ProxyOverride.pnr-saved", "*.example.com", RegistryValueKind.String);
                legacy.SetValue("ProxyEnable.pnr-saved", 0, RegistryValueKind.DWord);
            }

            var store = new WinInetSystemProxyStore(keyPath);
            store.Enable("http://127.0.0.1:18081", "localhost");
            store.Disable("http://127.0.0.1:18081");

            var off = store.Read();
            Assert.False(off.Enabled); // the owner's switch was off
            Assert.Equal("http://192.0.2.1:8080", off.Server); // their proxy, not our address
            Assert.Equal("*.example.com", off.Override);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }
    }

    [Fact]
    public void SysProxyReEnableOverALegacySwitchWithoutASaveDoesNotSaveOurAddress()
    {
        var keyPath = NewSysProxyKey();
        try
        {
            // a build that wrote neither the save nor the record left our address switched on
            SeedUserProxy(keyPath, "http://127.0.0.1:18081", "localhost", proxyEnable: 1);
            var store = new WinInetSystemProxyStore(keyPath);

            store.Enable("http://127.0.0.1:18081", "localhost");
            store.Disable("http://127.0.0.1:18081");

            using var key = Registry.CurrentUser.OpenSubKey(keyPath);
            Assert.Equal(0, key!.GetValue("ProxyEnable")); // not "restored" to our own enabled proxy
            Assert.Null(key.GetValue("ProxyServer"));
            Assert.Null(key.GetValue("ProxyServer.pnr-saved"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }
    }

    [Fact]
    public void SysProxyReEnableAfterTheOwnerReplacedOurServerSavesTheirNewValue()
    {
        var keyPath = NewSysProxyKey();
        try
        {
            SeedUserProxy(keyPath, "http://192.0.2.1:8080", "*.example.com", proxyEnable: 1);
            var store = new WinInetSystemProxyStore(keyPath);

            store.Enable("http://127.0.0.1:18081", "localhost");
            using (var replaced = Registry.CurrentUser.OpenSubKey(keyPath, writable: true))
            {
                // a crash leaves our values behind and the owner replaces them with their own
                replaced!.SetValue("ProxyServer", "http://192.0.2.7:7777", RegistryValueKind.String);
            }

            store.Enable("http://127.0.0.1:18081", "localhost");
            store.Disable("http://127.0.0.1:18081");

            var off = store.Read();
            Assert.True(off.Enabled);
            Assert.Equal("http://192.0.2.7:7777", off.Server); // the owner's latest choice, not the stale save
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }
    }

    [Fact]
    public void SysProxyOffLeavesAForeignEnabledProxyUntouched()
    {
        var keyPath = NewSysProxyKey();
        try
        {
            SeedUserProxy(keyPath, "http://192.0.2.5:9999", "*.other.example", proxyEnable: 1);
            var store = new WinInetSystemProxyStore(keyPath);

            store.Disable("http://127.0.0.1:18081"); // the ours-hint does not match the values
            store.Disable("http://127.0.0.1:18081"); // a repeated off changes nothing either

            using (var key = Registry.CurrentUser.OpenSubKey(keyPath))
            {
                Assert.Equal(1, key!.GetValue("ProxyEnable")); // the owner's switch stays on
                Assert.Equal("http://192.0.2.5:9999", key.GetValue("ProxyServer"));
                Assert.Equal("*.other.example", key.GetValue("ProxyOverride"));
                Assert.Null(key.GetValue("ProxyServer.pnr-ours"));
                Assert.Null(key.GetValue("ProxyServer.pnr-saved"));
                Assert.Null(key.GetValue("ProxyOverride.pnr-saved"));
                Assert.Null(key.GetValue("ProxyEnable.pnr-saved"));
            }
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }
    }

    [Fact]
    public void SysProxyOnRestoresTheOwnersEnabledProxyCompletely()
    {
        var keyPath = NewSysProxyKey();
        try
        {
            SeedUserProxy(keyPath, "http://192.0.2.1:8080", "*.example.com", proxyEnable: 1);
            var store = new WinInetSystemProxyStore(keyPath);

            store.Enable("http://127.0.0.1:18081", "localhost");
            var on = store.Read();
            Assert.True(on.Enabled);
            Assert.True(on.Ours); // the enabled server is the address this installation wrote
            Assert.Equal("http://127.0.0.1:18081", on.Server);

            store.Disable("http://127.0.0.1:18081");
            var off = store.Read();
            Assert.True(off.Enabled); // the owner's switch was on and comes back on
            Assert.False(off.Ours);
            Assert.Equal("http://192.0.2.1:8080", off.Server);
            Assert.Equal("*.example.com", off.Override);
            using var key = Registry.CurrentUser.OpenSubKey(keyPath);
            Assert.Null(key!.GetValue("ProxyServer.pnr-ours")); // the save and the record are consumed
            Assert.Null(key.GetValue("ProxyServer.pnr-saved"));
            Assert.Null(key.GetValue("ProxyEnable.pnr-saved"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }
    }

    [Fact]
    public void SysProxyReadTellsItsOwnProxyFromAForeignOne()
    {
        var keyPath = NewSysProxyKey();
        try
        {
            SeedUserProxy(keyPath, "http://192.0.2.5:9999", "*.other.example", proxyEnable: 1);
            var store = new WinInetSystemProxyStore(keyPath);
            Assert.False(store.Read().Ours); // someone else's enabled proxy is not ours

            store.Enable("http://127.0.0.1:18081", "localhost");
            Assert.True(store.Read().Ours);

            // a crash between enable and off leaves exactly this state: the record makes it ours
            store.Disable("http://127.0.0.1:18081");
            Assert.Equal("http://192.0.2.5:9999", store.Read().Server);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }
    }

    [Fact]
    public void SysProxyOffConsumesAStaleSaveWhenTheOwnerReplacedOurServer()
    {
        var keyPath = NewSysProxyKey();
        try
        {
            SeedUserProxy(keyPath, "http://192.0.2.1:8080", "*.example.com");
            var store = new WinInetSystemProxyStore(keyPath);

            store.Enable("http://127.0.0.1:18081", "localhost");
            using (var replaced = Registry.CurrentUser.OpenSubKey(keyPath, writable: true))
            {
                replaced!.SetValue("ProxyServer", "http://192.0.2.7:7777", RegistryValueKind.String);
                replaced.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
            }

            store.Disable("http://127.0.0.1:18081"); // our recorded address is no longer on the switch

            using var key = Registry.CurrentUser.OpenSubKey(keyPath);
            Assert.Equal("http://192.0.2.7:7777", key!.GetValue("ProxyServer")); // the owner's choice survives
            Assert.Equal(1, key.GetValue("ProxyEnable"));
            Assert.Null(key.GetValue("ProxyServer.pnr-saved")); // the stale save is not kept for a later off
            Assert.Null(key.GetValue("ProxyServer.pnr-ours"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }
    }

    [Fact]
    public async Task SystemProxyStatusMarksAForeignEnabledProxyAsPartial()
    {
        var config = new AppConfig();
        var service = MakeService(
            config,
            new FakeEgressPolicyStore(),
            new FakeBanSystemOps(),
            new FakeSystemProxyStore { Status = new SystemProxyStatus(true, "http://192.0.2.5:9999", "*.other.example") },
            new FakeElevatedRunner(),
            out _);

        var snapshot = await service.GetStatusAsync(CancellationToken.None);

        Assert.Equal(GuardState.Partial, snapshot[GuardKind.SystemProxy].State);
        Assert.Contains("not this application's proxy", snapshot[GuardKind.SystemProxy].Detail);
    }
}
