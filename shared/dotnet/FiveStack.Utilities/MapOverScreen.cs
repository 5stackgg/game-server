using System.Globalization;
using FiveStack.Entities;

namespace FiveStack.Utilities;

// `Given`: the match went to the winner whatever the score, from a surrender or
// from an organizer. `SecondsLeft` is of the TV delay: at 0 a server that sends
// its own demo is uploading it.
public record MapOverFacts(
    MatchData Match,
    MatchMap Map,
    Guid? Winner,
    int Lineup1Rounds,
    int Lineup2Rounds,
    int SecondsLeft,
    bool OnGameNode,
    bool Given = false,
    bool ByOrganizer = false
);

// What a player still on the server reads once a map is over: the result and
// what their rating waits for, or the next map and when it starts.
public static class MapOverScreen
{
    // match_maps holds every vetoed map, including ones a decided series will
    // never play, and this map's winner is not on it yet.
    public static MatchMap? NextMap(MatchData match, MatchMap map, Guid? winner)
    {
        int mapsToWin = (match.options.best_of / 2) + 1;

        if (
            Wins(match, map, winner, match.lineup_1_id) >= mapsToWin
            || Wins(match, map, winner, match.lineup_2_id) >= mapsToWin
        )
        {
            return null;
        }

        return match.match_maps.FirstOrDefault(next => next.order == map.order + 1);
    }

    public static List<PlayerLine> Lines(MapOverFacts facts, Guid? lineup)
    {
        MatchMap? next = facts.Given
            ? null
            : NextMap(facts.Match, facts.Map, facts.Winner);

        return next == null ? MatchOver(facts, lineup) : UpNext(facts, next, lineup);
    }

    private static List<PlayerLine> MatchOver(MapOverFacts facts, Guid? lineup)
    {
        List<PlayerLine> lines = [Result(facts, lineup)];

        if (facts.ByOrganizer)
        {
            lines.Add(Line("match.over.organizer", "An organizer ended the match."));
        }

        lines.Add(Line("match.over.leave", "You can leave and find your next match."));

        if (Rated(facts.Match))
        {
            lines.Add(Rating(facts));
        }

        lines.Add(Line("match.over.stats", "Stats and replay: after the demo"));

        return lines;
    }

    private static PlayerLine Result(MapOverFacts facts, Guid? lineup)
    {
        MatchData match = facts.Match;
        bool series = match.options.best_of > 1;
        int wins1 = series
            ? Wins(match, facts.Map, facts.Winner, match.lineup_1_id)
            : facts.Lineup1Rounds;
        int wins2 = series
            ? Wins(match, facts.Map, facts.Winner, match.lineup_2_id)
            : facts.Lineup2Rounds;

        if (facts.Given ? facts.Winner == null : wins1 == wins2)
        {
            return Line("match.over.tie", "The match is a tie");
        }

        bool lineup1Won = facts.Given ? facts.Winner == match.lineup_1_id : wins1 > wins2;
        string winner = lineup1Won ? match.lineup_1.name : match.lineup_2.name;

        if (facts.Given)
        {
            return Line("match.over.given", "{0} won", winner);
        }

        if (lineup == match.lineup_1_id || lineup == match.lineup_2_id)
        {
            bool mine1 = lineup == match.lineup_1_id;
            string own = mine1 ? $"{wins1}–{wins2}" : $"{wins2}–{wins1}";

            return mine1 == lineup1Won
                ? Line("match.over.won", "You won {0}", own)
                : Line("match.over.lost", "You lost {0}", own);
        }

        return Line(
            "match.over.winner",
            "{0} won {1}",
            winner,
            lineup1Won ? $"{wins1}–{wins2}" : $"{wins2}–{wins1}"
        );
    }

    // A result an organizer gave is rated as soon as it is given.
    private static PlayerLine Rating(MapOverFacts facts)
    {
        if (facts.ByOrganizer)
        {
            return Line("match.over.rating_ready", "Your rating is on the match page");
        }

        return facts.SecondsLeft > 0 || facts.OnGameNode
            ? Line(
                "match.over.rating_tv",
                "Rating: waiting for the TV delay, {0}",
                Clock(facts.SecondsLeft)
            )
            : Line("match.over.rating_upload", "Rating: waiting for the demo to upload");
    }

    private static List<PlayerLine> UpNext(MapOverFacts facts, MatchMap next, Guid? lineup)
    {
        string nextName = MapName(next.map.name);
        string name = MapName(facts.Map.map.name);
        List<PlayerLine> lines = [];

        if (facts.OnGameNode)
        {
            lines.Add(
                Line("match.next.until", "{0} until {1}", Clock(facts.SecondsLeft), nextName)
            );
        }
        else
        {
            lines.Add(Line("match.next.map", "{0} is next", nextName));
            lines.Add(
                facts.SecondsLeft > 0
                    ? Line(
                        "match.next.tv_upload",
                        "TV delay, {0}, then the {1} demo uploads",
                        Clock(facts.SecondsLeft),
                        name
                    )
                    : Line("match.next.upload", "Waiting for the {0} demo to upload", name)
            );
        }

        string? side = StartingSide(facts.Match, next, lineup);
        if (side != null)
        {
            lines.Add(Line("match.next.side", "You start on {0}", side));
        }

        lines.Add(Line("match.next.stay", "Stay connected"));

        return lines;
    }

    private static string? StartingSide(MatchData match, MatchMap next, Guid? lineup)
    {
        if (match.options.KnifeRoundEnabled() && next.order == match.options.best_of)
        {
            return null;
        }

        string side =
            lineup == match.lineup_1_id ? next.lineup_1_side
            : lineup == match.lineup_2_id ? next.lineup_2_side
            : "";

        return side switch
        {
            "CT" => "CT",
            "TERRORIST" => "T",
            _ => null,
        };
    }

    // The api sends what a win is worth only on a match that is rated.
    private static bool Rated(MatchData match)
    {
        return match
            .lineup_1.lineup_players.Concat(match.lineup_2.lineup_players)
            .Any(member => member.elo_win != null);
    }

    private static int Wins(MatchData match, MatchMap map, Guid? winner, Guid lineup)
    {
        return match.match_maps.Count(played =>
            (played.id == map.id ? winner : played.winning_lineup_id) == lineup
        );
    }

    private static string Clock(int seconds)
    {
        int left = Math.Max(seconds, 0);

        return $"{left / 60}:{left % 60:00}";
    }

    public static string MapName(string map)
    {
        string[] words = map.Split('_', StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<string> shown = words.Length > 1 && words[0].Length <= 3 ? words.Skip(1) : words;

        return string.Join(
            " ",
            shown.Select(word => char.ToUpperInvariant(word[0]) + word[1..])
        );
    }

    private static PlayerLine Line(string key, string english, params object[] args)
    {
        return new PlayerLine(
            key,
            args,
            string.Format(CultureInfo.InvariantCulture, english, args)
        );
    }
}
