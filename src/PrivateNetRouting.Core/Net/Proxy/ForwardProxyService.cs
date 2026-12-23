using System.Buffers;
using System.Net;
using System.Net.Sockets;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.Net.Dns;
using PrivateNetRouting.Core.Net.Socks;
using PrivateNetRouting.Core.Runtime;

namespace PrivateNetRouting.Core.Net.Proxy;

/// <summary>Proxy statistics for the diagnostics summary (implementation — ForwardProxyService).</summary>
public interface IProxyStatistics
{
    bool IsRunning { get; }

    /// <summary>
    /// True only when the proxy service lives in this process. IsRunning is port liveness —
    /// a detached worker or another of our processes may hold the listener, and then the pid
    /// shown by the diagnostics must be the listener's owner, not this process.
    /// </summary>
    bool IsRunningInThisProcess => IsRunning;

    IReadOnlyList<string> ListenerEndpoints { get; }

    int ActiveConnections { get; }

    long TotalConnections { get; }

    long FailedConnections { get; }

    /// <summary>
    /// False when the listener is held by another process (a detached worker): the counters above
    /// belong to this process's idle instance and say nothing about the traffic.
    /// </summary>
    bool CountersAreLocal => true;
}

/// <summary>
/// A single proxy instance from the supervisor's point of view: control and statistics.
/// IsRunning is redeclared to disambiguate the two parent interfaces.
/// </summary>
public interface IForwardProxyInstance : IProxyControl, IProxyStatistics
{
    new bool IsRunning { get; }
}

/// <summary>
/// Local CONNECT proxy. In the tailscale mode it resolves names via DoH through the SOCKS5
/// upstream — system resolution is not used (it is overridden by the bans) — and dials by IP
/// over the same SOCKS5. In the socks5 mode the trusted external upstream resolves on its side:
/// the target name rides the CONNECT itself (ATYP=3, no DoH machinery exists in that mode at
/// all). A name inside a configured bypass zone takes the direct route in both modes: it is
/// resolved by the system resolver and dialed from this machine (<see cref="DirectRoute"/>). It binds to the primary address from the config and on the WSL NAT gateway once the
/// adapter appears, following the gateway address if the WSL network is recreated. Normal mode — silence in the log: start/stop, warnings, errors;
/// per-request tracing — Debug.
/// </summary>
public sealed class ForwardProxyService : IForwardProxyInstance, IAsyncDisposable
{
    private static readonly byte[] EstablishResponse =
        "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray();

    private static readonly byte[] BadRequestResponse =
        "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    private static readonly byte[] ForbiddenResponse =
        "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    private static readonly byte[] BadGatewayResponse =
        "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    private readonly ForwardProxyConfig _config;
    private readonly IDnsResolver? _resolver;
    private readonly Socks5Client _socks;
    private readonly ActivityMarker _marker;
    private readonly FileLog _log;
    private readonly bool _passHostName;
    private readonly DirectRoute? _direct;

    /// <summary>Per start: StopAsync cancels the token, and a fresh one is issued on the next
    /// StartAsync — a reused token would kill the accept loop the moment it starts. Everything
    /// that outlives the start call (accept loops, handlers, the WSL bind) works with the token
    /// of its own start, never re-reads this field.</summary>
    private CancellationTokenSource _cts = new();

    /// <summary>Serialises StartAsync/StopAsync/DisposeAsync: the token, the listener list and
    /// the running flag change together.</summary>
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly List<TcpListener> _listeners = [];
    private readonly object _gate = new();
    private Task? _wslBindTask;
    private int _activeConnections;
    private long _totalConnections;
    private long _failedConnections;
    private volatile bool _running;

    public ForwardProxyService(
        ForwardProxyConfig config,
        IDnsResolver? resolver,
        Socks5Client socks,
        ActivityMarker marker,
        FileLog log,
        bool passHostNameToUpstream = false,
        DirectRoute? direct = null)
    {
        _config = config;
        _resolver = resolver;
        _socks = socks;
        _marker = marker;
        _log = log;
        _passHostName = passHostNameToUpstream;
        _direct = direct;
    }

    public bool IsRunning => _running;

    public bool IsOwned => _running;

    /// <summary>The in-process service binds only a free port; the supervisor owns the busy-port guard.</summary>
    public void EnsureOwnedOrFree()
    {
    }

