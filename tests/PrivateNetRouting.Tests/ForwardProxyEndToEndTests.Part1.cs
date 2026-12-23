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
public partial class ForwardProxyEndToEndTests
{
    [Fact]
    public async Task ConnectsTunnelsAndCounts()
    {
        var origin = await StartEchoServerAsync();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var socksUpstream = await StartRelaySocksAsync();
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT target.example:{originPort} HTTP/1.1\r\n\r\n"));

        var status = await ReadLineAsync(stream);
        Assert.StartsWith("HTTP/1.1 200", status);

        await stream.WriteAsync("ping"u8.ToArray());
        var echo = new byte[16];
        var total = 0;
        while (total < 4)
        {
            var read = await stream.ReadAsync(echo.AsMemory(total));
            Assert.True(read > 0);
            total += read;
        }

        Assert.Equal("pong"u8.ToArray(), echo[..4]);
        Assert.True(proxy.TotalConnections >= 1);
    }

    [Fact]
    public async Task ConnectsThroughAuthenticatedUpstream()
    {
        var origin = await StartEchoServerAsync();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var socksUpstream = await StartRelaySocksAsync("alice", "s3cret");
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300),
            "alice",
            "s3cret");

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT target.example:{originPort} HTTP/1.1\r\n\r\n"));

        var status = await ReadLineAsync(stream);
        Assert.StartsWith("HTTP/1.1 200", status);
    }

    [Fact]
    public async Task Replies400ToNonConnect()
    {
        var socksUpstream = await StartRelaySocksAsync();
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync("GET http://example.com/ HTTP/1.1\r\nHost: example.com\r\n\r\n"u8.ToArray());

        var status = await ReadLineAsync(stream);
        Assert.StartsWith("HTTP/1.1 400", status);
    }

    [Fact]
    public async Task Replies502WhenResolveFails()
    {
        var socksUpstream = await StartRelaySocksAsync();
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => throw new IOException("doh: no endpoint responded"));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync("CONNECT unresolvable.example:443 HTTP/1.1\r\n\r\n"u8.ToArray());

        var status = await ReadLineAsync(stream);
        Assert.StartsWith("HTTP/1.1 502", status);
        Assert.True(proxy.FailedConnections >= 1);
    }

    [Fact]
    public async Task HealthCheckFailsWhenTheUpstreamReportsSuccessWithoutReachingTheTarget()
    {
        // nobody listens on the port: the relay has already answered "connected", like an upstream
        // that replies before it dials
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var deadPort = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        var socksUpstream = await StartRelaySocksAsync();
        var (_, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300));

        var result = await ProxyHealthCheck.ProbeAsync(
            "127.0.0.1", proxyEndpoint.Port, "health.example", deadPort, TimeSpan.FromSeconds(5));

        Assert.False(result.Ok);
        Assert.StartsWith("HTTP/1.1 200", result.Detail);
        Assert.Contains("the target does not answer", result.Detail);
    }

    [Fact]
    public async Task HealthCheckPassesThroughRunningProxy()
    {
        var origin = TlsAnswer.StartOrigin();
        _listeners.Add(origin);
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var socksUpstream = await StartRelaySocksAsync();
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300));

        var alive = await ProxyHealthCheck.CheckAsync(
            "127.0.0.1", proxyEndpoint.Port, "health.example", originPort, TimeSpan.FromSeconds(5));

        Assert.True(alive);
    }

    [Fact]
    public async Task HealthProbeDoesNotTouchActivityMarker()
    {
        var origin = TlsAnswer.StartOrigin();
        _listeners.Add(origin);
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var socksUpstream = await StartRelaySocksAsync();
        var (_, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300));
        var markerPath = Path.Combine(_tempDir, "marker");

        var alive = await ProxyHealthCheck.CheckAsync(
            "127.0.0.1", proxyEndpoint.Port, "health.example", originPort, TimeSpan.FromSeconds(5));
        Assert.True(alive);

        // the marker is touched right after the 200 is written: give a wrongly touching proxy time to do it
        await Task.Delay(300);
        Assert.False(File.Exists(markerPath), "a health probe counted as client activity");

        // a real client CONNECT does touch it
        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT target.example:{originPort} HTTP/1.1\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 200", await ReadLineAsync(stream));

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(markerPath) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(File.Exists(markerPath), "client traffic did not touch the activity marker");
    }

    [Fact]
    public async Task Socks5ModePassesTargetNameToUpstream()
    {
        var origin = await StartEchoServerAsync();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var (socksUpstream, seenName) = await StartNameRelaySocksAsync(originPort);

        // the resolver must never be called: in the socks5 mode the name goes to the upstream
        var log = new FileLog(Path.Combine(_tempDir, "proxy-passthrough.log"));
        var config = new ForwardProxyConfig
        {
            Listen = "127.0.0.1:0",
            BindWslGateway = false,
            HeaderTimeoutSeconds = 5,
            SocksTimeoutSeconds = 5,
        };
        var proxy = new ForwardProxyService(
            config,
            new FakeResolver(_ => throw new IOException("resolution must not happen in the socks5 mode")),
            new Socks5Client(socksUpstream),
            new ActivityMarker(Path.Combine(_tempDir, "marker-passthrough"), TimeSpan.FromSeconds(60)),
            log,
            passHostNameToUpstream: true);
        await proxy.StartAsync(CancellationToken.None);

        using var client = new TcpClient();
        await client.ConnectAsync(ParseIpEndPoint(proxy.ListenerEndpoints[0]));
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT target.example:{originPort} HTTP/1.1\r\n\r\n"));

        var status = await ReadLineAsync(stream);
        Assert.StartsWith("HTTP/1.1 200", status);

        await stream.WriteAsync("ping"u8.ToArray());
        var echo = new byte[16];
        var total = 0;
        while (total < 4)
        {
            var read = await stream.ReadAsync(echo.AsMemory(total));
            Assert.True(read > 0);
            total += read;
        }

        Assert.Equal("pong"u8.ToArray(), echo[..4]);
        Assert.Equal("target.example", await seenName);
    }

    /// <summary>
    /// StopAsync used to close only the listeners: tunnels already established kept relaying
    /// (ActiveConnections stayed above zero and the chain "stopped" while Claude still worked).
    /// </summary>
    [Fact]
    public async Task StopEndsEstablishedTunnels()
    {
        var origin = await StartEchoServerAsync();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var socksUpstream = await StartRelaySocksAsync();
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT target.example:{originPort} HTTP/1.1\r\n\r\n"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.StartsWith("HTTP/1.1 200", await ReadLineAsync(stream, timeout.Token));
        Assert.Equal(1, proxy.ActiveConnections);

        await proxy.StopAsync();

        // the client sees the tunnel closed: EOF (or a reset) instead of an open, silent socket
        var buffer = new byte[16];
        var read = 0;
        try
        {
            read = await stream.ReadAsync(buffer, timeout.Token);
        }
        catch (IOException)
        {
        }

        Assert.Equal(0, read);
        while (proxy.ActiveConnections > 0)
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    /// <summary>
    /// Regression of the "deaf restart": StopAsync used to cancel the token shared across
    /// starts, so a second StartAsync in the same process bound a listener whose accept loop
    /// died the moment it started — the port answered the TCP handshake and nobody read the
    /// requests (the health check failed silently). Each start must issue a fresh token and
    /// the proxy must serve again.
    /// </summary>
    [Fact]
    public async Task ServesAgainAfterStopAndStart()
    {
        var origin = await StartEchoServerAsync();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var socksUpstream = await StartRelaySocksAsync();
        var (proxy, _) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300));

        await proxy.StopAsync();
        await proxy.StartAsync(CancellationToken.None);
        var endpoint = ParseIpEndPoint(proxy.ListenerEndpoints[0]);

        using var client = new TcpClient();
        await client.ConnectAsync(endpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT target.example:{originPort} HTTP/1.1\r\n\r\n"));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var status = await ReadLineAsync(stream, timeout.Token);
        Assert.StartsWith("HTTP/1.1 200", status);
    }

    /// <summary>
    /// A client may send the first tunnel bytes (a TLS ClientHello) right behind the CONNECT
    /// header, in the same segment; they were read with the header and must reach the origin.
    /// </summary>
    [Fact]
    public async Task ForwardsBytesPipelinedBehindTheConnectHeader()
    {
        var origin = await StartEchoServerAsync();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var socksUpstream = await StartRelaySocksAsync();
        var (_, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT target.example:{originPort} HTTP/1.1\r\n\r\nping"));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var received = new List<byte>();
        var buffer = new byte[64];
        while (!Encoding.ASCII.GetString(received.ToArray()).EndsWith("pong", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer, timeout.Token);
            Assert.True(read > 0, "the tunnel closed without answering the pipelined bytes");
            received.AddRange(buffer.AsSpan(0, read).ToArray());
        }

        Assert.StartsWith("HTTP/1.1 200", Encoding.ASCII.GetString(received.ToArray()));
    }

    /// <summary>
    /// The client finishing its side (FIN) must not cut the answer still on its way back: the
    /// origin replies only after it has seen the end of the request.
    /// </summary>
    [Fact]
    public async Task HalfCloseFromTheClientStillDeliversTheAnswer()
    {
        var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        _listeners.Add(origin);
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            using var session = await origin.AcceptTcpClientAsync();
            var originStream = session.GetStream();
            var drain = new byte[64];
            while (await originStream.ReadAsync(drain) > 0)
            {
                // the request ends with the client's FIN
            }

            await originStream.WriteAsync("bye"u8.ToArray());
            session.Client.Shutdown(SocketShutdown.Send);
        });
        var socksUpstream = await StartRelaySocksAsync();
        var (_, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT target.example:{originPort} HTTP/1.1\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 200", await ReadLineAsync(stream, timeout.Token));

        client.Client.Shutdown(SocketShutdown.Send);

        var answer = new MemoryStream();
        await stream.CopyToAsync(answer, timeout.Token); // until the proxy ends the tunnel
        Assert.Equal("bye", Encoding.ASCII.GetString(answer.ToArray()));
    }

    /// <summary>
    /// A client aborting its side while the server stays silent ends the tunnel: the opposite
    /// pump is woken by the tunnel cancellation, not left waiting for a server that never speaks.
    /// </summary>
    [Fact]
    public async Task ClientAbortEndsTheTunnelWhenTheServerIsSilent()
    {
        var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        _listeners.Add(origin);
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        TcpClient? silent = null;
        _ = Task.Run(async () =>
        {
            try
            {
                silent = await origin.AcceptTcpClientAsync();
                await Task.Delay(Timeout.Infinite); // keep the accepted connection open and silent
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException or OperationCanceledException)
            {
            }
        });
        var socksUpstream = await StartRelaySocksAsync();
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300));

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(proxyEndpoint);
            var stream = client.GetStream();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT target.example:{originPort} HTTP/1.1\r\n\r\n"));
            Assert.StartsWith("HTTP/1.1 200", await ReadLineAsync(stream, timeout.Token));
            Assert.Equal(1, proxy.ActiveConnections);

            // a hard abort (RST) of the client side: the server never writes and never closes
            client.Client.Close(0);

            while (proxy.ActiveConnections > 0)
            {
                await Task.Delay(20, timeout.Token);
            }
        }
        finally
        {
            silent?.Dispose();
        }
    }

    /// <summary>
    /// Start and stop calls racing each other must leave a consistent service: whatever the
    /// order, the last stop leaves nothing bound and a following start serves again.
    /// </summary>
    [Fact]
    public async Task ConcurrentStartAndStopLeaveNothingBound()
    {
        var socksUpstream = await StartRelaySocksAsync();
        var (proxy, _) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300));
        await proxy.StopAsync();

        for (var round = 0; round < 20; round++)
        {
            await Task.WhenAll(
                Task.Run(() => proxy.StartAsync(CancellationToken.None)),
                Task.Run(() => proxy.StopAsync()),
                Task.Run(() => proxy.StartAsync(CancellationToken.None)),
                Task.Run(() => proxy.StopAsync()));
            await proxy.StopAsync();

            Assert.False(proxy.IsRunning);
            Assert.Empty(proxy.ListenerEndpoints);
        }

        await proxy.StartAsync(CancellationToken.None);
        Assert.True(proxy.IsRunning);
        Assert.Single(proxy.ListenerEndpoints);
    }

    /// <summary>
    /// Regression of the GUI deadlock on exit: OnExit synchronously waits for DisposeAsync under a
    /// SynchronizationContext whose thread is blocked by that same wait (Dispatcher).
    /// Stop await continuations must go to the pool, not to the captured context.
    /// </summary>
    [Fact]
