using System.IO.Pipes;

namespace PrivateNetRouting.Tests;

/// <summary>
/// A named pipe that answers every probe of a test, the way the real daemon serves its IPC pipe: a
/// fresh listening instance is ready for each connect. The instances wait asynchronously on purpose:
/// a blocking WaitForConnection cannot be interrupted, not even by Dispose, so each one would hold
/// a thread-pool thread until the test process exits and starve the tests running beside it.
/// </summary>
internal sealed class AnsweringPipe : IDisposable
{
    /// <summary>More than the probes of one 3 s stop window (one per 200 ms and one at the end).</summary>
    private const int Instances = 40;

    private readonly List<NamedPipeServerStream> _servers = [];

    public AnsweringPipe(string name)
    {
        for (var i = 0; i < Instances; i++)
        {
            var server = new NamedPipeServerStream(
                name,
                PipeDirection.In,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
            _servers.Add(server);
            _ = AcceptAsync(server);
        }
    }

    public void Dispose()
    {
        foreach (var server in _servers)
        {
            server.Dispose();
        }
    }

    private static async Task AcceptAsync(NamedPipeServerStream server)
    {
        try
        {
            await server.WaitForConnectionAsync();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // the test ended before this instance was needed
        }
    }
}
