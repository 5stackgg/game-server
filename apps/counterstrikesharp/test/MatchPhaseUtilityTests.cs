using FiveStack.Enums;
using FiveStack.Utilities;
using Xunit;

// A phase is what a timer or a vote belongs to: Paused is still play, and
// WaitingForTV is already the end of the map.
public class MatchPhaseUtilityTests
{
    [Theory]
    [InlineData(eMapStatus.Scheduled, eMatchPhase.Warmup)]
    [InlineData(eMapStatus.Warmup, eMatchPhase.Warmup)]
    [InlineData(eMapStatus.Knife, eMatchPhase.Knife)]
    [InlineData(eMapStatus.Live, eMatchPhase.InPlay)]
    [InlineData(eMapStatus.Overtime, eMatchPhase.InPlay)]
    [InlineData(eMapStatus.Paused, eMatchPhase.InPlay)]
    [InlineData(eMapStatus.WaitingForTV, eMatchPhase.Over)]
    [InlineData(eMapStatus.UploadingDemo, eMatchPhase.Over)]
    [InlineData(eMapStatus.Finished, eMatchPhase.Over)]
    [InlineData(eMapStatus.Surrendered, eMatchPhase.Over)]
    [InlineData(eMapStatus.Unknown, eMatchPhase.None)]
    public void Every_Status_Belongs_To_One_Phase(eMapStatus status, eMatchPhase phase)
    {
        Assert.Equal(phase, MatchPhaseUtility.PhaseOf(status));
    }

    [Fact]
    public void Only_Unknown_Has_No_Phase()
    {
        Assert.Equal(
            new[] { eMapStatus.Unknown },
            Enum.GetValues<eMapStatus>()
                .Where(status => MatchPhaseUtility.PhaseOf(status) == eMatchPhase.None)
                .ToArray()
        );
    }

    [Theory]
    [InlineData(eMapStatus.WaitingForTV, eMapStatus.Paused)]
    [InlineData(eMapStatus.WaitingForTV, eMapStatus.Live)]
    [InlineData(eMapStatus.WaitingForTV, eMapStatus.Warmup)]
    [InlineData(eMapStatus.Finished, eMapStatus.Knife)]
    [InlineData(eMapStatus.UploadingDemo, eMapStatus.Overtime)]
    [InlineData(eMapStatus.Surrendered, eMapStatus.Scheduled)]
    [InlineData(eMapStatus.WaitingForTV, eMapStatus.Surrendered)]
    [InlineData(eMapStatus.UploadingDemo, eMapStatus.Surrendered)]
    [InlineData(eMapStatus.Finished, eMapStatus.Surrendered)]
    public void A_Map_That_Is_Over_Is_Never_Played_Again_Or_Surrendered(
        eMapStatus current,
        eMapStatus next
    )
    {
        Assert.True(MatchPhaseUtility.Reopens(current, next));
    }

    [Theory]
    [InlineData(eMapStatus.WaitingForTV, eMapStatus.UploadingDemo)]
    [InlineData(eMapStatus.WaitingForTV, eMapStatus.Finished)]
    [InlineData(eMapStatus.Surrendered, eMapStatus.WaitingForTV)]
    [InlineData(eMapStatus.Live, eMapStatus.Surrendered)]
    [InlineData(eMapStatus.Paused, eMapStatus.Surrendered)]
    [InlineData(eMapStatus.Finished, eMapStatus.Unknown)]
    [InlineData(eMapStatus.Live, eMapStatus.WaitingForTV)]
    [InlineData(eMapStatus.Paused, eMapStatus.Live)]
    [InlineData(eMapStatus.Unknown, eMapStatus.Paused)]
    [InlineData(eMapStatus.Knife, eMapStatus.Warmup)]
    public void Every_Other_Move_Is_Allowed(eMapStatus current, eMapStatus next)
    {
        Assert.False(MatchPhaseUtility.Reopens(current, next));
    }

    [Fact]
    public void A_Server_That_Starts_With_The_Map_Waiting_For_TV_Starts_Into_The_Wait()
    {
        Assert.True(
            MatchPhaseUtility.StartsIntoTvWait(eMapStatus.Unknown, eMapStatus.WaitingForTV)
        );
    }

    [Theory]
    [InlineData(eMapStatus.WaitingForTV, eMapStatus.WaitingForTV)]
    [InlineData(eMapStatus.Live, eMapStatus.WaitingForTV)]
    [InlineData(eMapStatus.Unknown, eMapStatus.Live)]
    [InlineData(eMapStatus.Unknown, eMapStatus.UploadingDemo)]
    [InlineData(eMapStatus.Unknown, eMapStatus.Finished)]
    public void Anything_Else_Does_Not(eMapStatus known, eMapStatus reported)
    {
        Assert.False(MatchPhaseUtility.StartsIntoTvWait(known, reported));
    }

    // A panel match server is a game node; with tv_delay 0 the map used to restart
    // a second after game over, before the win panel, and stuck at 12-11.
    [Theory]
    [InlineData(0, true, 30)]
    [InlineData(115, true, 145)]
    [InlineData(0, false, 300)]
    [InlineData(115, false, 415)]
    [InlineData(-5, true, 30)]
    public void Cs2_Restarts_The_Map_Only_After_The_Plugin_Has_Ended_It(
        int tvDelay,
        bool onGameNode,
        int restartDelay
    )
    {
        Assert.Equal(restartDelay, MatchPhaseUtility.MatchRestartDelay(tvDelay, onGameNode));
    }

    // CS2's own phases: 4 is halftime, 5 the end of the match.
    [Theory]
    [InlineData(5, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(null, false)]
    public void Only_The_Last_Phase_Means_CS2_Has_Ended_The_Match(int? gamePhase, bool over)
    {
        Assert.Equal(over, MatchPhaseUtility.MatchOver(gamePhase));
    }

    [Theory]
    [InlineData(eMapStatus.Knife, true)]
    [InlineData(eMapStatus.Live, true)]
    [InlineData(eMapStatus.Overtime, true)]
    [InlineData(eMapStatus.Paused, true)]
    [InlineData(eMapStatus.Warmup, false)]
    [InlineData(eMapStatus.WaitingForTV, false)]
    [InlineData(eMapStatus.Finished, false)]
    [InlineData(eMapStatus.Surrendered, false)]
    public void Only_A_Map_Being_Played_Is_Cut_Short(eMapStatus status, bool cutShort)
    {
        Assert.Equal(cutShort, MatchPhaseUtility.CanBeCutShort(status));
    }
}
