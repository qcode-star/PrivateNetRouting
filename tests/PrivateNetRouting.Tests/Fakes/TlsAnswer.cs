using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PrivateNetRouting.Tests;

/// <summary>
/// The far end of a health probe: completes a TLS handshake with a self-signed certificate, the
/// way the real target answers through a tunnel that works.
/// </summary>
internal static class TlsAnswer
{
    private static readonly Lazy<X509Certificate2> Certificate = new(() =>
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=health.example", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        // SChannel does not serve a certificate whose key lives only in memory
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    });

    /// <summary>Answers the handshake on an open stream and holds it until the client leaves.</summary>
    public static async Task ServeAsync(Stream stream)
    {
        try
        {
            await using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
            await tls.AuthenticateAsServerAsync(Certificate.Value);
            _ = await tls.ReadAsync(new byte[1]);
        }
        catch (IOException)
        {
            // the probe drops the session once the handshake is done
        }
    }

    /// <summary>A listener that answers every connection with a handshake.</summary>
    public static TcpListener StartOrigin()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient session;
                try
                {
                    session = await listener.AcceptTcpClientAsync();
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    using var _ = session;
                    await ServeAsync(session.GetStream());
                });
            }
        });
        return listener;
    }
}
