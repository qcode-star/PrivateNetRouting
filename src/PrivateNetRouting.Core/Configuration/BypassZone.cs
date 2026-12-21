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
        return trimmed.Length == 0 || trimmed.Contains('*', StringComparison.Ordinal) ? null : trimmed;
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
