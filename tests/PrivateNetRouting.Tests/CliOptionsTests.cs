using PrivateNetRouting.Core.Cli;
using PrivateNetRouting.Core.Configuration;

namespace PrivateNetRouting.Tests;

public sealed class CliOptionsTests
{
    [Fact]
    public void FlagsAreRecognizedAndAnythingElseIsNamed()
    {
        Assert.True(CliOptions.TryParseProxy(["--detached"], out var detached, out _));
        Assert.True(detached);
        Assert.False(CliOptions.TryParseProxy(["--detach"], out _, out var error));
        Assert.Equal("unknown option: --detach (--detached)", error);
        Assert.True(CliOptions.TryParseCodexUpdate([], out var check, out _));
        Assert.False(check);
    }

    [Fact]
    public void TheLaunchesShareTheirOptionsAndOnlyClaudeTakesNoSplash()
    {
        Assert.True(CliOptions.TryParseLaunch(["--restart", "--check-only", "--no-splash"], acceptNoSplash: true, out var parsed, out _));
        Assert.Equal(new LaunchArguments(CheckOnly: true, Restart: true), parsed);
        Assert.False(CliOptions.TryParseLaunch(["--no-splash"], acceptNoSplash: false, out _, out var error));
        Assert.Equal("unknown option: --no-splash (--check-only | --restart)", error);
    }

    [Theory]
    [InlineData("--url")]
    [InlineData("--url", "--private")]
    public void AUrlOptionWithoutItsValueIsRefused(params string[] args)
    {
        Assert.False(CliOptions.TryParseBrowser(args, out _, out var error));
        Assert.Equal("--url requires a value", error);
        Assert.False(CliOptions.TryParseUpdate(args[..1], out _, out error));
        Assert.Equal("--url requires a value", error);
    }

    [Fact]
    public void BrowserOptionsCarryIntoTheLauncher()
    {
        Assert.True(CliOptions.TryParseBrowser(["--private", "--yes", "--url", "https://host.example/"], out var parsed, out _));
        Assert.True(parsed.AssumeYes);
        Assert.True(parsed.Launch.Private);
        Assert.False(parsed.Launch.CheckOnly);
        Assert.Equal("https://host.example/", parsed.Launch.Url);
    }

    [Theory]
    [InlineData(new[] { "--distro" }, "option --distro requires a value")]
    [InlineData(new[] { "--distro", "-x" }, "option --distro requires a value")]
    [InlineData(new[] { "--distro", "a", "--distro", "b" }, "option --distro specified more than once")]
    [InlineData(new[] { "a" }, "unknown option: a (--distro <name>)")]
    public void WslUpdateRefusesAMalformedDistroOption(string[] args, string expected)
    {
        Assert.False(CliOptions.TryParseWslUpdate(args, out _, out var error));
        Assert.Equal(expected, error);
    }

    [Fact]
    public void UpdateRefusesFlagsTheChosenModeWouldIgnore()
    {
        Assert.True(CliOptions.TryParseUpdate(["--install-from", "p.msix", "--keep-running"], out var parsed, out _));
        Assert.Equal("p.msix", parsed.InstallFrom);
        Assert.True(parsed.Options.KeepRunning);
        Assert.False(CliOptions.TryParseUpdate(["--check", "--force"], out _, out var error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void TheUpstreamIsShownWithItsUserAndNeverItsPassword()
    {
        var config = new AppConfig { Chain = { Mode = "socks5", Socks5 = { Upstream = "192.0.2.5:1080", User = "u", Password = "s3cret" } } };
        Assert.Equal("u@192.0.2.5:1080", AppProxyEndpoint.UpstreamDisplay(config));

        config.Chain.Socks5.User = "";
        Assert.Equal("192.0.2.5:1080", AppProxyEndpoint.UpstreamDisplay(config));

        config.Chain.Mode = "http";
        config.Chain.Http.Upstream = "192.0.2.6:8080";
        Assert.Equal("192.0.2.6:8080", AppProxyEndpoint.UpstreamDisplay(config));
    }

    [Fact]
    public void ShowLogTakesOneNameAndAPositiveTail()
    {
        Assert.True(CliOptions.TryParseShowLog(["--tail", "5", "proxy"], out var name, out var tail, out _));
        Assert.Equal(("proxy", 5), (name, tail));
        Assert.True(CliOptions.TryParseShowLog(["proxy"], out _, out tail, out _));
        Assert.Equal(50, tail);
        foreach (var bad in new string[][] { [], ["a", "b"], ["a", "--tail"], ["a", "--tail", "0"], ["a", "--tail", "-1"], ["--typo"] })
        {
            Assert.False(CliOptions.TryParseShowLog(bad, out _, out _, out var error), string.Join(' ', bad));
            Assert.NotEmpty(error);
        }
    }
}
