using FiveStack.Utilities;
using Xunit;

public class MapChangeGuardTests
{
    private const string Workshop = "host_workshop_map 3070284539";
    private const string Inferno = "changelevel \"de_inferno\"";

    private static readonly DateTime Sent = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void TheSameChangeIsNotSentAgainWhileItLoads()
    {
        MapChangeGuard guard = new();

        Assert.True(guard.TryBegin(Workshop, Sent));
        Assert.False(guard.TryBegin(Workshop, Sent.AddSeconds(1)));
        Assert.False(guard.TryBegin(Workshop, Sent + MapChangeGuard.Hold - TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void AnotherMapIsSentAtOnce()
    {
        MapChangeGuard guard = new();
        guard.TryBegin(Workshop, Sent);

        Assert.True(guard.TryBegin(Inferno, Sent.AddSeconds(1)));
        Assert.False(guard.TryBegin(Inferno, Sent.AddSeconds(2)));
    }

    [Fact]
    public void AMapLoadEndsTheChange()
    {
        MapChangeGuard guard = new();
        guard.TryBegin(Workshop, Sent);

        guard.Loaded();

        Assert.True(guard.TryBegin(Workshop, Sent.AddSeconds(1)));
    }

    [Fact]
    public void AChangeThatNeverLoadsIsSentAgainAfterTheHold()
    {
        MapChangeGuard guard = new();
        guard.TryBegin(Workshop, Sent);

        Assert.True(guard.TryBegin(Workshop, Sent + MapChangeGuard.Hold));
        Assert.False(guard.TryBegin(Workshop, Sent + MapChangeGuard.Hold + TimeSpan.FromSeconds(1)));
    }
}
