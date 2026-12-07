using FiveStack.Entities;
using FiveStack.Utilities;
using Xunit;

// The second CSTV instance has no delay, so it only runs for a replay camera on a
// playcast match, takes no direct spectators, and stays off on a CS2 without it.
public class ReplayRelayTests
{
    private const string RelayUrl = "https://relay.example";

    private static readonly Guid MatchId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private static ReplayRelay For(bool usePlaycast, bool replayRelay)
    {
        return ReplayRelay.For(
            new MatchData
            {
                id = MatchId,
                password = "connectme",
                options = new MatchOptions
                {
                    use_playcast = usePlaycast,
                    replay_relay = replayRelay,
                },
            },
            RelayUrl
        );
    }

    [Fact]
    public void ACameraOnAPlaycastMatchGetsTheUndelayedBroadcast()
    {
        ReplayRelay relay = For(usePlaycast: true, replayRelay: true);

        Assert.True(relay.Broadcast);
        Assert.Equal($"{RelayUrl}/{MatchId}-replay", relay.Url);
        Assert.Equal($"{MatchId}:connectme", relay.OriginAuth);
        Assert.Equal("tv_broadcast1 1", relay.BroadcastCommand);
        Assert.Equal(
            new[]
            {
                "tv_maxclients1",
                "tv_delay1",
                "tv_broadcast_url1",
                "tv_broadcast_origin_auth1",
                "tv_broadcast1",
            },
            relay.ConVars
        );
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void AnythingElseTurnsItOff(bool usePlaycast, bool replayRelay)
    {
        ReplayRelay relay = For(usePlaycast, replayRelay);

        Assert.False(relay.Broadcast);
        Assert.Equal("tv_broadcast1 0", relay.BroadcastCommand);
        Assert.Equal(new[] { "tv_broadcast1" }, relay.ConVars);
    }

    [Fact]
    public void AnOldMatchPayloadLeavesItOff()
    {
        Assert.False(new MatchOptions().replay_relay);
    }

    [Fact]
    public void EveryMissingConVarIsNamed()
    {
        List<string> missing = For(usePlaycast: true, replayRelay: true)
            .Missing(name => name == "tv_maxclients1" || name == "tv_broadcast1");

        Assert.Equal(
            new[] { "tv_delay1", "tv_broadcast_url1", "tv_broadcast_origin_auth1" },
            missing
        );
        Assert.Contains(
            "tv_delay1, tv_broadcast_url1, tv_broadcast_origin_auth1",
            ReplayRelay.MissingWarning(missing)
        );
    }

    [Fact]
    public void NothingIsMissingOnACs2ThatHasTheSecondInstance()
    {
        Assert.Empty(For(usePlaycast: true, replayRelay: true).Missing(_ => true));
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
