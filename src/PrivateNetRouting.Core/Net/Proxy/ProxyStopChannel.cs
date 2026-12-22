using PrivateNetRouting.Core.Configuration;

namespace PrivateNetRouting.Core.Net.Proxy;

/// <summary>
/// How a process that does not own the proxy listener asks the process that does (the GUI in
/// the tray, a foreground `pnr proxy`) to stop it: the detached idle stopper cannot kill the GUI
/// that hosts the in-process proxy, but the idle stop must take the whole chain down. The
/// profile is part of the address so a named profile never signals another profile's owner.
/// </summary>
public interface IProxyStopChannel
{
    /// <summary>The owner side: <paramref name="onStopRequested"/> runs when someone calls <see cref="Request"/> for this profile and port. Dispose ends the listening.</summary>
    IDisposable Listen(ProfileContext profile, int port, Func<Task> onStopRequested);

    /// <summary>The asking side: true when an owner of this profile is listening on the port and was signalled.</summary>
    bool Request(ProfileContext profile, int port);

    /// <summary>
    /// Whether an in-process owner of this profile is listening on the port; signals nothing. This
    /// is how another process of the same profile recognizes the listener its GUI hosts.
    /// </summary>
    bool HasOwner(ProfileContext profile, int port);
}

/// <summary>
/// A named event per profile and port in the session-local namespace (the GUI and the stopper are
/// the same user in the same session): the owner waits on it, the asker opens it and sets it.
/// Anyone able to set it could kill the proxy process anyway, so it carries no extra authority.
/// </summary>
public sealed class NamedEventProxyStopChannel : IProxyStopChannel
{
    private static string EventName(ProfileContext profile, int port) =>
        profile.IsDefault
            ? $@"Local\PrivateNetRouting.ProxyStop.{port}"
            : $@"Local\PrivateNetRouting.ProxyStop.{profile.Name}.{port}";

    public IDisposable Listen(ProfileContext profile, int port, Func<Task> onStopRequested) =>
        new Listener(EventName(profile, port), onStopRequested);

    public bool Request(ProfileContext profile, int port)
    {
        if (!EventWaitHandle.TryOpenExisting(EventName(profile, port), out var handle))
        {
            return false;
        }

        using (handle)
        {
            return handle.Set();
        }
    }

    public bool HasOwner(ProfileContext profile, int port)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(EventName(profile, port), out var handle))
            {
                return false;
            }

            handle.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // an elevated owner: its event cannot be opened from here, but it exists under this
            // profile's name - the listener is this profile's
            return true;
        }
    }

    private sealed class Listener : IDisposable
    {
        private readonly EventWaitHandle _event;
        private readonly RegisteredWaitHandle _registration;

        public Listener(string name, Func<Task> onStopRequested)
        {
            _event = new EventWaitHandle(false, EventResetMode.AutoReset, name);
            _registration = ThreadPool.RegisterWaitForSingleObject(
                _event,
                (_, _) => _ = Task.Run(onStopRequested),
                null,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }

        public void Dispose()
        {
            _registration.Unregister(null);
            _event.Dispose();
        }
    }
}
