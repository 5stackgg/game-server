using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

// What players read is tested in MapOverScreenTests and what can be cut short in
// MatchPhaseUtilityTests. Acting on either needs the engine, so these read the plugin.
public class MapOverWiringTests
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

    private static string MapOver()
    {
        return Code("FiveStack.Events", "MapOver.cs");
    }

    private static string Conclude()
    {
        return Method(Code("FiveStack.Events", "GameEnd.cs"), "private void ConcludeMap()");
    }

    // With Playcast everything else about the end of the map waits out the TV delay.
    [Fact]
    public void PlayersAreToldBeforeAPlaycastMatchWaitsOutItsDelay()
    {
        string conclude = Conclude();

        Assert.True(
            At(conclude, "ShowMapOver(") < At(conclude, "if (matchData.options.use_playcast)")
        );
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
        string end = Method(MapOver(), "private string EndMatchFromApi(");

        Assert.True(At(end, "matchData.id != id") < At(end, "_endedByApi = (id, winningLineupId);"));
        Assert.True(
            At(end, "!MatchPhaseUtility.CanBeCutShort(match.GetCurrentMapStatus())")
                < At(end, "_endedByApi = (id, winningLineupId);")
        );
    }

    [Fact]
    public void AGameThatPlaysOnAnywayIsEndedByThePlugin()
    {
        string end = Method(MapOver(), "private string EndMatchFromApi(");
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
    public void EveryLineIsInEveryLanguageAsItReadsInEnglish()
    {
        string screen = File.ReadAllText(
            Path.Combine(
                SourceDir(),
                "../../../shared/dotnet/FiveStack.Utilities/MapOverScreen.cs"
            )
        );
        MatchCollection lines = Regex.Matches(
            screen,
            @"Line\(\s*""(match\.\w+\.\w+)"",\s*""([^""]+)"""
        );

        Assert.Equal(17, lines.Count);

        foreach (string file in Directory.GetFiles(Path.Combine(SourceDir(), "resources", "translations")))
        {
            Dictionary<string, string> translations = JsonSerializer.Deserialize<
                Dictionary<string, string>
            >(
                File.ReadAllText(file),
                new JsonSerializerOptions
                {
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                }
            )!;

            foreach (Match line in lines)
            {
                string key = line.Groups[1].Value;

                Assert.True(translations.ContainsKey(key), $"{Path.GetFileName(file)} has no {key}");

                if (Path.GetFileNameWithoutExtension(file) == "en")
                {
                    Assert.Equal(line.Groups[2].Value, translations[key]);
                }
            }
        }
    }
}
