using PrivateNetRouting.Core.Updater;

namespace PrivateNetRouting.Tests;

/// <summary>When the background Claude update check is repeated, and when its balloon is.</summary>
public class UpdateRecheckTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly ManualTime _time = new();

    [Fact]
    public void AFullyUpChainIsCheckedOnceADay()
    {
        var recheck = new UpdateRecheck(_time);

        Assert.True(recheck.TryClaim(chainFullyUp: true, blocked: false));
        _time.Now += TimeSpan.FromHours(23);
        Assert.False(recheck.TryClaim(chainFullyUp: true, blocked: false));
        _time.Now += TimeSpan.FromHours(1);
        Assert.True(recheck.TryClaim(chainFullyUp: true, blocked: false));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void ADownChainOrABlockedCallerClaimsNothing(bool chainFullyUp, bool blocked)
    {
        var recheck = new UpdateRecheck(_time);

        Assert.False(recheck.TryClaim(chainFullyUp, blocked));
        Assert.True(recheck.TryClaim(chainFullyUp: true, blocked: false)); // the day was not used up
    }

    [Fact]
    public void TheSameVersionIsAnnouncedOnce()
    {
        var recheck = new UpdateRecheck(_time);

        Assert.True(recheck.TryAnnounce("1.2.0"));
        Assert.False(recheck.TryAnnounce("1.2.0"));
        Assert.True(recheck.TryAnnounce("1.3.0"));
    }
}
