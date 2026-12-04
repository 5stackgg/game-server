using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

// CS2 ends the match on the last round's round_end, and the plugin only hears of
// it from the win panel a few seconds later. A player leaving in between must not
// pause a map that is over.
public class MatchOverPauseWiringTests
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

    private static string PauseMatch()
    {
        return Method(Code("FiveStack.Services", "MatchManager.cs"), "public void PauseMatch(");
    }

    private static Match Guard(string pause)
    {
        Match guard = Regex.Match(
            pause,
            @"if \(\s*(?:reason != ePauseReason\.Restore\s*&&\s*)?MatchPhaseUtility\.MatchOver\(MatchUtility\.Rules\(\)\?\.GamePhase\)\s*\)\s*\{[\s\S]*?\breturn;\s*\}"
        );

        Assert.True(guard.Success, "PauseMatch does not stop for a match CS2 has ended");

        return guard;
    }

    private static int At(string code, string text)
    {
        int at = code.IndexOf(text, StringComparison.Ordinal);

        Assert.True(at >= 0, $"no {text}");

        return at;
    }

    [Fact]
    public void A_Match_CS2_Has_Ended_Is_Never_Paused()
    {
        string pause = PauseMatch();
        int guard = Guard(pause).Index;

        Assert.True(
            guard < At(pause, "IsTimeoutActive()"),
            "a pause queued behind a timeout is not stopped once the match is over"
        );
        Assert.True(
            guard < At(pause, "mp_pause_match"),
            "the server is paused before the end of the match is checked"
        );
    }

    // A restore takes the map back into play, and the restored round waits for the players.
    [Fact]
    public void A_Restore_Still_Pauses_Once_The_Match_Is_Over()
    {
        Assert.Contains("reason != ePauseReason.Restore", Guard(PauseMatch()).Value);
    }

    [Fact]
    public void A_Pause_The_End_Of_The_Match_Stopped_Owes_No_Team_Resume()
    {
        Assert.Matches(
            @"if \(!IsPaused\(\)\)\s*\{\s*_timeoutSystem\.ClearPendingTeamResumes\(\);\s*\}\s*return;\s*\}$",
            Guard(PauseMatch()).Value
        );
    }
}
