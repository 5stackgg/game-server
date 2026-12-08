using FiveStack.Entities;
using FiveStack.Utilities;
using Xunit;

public class MapChangeKeyTests
{
    private static readonly Map Workshop = new() { name = "de_cache", workshop_map_id = "3437809122" };
    private static readonly Map Stock = new() { name = "de_inferno" };
    private static readonly string[] Competitive = ["game_type 0", "game_mode 1"];
    private static readonly string[] Wingman = ["game_type 0", "game_mode 2"];
    private static readonly DateTime Sent = new(2026, 12, 8, 20, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AWorkshopMapIsStillLoadingOnceItsDownloadLands()
    {
        MapChangeGuard guard = new();

        Assert.True(guard.TryBegin(MapLoadUtility.ChangeKey(Workshop, Competitive), Sent));
        Assert.False(guard.TryBegin(MapLoadUtility.ChangeKey(Workshop, Competitive), Sent.AddSeconds(40)));
    }

    [Fact]
    public void TheSameMapInAnotherModeIsAnotherChange()
    {
        MapChangeGuard guard = new();

        Assert.True(guard.TryBegin(MapLoadUtility.ChangeKey(Stock, Competitive), Sent));
        Assert.True(guard.TryBegin(MapLoadUtility.ChangeKey(Stock, Wingman), Sent.AddSeconds(5)));
    }

    [Fact]
    public void TheSameMapInTheSameModeIsHeld()
    {
        MapChangeGuard guard = new();

        Assert.True(guard.TryBegin(MapLoadUtility.ChangeKey(Stock, Competitive), Sent));
        Assert.False(guard.TryBegin(MapLoadUtility.ChangeKey(Stock, Competitive), Sent.AddSeconds(5)));
    }

    [Fact]
    public void AnotherMapIsAnotherChange()
    {
        MapChangeGuard guard = new();

        Assert.True(guard.TryBegin(MapLoadUtility.ChangeKey(Stock, Competitive), Sent));
        Assert.True(guard.TryBegin(MapLoadUtility.ChangeKey(Workshop, Competitive), Sent.AddSeconds(5)));
    }
}
