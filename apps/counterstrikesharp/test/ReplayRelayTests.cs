using FiveStack.Entities;
using FiveStack.Utilities;
using Xunit;

public class ReplayRelayTests
{
    private static readonly Guid MatchId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private const string RelayUrl = "https://relay.example";

    private static readonly string[] Instance1 =
    [
        "tv_password1",
        "tv_delay1",
        "tv_broadcast_url1",
        "tv_broadcast_origin_auth1",
        "tv_broadcast1",
    ];

    private static MatchData Match(bool usePlaycast, bool replayRelay)
    {
        return new MatchData
        {
            id = MatchId,
            password = "connectme",
            options = new MatchOptions { use_playcast = usePlaycast, replay_relay = replayRelay },
        };
    }

    private static Func<string, bool> Has(params string[] names)
    {
        return name => names.Contains(name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACameraStartsTheRelayOnPlaycastAndGotvMatches(bool usePlaycast)
    {
        MatchData match = Match(usePlaycast, replayRelay: true);

        Assert.True(ReplayRelay.Wanted(match));
        Assert.Equal(
            new ReplayRelayPlan(Lock: true, Start: true, Stop: false, Warning: null),
            ReplayRelay.Plan(ReplayRelay.Wanted(match), RelayUrl, Has(Instance1))
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WithoutACameraItStaysOff(bool usePlaycast)
    {
        Assert.False(ReplayRelay.Wanted(Match(usePlaycast, replayRelay: false)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void WithoutARelayUrlThereIsNoUndelayedBroadcast(string? relayUrl)
    {
        Assert.Equal(
            new ReplayRelayPlan(
                Lock: true,
                Start: false,
                Stop: true,
                Warning: "Replay relay off: there is no relay URL"
            ),
            ReplayRelay.Plan(true, relayUrl, Has(Instance1))
        );
    }

    [Fact]
    public void AnOldMatchPayloadLeavesItOff()
    {
        Assert.False(new MatchOptions().replay_relay);
    }

    [Theory]
    [InlineData(RelayUrl)]
    [InlineData(null)]
    public void InstanceOneIsLockedWhenTheRelayIsOff(string? relayUrl)
    {
        Assert.Equal(
            new ReplayRelayPlan(Lock: true, Start: false, Stop: true, Warning: null),
            ReplayRelay.Plan(false, relayUrl, Has(Instance1))
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WithoutAPasswordThereIsNoUndelayedBroadcast(bool wanted)
    {
        ReplayRelayPlan plan = ReplayRelay.Plan(wanted, RelayUrl, name => name != "tv_password1");

        Assert.False(plan.Lock);
        Assert.False(plan.Start);
        Assert.True(plan.Stop);
        Assert.Equal("Replay relay off: this CS2 has no tv_password1", plan.Warning);
    }

    [Fact]
    public void EveryMissingConVarIsNamedOnce()
    {
        ReplayRelayPlan plan = ReplayRelay.Plan(
            true,
            RelayUrl,
            Has("tv_password1", "tv_broadcast1")
        );

        Assert.True(plan.Lock);
        Assert.False(plan.Start);
        Assert.True(plan.Stop);
        Assert.Equal(
            "Replay relay off: this CS2 has no tv_delay1, tv_broadcast_url1, tv_broadcast_origin_auth1",
            plan.Warning
        );
    }

    [Fact]
    public void TheOffPathNeedsNoMatch()
    {
        Assert.False(ReplayRelay.Wanted(null));
        Assert.True(ReplayRelay.Plan(ReplayRelay.Wanted(null), null, Has(Instance1)).Stop);
    }

    [Fact]
    public void ACs2WithoutTheSecondInstanceHasNothingToStop()
    {
        Assert.False(ReplayRelay.Plan(false, null, Has()).Stop);
    }

    [Fact]
    public void TheNextFrameSeesARelayTurnedOffMeanwhile()
    {
        MatchData match = Match(usePlaycast: false, replayRelay: true);

        Assert.True(ReplayRelay.Wanted(match));

        match.options.replay_relay = false;

        Assert.False(ReplayRelay.Wanted(match));
    }

    [Fact]
    public void TheRelayIsThisMatchsReplayPath()
    {
        Assert.Equal($"https://relay.example/{MatchId}-replay", ReplayRelay.Url(RelayUrl, MatchId));
        Assert.Equal(
            $"{MatchId}:connectme",
            ReplayRelay.OriginAuth(Match(usePlaycast: true, replayRelay: true))
        );
        Assert.Equal("tv_broadcast1 1", ReplayRelay.StartCommand);
        Assert.Equal("tv_broadcast1 0", ReplayRelay.StopCommand);
    }

    [Fact]
    public void ThePasswordIsRandomEachTime()
    {
        string first = ReplayRelay.NewPassword("connectme");
        string second = ReplayRelay.NewPassword("connectme");

        Assert.Matches("^[0-9a-f]{32}$", first);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void ThePasswordIsNeverTheMatchPassword()
    {
        Queue<string> draws = new(new[] { "connectme", "connectme", "f00d" });

        Assert.Equal("f00d", ReplayRelay.NewPassword("connectme", draws.Dequeue));
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData(" 0 ", false)]
    [InlineData("false", false)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TvOneReadsAsOnOffOrUnknown(string? value, bool? on)
    {
        Assert.Equal(on, ReplayRelay.On(value));
    }

    [Fact]
    public void ATvOneThatIsOffSaysHowToTurnItOn()
    {
        Assert.Equal(
            "Replay relay will not start: tv_enable1 is 0, so CSTV instance 1 is not running. The server needs -addhltv1 +tv_enable1 1 at launch",
            ReplayRelay.InstanceOff(false)
        );
        Assert.Null(ReplayRelay.InstanceOff(true));
        Assert.Null(ReplayRelay.InstanceOff(null));
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData(" 0 ", false)]
    [InlineData("", null)]
    [InlineData("on", null)]
    [InlineData(null, null)]
    public void TheCommandTakesZeroOrOne(string? arg, bool? enabled)
    {
        Assert.Equal(enabled, ReplayRelay.Toggle(arg));
    }
}
