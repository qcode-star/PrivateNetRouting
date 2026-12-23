using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PrivateNetRouting.Core.Net.Proxy;

/// <summary>Result of a detailed probe: success, roundtrip time and the first response line (or the failure reason).</summary>
public sealed record HealthProbeResult(bool Ok, long Milliseconds, string Detail)
{
    public static HealthProbeResult OkIn(long milliseconds, string statusLine) => new(true, milliseconds, statusLine);

    public static HealthProbeResult FailIn(long milliseconds, string detail) => new(false, milliseconds, detail);
}

/// <summary>
/// Liveness of the whole chain with a single CONNECT roundtrip through the proxy under test:
/// catches the death of any link (daemon, keeper, DoH, connector). Success — a 2xx response to
/// CONNECT and then a TLS handshake with the target through the tunnel: an upstream proxy may
/// answer "connected" before it dials, so the 2xx alone does not prove that the exit works.
/// </summary>
public static class ProxyHealthCheck
{
    public static async Task<bool> CheckAsync(
        string proxyHost,
        int proxyPort,
        string targetHost,
        int targetPort,
        TimeSpan timeout,
        CancellationToken ct = default) =>
        (await ProbeAsync(proxyHost, proxyPort, targetHost, targetPort, timeout, ct)).Ok;

    /// <summary>
    /// The same probe with details for diagnostics: the roundtrip time and the first response line
    /// from the proxy (like "CONNECT tunnel in N ms" / "proxy responded: …").
    /// </summary>
    public static async Task<HealthProbeResult> ProbeAsync(
        string proxyHost,
        int proxyPort,
        string targetHost,
        int targetPort,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            using var client = new TcpClient();
            await client.ConnectAsync(proxyHost, proxyPort, cts.Token);
            var stream = client.GetStream();
            // the marker header tells our own proxy that this is a liveness probe, not client
            // traffic: otherwise every status poll would refresh the activity marker and the
            // idle stopper would never see an idle chain
            // HTTP/1.1 requires Host; a strict upstream proxy (the http mode) answers 400 without it
            // the target is bracketed when it is an IPv6 literal (ConnectRequest.Authority) — an
            // unbracketed one is rejected by the proxy as an ambiguous port
            var target = ConnectRequest.Authority(targetHost, targetPort);
            var request = $"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n" +
                          $"{ConnectRequestParser.ProbeHeaderName}: 1\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request), cts.Token);

            var statusLine = await ReadStatusLineAsync(stream, cts.Token);
            if (statusLine is null)
            {
                return HealthProbeResult.FailIn(stopwatch.ElapsedMilliseconds, "connection closed without response");
            }

            if (!IsSuccess(statusLine))
            {
                return HealthProbeResult.FailIn(stopwatch.ElapsedMilliseconds, statusLine);
            }

            var failure = await TargetFailureAsync(stream, targetHost, cts.Token);
            ct.ThrowIfCancellationRequested();
            return failure is null
                ? HealthProbeResult.OkIn(stopwatch.ElapsedMilliseconds, statusLine)
                : HealthProbeResult.FailIn(
                    stopwatch.ElapsedMilliseconds, $"{statusLine}, but the target does not answer: {failure}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            // the probe's own timeout (linked cts.CancelAfter above) is a failed probe; only the
            // caller's cancellation propagates
            return HealthProbeResult.FailIn(stopwatch.ElapsedMilliseconds, ex.Message);
        }
    }

    private static bool IsSuccess(string statusLine) =>
        statusLine.StartsWith("HTTP/1.1 2", StringComparison.Ordinal)
        || statusLine.StartsWith("HTTP/1.0 2", StringComparison.Ordinal);

    /// <summary>
    /// Whether the far end of an established tunnel is really there: a TLS handshake with the
    /// target. Null — it completed; otherwise why it did not. The certificate is not judged: the
    /// question is whether the exit carries traffic, nothing is sent over the session, and the
    /// clients verify the certificate themselves. The chain policy keeps Windows from fetching
    /// certificates or revocation lists, which would go past the tunnel.
    /// </summary>
    internal static async Task<string?> TargetFailureAsync(Stream tunnel, string targetHost, CancellationToken ct)
    {
        try
        {
            await using var tls = new SslStream(tunnel, leaveInnerStreamOpen: true);
            await tls.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = targetHost,
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                    CertificateChainPolicy = new X509ChainPolicy
                    {
                        DisableCertificateDownloads = true,
                        RevocationMode = X509RevocationMode.NoCheck,
                    },
                },
                ct);
            return null;
        }
        catch (OperationCanceledException)
        {
            return "no TLS answer in time";
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// The first response line, however the segments split it; null — the peer closed before
    /// sending anything. A success response is read to its blank line, so the tunnel starts clean;
    /// a refusal returns as soon as its line is complete.
    /// </summary>
    private static async Task<string?> ReadStatusLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (read == 0)
            {
                break;
            }

            total += read;
            var received = buffer.AsSpan(0, total);
            if (received.IndexOf("\r\n\r\n"u8) >= 0
                || (received.IndexOfAny((byte)'\r', (byte)'\n') is var end and >= 0
                    && !IsSuccess(Encoding.ASCII.GetString(received[..end]))))
            {
                break;
            }
        }

        if (total == 0)
        {
            return null;
        }

        var text = Encoding.ASCII.GetString(buffer, 0, total);
        var lineEnd = text.IndexOfAny(['\r', '\n']);
        return lineEnd < 0 ? text : text[..lineEnd];
    }
}
