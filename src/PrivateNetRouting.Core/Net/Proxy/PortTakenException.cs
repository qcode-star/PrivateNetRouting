namespace PrivateNetRouting.Core.Net.Proxy;

/// <summary>The proxy port is held by a process that is not this profile's proxy.</summary>
public sealed class PortTakenException(int port, string message) : IOException(message)
{
    public int Port => port;
}
