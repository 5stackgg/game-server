using FiveStack.Utilities;
using Xunit;

public class TacticalTimeoutTrackerTests
{
    [Fact]
    public void ATimeoutStartsWhenItRunsInFreezeTime()
    {
        TacticalTimeoutTracker tracker = new();

        Assert.Equal(
            new TacticalTimeoutChange(Terrorist: true, Started: true),
            tracker.Observe(terroristActive: true, ctActive: false, freezePeriod: true)
        );
        Assert.True(tracker.Running);
    }

    [Fact]
    public void OneCalledMidRoundWaitsForFreezeTime()
    {
        TacticalTimeoutTracker tracker = new();

        Assert.Null(tracker.Observe(terroristActive: false, ctActive: true, freezePeriod: false));
        Assert.Equal(
            new TacticalTimeoutChange(Terrorist: false, Started: true),
            tracker.Observe(terroristActive: false, ctActive: true, freezePeriod: true)
        );
    }

    [Fact]
    public void ItIsReportedOnceAndEndsWhenCs2DropsIt()
    {
        TacticalTimeoutTracker tracker = new();

        tracker.Observe(terroristActive: false, ctActive: true, freezePeriod: true);

        Assert.Null(tracker.Observe(terroristActive: false, ctActive: true, freezePeriod: true));
        Assert.Equal(
            new TacticalTimeoutChange(Terrorist: false, Started: false),
            tracker.Observe(terroristActive: false, ctActive: false, freezePeriod: true)
        );
        Assert.False(tracker.Running);
        Assert.Null(tracker.Observe(terroristActive: false, ctActive: false, freezePeriod: true));
    }

    [Fact]
    public void TheOtherTeamsTimeoutAfterwardsIsItsOwn()
    {
        TacticalTimeoutTracker tracker = new();

        tracker.Observe(terroristActive: true, ctActive: false, freezePeriod: true);

        Assert.Equal(
            new TacticalTimeoutChange(Terrorist: true, Started: false),
            tracker.Observe(terroristActive: false, ctActive: true, freezePeriod: true)
        );
        Assert.Equal(
            new TacticalTimeoutChange(Terrorist: false, Started: true),
            tracker.Observe(terroristActive: false, ctActive: true, freezePeriod: true)
        );
    }

    [Fact]
    public void AMapThatEndsMidTimeoutEndsIt()
    {
        TacticalTimeoutTracker tracker = new();

        Assert.Null(tracker.End());

        tracker.Observe(terroristActive: true, ctActive: false, freezePeriod: true);

        Assert.Equal(new TacticalTimeoutChange(Terrorist: true, Started: false), tracker.End());
        Assert.Null(tracker.End());
    }

    [Fact]
    public void AnUnloadForgetsItWithoutAnEnd()
    {
        TacticalTimeoutTracker tracker = new();

        tracker.Observe(terroristActive: true, ctActive: false, freezePeriod: true);
        tracker.Forget();

        Assert.False(tracker.Running);
        Assert.Null(tracker.End());
        Assert.Null(tracker.Observe(terroristActive: false, ctActive: false, freezePeriod: true));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void TheWatchRunsThroughFreezeTime(bool freezePeriod, bool watching)
    {
        Assert.Equal(watching, new TacticalTimeoutTracker().KeepWatching(freezePeriod));
    }

    [Fact]
    public void ARunningTimeoutKeepsTheWatchPastFreezeTime()
    {
        TacticalTimeoutTracker tracker = new();

        tracker.Observe(terroristActive: true, ctActive: false, freezePeriod: true);

        Assert.True(tracker.KeepWatching(freezePeriod: false));
    }

    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 2)]
    [InlineData(false, true, 2)]
    [InlineData(false, false, 1)]
    public void TheLineupOnTheCallingSideCalledIt(
        bool lineup1Terrorist,
        bool terroristCalled,
        int lineup
    )
    {
        Assert.Equal(lineup, TacticalTimeoutTracker.Lineup(lineup1Terrorist, terroristCalled));
    }
}
