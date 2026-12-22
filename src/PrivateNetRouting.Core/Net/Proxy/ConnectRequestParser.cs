namespace PrivateNetRouting.Core.Net.Proxy;

/// <summary>
/// Parsed CONNECT: the host is normalized (no trailing dot, lowercase). IsProbe — the request
/// carries the health-probe marker header: the proxy still serves it, but it is our own
/// liveness check, not client traffic, so it must not count as activity for the idle stopper.
/// </summary>
public sealed record ConnectRequest(string Host, int Port, bool IsProbe = false)
{
    /// <summary>Host:port as written in a CONNECT (an IPv6 literal in brackets).</summary>
    public override string ToString() => Authority(Host, Port);

    /// <summary>host:port with an IPv6 literal in brackets — the only form a CONNECT line may carry.</summary>
    public static string Authority(string host, int port) => host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
}

/// <summary>
/// Parses the first line of a proxy request: "CONNECT host:port HTTP/x.y". Only CONNECT is
/// supported (https traffic); plain HTTP gets a 400 with a log entry.
/// </summary>
public static class ConnectRequestParser
{
    public const int MaxHeaderBytes = 64 * 1024;
    public const int MaxRequestLineBytes = 2048;
    public const int DefaultPort = 443;

    /// <summary>The header our own health probes put on their CONNECT (see <see cref="ProxyHealthCheck"/>).</summary>
    public const string ProbeHeaderName = "X-Pnr-Probe";

    public static bool TryParse(ReadOnlySpan<byte> header, out ConnectRequest? request, out string? error)
    {
        request = null;
        error = null;
        var lineEnd = header.IndexOf((byte)'\r');
        if (lineEnd < 0)
        {
            error = "no request line terminator";
            return false;
        }

        if (lineEnd > MaxRequestLineBytes)
        {
            error = "request line too long";
            return false;
        }

        var line = System.Text.Encoding.Latin1.GetString(header[..lineEnd]);
        var parts = line.Split(' ', StringSplitOptions.TrimEntries);
        if (parts.Length != 3 || !parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            // the method only: the rest of the line is a URL, and a URL can carry tokens
            error = parts.Length == 3
                ? $"not a CONNECT request (method {Safe(parts[0], 16)})"
                : "malformed request line";
            return false;
        }

        var authority = parts[1];
        int port;
        string host;
        var ipv6Literal = authority.StartsWith('[');
        if (ipv6Literal)
        {
            // "[2001:db8::1]:443": the brackets keep the address colons apart from the port's
            var close = authority.IndexOf(']');
            if (close < 0)
            {
                error = $"invalid host: {Safe(authority)}";
                return false;
            }

            host = authority[1..close];
            var rest = authority[(close + 1)..];
            if (rest.Length == 0)
            {
                port = DefaultPort;
            }
            else if (rest[0] != ':' || !int.TryParse(rest[1..], System.Globalization.NumberStyles.None, null, out port) || port is < 1 or > 65535)
            {
                error = $"invalid port: {Safe(authority)}";
                return false;
            }
        }
        else
        {
            var separator = authority.LastIndexOf(':');
            if (separator >= 0)
            {
                host = authority[..separator];
                if (!int.TryParse(authority[(separator + 1)..], System.Globalization.NumberStyles.None, null, out port) || port is < 1 or > 65535)
                {
                    error = $"invalid port: {Safe(authority)}";
                    return false;
                }
            }
            else
            {
                host = authority;
                port = DefaultPort;
            }
        }

        if (host.Length == 0)
        {
            error = "empty host";
            return false;
        }

        host = host.TrimEnd('.').ToLowerInvariant();
        if (!IsDialableHost(host, ipv6Literal))
        {
            error = $"invalid host: {Safe(host)}";
            return false;
        }

        request = new ConnectRequest(host, port, HasProbeHeader(header[lineEnd..]));
        return true;
    }

    /// <summary>
    /// A bracketed IPv6 literal (no zone), an IPv4 literal, or a DNS name: non-empty LDH labels
    /// (letters, digits, hyphen, underscore) of at most 63 bytes, 253 in all. Anything else
    /// ("a..b", a control character, a percent sign) is a log-line forgery or an undialable name
    /// that could only fail after the upstream dial was spent.
    /// </summary>
    private static bool IsDialableHost(string host, bool ipv6Literal)
    {
        if (host.Length is 0 or > 253)
        {
            return false;
        }

        if (ipv6Literal)
        {
            return System.Net.IPAddress.TryParse(host, out var v6)
                && v6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                && v6.ScopeId == 0;
        }

        // an IPv4 literal is the canonical dotted quad only: the platform parser also takes the
        // inet_aton shorthands ("1" is 0.0.0.1, "0x7f.1" is 127.0.0.1) that no client means
        if (System.Net.IPAddress.TryParse(host, out var literal))
        {
            return literal.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                && literal.ToString() == host;
        }

        var labels = host.Split('.');
        foreach (var label in labels)
        {
            if (label.Length is < 1 or > 63 || !IsLdhLabel(label))
            {
                return false;
            }
        }

        // a name whose last label is numeric (or hex) is a malformed address, never a DNS name
        var last = labels[^1];
        return !last.All(char.IsAsciiDigit) && !last.StartsWith("0x", StringComparison.Ordinal);
    }

    /// <summary>Letters, digits, hyphen and underscore only: a control character or a space in a
    /// name forges the log line it is written to, and no resolver would take it.</summary>
    private static bool IsLdhLabel(string label)
    {
        foreach (var ch in label)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether the header block (the part after the request line) holds the probe marker header.</summary>
    private static bool HasProbeHeader(ReadOnlySpan<byte> headers)
    {
        ReadOnlySpan<byte> probe = "X-Pnr-Probe"u8;
        var start = 0;
        while (start < headers.Length)
        {
            var relativeEnd = headers[start..].IndexOf((byte)'\n');
            var line = relativeEnd < 0 ? headers[start..] : headers.Slice(start, relativeEnd);
            if (!line.IsEmpty && line[^1] == (byte)'\r')
            {
                line = line[..^1];
            }

            var colon = line.IndexOf((byte)':');
            if (colon > 0)
            {
                var name = line[..colon];
                while (!name.IsEmpty && name[0] is (byte)' ' or (byte)'\t')
                {
                    name = name[1..];
                }

                while (!name.IsEmpty && name[^1] is (byte)' ' or (byte)'\t')
                {
                    name = name[..^1];
                }

                if (EqualsIgnoreCaseAscii(name, probe))
                {
                    return true;
                }
            }

            if (relativeEnd < 0)
            {
                break;
            }

            start += relativeEnd + 1;
        }

        return false;
    }

    private static bool EqualsIgnoreCaseAscii(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            var a = left[i];
            var b = right[i];
            if (a == b)
            {
                continue;
            }

            if (a is >= (byte)'A' and <= (byte)'Z')
            {
                a = (byte)(a + 32);
            }

            if (b is >= (byte)'A' and <= (byte)'Z')
            {
                b = (byte)(b + 32);
            }

            if (a != b)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// For error text: cut at a path or query (a URL can carry tokens), replace control
    /// characters (a request line can hold a bare LF or NUL — log-line forgery) and shorten.
    /// </summary>
    private static string Safe(string value, int max = 64)
    {
        var cut = value.IndexOfAny(['/', '?', '#']);
        var text = cut < 0 ? value : value[..cut];
        var length = Math.Min(text.Length, max);
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = char.IsControl(text[i]) ? '?' : text[i];
        }

        return new string(chars);
    }
}
