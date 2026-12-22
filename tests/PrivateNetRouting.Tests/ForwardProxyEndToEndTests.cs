using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.Net.Dns;
using PrivateNetRouting.Core.Net.Proxy;
using PrivateNetRouting.Core.Net.Socks;
using PrivateNetRouting.Core.Runtime;

namespace PrivateNetRouting.Tests;

/// <summary>
/// End-to-end run of the forward proxy: client → proxy → fake SOCKS5 → echo server.
/// Verifies 200 on CONNECT, a two-way tunnel, 400 on non-CONNECT and the health check.
/// </summary>
public partial class ForwardProxyEndToEndTests : IAsyncDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("pnr-e2e-").FullName;
    private readonly List<TcpListener> _listeners = [];

    /// <summary>A documentation-range address (RFC 5737) the fixtures dial through the fake upstream: real-looking, not forbidden by the target policy, not routable.</summary>
    private static readonly IPAddress FixtureIp = IPAddress.Parse("192.0.2.10");

#pragma warning restore xUnit1031

    /// <summary>"Blocked dispatcher" context: Post enqueues and never executes.</summary>
    private sealed class TrappedPostContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _posts = new();

        public override void Post(SendOrPostCallback d, object? state) =>
            _posts.Enqueue((d, state));

        public override void Send(SendOrPostCallback d, object? state) =>
            throw new InvalidOperationException("unexpected Send on trapped context");

        public void Drain()
        {
            while (_posts.TryDequeue(out var item))
            {
                item.Callback(item.State);
            }
        }
    }

    // ----- the direct route of the bypass zones -----

    private static DirectRoute Direct(
        IEnumerable<string> zones,
        IEnumerable<string> banNames,
        ISystemResolver system,
        IDirectDialer dialer) =>
        new(() => zones, () => banNames, system, dialer);

    /// <summary>The system resolver as the tests need it: a canned answer per name, and the names it was asked.</summary>
    private sealed class FakeSystemResolver(Func<string, IPAddress[]> answer) : ISystemResolver
    {
        public ConcurrentQueue<string> Asked { get; } = new();

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            Asked.Enqueue(host);
            return Task.FromResult(answer(host));
        }
    }

    /// <summary>
    /// The direct dialer standing in for "this machine reached the target": records every dial,
    /// fails where told to, and otherwise opens a connection to the echo server on the loopback.
    /// </summary>
    private sealed class FakeDirectDialer(int echoPort, Func<IPAddress, bool>? fails = null) : IDirectDialer
    {
        public ConcurrentQueue<(IPAddress Address, int Port)> Dials { get; } = new();

        public async Task<Socket> ConnectAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken ct)
        {
            Dials.Enqueue((address, port));
            if (fails?.Invoke(address) == true)
            {
                throw new SocketException((int)SocketError.ConnectionRefused);
            }

            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, echoPort, ct);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    private int _upstreamDials;

    /// <summary>SOCKS5 upstream that only counts handshakes: the refusal tests assert nothing ever reaches it.</summary>
    private async Task<string> StartCountingSocksAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _listeners.Add(listener);
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient session;
                try
                {
                    session = await listener.AcceptTcpClientAsync();
                }
                catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
                {
                    return;
                }

                Interlocked.Increment(ref _upstreamDials);
                session.Dispose();
            }
        });
        return ((IPEndPoint)listener.LocalEndpoint).ToString();
    }

    /// <summary>SOCKS5 upstream that answers "connection refused" for one IPv4 address and relays every other to the origin.</summary>
    private async Task<string> StartRefusingSocksAsync(int originPort, IPAddress refusedAddress)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _listeners.Add(listener);
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient session;
                try
                {
                    session = await listener.AcceptTcpClientAsync();
                }
                catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    using var _ = session;
                    var stream = session.GetStream();
                    if (!await TryReadExactAsync(stream, new byte[3]))
                    {
                        return;
                    }

                    await stream.WriteAsync(new byte[] { 5, 0 });
                    var request = new byte[10]; // VER CMD RSV ATYP=1 IPv4 port
                    if (!await TryReadExactAsync(stream, request))
                    {
                        return;
                    }

                    if (new IPAddress(request[4..8]).Equals(refusedAddress))
                    {
                        await stream.WriteAsync(new byte[] { 5, 5, 0, 1, 0, 0, 0, 0, 0, 0 }); // REP=5: refused
                        return;
                    }

                    await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
                    try
                    {
                        using var target = new TcpClient();
                        await target.ConnectAsync(IPAddress.Loopback, originPort);
                        var targetStream = target.GetStream();
                        await Task.WhenAll(
                            RelayAsync(stream, targetStream),
                            RelayAsync(targetStream, stream));
                    }
                    catch (SocketException)
                    {
                    }
                });
            }
        });
        return ((IPEndPoint)listener.LocalEndpoint).ToString();
    }

    private async Task<(ForwardProxyService Proxy, IPEndPoint Endpoint)> StartProxyAsync(
        string socksUpstream,
        Func<string, Core.Net.Dns.ResolveResult> resolve,
        string? user = null,
        string? password = null,
        int headerTimeoutSeconds = 5,
        TimeProvider? markerTime = null,
        DirectRoute? direct = null)
    {
        var log = new FileLog(Path.Combine(_tempDir, "proxy.log"));
        var config = new ForwardProxyConfig
        {
            Listen = "127.0.0.1:0",
            BindWslGateway = false,
            HeaderTimeoutSeconds = headerTimeoutSeconds,
            SocksTimeoutSeconds = 5,
        };
        var proxy = new ForwardProxyService(
            config,
            new FakeResolver(resolve),
            new Socks5Client(socksUpstream, user, password),
            new ActivityMarker(Path.Combine(_tempDir, "marker"), TimeSpan.FromSeconds(60), markerTime),
            log,
            direct: direct);
        await proxy.StartAsync(CancellationToken.None);
        return (proxy, ParseIpEndPoint(proxy.ListenerEndpoints[0]));
    }

    private static IPEndPoint ParseIpEndPoint(string hostPort)
    {
        var parts = hostPort.Split(':');
        return new IPEndPoint(IPAddress.Parse(parts[0]), int.Parse(parts[1]));
    }

    /// <summary>Echo server: answers "pong" to "ping", echoes everything else.</summary>
    private async Task<TcpListener> StartEchoServerAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _listeners.Add(listener);
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient session;
                try
                {
                    session = await listener.AcceptTcpClientAsync();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    using var _ = session;
                    var stream = session.GetStream();
                    var buffer = new byte[4096];
                    try
                    {
                        while (true)
                        {
                            var read = await stream.ReadAsync(buffer);
                            if (read == 0)
                            {
                                return;
                            }

                            var reply = buffer[..read].SequenceEqual("ping"u8)
                                ? "pong"u8.ToArray()
                                : buffer[..read];
                            await stream.WriteAsync(reply);
                        }
                    }
                    catch (IOException)
                    {
                    }
                });
            }
        });
        return listener;
    }

    /// <summary>What the relay SOCKS5 fixture was asked to dial: the ATYP and, for an IPv4 request, the address.</summary>
    private readonly ConcurrentQueue<(byte Atyp, IPAddress? Address)> _relayRequests = new();

    /// <summary>
    /// SOCKS5 upstream that accepts the CONNECT and relays bytes; the requested address is not
    /// dialed (the fixtures dial a documentation-range address nothing here can route), only
    /// recorded in <see cref="_relayRequests"/> — the relay connects to the requested port on the
    /// loopback, standing in for "the upstream reached the target". With credentials — the
    /// RFC 1929 subnegotiation first, and only the exact pair opens the tunnel.
    /// </summary>
    private async Task<string> StartRelaySocksAsync(string? user = null, string? password = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _listeners.Add(listener);
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient session;
                try
                {
                    session = await listener.AcceptTcpClientAsync();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    using var _ = session;
                    var stream = session.GetStream();
                    var greeting = new byte[3];
                    if (!await TryReadExactAsync(stream, greeting))
                    {
                        return;
                    }

                    if (user is null)
                    {
                        await stream.WriteAsync(new byte[] { 5, 0 });
                    }
                    else
                    {
                        await stream.WriteAsync(new byte[] { 5, 2 });
                        var subnegotiation = new byte[2]; // VER ULEN
                        if (!await TryReadExactAsync(stream, subnegotiation) || subnegotiation[0] != 1)
                        {
                            return;
                        }

                        var uname = new byte[subnegotiation[1]];
                        var plen = new byte[1];
                        if (!await TryReadExactAsync(stream, uname) || !await TryReadExactAsync(stream, plen))
                        {
                            return;
                        }

                        var passwd = new byte[plen[0]];
                        if (!await TryReadExactAsync(stream, passwd))
                        {
                            return;
                        }

                        var ok = Encoding.UTF8.GetString(uname) == user
                            && Encoding.UTF8.GetString(passwd) == password;
                        await stream.WriteAsync(new byte[] { 1, ok ? (byte)0 : (byte)1 });
                        if (!ok)
                        {
                            return;
                        }
                    }

                    var request = new byte[10];
                    if (!await TryReadExactAsync(stream, request))
                    {
                        return;
                    }

                    // the requested address is only recorded (see the helper's doc comment), the port is what the tunnel aims at
                    _relayRequests.Enqueue((request[3], request[3] == 1 ? new IPAddress(request.AsSpan(4, 4)) : null));
                    var port = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(8, 2));
                    await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 });

                    try
                    {
                        using var target = new TcpClient();
                        await target.ConnectAsync(IPAddress.Loopback, port);
                        var targetStream = target.GetStream();
                        await Task.WhenAll(
                            RelayAsync(stream, targetStream),
                            RelayAsync(targetStream, stream));
                    }
                    catch (SocketException)
                    {
                    }
                });
            }
        });
        return ((IPEndPoint)listener.LocalEndpoint).ToString();
    }

    /// <summary>
    /// SOCKS5 upstream for the passthrough tests: accepts a CONNECT by name (ATYP=3), records
    /// the seen name and relays to the prearranged local port (stands in for "the upstream
    /// resolved the name").
    /// </summary>
    private async Task<(string Upstream, Task<string> SeenName)> StartNameRelaySocksAsync(int originPort)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _listeners.Add(listener);
        var tcs = new TaskCompletionSource<string>();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient session;
                try
                {
                    session = await listener.AcceptTcpClientAsync();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    using var _ = session;
                    var stream = session.GetStream();
                    var greeting = new byte[3];
                    if (!await TryReadExactAsync(stream, greeting))
                    {
                        return;
                    }

                    await stream.WriteAsync(new byte[] { 5, 0 });

                    var header = new byte[4]; // VER CMD RSV ATYP
                    if (!await TryReadExactAsync(stream, header) || header[3] != 0x03)
                    {
                        return;
                    }

                    var len = new byte[1];
                    if (!await TryReadExactAsync(stream, len))
                    {
                        return;
                    }

                    var name = new byte[len[0]];
                    if (!await TryReadExactAsync(stream, name))
                    {
                        return;
                    }

                    var portBytes = new byte[2];
                    if (!await TryReadExactAsync(stream, portBytes))
                    {
                        return;
                    }

                    tcs.TrySetResult(Encoding.UTF8.GetString(name));
                    await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 });

                    try
                    {
                        using var target = new TcpClient();
                        await target.ConnectAsync(IPAddress.Loopback, originPort);
                        var targetStream = target.GetStream();
                        await Task.WhenAll(
                            RelayAsync(stream, targetStream),
                            RelayAsync(targetStream, stream));
                    }
                    catch (SocketException)
                    {
                    }
                });
            }
        });
        return (((IPEndPoint)listener.LocalEndpoint).ToString(), tcs.Task);
    }

    private static async Task RelayAsync(NetworkStream from, NetworkStream to)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var read = await from.ReadAsync(buffer);
                if (read == 0)
                {
                    // a real SOCKS relay passes the end of one direction on as a half-close
                    to.Socket.Shutdown(SocketShutdown.Send);
                    break;
                }

                await to.WriteAsync(buffer.AsMemory(0, read));
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    private static async Task<bool> TryReadExactAsync(NetworkStream stream, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var chunk = await stream.ReadAsync(buffer.AsMemory(read));
            if (chunk == 0)
            {
                return false;
            }

            read += chunk;
        }

        return true;
    }

    private static async Task<string> ReadLineAsync(NetworkStream stream, CancellationToken ct = default)
    {
        var buffer = new byte[256];
        var read = await stream.ReadAsync(buffer, ct);
        var text = Encoding.ASCII.GetString(buffer, 0, read);
        return text.Split("\r\n")[0];
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var listener in _listeners)
        {
            listener.Stop();
        }

        await Task.Delay(TimeSpan.FromMilliseconds(100)); // let the listener closures settle
        Directory.Delete(_tempDir, recursive: true);
    }
}
