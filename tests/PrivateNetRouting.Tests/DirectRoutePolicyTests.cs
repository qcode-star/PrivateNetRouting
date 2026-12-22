using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Net.Proxy;

namespace PrivateNetRouting.Tests;

public class DirectRoutePolicyTests
{
    private static readonly string[] Zones = ["corp.example", "intranet.test"];
    private static readonly string[] Bans = ["claude.ai", "blocked.example", "chatgpt.livekit.cloud"];

    [Theory]
    [InlineData("corp.example")] // the zone itself
    [InlineData("wiki.corp.example")] // anything under it
    [InlineData("a.b.c.intranet.test")]
    [InlineData("CORP.EXAMPLE")] // the compare does not care about the case
    public void ANameInsideABypassZoneGoesDirect(string host)
    {
        Assert.True(GoesDirect(host));
    }

    [Theory]
    [InlineData("example")] // a suffix of the zone is not the zone
    [InlineData("notcorp.example")]
    [InlineData("corp.example.evil.test")] // the zone as the beginning of another name
    [InlineData("api.anthropic.com")]
    [InlineData("203.0.113.5")] // IP literals never take the direct route: the zones are names
    [InlineData("10.1.2.3")]
    [InlineData("2001:db8::1")]
    public void NothingElseDoes(string host)
    {
        Assert.False(GoesDirect(host));
    }

    [Fact]
    public void ABanNameInsideABypassZoneStaysOnTheChain()
    {
        // a zone wide enough to cover a ban name: the ban wins, the rest of the zone goes direct
        Assert.True(GoesDirect("anything.example", ["example"], []));
        Assert.True(GoesDirect("other.example", ["example"], Bans));
        Assert.False(GoesDirect("blocked.example", ["example"], Bans));
        Assert.False(GoesDirect("api.blocked.example", ["example"], Bans));

        // a banned host outside every NRPT tree (the hosts list carries such entries too) is no
        // exception: the ban list passed by the runtime is hosts and trees together
        Assert.False(GoesDirect("chatgpt.livekit.cloud", ["cloud"], Bans));
        Assert.False(GoesDirect("a.chatgpt.livekit.cloud", ["cloud"], Bans));
    }

    [Fact]
    public void WithoutZonesThereIsNoDirectRoute()
    {
        Assert.False(GoesDirect("corp.example", [], []));
        Assert.False(GoesDirect("corp.example", ["", "  ", "."], [])); // blank entries are nothing
        Assert.False(GoesDirect("corp.example", ["*", "*.", ". ."], []));
    }

    [Fact]
    public void ZonesAreSpelledAsTheBypassListsSpellThem()
    {
        // leading dot (NO_PROXY), wildcard (Chromium) and spaces name the same zone
        Assert.True(GoesDirect("wiki.corp.example", [".corp.example"], []));
        Assert.True(GoesDirect("wiki.corp.example", ["*.corp.example"], []));
        Assert.True(GoesDirect("corp.example", [" corp.example "], []));
        Assert.True(GoesDirect("corp.example", ["corp.example."], []));
        Assert.Single(BypassZone.NormalizeAll(["", "*.corp.example", "."]));
    }

    [Theory]
    [InlineData("corp.example\"")]
    [InlineData("corp\\example")]
    [InlineData("corp.example\nuser_pref(\"x\", true)")]
    [InlineData("corp example")]
    [InlineData("corp..example")]
    [InlineData("corp|example")]
    [InlineData("corp.example;other")]
    [InlineData("*")] // would switch the proxy off for everything
    [InlineData("*.*")]
    [InlineData("*corp.example")]
    [InlineData("corp.*")]
    [InlineData("corp.example'")]
    public void ZoneEntriesThatCouldBreakAConsumerAreDropped(string zone)
    {
        Assert.Null(BypassZone.Normalize(zone));
        Assert.False(GoesDirect("wiki.corp.example", [zone], []));
    }

    [Fact]
    public void ADirectRouteReadsTheLiveLists()
    {
        // the runtime hands the route providers of the config: a reload replaces the zones and
        // copies the ban lists in place, and the next CONNECT sees the fresh lists
        var zones = new List<string>();
        var bans = new List<string>();
        var route = new DirectRoute(() => zones, () => bans, new SystemDnsResolver(), new TcpDirectDialer());

        Assert.False(route.GoesDirect("wiki.corp.example"));
        Assert.Equal(0, route.ZoneCount);

        zones.Add("corp.example");
        Assert.True(route.GoesDirect("wiki.corp.example"));
        Assert.Equal(1, route.ZoneCount);

        bans.Add("blocked.corp.example");
        Assert.False(route.GoesDirect("blocked.corp.example"));
        Assert.True(route.GoesDirect("wiki.corp.example"));
    }

    private static bool GoesDirect(string host) => GoesDirect(host, Zones, Bans);

    private static bool GoesDirect(string host, IEnumerable<string> zones, IEnumerable<string> bans) =>
        DirectRoutePolicy.GoesDirectNormalized(host, BypassZone.NormalizeAll(zones), BypassZone.NormalizeAll(bans));
}
