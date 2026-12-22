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
    /// <summary>A zone wide enough to cover a ban name: the ban wins, the name stays on the chain path.</summary>
    [Fact]
    public async Task ABanNameInsideABypassZoneNeverGoesDirect()
    {
        var origin = await StartEchoServerAsync();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var socksUpstream = await StartRelaySocksAsync();
        var system = new FakeSystemResolver(_ => [FixtureIp]);
        var dialer = new FakeDirectDialer(originPort);
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300),
            direct: Direct(["example"], ["blocked.example"], system, dialer));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT api.blocked.example:{originPort} HTTP/1.1\r\n\r\n"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.StartsWith("HTTP/1.1 200", await ReadLineAsync(stream, timeout.Token));

        Assert.Empty(system.Asked); // the poisoned system resolver is never asked about a ban name
        Assert.Empty(dialer.Dials);
        Assert.Equal([(1, FixtureIp)], _relayRequests.ToArray());
    }

    /// <summary>
    /// A banned exact host outside every NRPT tree (the hosts list carries such names) is no
    /// exception either: the live ban list passed by the runtime includes both lists.
    /// </summary>
    [Fact]
    public async Task ABanHostOutsideTheTreesInABypassZoneNeverGoesDirect()
    {
        var origin = await StartEchoServerAsync();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var socksUpstream = await StartRelaySocksAsync();
        var system = new FakeSystemResolver(_ => [FixtureIp]);
        var dialer = new FakeDirectDialer(originPort);
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300),
            direct: Direct(["cloud"], ["chatgpt.livekit.cloud"], system, dialer));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT chatgpt.livekit.cloud:{originPort} HTTP/1.1\r\n\r\n"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.StartsWith("HTTP/1.1 200", await ReadLineAsync(stream, timeout.Token));

        Assert.Empty(system.Asked);
        Assert.Empty(dialer.Dials);
        Assert.Equal([(1, FixtureIp)], _relayRequests.ToArray());
    }

    /// <summary>
    /// A direct dial would reach this machine's own loopback for real: the target policy is
    /// checked on the system resolver's answer before any dial.
    /// </summary>
    [Fact]
    public async Task ABypassZoneThatResolvesToLoopbackOnlyIsRefused()
    {
        var socksUpstream = await StartCountingSocksAsync();
        var dialer = new FakeDirectDialer(9);
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300),
            direct: Direct(["corp.example"], [], new FakeSystemResolver(_ => [IPAddress.Loopback]), dialer));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("CONNECT wiki.corp.example:22 HTTP/1.1\r\n\r\n"));

        Assert.StartsWith("HTTP/1.1 403", await ReadLineAsync(stream));
        Assert.Empty(dialer.Dials);
        Assert.Equal(0, _upstreamDials);
        Assert.Equal(0, proxy.FailedConnections); // a refusal is policy, not a failure
    }

    [Fact]
    public async Task ABypassZoneTheSystemResolverDoesNotKnowIs502()
    {
        var socksUpstream = await StartCountingSocksAsync();
        var dialer = new FakeDirectDialer(9);
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300),
            direct: Direct(
                ["corp.example"], [],
                new FakeSystemResolver(_ => throw new SocketException((int)SocketError.TryAgain)),
                dialer));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("CONNECT wiki.corp.example:22 HTTP/1.1\r\n\r\n"));

        Assert.StartsWith("HTTP/1.1 502", await ReadLineAsync(stream));
        Assert.Empty(dialer.Dials);
        Assert.Equal(1, proxy.FailedConnections);
        Assert.Equal(0, _upstreamDials); // no fall-back to the chain: the zone is either direct or nothing
    }

    [Fact]
    public async Task AFailedDirectDialIs502()
    {
        var socksUpstream = await StartCountingSocksAsync();
        var dialer = new FakeDirectDialer(9, _ => true);
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300),
            direct: Direct(["corp.example"], [], new FakeSystemResolver(_ => [FixtureIp]), dialer));

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("CONNECT wiki.corp.example:22 HTTP/1.1\r\n\r\n"));

        Assert.StartsWith("HTTP/1.1 502", await ReadLineAsync(stream));
        Assert.Equal([(FixtureIp, 22)], dialer.Dials.ToArray());
        Assert.Equal(1, proxy.FailedConnections);
        Assert.Equal(0, _upstreamDials);
    }

    /// <summary>The real dialer: a connection it can make, and a cancelled one ends cancelled with nothing left open.</summary>
    [Fact]
    public async Task TheTcpDialerConnectsAndHonoursCancellation()
    {
        var origin = await StartEchoServerAsync();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var dialer = new TcpDirectDialer();

        using (var socket = await dialer.ConnectAsync(IPAddress.Loopback, originPort, TimeSpan.FromSeconds(5), CancellationToken.None))
        {
            Assert.True(socket.Connected);
            using var stream = new NetworkStream(socket, ownsSocket: false);
            await stream.WriteAsync("ping"u8.ToArray());
            var echo = new byte[4];
            await stream.ReadExactlyAsync(echo);
            Assert.Equal("pong"u8.ToArray(), echo);
        }

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => dialer.ConnectAsync(IPAddress.Loopback, originPort, TimeSpan.FromSeconds(5), cancelled.Token));
    }

    /// <summary>
    /// A failure of the activity marker right behind the 200 must not break the tunnel — the
    /// client already speaks TLS there — nor write a 502 or count as a failed CONNECT.
    /// </summary>
    [Fact]
    public async Task AnActivityMarkerFailureDoesNotBreakAnEstablishedTunnel()
    {
        var origin = await StartEchoServerAsync();
        var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        var socksUpstream = await StartRelaySocksAsync();
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300),
            markerTime: new ThrowingTimestampProvider());

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT target.example:{originPort} HTTP/1.1\r\n\r\n"));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var status = await ReadLineAsync(stream, timeout.Token);
        Assert.StartsWith("HTTP/1.1 200", status);
        Assert.DoesNotContain("502", status);

        await stream.WriteAsync("ping"u8.ToArray(), timeout.Token);
        var echo = new byte[16];
        var read = await stream.ReadAsync(echo, timeout.Token);
        Assert.Equal("pong"u8.ToArray(), echo[..read]);
        Assert.Equal(0, proxy.FailedConnections);
    }

    /// <summary>
    /// A socket error that keeps repeating on accept: the loop backs off, warns once per error
    /// code, and a listener taken down during the pause ("not listening") ends it without a fault.
    /// </summary>
    [Fact]
    public async Task TheAcceptLoopBacksOffWarnsOnceAndEndsOnAStoppedListener()
    {
        var logPath = Path.Combine(_tempDir, "accept.log");
        using var log = new FileLog(logPath);
        var failures = 0;
        var delays = new List<TimeSpan>();

        var loop = ForwardProxyService.RunAcceptLoopAsync(
            _ => ++failures switch
            {
                <= 6 => throw new SocketException((int)SocketError.ConnectionReset),
                7 => throw new SocketException((int)SocketError.NoBufferSpaceAvailable),
                _ => throw new InvalidOperationException("Not listening. You must call the Start() method before calling this method."),
            },
            _ => { },
            log,
            CancellationToken.None,
            (pause, _) =>
            {
                delays.Add(pause);
                return Task.CompletedTask;
            });
        await loop.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(loop.IsCompletedSuccessfully);
        Assert.Equal(
            [50, 100, 200, 400, 800, 1600, 2000],
            delays.Select(d => (int)d.TotalMilliseconds));
        var text = File.ReadAllText(logPath);
        Assert.Equal(1, text.Split("accept failed (ConnectionReset)").Length - 1);
        Assert.Equal(1, text.Split("accept failed (NoBufferSpaceAvailable)").Length - 1);
    }

    [Fact]
    public async Task ASuccessfulAcceptResetsTheBackoffAndTheWarning()
    {
        var logPath = Path.Combine(_tempDir, "accept-reset.log");
        using var log = new FileLog(logPath);
        var calls = 0;
        var delays = new List<TimeSpan>();

        await ForwardProxyService.RunAcceptLoopAsync(
            _ => ++calls switch
            {
                1 or 2 or 4 => throw new SocketException((int)SocketError.ConnectionReset),
                3 => ValueTask.FromResult(new TcpClient()),
                _ => throw new ObjectDisposedException("listener"),
            },
            client => client.Dispose(),
            log,
            CancellationToken.None,
            (pause, _) =>
            {
                delays.Add(pause);
                return Task.CompletedTask;
            }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([50, 100, 50], delays.Select(d => (int)d.TotalMilliseconds));
        Assert.Equal(2, File.ReadAllText(logPath).Split("accept failed (ConnectionReset)").Length - 1);
    }

    /// <summary>
    /// A client that connects and never sends its request (a port scan, an idle pre-connect) is
    /// closed without a 502 and is not a proxy failure.
    /// </summary>
    [Fact]
    public async Task AnIdleClientIsClosedQuietlyAndNotCountedAsAFailure()
    {
        var socksUpstream = await StartRelaySocksAsync();
        var (proxy, proxyEndpoint) = await StartProxyAsync(
            socksUpstream,
            host => new ResolveResult(FixtureIp, "fake", 300),
            headerTimeoutSeconds: 1);

        using var client = new TcpClient();
        await client.ConnectAsync(proxyEndpoint);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var read = await client.GetStream().ReadAsync(new byte[64], timeout.Token);

        Assert.Equal(0, read); // closed, nothing written (no 502)
        Assert.Equal(0, proxy.FailedConnections);
    }

    /// <summary>
    /// A log IO failure used to throw out of the start after BindListener and leave the port bound
    /// while <see cref="IProxyStatistics.IsRunning"/> stayed false (A-13). Write now swallows the
    /// failure — the start completes.
    /// </summary>
    [Fact]
    public async Task ALogWriteFailureDoesNotAbortTheStart()
    {
        var logPath = Path.Combine(_tempDir, "dying.log");
        var log = new FileLog(logPath);
        File.Delete(logPath);
        Directory.CreateDirectory(logPath); // every open of the log path now fails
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
            new ActivityMarker(Path.Combine(_tempDir, "marker-dying"), TimeSpan.FromSeconds(60)),
            log);

        await proxy.StartAsync(CancellationToken.None);

        Assert.True(proxy.IsRunning);
        Assert.NotEmpty(proxy.ListenerEndpoints);
        await proxy.StopAsync();
    }

    /// <summary>
    /// A start that fails on a busy port must leave nothing behind: the catch stops what this start
    /// bound, IsRunning stays false and the service can start again once the port frees.
    /// </summary>
    [Fact]
    public async Task AFailedStartLeavesTheServiceRestartable()
    {
        var foreign = new TcpListener(IPAddress.Loopback, 0);
        foreign.Start();
        _listeners.Add(foreign);
        var port = ((IPEndPoint)foreign.LocalEndpoint).Port;
        var config = new ForwardProxyConfig
        {
            Listen = $"127.0.0.1:{port}",
            BindWslGateway = false,
            HeaderTimeoutSeconds = 5,
            SocksTimeoutSeconds = 5,
        };
        var proxy = new ForwardProxyService(
            config,
            new FakeResolver(host => new ResolveResult(FixtureIp, "fake", 300)),
            new Socks5Client("127.0.0.1:1"),
            new ActivityMarker(Path.Combine(_tempDir, "marker-collision"), TimeSpan.FromSeconds(60)),
            new FileLog(Path.Combine(_tempDir, "proxy-collision.log")));

        await Assert.ThrowsAnyAsync<SocketException>(() => proxy.StartAsync(CancellationToken.None));
        Assert.False(proxy.IsRunning);

        foreign.Stop();
        await proxy.StartAsync(CancellationToken.None); // the failed start left no bound listener
        Assert.True(proxy.IsRunning);
        await proxy.StopAsync();
    }

    /// <summary>
    /// A start that fails after the listener is bound (a later step throws) rolls that listener
    /// back: the port is free and the service restartable. The busy-port case above fails in the
    /// bind itself, before anything is recorded — this one is what the rollback exists for.
    /// </summary>
    [Fact]
    public async Task AFailedStartAfterTheBindStopsTheListenerItBound()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var config = new ForwardProxyConfig
        {
            Listen = $"127.0.0.1:{port}",
            BindWslGateway = false,
            HeaderTimeoutSeconds = 5,
            SocksTimeoutSeconds = 5,
        };
        var proxy = new ForwardProxyService(
            config,
            new FakeResolver(host => new ResolveResult(FixtureIp, "fake", 300)),
            new Socks5Client("127.0.0.1:1"),
            new ActivityMarker(Path.Combine(_tempDir, "marker-rollback"), TimeSpan.FromSeconds(60)),
            new FileLog(Path.Combine(_tempDir, "proxy-rollback.log")))
        {
            TestAfterBind = () => throw new InvalidOperationException("a later start step failed"),
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.StartAsync(CancellationToken.None));

        Assert.False(proxy.IsRunning);
        Assert.Empty(proxy.ListenerEndpoints); // the bound listener did not survive the failed start
        var rebound = new TcpListener(IPAddress.Loopback, port);
        rebound.Start(); // the port was released, not left bound by the failed start
        rebound.Stop();

        proxy.TestAfterBind = null;
        await proxy.StartAsync(CancellationToken.None);
        Assert.True(proxy.IsRunning);
        await proxy.StopAsync();
    }
}