    /// <summary>
    /// Fault injection for the regression test of the start rollback: runs after the listener is
    /// bound and before the start completes. Production leaves it null.
    /// </summary>
    internal Action? TestAfterBind { get; set; }

    public IReadOnlyList<string> ListenerEndpoints
    {
        get
        {
            lock (_gate)
            {
                return _listeners
                    .Where(l => l.LocalEndpoint is IPEndPoint)
                    .Select(l => ((IPEndPoint)l.LocalEndpoint!).ToString())
                    .ToList();
            }
        }
    }

    public int ActiveConnections => Volatile.Read(ref _activeConnections);

    public long TotalConnections => Volatile.Read(ref _totalConnections);

    public long FailedConnections => Volatile.Read(ref _failedConnections);

    public async Task StartAsync(CancellationToken ct)
    {
        // ConfigureAwait is mandatory here and in StopAsync (see there)
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_running)
            {
                return;
            }

            var cts = new CancellationTokenSource();
            var token = cts.Token;
            var previous = _cts;
            _cts = cts;
            previous.Dispose(); // cancelled by its stop (or never used); handlers keep only its token

            try
            {
                var listen = Socks5Client.ParseEndPoint(_config.Listen);
                var listener = BindListener(listen, token)!;
                _ = AcceptLoopAsync(listener, token);
                _log.Info($"forward-proxy: listening on {listen}");
                if (!IPAddress.IsLoopback(listen.Address))
                {
                    // the proxy has no client authentication: whoever can reach this address can use the chain
                    _log.Warn($"forward-proxy: {listen} is not a loopback address — any host that can reach it can use the proxy and the chain behind it");
                }

                if (_config.BindWslGateway)
                {
                    _wslBindTask = Task.Run(() => WslBindWaitAsync(listen.Port, token), CancellationToken.None);
                }

                if (_direct is { ZoneCount: > 0 } direct)
                {
                    _log.Info($"forward-proxy: {direct.ZoneCount} bypass zone(s) take the direct route (the system resolver answers, the target policy checks)");
                }

                TestAfterBind?.Invoke();
            }
            catch
            {
                await cts.CancelAsync().ConfigureAwait(false);
                // the listeners this start bound must not outlive it: a failure after BindListener
                // used to leave the port bound while _running stayed false — StopAsync returned at
                // once and every later start failed with "address already in use"
                lock (_gate)
                {
                    foreach (var listener in _listeners)
                    {
                        listener.Stop();
                    }

                    _listeners.Clear();
                }

                throw;
            }

            _running = true;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync()
    {
        // ConfigureAwait is mandatory: the shutdown is awaited blocking (OnExit GUI) under the
        // Dispatcher context — a captured context would deadlock the wait
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_running)
            {
                return;
            }

            _running = false;
            await _cts.CancelAsync().ConfigureAwait(false);
            lock (_gate)
            {
                foreach (var listener in _listeners)
                {
                    listener.Stop();
                }

                _listeners.Clear();
            }

