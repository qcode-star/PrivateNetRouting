namespace PrivateNetRouting.Tests;

/// <summary>
/// A port number for tests of the real stop channel. Its named events are visible to the whole
/// Windows session: a fixed number would let concurrent test runs (or a running application, for the
/// default port) signal each other's listeners.
/// </summary>
internal static class StopChannelPort
{
    public static int Next() => Random.Shared.Next(20_000, 60_000);
}