#pragma warning disable xUnit1031 // the blocking wait here is exactly the scenario under test
    public void StopCompletesUnderBlockedSynchronizationContext()
    {
        var previous = SynchronizationContext.Current;
        var trapped = new TrappedPostContext();
        SynchronizationContext.SetSynchronizationContext(trapped);
        try
        {
            var log = new FileLog(Path.Combine(_tempDir, "proxy-stop-context.log"));
            var config = new ForwardProxyConfig
            {
                Listen = "127.0.0.1:0",
                BindWslGateway = false,
                HeaderTimeoutSeconds = 5,
                SocksTimeoutSeconds = 5,
            };
            var proxy = new ForwardProxyService(
                config,
                new FakeResolver(host => new ResolveResult(FixtureIp, "fake", 300)),
                new Socks5Client("127.0.0.1:1"),
                new ActivityMarker(Path.Combine(_tempDir, "marker-context"), TimeSpan.FromSeconds(60)),
                log);
            proxy.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

            var stop = proxy.DisposeAsync().AsTask();
            Assert.True(
                stop.Wait(TimeSpan.FromSeconds(5)),
                "DisposeAsync did not complete: stop continuation was posted to the blocked SynchronizationContext");

            trapped.Drain();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    /// <summary>
    /// A name that resolves to several addresses: the upstream refuses the first one, the second
    /// is dialed — the answer used to be reduced to its first address.
    /// </summary>
    [Fact]
    public async Task DialsTheNextAddressWhenTheFirstIsRefused()
    {
        var origin = await StartEchoServerAsync();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var refused = IPAddress.Parse("192.0.2.1");
        var socksUpstream = await StartRefusingSocksAsync(originPort, refused);
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(refused, "fake", 300, [IPAddress.Parse("192.0.2.2")]));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT target.example:{originPort} HTTP/1.1\r\n\r\n"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.StartsWith("HTTP/1.1 200", await ReadLineAsync(stream, timeout.Token));

        await stream.WriteAsync("ping"u8.ToArray());
        var echo = new byte[16];
        var read = await stream.ReadAsync(echo, timeout.Token);
        Assert.Equal("pong"u8.ToArray(), echo[..read]);
        Assert.Equal(0, proxy.FailedConnections);
    }

    /// <summary>
    /// The 403 policy covers the resolved addresses too: a name that resolves into the upstream
    /// host's own loopback or link-local (DNS rebinding, a hostile or misconfigured resolver) is
    /// refused without a single dial.
    /// </summary>
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    public async Task RefusesANameThatResolvesToAForbiddenAddress(string resolved)
    {
        var socksUpstream = await StartCountingSocksAsync();
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(IPAddress.Parse(resolved), "fake", 300));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync("CONNECT target.example:22 HTTP/1.1\r\n\r\n"u8.ToArray());

        var status = await ReadLineAsync(stream);
        Assert.StartsWith("HTTP/1.1 403", status);
        Assert.Equal(0, _upstreamDials); // nothing was sent towards the upstream
        Assert.Equal(0, proxy.FailedConnections); // a refusal is policy, not a failure
    }

    /// <summary>
    /// A mixed resolution: the forbidden address is dropped, the allowed one is dialed — the name
    /// still works. The forbidden one comes first, so a proxy that ignored the policy would dial it.
    /// </summary>
    [Fact]
    public async Task DialsOnlyTheAllowedAddressesOfAMixedResolution()
    {
        var origin = await StartEchoServerAsync();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var socksUpstream = await StartRelaySocksAsync();
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(IPAddress.Loopback, "fake", 300, [FixtureIp]));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT target.example:{originPort} HTTP/1.1\r\n\r\n"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.StartsWith("HTTP/1.1 200", await ReadLineAsync(stream, timeout.Token));

        await stream.WriteAsync("ping"u8.ToArray());
        var echo = new byte[16];
        var read = await stream.ReadAsync(echo, timeout.Token);
        Assert.Equal("pong"u8.ToArray(), echo[..read]);
        Assert.Equal(0, proxy.FailedConnections);
        Assert.Equal([(1, FixtureIp)], _relayRequests.ToArray()); // one dial, by IPv4, of the allowed address only
    }

    /// <summary>
    /// A name inside a bypass zone leaves the machine directly: the system resolver answers, the
    /// direct dialer gets the address and the port, and neither the DoH resolver nor the SOCKS5
    /// upstream sees the request.
    /// </summary>
    [Fact]
    public async Task ABypassZoneTakesTheDirectRoute()
    {
        var origin = await StartEchoServerAsync();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var socksUpstream = await StartCountingSocksAsync();
        var system = new FakeSystemResolver(_ => [IPAddress.Parse("192.0.2.1"), FixtureIp]);
        var dialer = new FakeDirectDialer(originPort, address => address.Equals(IPAddress.Parse("192.0.2.1")));
        var chainResolutions = 0;
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host =>
            {
                chainResolutions++;
                return new ResolveResult(FixtureIp, "fake", 300);
            },
            direct: Direct(["corp.example"], ["claude.ai"], system, dialer));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT wiki.corp.example:{originPort} HTTP/1.1\r\n\r\n"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.StartsWith("HTTP/1.1 200", await ReadLineAsync(stream, timeout.Token));

        await stream.WriteAsync("ping"u8.ToArray());
        var echo = new byte[16];
        var read = await stream.ReadAsync(echo, timeout.Token);
        Assert.Equal("pong"u8.ToArray(), echo[..read]);
        Assert.Equal(["wiki.corp.example"], system.Asked.ToArray());
        Assert.Equal([(IPAddress.Parse("192.0.2.1"), originPort), (FixtureIp, originPort)], dialer.Dials.ToArray()); // the refused address first, then the one that answers
        Assert.Equal(0, chainResolutions); // the DoH/chain resolver was never asked
        Assert.Equal(0, _upstreamDials); // nothing rode the chain
        Assert.Equal(0, proxy.FailedConnections);
    }

    /// <summary>A name outside every zone keeps riding the chain, with the direct route configured or without.</summary>
    [Fact]
    public async Task ANameOutsideTheZonesStillRidesTheChain()
    {
        var origin = await StartEchoServerAsync();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var socksUpstream = await StartRelaySocksAsync();
        var system = new FakeSystemResolver(_ => [FixtureIp]);
        var dialer = new FakeDirectDialer(originPort);
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300),
            direct: Direct(["corp.example"], ["claude.ai"], system, dialer));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT target.example:{originPort} HTTP/1.1\r\n\r\n"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.StartsWith("HTTP/1.1 200", await ReadLineAsync(stream, timeout.Token));

        await stream.WriteAsync("ping"u8.ToArray());
        var echo = new byte[16];
        var read = await stream.ReadAsync(echo, timeout.Token);
        Assert.Equal("pong"u8.ToArray(), echo[..read]);
        Assert.Empty(system.Asked);
        Assert.Empty(dialer.Dials);
        Assert.Equal([(1, FixtureIp)], _relayRequests.ToArray()); // by IPv4, through the upstream
    }
}
