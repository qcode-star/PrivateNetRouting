using PrivateNetRouting.Core.Net.Proxy;

namespace PrivateNetRouting.Tests;

public class DirectRoutePolicyTests
{
    private static readonly string[] Zones = ["corp.example", "intranet.test"];
    private static readonly string[] Trees = ["claude.ai", "blocked.example"];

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
        // a zone wide enough to cover a ban tree: the ban wins, the rest of the zone goes direct
        Assert.True(DirectRoutePolicy.GoesDirect("anything.example", ["example"], []));
        Assert.True(DirectRoutePolicy.GoesDirect("other.example", ["example"], Trees));
        Assert.False(DirectRoutePolicy.GoesDirect("blocked.example", ["example"], Trees));
        Assert.False(DirectRoutePolicy.GoesDirect("api.blocked.example", ["example"], Trees));
    }

    [Fact]
    public void WithoutZonesThereIsNoDirectRoute()
    {
        Assert.False(DirectRoutePolicy.GoesDirect("corp.example", [], []));
        Assert.False(DirectRoutePolicy.GoesDirect("corp.example", ["", "  ", "."], [])); // blank entries are nothing
    }

    [Fact]
    public void ZonesAreSpelledAsTheBypassListsSpellThem()
    {
        // a leading dot (the NO_PROXY spelling) is tolerated, as the Chromium list builder tolerates it
        Assert.True(DirectRoutePolicy.GoesDirect("wiki.corp.example", [".corp.example"], []));
        Assert.True(DirectRoutePolicy.GoesDirect("corp.example", [" corp.example "], []));
    }

    private static bool GoesDirect(string host) => DirectRoutePolicy.GoesDirect(host, Zones, Trees);
}
