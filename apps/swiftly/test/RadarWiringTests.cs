using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

public class RadarWiringTests
{
    private static string SourceDir([CallerFilePath] string testFile = "")
    {
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFile)!, "..", "src"));
    }

    private static string Code(params string[] path)
    {
        return Regex.Replace(
            File.ReadAllText(Path.Combine(new[] { SourceDir() }.Concat(path).ToArray())),
            @"//[^\n]*",
            ""
        );
    }

    [Fact]
    public void EveryRoundStartsWithNoBombAndNoKills()
    {
        Assert.Contains("_radarFeed.RoundStarted();", Code("FiveStack.Events", "RoundStart.cs"));
    }

    [Fact]
    public void TheBombEventsReachTheRadar()
    {
        string bomb = Code("FiveStack.Events", "Bomb.cs");

        Assert.Contains("_radarFeed.BombPlanted(planter);", bomb);
        Assert.Contains("_radarFeed.BombDefused();", bomb);
        Assert.Contains("_radarFeed.BombExploded();", bomb);
    }

    [Fact]
    public void KnifeRoundKillsReachTheRadarToo()
    {
        string kills = Code("FiveStack.Events", "PlayerKills.cs");
        int recorded = kills.IndexOf("_radarFeed.RecordKill(", StringComparison.Ordinal);
        int inPlay = kills.IndexOf("if (!match.IsInPlay())", StringComparison.Ordinal);

        Assert.True(recorded >= 0, "the kill never reaches the radar");
        Assert.True(recorded < inPlay, "only live kills reach the radar");
    }

    [Fact]
    public void FramesNeverWaitForAnAck()
    {
        string events = Code("FiveStack.Services", "MatchEvents.cs");

        Assert.Contains("FullMode = BoundedChannelFullMode.DropOldest", events);
        Assert.DoesNotContain("_pendingMessages[", Regex.Match(events, @"public void PublishRadarFrame[\s\S]*?\n    }\n").Value);
    }
}
