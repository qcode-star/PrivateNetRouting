using System.Net;
using PrivateNetRouting.Core.Configuration;

namespace PrivateNetRouting.Core.Net.Proxy;

/// <summary>
/// Which CONNECT targets take the direct route of the forward proxy: they leave this machine on
/// its own network path (the LAN, the corporate VPN) instead of riding the chain. The route is
/// for the clients that cannot keep a bypass list of their own - a desktop shell whose pinned
/// proxy policy overrides the bypass list its launcher passes still sends the intranet names to
/// the proxy - and puts them on the path every other client takes to those zones. On the chain
/// such a name depends on the far end: a SOCKS5 upstream resolves it itself, a tailnet exit
/// carries it only while it advertises the routes and its resolvers answer the name.
/// A name takes the direct route when it is inside a configured bypass zone (the zone itself or
/// anything under it) and inside no ban name: the direct-access ban wins over any bypass entry,
/// so a name of the AI services never gets a direct dial because of a stray zone. Ban names are
/// the hosts list and the NRPT trees together - an exact host outside the trees is banned too.
/// An IP literal never takes it: the zones are names.
/// </summary>
public static class DirectRoutePolicy
{
    /// <summary>Whether a CONNECT to this host (normalized as the parser yields it) leaves this machine directly.</summary>
    public static bool GoesDirect(string host, IEnumerable<string> bypassZones, IEnumerable<string> banNames) =>
        GoesDirectNormalized(
            host,
            BypassZone.NormalizeAll(bypassZones),
            BypassZone.NormalizeAll(banNames));

    /// <summary>As <see cref="GoesDirect(string, IEnumerable{string}, IEnumerable{string})"/> with pre-normalized lists.</summary>
    public static bool GoesDirectNormalized(string host, IReadOnlyList<string> bypassZones, IReadOnlyList<string> banNames)
    {
        if (IPAddress.TryParse(host, out _) || !IsInsideNormalized(host, bypassZones))
        {
            return false;
        }

        return !IsInsideNormalized(host, banNames);
    }

    private static bool IsInsideNormalized(string host, IReadOnlyList<string> zones)
    {
        for (var i = 0; i < zones.Count; i++)
        {
            var zone = zones[i];
            if (host.Equals(zone, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The zone itself or anything under it: ordinal, case-insensitive; a zone accepts the same spellings as the bypass lists (bare, leading dot, wildcard).</summary>
    public static bool IsInside(string host, IEnumerable<string> zones)
    {
        foreach (var zone in BypassZone.NormalizeAll(zones))
        {
            if (host.Equals(zone, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The number of zones with a domain (the start log line).</summary>
    public static int ZoneCount(IEnumerable<string> zones) => BypassZone.NormalizeAll(zones).Count;
}
