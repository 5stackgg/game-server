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

    [Fact]
    public void A_Match_CS2_Has_Ended_Is_Never_Paused()
    {
        string pause = Method(
            Code("FiveStack.Services", "MatchManager.cs"),
            "public void PauseMatch("
        );

        Match guard = Regex.Match(
            pause,
            @"if \(MatchPhaseUtility\.MatchOver\(MatchUtility\.Rules\(\)\?\.GamePhase\)\)\s*\{\s*(?:_logger\.[^\n]*\n\s*)?return;\s*\}"
        );

        Assert.True(guard.Success, "PauseMatch does not stop for a match CS2 has ended");
        Assert.True(
            guard.Index < pause.IndexOf("IsTimeoutActive()", StringComparison.Ordinal),
            "a pause queued behind a timeout is not stopped once the match is over"
        );
        Assert.True(
            guard.Index < pause.IndexOf("mp_pause_match", StringComparison.Ordinal),
            "the server is paused before the end of the match is checked"
        );
    }
}
