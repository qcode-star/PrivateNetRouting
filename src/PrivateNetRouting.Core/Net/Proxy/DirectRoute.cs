using System.Net;
using System.Net.Sockets;

namespace PrivateNetRouting.Core.Net.Proxy;

/// <summary>
/// The system resolver of this machine: hosts, NRPT, the DNS of whatever network is up. It is
/// the one resolver that knows the bypass zones (intranet names exist only there), and it is
/// the poisoned one for the ban names - which is why the direct route is never offered to a ban
/// name, hosts list and NRPT trees together (<see cref="DirectRoutePolicy"/>), and why the chain
/// path never asks it.
/// </summary>
public interface ISystemResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
}

public sealed class SystemDnsResolver : ISystemResolver
{
    public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
        // fully qualified: inside this namespace "Dns" is the application's own resolver module
        await System.Net.Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
}

/// <summary>A TCP connection this machine makes on its own network path (the dial of the direct route).</summary>
public interface IDirectDialer
{
    /// <summary>Connects to the address; fails with a socket error, or with OperationCanceledException once the timeout is up.</summary>
    Task<Socket> ConnectAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken ct);
}

public sealed class TcpDirectDialer : IDirectDialer
{
    public async Task<Socket> ConnectAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(timeout);
            await socket.ConnectAsync(new IPEndPoint(address, port), budget.Token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>
/// The direct route of the forward proxy: when a CONNECT takes it, and how the name is then
/// resolved and dialed. The lists are providers rather than snapshots: the config reload
/// replaces the bypass zones and copies the ban lists in place, and the next CONNECT must see
/// the fresh zones and bans without recreating the proxy.
/// </summary>
public sealed record DirectRoute(
    Func<IEnumerable<string>> BypassZones,
    Func<IEnumerable<string>> BanNames,
    ISystemResolver Resolver,
    IDirectDialer Dialer)
{
    /// <summary>The number of configured zones, blank entries aside (the start log line).</summary>
    public int ZoneCount => DirectRoutePolicy.ZoneCount(BypassZones());

    public bool GoesDirect(string host) => DirectRoutePolicy.GoesDirect(host, BypassZones(), BanNames());
}
