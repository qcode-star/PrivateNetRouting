using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;

namespace PrivateNetRouting.Core.Net.Dns;

public interface IDohEndpointSource
{
    Task<IReadOnlyList<DohEndpoint>> GetEndpointsAsync(CancellationToken ct);
}

/// <summary>
/// Reads DoH resolvers from the tailnet config as seen by the sidecar daemon:
/// `tailscale --socket &lt;pipe&gt; debug netmap` carries them as http(s)://…/dns-query URLs —
/// to IP literals or to names. Any tailscale DNS config is honored: a named resolver is
/// resolved once at discovery by the system resolver (resolver names are not part of the
/// AI ban) and the name is kept for the TLS SNI; an IPv6 literal is dialed by ATYP=4. Changes on the admins' side are picked up automatically. The CLI and the pipe
/// are chain.tailscale.cliPath / .socket — the same ones the chain itself speaks through.
/// </summary>
public sealed partial class TailscaleNetmapDohSource(ChainTailscaleConfig tailscale, FileLog? log = null) : IDohEndpointSource
{
    /// <summary>Hard limit of one netmap call.</summary>
    private static readonly TimeSpan NetmapTimeout = TimeSpan.FromSeconds(40);

    /// <summary>Resolver-host problems already reported at Warn: discovery repeats on a timer, a repeat is Debug.</summary>
    private readonly HashSet<string> _reported = [];

    [GeneratedRegex(@"(https?)://(?<host>[A-Za-z0-9._-]+|\[[0-9a-fA-F:]+\])(?::(?<port>\d+))?/dns-query")]
    private static partial Regex DohRouteRegex();

    public async Task<IReadOnlyList<DohEndpoint>> GetEndpointsAsync(CancellationToken ct)
    {
        var info = new ProcessStartInfo(tailscale.CliPath)
        {
            ArgumentList = { "--socket", tailscale.Socket, "debug", "netmap" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var watch = Stopwatch.StartNew();
        var (exitCode, stdout, stderr) = await ProcessRunner
            .CaptureAsync(info, NetmapTimeout, ct, $"{tailscale.CliPath} debug netmap")
            .ConfigureAwait(false);
        if (exitCode != 0)
        {
            // a dead sidecar pipe: the pool keeps what it has instead of reading "no resolvers"
            var detail = stderr.Trim();
            throw new IOException($"{tailscale.CliPath} debug netmap exited with code {exitCode}"
                + (detail.Length == 0 ? string.Empty : $": {Truncate(detail)}"));
        }

        var remaining = NetmapTimeout - watch.Elapsed;
        using var parseCts = ProcessRunner.LinkedTimeout(ct, remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1));
        try
        {
            return await ParseEndpointsAsync(stdout, ResolveHostAsync, parseCts.Token, log, _reported).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{tailscale.CliPath} debug netmap resolution did not finish within {NetmapTimeout.TotalSeconds:F0}s");
        }
    }

    private static string Truncate(string value) => value.Length <= 200 ? value : value[..200];

    /// <summary>
    /// Parsing of the netmap text, separated for tests. A host that is not an IPv4 literal is
    /// resolved by the injected resolver; a resolver that does not resolve is skipped, the rest
    /// of the netmap still counts.
    /// </summary>
    internal static async Task<IReadOnlyList<DohEndpoint>> ParseEndpointsAsync(
        string netmap,
        Func<string, CancellationToken, Task<IPAddress?>> resolveHost,
        CancellationToken ct,
        FileLog? log = null,
        ISet<string>? reported = null)
    {
        var found = new List<DohEndpoint>();
        foreach (var match in DohRouteRegex().Matches(netmap).Cast<Match>())
        {
            ct.ThrowIfCancellationRequested();
            var secure = match.Groups[1].Value == Uri.UriSchemeHttps;
            var hostGroup = match.Groups["host"].Value;
            var host = hostGroup.StartsWith('[') ? hostGroup.Trim('[', ']') : hostGroup;
            // an omitted port means the scheme default (Uri semantics for the config seeds too);
            // an unusable one (overflow, 0, above 65535) drops this entry only, not the discovery
            var port = match.Groups["port"].Success
                ? int.TryParse(match.Groups["port"].Value, out var parsedPort) ? parsedPort : 0
                : secure ? 443 : 80;
            if (port is < 1 or > 65535)
            {
                log?.Debug($"doh: discovery: resolver entry with an invalid port skipped: {match.Value}");
                continue;
            }

            DohEndpoint? endpoint = null;
            if (IPAddress.TryParse(host, out var literal))
            {
                endpoint = new DohEndpoint(literal, port, secure);
            }
            else
            {
                try
                {
                    var resolved = await resolveHost(host, ct);
                    if (resolved is not null)
                    {
                        endpoint = new DohEndpoint(resolved, port, secure, HostName: host);
                    }
                    else
                    {
                        Report(log, reported, $"doh: discovery: resolver host {host} has no IPv4 address, skipped");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Report(log, reported, $"doh: discovery: resolver host {host} did not resolve, skipped: {ex.Message}");
                }
            }

            if (endpoint is null)
            {
                log?.Debug($"doh: discovery: unsuitable resolver entry skipped: {match.Value}");
                continue;
            }

            if (!found.Contains(endpoint))
            {
                found.Add(endpoint);
            }
        }

        return found;
    }

    /// <summary>Warn the first time a message is seen, Debug for its repeats (the discovery is periodic).</summary>
    private static void Report(FileLog? log, ISet<string>? reported, string message)
    {
        bool first;
        if (reported is null)
        {
            first = true;
        }
        else
        {
            lock (reported)
            {
                first = reported.Add(message);
            }
        }

        if (first)
        {
            log?.Warn(message);
        }
        else
        {
            log?.Debug(message);
        }
    }

    private static async Task<IPAddress?> ResolveHostAsync(string host, CancellationToken ct)
    {
        var addresses = await System.Net.Dns.GetHostAddressesAsync(host, ct);
        return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
    }
}
