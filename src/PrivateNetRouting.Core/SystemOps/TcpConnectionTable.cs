using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace PrivateNetRouting.Core.SystemOps;

/// <summary>
/// One TCP listener: address, port and owner. The process name (if it is still alive) is resolved
/// by the table implementation — the consumer does not need a separate lookup by PID.
/// </summary>
public sealed record TcpListenerEntry(IPAddress Address, int Port, int ProcessId, string? ProcessName);

/// <summary>Listeners of a local TCP port with the owner PID (analog of Get-NetTCPConnection -State Listen).</summary>
public interface ITcpConnectionTable
{
    /// <summary>One address family per query: IPv4 unless the caller's own listener is IPv6.</summary>
    IReadOnlyList<TcpListenerEntry> GetListeners(int port, AddressFamily family = AddressFamily.InterNetwork);
}

/// <summary>
/// TCP connection table via iphlpapi GetExtendedTcpTable (class OWNER_PID_LISTENER):
/// gives the listener's owner PID without PowerShell and without administrator rights. IPv6 is read
/// only on request (a forward proxy on [::1]); the daemon and the WSL gateway bind to IPv4.
/// </summary>
public sealed class TcpConnectionTable : ITcpConnectionTable
{
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;
    private const int TcpStateListen = 2;
    private const int ErrorInsufficientBuffer = 122;
    private const int MaxAttempts = 5;

    public IReadOnlyList<TcpListenerEntry> GetListeners(int port, AddressFamily family = AddressFamily.InterNetwork)
    {
        var af = family == AddressFamily.InterNetworkV6 ? AfInet6 : AfInet;
        // the table can grow between the size query and the fill (ERROR_INSUFFICIENT_BUFFER): ask
        // again with the size the call reported, a few times
        var size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, true, af, TcpTableOwnerPidListener, 0);
        for (var attempt = 0; attempt < MaxAttempts && size > 0; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var result = GetExtendedTcpTable(buffer, ref size, true, af, TcpTableOwnerPidListener, 0);
                if (result == ErrorInsufficientBuffer)
                {
                    continue; // size now holds the required length
                }

                if (result != 0)
                {
                    return [];
                }

                return af == AfInet6 ? ReadIpv6Listeners(buffer, port) : ReadListeners(buffer, port);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return [];
    }

    private static List<TcpListenerEntry> ReadListeners(IntPtr buffer, int port)
    {
        // MIB_TCPTABLE_OWNER_PID: dwNumEntries, then rows of 6 DWORDs:
        // state, localAddr, localPort, remoteAddr, remotePort, owningPid (network byte order)
        var entries = new List<TcpListenerEntry>();
        var count = Marshal.ReadInt32(buffer, 0);
        const int rowBytes = 24;
        for (var i = 0; i < count; i++)
        {
            var row = buffer + 4 + i * rowBytes;
            if (Marshal.ReadInt32(row, 0) != TcpStateListen)
            {
                continue;
            }

            var localPort = ntohs((ushort)Marshal.ReadInt32(row, 8));
            if (localPort != port)
            {
                continue;
            }

            var address = (uint)Marshal.ReadInt32(row, 4);
            var pid = Marshal.ReadInt32(row, 20);
            entries.Add(new TcpListenerEntry(new IPAddress(address), localPort, pid, ProcessNameOf(pid)));
        }

        return entries;
    }

    private static List<TcpListenerEntry> ReadIpv6Listeners(IntPtr buffer, int port)
    {
        // MIB_TCP6TABLE_OWNER_PID: dwNumEntries, then 56-byte rows: localAddr[16], localScopeId,
        // localPort, remoteAddr[16], remoteScopeId, remotePort, state, owningPid
        var entries = new List<TcpListenerEntry>();
        var count = Marshal.ReadInt32(buffer, 0);
        const int rowBytes = 56;
        for (var i = 0; i < count; i++)
        {
            var row = buffer + 4 + i * rowBytes;
            if (Marshal.ReadInt32(row, 48) != TcpStateListen)
            {
                continue;
            }

            var localPort = ntohs((ushort)Marshal.ReadInt32(row, 20));
            if (localPort != port)
            {
                continue;
            }

            var address = new byte[16];
            Marshal.Copy(row, address, 0, address.Length);
            var scope = (uint)Marshal.ReadInt32(row, 16);
            var pid = Marshal.ReadInt32(row, 52);
            entries.Add(new TcpListenerEntry(new IPAddress(address, scope), localPort, pid, ProcessNameOf(pid)));
        }

        return entries;
    }

    private static string? ProcessNameOf(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    [DllImport("iphlpapi.dll")]
    private static extern int GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, int reserved);

    [DllImport("ws2_32.dll")]
    private static extern ushort ntohs(ushort netShort);
}
