using System.Net;

namespace PrivateNetRouting.Core.Net.Proxy;

/// <summary>
/// Which CONNECT targets take the direct route of the forward proxy: they leave this machine on
/// its own network path (the LAN, the corporate VPN) instead of riding the chain. The route is
/// for the clients that cannot keep a bypass list of their own — a desktop shell whose pinned
/// proxy policy overrides the bypass list its launcher passes still sends the intranet names to
/// the proxy — and puts them on the path every other client takes to those zones. On the chain
/// such a name depends on the far end: a SOCKS5 upstream resolves it itself, a tailnet exit
/// carries it only while it advertises the routes and its resolvers answer the name.
/// A name takes the direct route when it is inside a configured bypass zone (the zone itself or
/// anything under it) and not inside a ban tree: the direct-access ban wins over any bypass
/// entry, so a name of the AI services never gets a direct dial because of a stray zone. An IP
/// literal never takes it: the zones are names.
/// </summary>
public static class DirectRoutePolicy
{
    /// <summary>Whether a CONNECT to this host (normalized as the parser yields it) leaves this machine directly.</summary>
    public static bool GoesDirect(string host, IReadOnlyList<string> bypassZones, IReadOnlyList<string> banTrees)
    {
        if (bypassZones.Count == 0 || IPAddress.TryParse(host, out _))
        {
            return false;
        }

        return IsInside(host, bypassZones) && !IsInside(host, banTrees);
    }

    /// <summary>The zone itself or anything under it: ordinal, case-insensitive; a zone is spelled as the bypass lists spell it (leading dots ignored).</summary>
    public static bool IsInside(string host, IReadOnlyList<string> zones)
    {
        foreach (var entry in zones)
        {
            var zone = entry.Trim().TrimStart('.');
            if (zone.Length == 0)
            {
                continue;
            }

            if (host.Equals(zone, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
