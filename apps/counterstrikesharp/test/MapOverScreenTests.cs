using FiveStack.Entities;
using FiveStack.Utilities;
using Xunit;

public class MapOverScreenTests
{
    private static readonly Guid Kestrel = Guid.NewGuid();
    private static readonly Guid Ironside = Guid.NewGuid();

    private static MatchData Match(int bestOf, bool rated = true, bool knife = true)
    {
        string[] maps = ["de_mirage", "de_ancient", "de_dust2"];

        return new MatchData
        {
            lineup_1_id = Kestrel,
            lineup_2_id = Ironside,
            lineup_1 = new MatchLineUp
            {
                name = "Kestrel",
                lineup_players = [new MatchMember { elo_win = rated ? 24 : null }],
            },
            lineup_2 = new MatchLineUp { name = "Ironside" },
            options = new MatchOptions { best_of = bestOf, knife_round = knife },
            match_maps = maps.Take(bestOf)
                .Select(
                    (name, index) =>
                        new MatchMap
                        {
                            id = Guid.NewGuid(),
                            order = index + 1,
                            map = new Map { name = name },
                            lineup_1_side = "TERRORIST",
                            lineup_2_side = "CT",
                        }
                )
                .ToArray(),
        };
    }

    private static MapOverFacts Facts(
        MatchData match,
        int order,
        Guid? winner,
        int secondsLeft = 112,
        bool onGameNode = true,
        bool given = false,
        bool byOrganizer = false,
        int rounds1 = 13,
        int rounds2 = 7
    )
    {
        return new MapOverFacts(
            match,
            match.match_maps.Single(map => map.order == order),
            winner,
            rounds1,
            rounds2,
            secondsLeft,
            onGameNode,
            given,
            byOrganizer
        );
    }

    private static string[] English(MapOverFacts facts, Guid? lineup)
    {
        return MapOverScreen.Lines(facts, lineup).Select(line => line.English).ToArray();
    }

    [Fact]
    public void ADecidedMatchSaysTheResultAndThatTheyCanLeave()
    {
        MapOverFacts facts = Facts(Match(1), 1, Kestrel);

        Assert.Equal(
            [
                "You won 13–7",
                "You can leave and find your next match.",
                "Rating: waiting for the TV delay, 1:52",
                "Stats and replay: after the demo",
            ],
            English(facts, Kestrel)
        );
        Assert.Equal("You lost 7–13", English(facts, Ironside)[0]);
        Assert.Equal("Kestrel won 13–7", English(facts, null)[0]);
    }

    [Fact]
    public void ASeriesIsCountedInMapsWithTheOneThatJustEnded()
    {
        MatchData match = Match(3);
        match.match_maps[0].winning_lineup_id = Ironside;

        Assert.Equal("You won 2–0", English(Facts(match, 2, Ironside), Ironside)[0]);
        Assert.Equal("You lost 0–2", English(Facts(match, 2, Ironside), Kestrel)[0]);
    }

    [Fact]
    public void ADecidedSeriesHasNoNextMapThoughOneWasVetoed()
    {
        MatchData match = Match(3);
        match.match_maps[0].winning_lineup_id = Kestrel;

        Assert.Null(MapOverScreen.NextMap(match, match.match_maps[1], Kestrel));
        Assert.Equal(3, MapOverScreen.NextMap(match, match.match_maps[1], Ironside)?.order);
    }

    [Fact]
    public void BetweenMapsItCountsDownToTheNextOneOnAGameNode()
    {
        MapOverFacts facts = Facts(Match(3), 1, Kestrel);

        Assert.Equal(
            ["1:52 until Ancient", "You start on T", "Stay connected"],
            English(facts, Kestrel)
        );
        Assert.Equal("You start on CT", English(facts, Ironside)[1]);
        Assert.Equal(["1:52 until Ancient", "Stay connected"], English(facts, null));
    }

    [Fact]
    public void AServerThatSendsItsOwnDemoWaitsForThatToo()
    {
        MatchData match = Match(3);

        Assert.Equal(
            [
                "Ancient is next",
                "TV delay, 1:52, then the Mirage demo uploads",
                "You start on T",
                "Stay connected",
            ],
            English(Facts(match, 1, Kestrel, onGameNode: false), Kestrel)
        );
        Assert.Equal(
            "Waiting for the Mirage demo to upload",
            English(Facts(match, 1, Kestrel, secondsLeft: 0, onGameNode: false), Kestrel)[1]
        );
        Assert.Contains(
            "Rating: waiting for the demo to upload",
            English(Facts(Match(1), 1, Kestrel, secondsLeft: -3, onGameNode: false), Kestrel)
        );
    }

    [Fact]
    public void TheKnifeDecidesTheSideOfTheLastMap()
    {
        MatchData knife = Match(3);
        knife.match_maps[0].winning_lineup_id = Ironside;
        MatchData picked = Match(3, knife: false);
        picked.match_maps[0].winning_lineup_id = Ironside;

        Assert.DoesNotContain("You start on T", English(Facts(knife, 2, Kestrel), Kestrel));
        Assert.Contains("You start on T", English(Facts(picked, 2, Kestrel), Kestrel));
    }

    // The picked winner can be the team behind, so no score is said.
    [Fact]
    public void AnOrganizersResultIsSaidAsTheyGaveIt()
    {
        MapOverFacts facts = Facts(
            Match(3),
            1,
            Ironside,
            given: true,
            byOrganizer: true
        );

        Assert.Equal(
            [
                "Ironside won",
                "An organizer ended the match.",
                "You can leave and find your next match.",
                "Your rating is on the match page",
                "Stats and replay: after the demo",
            ],
            English(facts, Kestrel)
        );
        Assert.Equal(
            "The match is a tie",
            English(facts with { Winner = null }, Kestrel)[0]
        );
    }

    [Fact]
    public void ALevelScoreIsATie()
    {
        Assert.Equal(
            "The match is a tie",
            English(Facts(Match(1), 1, null, rounds1: 12, rounds2: 12), Kestrel)[0]
        );
    }

    [Fact]
    public void NoRatingIsPromisedOnAnUnratedMatch()
    {
        Assert.DoesNotContain(
            English(Facts(Match(1, rated: false), 1, Kestrel), Kestrel),
            line => line.Contains("ating")
        );
    }

    [Theory]
    [InlineData("de_dust2", "Dust2")]
    [InlineData("rush_001", "Rush 001")]
    [InlineData("workshop", "Workshop")]
    public void AMapIsNamedWithoutItsPrefix(string map, string name)
    {
        Assert.Equal(name, MapOverScreen.MapName(map));
    }
}
