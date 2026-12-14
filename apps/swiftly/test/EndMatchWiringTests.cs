using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

// What can be cut short is tested in MatchPhaseUtilityTests. Cutting it short needs
// the engine, so these read the plugin.
public class EndMatchWiringTests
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

    private static string Method(string source, string signature)
    {
        int from = source.IndexOf(signature, StringComparison.Ordinal);

        Assert.True(from >= 0, $"{signature} is gone");

        int to = source.IndexOf("\n    }\n", from, StringComparison.Ordinal);

        Assert.True(to > from, $"the end of {signature} was not found");

        return source[from..to];
    }

    private static int At(string source, string text)
    {
        int index = source.IndexOf(text, StringComparison.Ordinal);

        Assert.True(index >= 0, $"{text} is gone");

        return index;
    }

    private static string EndMatch()
    {
        return Code("FiveStack.Events", "EndMatch.cs");
    }

    private static string Conclude()
    {
        return Method(Code("FiveStack.Events", "GameEnd.cs"), "private void ConcludeMap()");
    }

    [Fact]
    public void AMatchEndedOnTheWebsiteKeepsTheWinnerThatWasPicked()
    {
        string conclude = Conclude();

        Assert.True(
            At(conclude, "_matchEvents.GetWinningLineupId()")
                < At(conclude, "winningLineupId = _endedByApi!.Value.WinningLineupId;")
        );
        Assert.True(
            At(conclude, "winningLineupId = _endedByApi!.Value.WinningLineupId;")
                < At(conclude, "match.UpdateMapStatus(eMapStatus.WaitingForTV, winningLineupId);")
        );
    }

    [Fact]
    public void AMatchResumedAfterwardsCanBeEndedAgain()
    {
        Assert.Contains("_endedByApi = null;", Conclude());
    }

    // A dedicated server can be on its next match by the time it is told.
    [Fact]
    public void OnlyTheMatchTheApiNamedIsEnded()
    {
        string end = Method(EndMatch(), "private string EndMatchFromApi(");

        Assert.True(At(end, "matchData.id != id") < At(end, "_endedByApi = (id, winningLineupId);"));
        Assert.True(
            At(end, "!MatchPhaseUtility.CanBeCutShort(match.GetCurrentMapStatus())")
                < At(end, "_endedByApi = (id, winningLineupId);")
        );
    }

    [Fact]
    public void AGameThatPlaysOnAnywayIsEndedByThePlugin()
    {
        string end = Method(EndMatch(), "private string EndMatchFromApi(");
        string grace = end[At(end, "EndScreenGraceSeconds")..];

        Assert.Contains("current.gameEnded", grace);
        Assert.Contains("current.GetMatchData()?.id != id", grace);
        Assert.Contains("ConcludeMap();", grace);
    }

    [Fact]
    public void OnlyTheServerConsoleCanEndAMatch()
    {
        Assert.Matches(
            @"Command\(""api_end_match""[^\]]*\]publicvoidOnApiEndMatch\(ICommandContextcontext\)\{if\(context\.IsSentByPlayer\)\{return;\}",
            Regex.Replace(Code("FiveStack.Commands", "Match.cs"), @"\s+", "")
        );
    }

    [Fact]
    public void AKnifeRoundEndedOnTheWebsiteAsksNobodyToPickASide()
    {
        string end = Code("FiveStack.Events", "RoundEnd.cs");
        int guarded = At(end, "match.IsKnife() && _endedByApi?.MatchId != matchData.id");

        Assert.True(guarded < At(end, "match.knifeSystem.SetWinningTeam("));
        Assert.Single(Regex.Matches(end, @"knifeSystem\.SetWinningTeam\("));
    }

    // An organizer can end a best of three on its first map.
    [Fact]
    public void NobodyIsToldToWaitForANextMapOnceTheMatchWasEnded()
    {
        string events = Code("FiveStack.Events", "GameEnd.cs");

        Assert.Equal(
            2,
            Regex.Matches(
                Conclude(),
                @"HandleEndOfMap\(winningLineupId, surrendered, endedByApi: endedByApi\);"
            ).Count
        );
        Assert.Contains(
            "AnnounceMapConclusion(matchData, currentMap, winningLineupId, endedByApi);",
            Method(events, "private void HandleEndOfMap(")
        );
        Assert.Matches(
            @"bool seriesDecided =\s*endedByApi \|\|",
            Method(events, "private void AnnounceMapConclusion(")
        );
    }
}
