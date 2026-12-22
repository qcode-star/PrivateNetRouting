namespace PrivateNetRouting.Core.Updater;

/// <summary>
/// The background update feed answers only through the chain, which is usually still down when
/// the application starts: the check is repeated once the chain is seen fully up, at most once a
/// day, and one offered version is announced once. Used from one thread.
/// </summary>
public sealed class UpdateRecheck(TimeProvider time)
{
    private static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    private DateTimeOffset? _claimed;
    private string? _announced;

    /// <summary>True — check now; the day is used up by this answer.</summary>
    public bool TryClaim(bool chainFullyUp, bool blocked)
    {
        var now = time.GetUtcNow();
        if (!chainFullyUp || blocked || (_claimed is { } last && now - last < Interval))
        {
            return false;
        }

        _claimed = now;
        return true;
    }

    /// <summary>True — this version has not been announced yet.</summary>
    public bool TryAnnounce(string version)
    {
        if (string.Equals(version, _announced, StringComparison.Ordinal))
        {
            return false;
        }

        _announced = version;
        return true;
    }
}
