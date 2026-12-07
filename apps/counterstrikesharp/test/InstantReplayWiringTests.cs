using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

// The relay plan, the payloads and the timeout tracker are tested on their own;
// acting on them needs the engine, so these read the plugin.
public class InstantReplayWiringTests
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
    public void OnlyTheServerCanStartTheRelay()
    {
        string command = Code("FiveStack.Commands", "ReplayRelay.cs");
        int handler = command.IndexOf("public void OnReplayRelay(", StringComparison.Ordinal);

        Assert.True(handler >= 0, "OnReplayRelay is gone");
        Assert.Contains(
            "[CommandHelper(whoCanExecute: CommandUsage.SERVER_ONLY)]",
            command[..handler]
        );
    }

    [Fact]
    public void EveryBroadcastSetupAppliesTheRelay()
    {
        Assert.Contains(
            "SetupReplayRelay();",
            Method(Code("FiveStack.Services", "MatchManager.cs"), "public void SetupBroadcast(")
        );
    }

    [Fact]
    public void OnlyAnInPlayRoundGoesLive()
    {
        string freezeEnd = Method(
            Code("FiveStack.Events", "RoundStart.cs"),
            "public HookResult OnRoundFreezeEnd("
        );

        int inPlay = freezeEnd.IndexOf("matchManager.IsInPlay()", StringComparison.Ordinal);
        int publish = freezeEnd.IndexOf("\"roundLive\"", StringComparison.Ordinal);

        Assert.True(inPlay >= 0, "the in-play check is gone");
        Assert.True(publish > inPlay, "roundLive is not behind the in-play check");
    }

    [Fact]
    public void TimeoutsAreWatchedFromAnInPlayRoundStart()
    {
        string roundStart = Method(
            Code("FiveStack.Events", "RoundStart.cs"),
            "public HookResult OnRoundStart("
        );

        int inPlay = roundStart.IndexOf("if (!isInPlay)", StringComparison.Ordinal);
        int watch = roundStart.IndexOf("timeoutSystem.WatchTacticalTimeout();", StringComparison.Ordinal);

        Assert.True(inPlay >= 0, "the in-play check is gone");
        Assert.True(watch > inPlay, "the timeout watch is not behind the in-play check");
    }

    [Fact]
    public void AKillSaysItsTick()
    {
        Assert.Contains(
            "{ \"tick\", ",
            Code("FiveStack.Events", "PlayerKills.cs")
        );
    }
}
