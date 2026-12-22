namespace PrivateNetRouting.Core.Configuration;

/// <summary>
/// Normalization of the bypass zone entries shared by every consumer: the launchers' bypass
/// lists, NO_PROXY, the system proxy bypass, the browser profile and the forward proxy's direct
/// route. One spelling reaches all of them; the common wildcard spellings ("*.corp.example",
/// ".corp.example") name the same zone as the bare domain ("corp.example").
/// </summary>
public static class BypassZone
{
    /// <summary>The bare zone domain; null — blank or not a domain (a remaining wildcard is not a zone).</summary>
    public static string? Normalize(string? zone)
    {
        if (string.IsNullOrWhiteSpace(zone))
        {
            return null;
        }

        var trimmed = zone.Trim();
        while (trimmed.StartsWith("*.", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..];
        }

        trimmed = trimmed.Trim('.');
        return IsDomain(trimmed) ? trimmed : null;
    }

    /// <summary>
    /// A domain of non-empty DNS labels: no whitespace or control characters and none that could
    /// break a hosts file, a shell, a script or a JavaScript/pref string.
    /// </summary>
    private static bool IsDomain(string value)
    {
        if (value.Length is 0 or > 253)
        {
            return false;
        }

        foreach (var label in value.Split('.'))
        {
            if (label.Length is 0 or > 63)
            {
                return false;
            }
        }

        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c)
                || c is '*' or '\'' or '"' or '\\' or '/' or '?' or '#' or ';' or ',' or '$' or '`' or '|' or '&'
                    or '<' or '>' or '(' or ')' or '{' or '}' or '[' or ']' or '=' or '@' or ':' or '%')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The normalized zones in their input order, blank and wildcard-only entries dropped.</summary>
    public static IReadOnlyList<string> NormalizeAll(IEnumerable<string>? zones)
    {
        if (zones is null)
        {
            return [];
        }

        var normalized = new List<string>();
        foreach (var zone in zones)
        {
            if (Normalize(zone) is { } value)
            {
                normalized.Add(value);
            }
        }

        return normalized;
    }
}
