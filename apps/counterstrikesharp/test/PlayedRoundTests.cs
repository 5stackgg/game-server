using System.Runtime.CompilerServices;
using FiveStack.Utilities;
using Xunit;

public class PlayedRoundTests
{
    [Theory]
    [InlineData(0, false, 1)]
    [InlineData(4, false, 5)]
    [InlineData(5, true, 5)]
    [InlineData(0, true, 1)]
    public void AnEventAfterTheRoundEndsStaysInThatRound(int played, bool over, int round)
    {
        Assert.Equal(round, RoundUtility.Played(played, over));
    }

    // Sending an event needs the engine, so this reads the plugin.
    [Theory]
    [InlineData("Bomb.cs")]
    [InlineData("PlayerDamage.cs")]
    [InlineData("PlayerKills.cs")]
    [InlineData("PlayerUtility.cs")]
    public void EveryPlayerEventCarriesTheRoundItWasPlayedIn(string file)
    {
        string source = File.ReadAllText(Path.Combine(EventsDir(), file));

        Assert.Contains("GetPlayedRound()", source);
        Assert.DoesNotContain("GetCurrentRound()", source);
    }

    private static string EventsDir([CallerFilePath] string testFile = "")
    {
        return Path.GetFullPath(
            Path.Combine(Path.GetDirectoryName(testFile)!, "..", "src", "FiveStack.Events")
        );
    }
}
