using System.Text.Json;
using FiveStack.Enums;
using FiveStack.Utilities;
using Xunit;

// The api reads the replay off the top of the event's data, and only on Warmup.
// Anything else goes out exactly as it did before the marker.
public class MatchEventPayloadsTests
{
    private static readonly Guid Map = Guid.NewGuid();

    private static readonly DateTime At = new(2026, 11, 12, 12, 0, 0, DateTimeKind.Utc);

    private static JsonElement Sent(Dictionary<string, object> data)
    {
        return JsonDocument.Parse(JsonSerializer.Serialize(data)).RootElement;
    }

    [Fact]
    public void AReplayWarmupSaysSo()
    {
        JsonElement sent = Sent(
            MatchEventPayloads.MapStatus(eMapStatus.Warmup, null, At, Map, replay: true)
        );

        Assert.Equal("Warmup", sent.GetProperty("status").GetString());
        Assert.True(sent.GetProperty("replay").GetBoolean());
        Assert.Equal(Map.ToString(), sent.GetProperty("match_map_id").GetString());
    }

    [Theory]
    [InlineData(eMapStatus.Warmup, false)]
    [InlineData(eMapStatus.Live, false)]
    [InlineData(eMapStatus.Live, true)]
    [InlineData(eMapStatus.Paused, true)]
    public void AnyOtherStatusGoesOutAsBefore(eMapStatus status, bool replay)
    {
        Dictionary<string, object> data = MatchEventPayloads.MapStatus(
            status,
            null,
            At,
            Map,
            replay
        );

        Assert.Equal(
            new[] { "status", "winning_lineup_id", "time", "match_map_id" },
            data.Keys.ToArray()
        );
    }

    [Theory]
    [InlineData(ePauseReason.Break, "Break")]
    [InlineData(ePauseReason.Tech, "Tech")]
    public void APauseSaysWhy(ePauseReason reason, string sent)
    {
        Assert.Equal(
            sent,
            Sent(MatchEventPayloads.MapStatus(eMapStatus.Paused, null, At, Map, pauseReason: reason))
                .GetProperty("pause_reason")
                .GetString()
        );
    }

    [Theory]
    [InlineData(eMapStatus.Live)]
    [InlineData(eMapStatus.Overtime)]
    public void OnlyAPauseSaysWhy(eMapStatus status)
    {
        Assert.Equal(
            new[] { "status", "winning_lineup_id", "time", "match_map_id" },
            MatchEventPayloads
                .MapStatus(status, null, At, Map, pauseReason: ePauseReason.Break)
                .Keys.ToArray()
        );
    }

    // An api that predates the mark would alert on it, so it is only sent to one
    // that keeps reasons.
    [Fact]
    public void APauseThatTookOverAnotherSaysSo()
    {
        Assert.True(
            Sent(
                    MatchEventPayloads.MapStatus(
                        eMapStatus.Paused,
                        null,
                        At,
                        Map,
                        pauseReason: ePauseReason.Tech,
                        takenOver: true
                    )
                )
                .GetProperty("pause_taken_over")
                .GetBoolean()
        );
    }

    [Theory]
    [InlineData(eMapStatus.Paused, false)]
    [InlineData(eMapStatus.Live, true)]
    public void NothingElseTookAPauseOver(eMapStatus status, bool takenOver)
    {
        Assert.DoesNotContain(
            "pause_taken_over",
            MatchEventPayloads
                .MapStatus(
                    status,
                    null,
                    At,
                    Map,
                    pauseReason: ePauseReason.Tech,
                    takenOver: takenOver
                )
                .Keys
        );
    }

    [Fact]
    public void AStatusWithNoActiveMapNamesNone()
    {
        Assert.DoesNotContain(
            "match_map_id",
            MatchEventPayloads.MapStatus(eMapStatus.Warmup, null, At, null).Keys
        );
    }

