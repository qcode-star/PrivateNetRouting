using PrivateNetRouting.Core;
using PrivateNetRouting.Core.Configuration;

namespace PrivateNetRouting.Tests;

/// <summary>
/// Composition-root decisions: which SOCKS5 upstream the proxy dials in each chain mode, and
/// the drift check behind the config reload's restart hint.
/// </summary>
public class ProxyRuntimeTests
{
    [Fact]
    public void TailscaleModeDialsTheDaemonListener()
    {
        var config = new AppConfig
        {
            Chain = new ChainConfig
            {
                Mode = "tailscale",
                Tailscale = new ChainTailscaleConfig { SocksListen = "127.0.0.1:18083" },
                // a leftover from socks5-mode experiments: must not leak into the tailscale mode
                Socks5 = new ChainSocks5Config { Upstream = "127.0.0.1:11055", User = "alice", Password = "s3cret" },
            },
        };

        var (endpoint, user, password) = ProxyRuntime.ResolveUpstream(config);

        // the address comes from the daemon's own listener and needs no authentication
        Assert.Equal("127.0.0.1:18083", endpoint);
        Assert.Equal("", user);
        Assert.Equal("", password);
    }

    [Fact]
    public void Socks5ModeDialsTheExternalUpstream()
    {
        var config = new AppConfig
        {
            Chain = new ChainConfig
            {
                Mode = "socks5",
                Socks5 = new ChainSocks5Config { Upstream = "127.0.0.1:11055", User = "alice", Password = "s3cret" },
            },
        };

        var (endpoint, user, password) = ProxyRuntime.ResolveUpstream(config);

        Assert.Equal("127.0.0.1:11055", endpoint);
        Assert.Equal("alice", user);
        Assert.Equal("s3cret", password);
    }

    [Fact]
    public async Task ReloadOfAMissingNamedProfileFailsWithoutCreatingIt()
    {
        var dir = Directory.CreateTempSubdirectory("pnr-runtime-").FullName;
        try
        {
            var path = Path.Combine(dir, "sample.json");
            var config = new AppConfig { Logging = new LoggingConfig { Directory = dir } };
            await using var runtime = ProxyRuntime.FromConfig(config, profile: new ProfileContext("sample", path));

            Assert.Throws<FileNotFoundException>(runtime.ReloadConfig);
            Assert.False(File.Exists(path));
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task HttpModeComposesWithAnEmptyTailscaleSection()
    {
        var dir = Directory.CreateTempSubdirectory("pnr-runtime-").FullName;
        try
        {
            var config = new AppConfig
            {
                Logging = new LoggingConfig { Directory = dir },
                Chain = new ChainConfig
                {
                    Mode = "http",
                    Http = new ChainHttpConfig { Upstream = "127.0.0.1:3128" },
                    Tailscale = new ChainTailscaleConfig { SocksListen = "" },
                },
            };

            await using var runtime = ProxyRuntime.FromConfig(config);

            Assert.Null(runtime.ProxyService);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