            _log.Info("forward-proxy: stopped");
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Bind on the WSL gateway and keep it that way: waits for the adapter with retries, retries a
    /// failed bind the same way and follows the address — a recreated WSL NAT network (wsl
    /// --shutdown, a Windows update, a network reset) gets a new gateway, the old listener is
    /// dropped and a new one bound — until the start this belongs to is stopped.
    /// </summary>
    private async Task WslBindWaitAsync(int port, CancellationToken token)
    {
        string? lastFailure = null;
        TcpListener? bound = null;
        IPAddress? boundAddress = null;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var gateway = WslGateway.FindIpv4();
                if (bound is not null && !Equals(gateway, boundAddress))
                {
                    _log.Warn(gateway is null
                        ? $"forward-proxy: WSL gateway {boundAddress} is gone, its listener is dropped"
                        : $"forward-proxy: WSL gateway moved from {boundAddress} to {gateway}, rebinding");
                    UnbindListener(bound);
                    bound = null;
                    boundAddress = null;
                }

                if (bound is null && gateway is not null)
                {
                    bound = BindListener(new IPEndPoint(gateway, port), token);
                    if (bound is null)
                    {
                        return; // the service was stopped meanwhile: nothing may be bound any more
                    }

                    boundAddress = gateway;
                    lastFailure = null;
                    _ = AcceptLoopAsync(bound, token);
                    _log.Info($"forward-proxy: listening on WSL gateway {gateway}");
                }
                else if (bound is null)
                {
                    _log.Debug("forward-proxy: WSL gateway adapter not found, retrying in 30 s");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // a failed bind or a failed adapter lookup is retried: the next attempt may succeed
                var failure = $"WSL gateway bind failed: {ex.Message}";
                if (failure == lastFailure)
                {
                    _log.Debug($"forward-proxy: {failure}, retrying in 30 s");
                }
                else
                {
                    _log.Warn($"forward-proxy: {failure}, retrying every 30 s");
                    lastFailure = failure;
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Takes a listener of the WSL bind down; its accept loop ends on the stopped socket.</summary>
    private void UnbindListener(TcpListener listener)
    {
        lock (_gate)
        {
            _listeners.Remove(listener);
            listener.Stop();
        }
    }

    /// <summary>Null — the start this bind belongs to was stopped; a listener is never added after the stop cleared the list.</summary>
    private TcpListener? BindListener(IPEndPoint endpoint, CancellationToken token)
    {
        lock (_gate)
        {
            if (token.IsCancellationRequested)
            {
                return null;
            }

            var listener = new TcpListener(endpoint);
            listener.Start(backlog: 128);
            _listeners.Add(listener);
            return listener;
        }
    }

    private Task AcceptLoopAsync(TcpListener listener, CancellationToken token) =>
        RunAcceptLoopAsync(
            ct => listener.AcceptTcpClientAsync(ct),
            client => _ = Task.Run(() => HandleClientAsync(client, token), CancellationToken.None),
            _log,
            token);

    /// <summary>The first pause after a failed accept; it doubles while the failures go on.</summary>
    private static readonly TimeSpan AcceptRetryFirst = TimeSpan.FromMilliseconds(50);

    /// <summary>The longest pause between two accepts that keep failing.</summary>
    private static readonly TimeSpan AcceptRetryMax = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The accept loop of one listener. It runs fire-and-forget, so it never faults: a stopped
    /// listener (the service stop, a WSL rebind that took the listener down — also during a retry
    /// pause, when the next accept finds it no longer listening) ends it quietly. A socket error
    /// of its own does not end it — the listener stays bound and would answer nobody — but the
    /// retry backs off, and a failure is a Warn only the first time its error code shows up; a
    /// successful accept resets both.
    /// </summary>
    internal static async Task RunAcceptLoopAsync(
        Func<CancellationToken, ValueTask<TcpClient>> accept,
        Action<TcpClient> handle,
        FileLog log,
        CancellationToken token,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        delay ??= Task.Delay;
        var retry = AcceptRetryFirst;
        var warned = new HashSet<SocketError>();
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                // without capturing the caller's context: the accept loop must not depend
                // on the liveness of the UI thread (continuations — to the pool)
                client = await accept(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                // the listener was taken down (the service stop, a rebind): "not listening" any more
                return;
            }
            catch (SocketException ex) when (token.IsCancellationRequested
                || ex.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted or SocketError.Shutdown)
            {
                // the listener was stopped under the pending accept
                return;
            }
            catch (SocketException ex)
            {
                // a client reset in the backlog or a transient resource shortage must not end the
                // loop; a failure that repeats is not a Warn per round
                var message = $"forward-proxy: accept failed ({ex.SocketErrorCode}), retrying in {retry.TotalMilliseconds:F0} ms: {ex.Message}";
                if (warned.Add(ex.SocketErrorCode))
                {
                    log.Warn(message);
                }
                else
                {
                    log.Debug(message);
                }

                try
                {
                    await delay(retry, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                retry = retry * 2 < AcceptRetryMax ? retry * 2 : AcceptRetryMax;
                continue;
            }

            retry = AcceptRetryFirst;
            warned.Clear();
            handle(client);
        }
    }

    /// <summary>
    /// <paramref name="stopToken"/> is the token of the start that accepted this client: a stop
    /// must end its tunnels, and a later start must not hand them its fresh one.
    /// </summary>
    private async Task HandleClientAsync(TcpClient client, CancellationToken stopToken)
    {
        using var _ = client;
        Interlocked.Increment(ref _totalConnections);
        Interlocked.Increment(ref _activeConnections);
        ConnectRequest? target = null;

        // once the 200 is on its way the client speaks its own protocol (TLS) over the tunnel: no
        // proxy answer may follow it any more
        var established = false;
        try
        {
            var stream = client.GetStream();

            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            headerCts.CancelAfter(TimeSpan.FromSeconds(_config.HeaderTimeoutSeconds));
            (byte[] Header, byte[] Leftover)? received;
            try
            {
                received = await ReadHeaderAsync(stream, headerCts.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException
                || (ex is OperationCanceledException && !stopToken.IsCancellationRequested))
            {
                // a client that never finished its request (a port scan, an idle pre-connect) or
                // left mid-way: not a proxy failure, nothing to answer
                if (_log.IsDebugEnabled)
                {
                    _log.Debug($"forward-proxy: {DescribeRemote(client)}: no complete request ({(ex is OperationCanceledException ? "timeout" : ex.Message)})");
                }

                return;
            }

            if (received is null)
            {
                return;
            }

            if (!ConnectRequestParser.TryParse(received.Value.Header, out var request, out var parseError))
            {
                await stream.WriteAsync(BadRequestResponse, stopToken);
                _log.Warn($"forward-proxy: {DescribeRemote(client)}: {parseError}");
                return;
            }

            target = request!;
            if (ConnectTargetPolicy.IsForbidden(target.Host))
            {
                await stream.WriteAsync(ForbiddenResponse, stopToken);
                _log.Warn($"forward-proxy: {DescribeRemote(client)} -> {target}: refused (a loopback or link-local target would reach the upstream's own host)");
                return;
            }

            Socket upstreamSocket;
            string route;
            if (_direct is { } direct && direct.GoesDirect(target.Host))
            {
                // the bypass zone leaves this machine on its own network path: the system
                // resolver knows the name, and what it answered is checked before any dial — a
                // direct dial would reach this machine's own loopback for real
                IPAddress[] resolved = await ResolveDirectAsync(target.Host, direct, stopToken);
                var dialable = await AllowedAddressesAsync(resolved, target, stream, client,
                    "a bypass zone resolved to a loopback or link-local address only, which a direct dial would reach on this machine",
                    stopToken);
                if (dialable is null)
                {
                    return;
                }

                (upstreamSocket, var dialed) = await DialFirstAsync(
                    dialable, target, (address, timeout) => direct.Dialer.ConnectAsync(address, target.Port, timeout, stopToken), stopToken);
                route = $"{dialed} (direct)";
            }
            else if (_passHostName)
            {
                // the socks5 mode: the name rides the CONNECT, the trusted upstream resolves. The
                // resolved address never surfaces here, so the resolved-IP refusal of the by-IP
                // path cannot apply — the upstream resolving honestly is that mode's contract.
                upstreamSocket = await _socks.ConnectAsync(
                    target.Host, target.Port, TimeSpan.FromSeconds(_config.SocksTimeoutSeconds), stopToken);
                route = "upstream resolves";
            }
            else
            {
                var resolver = _resolver
                    ?? throw new InvalidOperationException("forward-proxy: no resolver configured for by-IP dialing");
                var destination = IPAddress.TryParse(target.Host, out var literal)
                    ? new ResolveResult(literal, "literal", null)
                    : await resolver.ResolveAsync(target.Host, stopToken);

                IPAddress[] addresses = [destination.Ip, .. destination.Alternates ?? []];
                var dialable = await AllowedAddressesAsync(addresses, target, stream, client,
                    "resolved to a loopback or link-local address, which would reach the upstream's own host",
                    stopToken);
                if (dialable is null)
                {
                    return;
                }

                // a name with several addresses: the first one that the upstream manages to dial
                (upstreamSocket, var dialed) = await DialFirstAsync(
                    dialable, target, (address, timeout) => _socks.ConnectAsync(address, target.Port, timeout, stopToken), stopToken);
                route = $"{dialed} ({destination.Source})";
            }

            using var upstreamClient = upstreamSocket;
            established = true;
            await stream.WriteAsync(EstablishResponse, stopToken);
            if (!target.IsProbe)
            {
                try
                {
                    _marker.Touch();
                }
                catch (Exception)
                {
                    // the marker is auxiliary: it never breaks an established tunnel
                }
            }

            if (_log.IsDebugEnabled)
            {
                _log.Debug($"forward-proxy: {target} -> {route}");
            }

            // a peer that vanished without a FIN (a WSL distro shut down, a dropped link) would
            // otherwise leave the tunnel relaying nothing forever and counted as activity
            EnableKeepAlive(client.Client);
            EnableKeepAlive(upstreamClient);

            var upstreamStream = new NetworkStream(upstreamClient, ownsSocket: false);

            // bytes the client sent right behind the CONNECT header (a pipelined ClientHello)
            // belong to the tunnel: they were read together with the header
            var pipelined = received.Value.Leftover;
            if (pipelined.Length > 0)
            {
                await upstreamStream.WriteAsync(pipelined, stopToken);
            }

            await TunnelAsync(stream, upstreamStream, stopToken);
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            // service stop: close silently
        }
        catch (Exception ex) when (established)
        {
            // the tunnel was already handed to the client: a 502 now would inject bytes into its
            // TLS stream — the connection is just closed, and it is not a failed CONNECT
            if (_log.IsDebugEnabled)
            {
                _log.Debug($"forward-proxy: {DescribeRemote(client)} -> {target}: tunnel ended with an error: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            // any failure of one connection before the tunnel is established (an unsupported
            // address family, a bad certificate of a DoH endpoint, a reset client) ends in a 502
            // and a counter, never in an unobserved fault
            Interlocked.Increment(ref _failedConnections);
            var detail = ex is OperationCanceledException
                ? "timeout"
                : ex.Message;
            _log.Warn($"forward-proxy: {DescribeRemote(client)} -> {target?.ToString() ?? "(no target yet)"}: {detail}");
            try
            {
                await client.GetStream().WriteAsync(BadGatewayResponse, CancellationToken.None);
            }
            catch (Exception ex2) when (ex2 is IOException or InvalidOperationException or ObjectDisposedException or SocketException)
            {
            }
        }
        finally
        {
            Interlocked.Decrement(ref _activeConnections);
        }
    }

    /// <summary>The system resolver's answer for a bypass zone, within the dial timeout; no address at all is a failure (502), not a refusal.</summary>
    private async Task<IPAddress[]> ResolveDirectAsync(string host, DirectRoute direct, CancellationToken stopToken)
    {
        IPAddress[] resolved;
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(stopToken))
        {
            budget.CancelAfter(TimeSpan.FromSeconds(_config.SocksTimeoutSeconds));
            resolved = await direct.Resolver.ResolveAsync(host, budget.Token);
        }

        return resolved.Length > 0
            ? resolved
            : throw new IOException($"{host}: the system resolver returned no address");
    }

    /// <summary>
    /// The addresses of a resolution that may be dialed; null — every one of them is forbidden
    /// and the 403 is already on its way (a refusal is policy, not a failed CONNECT). A resolved
    /// address is a dial target just as much as the CONNECT literal: a name that resolves into
    /// a loopback or link-local address must not be dialed there (DNS rebinding, a hostile or
    /// misconfigured resolver).
    /// </summary>
    private async Task<IPAddress[]?> AllowedAddressesAsync(
        IReadOnlyList<IPAddress> addresses, ConnectRequest target, NetworkStream stream, TcpClient client, string refusal, CancellationToken stopToken)
    {
        var dialable = addresses.Where(address => !ConnectTargetPolicy.IsForbidden(address)).ToArray();
        if (dialable.Length == 0)
        {
            await stream.WriteAsync(ForbiddenResponse, stopToken);
            _log.Warn($"forward-proxy: {DescribeRemote(client)} -> {target}: refused ({refusal})");
            return null;
        }

        if (dialable.Length < addresses.Count)
        {
            _log.Warn($"forward-proxy: {target}: dropped {addresses.Count - dialable.Length} loopback/link-local address(es) of the resolution, dialing the rest only");
        }

        return dialable;
    }

    /// <summary>Dials the addresses of one name in order, each one with <paramref name="dial"/>; the last failure is the one that propagates.</summary>
    private async Task<(Socket Socket, IPAddress Address)> DialFirstAsync(
        IReadOnlyList<IPAddress> addresses, ConnectRequest target, Func<IPAddress, TimeSpan, Task<Socket>> dial, CancellationToken stopToken)
    {
        var timeout = TimeSpan.FromSeconds(_config.SocksTimeoutSeconds);
        for (var i = 0; ; i++)
        {
            try
            {
                return (await dial(addresses[i], timeout), addresses[i]);
            }
            catch (Exception) when (i < addresses.Count - 1 && !stopToken.IsCancellationRequested)
            {
                if (_log.IsDebugEnabled)
                {
                    _log.Debug($"forward-proxy: {target}: dialing {addresses[i]} failed, trying the next address");
                }
            }
        }
    }

    /// <summary>The peer address for log lines; a reset client no longer has one.</summary>
    private static string DescribeRemote(TcpClient client)
    {
        try
        {
            return client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            return "unknown";
        }
    }

    /// <summary>
    /// Pumps bytes in both directions until both have ended. A clean end of one direction is a
    /// half-close: only the sending side of the peer is shut down, the other direction keeps
    /// flowing. A failure or the cancellation of <paramref name="ct"/> (the service stop) cancels
    /// the tunnel's linked token so the opposite pump ends too — on Windows shutting a socket down
    /// does not complete a pending ReadAsync in the opposite direction.
    /// </summary>
    private static async Task TunnelAsync(NetworkStream client, NetworkStream upstream, CancellationToken ct)
    {
        using var tunnel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var up = PumpAsync(client, upstream, tunnel);
        var down = PumpAsync(upstream, client, tunnel);
        await Task.WhenAll(up, down);
    }

    private static void EnableKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 60);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or NotSupportedException)
        {
            // keepalive is a safety net, not a requirement
        }
    }

    private static async Task PumpAsync(NetworkStream from, NetworkStream to, CancellationTokenSource tunnel)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var cleanEnd = false;
        var failed = false;
        try
        {
            while (true)
            {
                var read = await from.ReadAsync(buffer, tunnel.Token);
                if (read == 0)
                {
                    cleanEnd = true;
                    break;
                }

                await to.WriteAsync(buffer.AsMemory(0, read), tunnel.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // the service stop or the opposite direction's failure: end the tunnel
            failed = true;
        }
        catch (IOException)
        {
            failed = true;
        }
        catch (SocketException)
        {
            failed = true;
        }
        catch (InvalidOperationException)
        {
            // a stream closed or disposed under the pump (ObjectDisposedException included)
            failed = true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (failed)
        {
            // wake the opposite pump: its pending ReadAsync would otherwise wait for a peer that
            // never speaks again (a local Shutdown does not complete it on Windows)
            tunnel.Cancel();
        }

        try
        {
            if (to.Socket.Connected)
            {
                to.Socket.Shutdown(cleanEnd ? SocketShutdown.Send : SocketShutdown.Both);
            }
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Reads the header up to \r\n\r\n with a size limit and returns it together with the bytes
    /// that arrived behind it in the same reads; null — the client left silently or the header is too long.
    /// The read buffer is pooled and scanned incrementally; only the exact header and leftover
    /// are copied out.
    /// </summary>
    private static async Task<(byte[] Header, byte[] Leftover)?> ReadHeaderAsync(NetworkStream stream, CancellationToken ct)
    {
        const int chunkSize = 8192;
        var buffer = ArrayPool<byte>.Shared.Rent(ConnectRequestParser.MaxHeaderBytes + chunkSize);
        var length = 0;
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(length, Math.Min(chunkSize, buffer.Length - length)), ct);
                if (read == 0)
                {
                    return null;
                }

                var searchFrom = Math.Max(0, length - 3);
                length += read;
                var relative = buffer.AsSpan(searchFrom, length - searchFrom).IndexOf("\r\n\r\n"u8);
                if (relative >= 0)
                {
                    var headerLength = searchFrom + relative + 4;
                    if (headerLength > ConnectRequestParser.MaxHeaderBytes)
                    {
                        return null;
                    }

                    var header = buffer.AsSpan(0, headerLength).ToArray();
                    var leftover = buffer.AsSpan(headerLength, length - headerLength).ToArray();
                    return (header, leftover);
                }

                if (length > ConnectRequestParser.MaxHeaderBytes || length == buffer.Length)
                {
                    return null;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);

        // under the lifecycle lock: a start racing the dispose must not see a disposed source;
        // handlers still alive hold only the (already cancelled) token, which stays usable
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            _cts.Dispose();
        }
        finally
        {
            _lifecycle.Release();
        }
    }
}