    [Fact]
    public void AReplayResetSaysSo()
    {
        JsonElement sent = Sent(MatchEventPayloads.RestoreRound(0, Map, replay: true));

        Assert.Equal(0, sent.GetProperty("round").GetInt32());
        Assert.Equal(Map.ToString(), sent.GetProperty("match_map_id").GetString());
        Assert.True(sent.GetProperty("replay").GetBoolean());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void AnOrdinaryResetGoesOutAsBefore(int round)
    {
        Assert.Equal(
            new[] { "round", "match_map_id" },
            MatchEventPayloads.RestoreRound(round, Map).Keys.ToArray()
        );
    }

    [Fact]
    public void ARoundGoingLiveSaysWhenAndOnWhichTick()
    {
        JsonElement sent = Sent(MatchEventPayloads.RoundLive(At, Map, 7, 40960));

        Assert.Equal(
            new[] { "time", "match_map_id", "round", "tick" },
            sent.EnumerateObject().Select(property => property.Name).ToArray()
        );
        Assert.Equal(Map.ToString(), sent.GetProperty("match_map_id").GetString());
        Assert.Equal(7, sent.GetProperty("round").GetInt32());
        Assert.Equal(40960, sent.GetProperty("tick").GetInt32());
    }

    [Fact]
    public void ATimeoutStartSaysWhoCalledItAndForHowLong()
    {
        JsonElement sent = Sent(MatchEventPayloads.TimeoutStarted(At, Map, 9, 2, 31));

        Assert.Equal(
            new[] { "time", "match_map_id", "round", "lineup", "state", "seconds" },
            sent.EnumerateObject().Select(property => property.Name).ToArray()
        );
        Assert.Equal(9, sent.GetProperty("round").GetInt32());
        Assert.Equal(2, sent.GetProperty("lineup").GetInt32());
        Assert.Equal("start", sent.GetProperty("state").GetString());
        Assert.Equal(31, sent.GetProperty("seconds").GetInt32());
    }

    [Fact]
    public void ATimeoutEndHasNoLength()
    {
        JsonElement sent = Sent(MatchEventPayloads.TimeoutEnded(At, Map, 9, 1));

        Assert.Equal(1, sent.GetProperty("lineup").GetInt32());
        Assert.Equal("end", sent.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, sent.GetProperty("seconds").ValueKind);
    }

    [Fact]
    public void ARoundEndSaysWhenTheNextRoundCanGoLiveAtTheSoonest()
    {
        JsonElement sent = Sent(MatchEventPayloads.RoundEnd(At, Map, 7, 90_000, 7, 20));

        Assert.Equal(Map.ToString(), sent.GetProperty("match_map_id").GetString());
        Assert.Equal(7, sent.GetProperty("round").GetInt32());
        Assert.Equal(90_000, sent.GetProperty("tick").GetInt32());
        Assert.Equal(27_000, sent.GetProperty("next_live_ms").GetInt32());
        Assert.Equal(
            7_500,
            Sent(MatchEventPayloads.RoundEnd(At, Map, 7, 90_000, 2.5, 5))
                .GetProperty("next_live_ms")
                .GetInt32()
        );
    }

    [Theory]
    [InlineData(null, 20.0)]
    [InlineData(7.0, null)]
    public void ARoundEndLeavesTheNextLiveOutWithoutBothSettings(double? delay, double? freeze)
    {
        Assert.False(
            MatchEventPayloads.RoundEnd(At, Map, 7, 90_000, delay, freeze).ContainsKey("next_live_ms")
        );
    }

    [Theory]
    [InlineData("7", 7.0)]
    [InlineData("7.5", 7.5)]
    [InlineData("0", 0.0)]
    public void ASettingIsReadAsSeconds(string value, double seconds)
    {
        Assert.Equal(seconds, MatchEventPayloads.Seconds(value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("seven")]
    [InlineData("-1")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void ASettingThatIsNotSecondsIsNone(string? value)
    {
        Assert.Null(MatchEventPayloads.Seconds(value));
    }
}
