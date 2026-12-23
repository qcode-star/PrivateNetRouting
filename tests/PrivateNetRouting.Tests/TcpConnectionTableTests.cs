using System.Net;
using System.Net.Sockets;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.Net.Proxy;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Tests;

public class TcpConnectionTableTests
{
    [Fact]
    public void AnIpv6LoopbackListenerIsFoundWithItsOwnerWhenAskedForThatFamily()
    {
        var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
        try
        {
            listener.Start();
        }
        catch (SocketException)
        {
            return; // no IPv6 loopback on this machine
        }

        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var entry = Assert.Single(
                new TcpConnectionTable().GetListeners(port, AddressFamily.InterNetworkV6),
                e => e.Address.Equals(IPAddress.IPv6Loopback));

            Assert.Equal(Environment.ProcessId, entry.ProcessId);
            Assert.Equal(port, entry.Port);
            Assert.DoesNotContain(
                new TcpConnectionTable().GetListeners(port),
                e => e.Address.AddressFamily == AddressFamily.InterNetworkV6);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Theory]
    [InlineData("127.0.0.1:18081", AddressFamily.InterNetwork)]
    [InlineData("[::1]:18081", AddressFamily.InterNetworkV6)]
    public void TheProxySupervisorAsksForTheFamilyItListensOn(string listen, AddressFamily family)
    {
        var table = new FakeTcpTable();
        var logPath = Path.Combine(Path.GetTempPath(), $"pnr-tcp-family-{Guid.NewGuid():N}.log");
        var supervisor = new ForwardProxySupervisor(
            new ForwardProxyConfig { Listen = listen },
            new FakeProxyInstance(),
            new FakePortProbe(),
            table,
            new FakeProcessFinder(),
            new FileLog(logPath));

        _ = supervisor.ListenerEndpoints;

        Assert.Equal(family, table.LastFamily);
    }
}
