using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

// When a change counts as in flight is tested in the Swiftly plugin's
// MapChangeGuardTests. Sending one needs the engine, so these read the plugin.
public class MapChangeWiringTests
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

    [Fact]
    public void AChangeStillLoadingIsNotSentAgain()
    {
        string change = Method(
            Code("FiveStack.Services", "MatchManager.cs"),
            "public void ChangeMap("
        );

        int asked = At(change, "_matchService.TryBeginMapChange(MapLoadUtility.ChangeKey(map, gameModeCommands))");

        Assert.True(At(change, "string[] gameModeCommands = GetGameModeCommands();") < asked, "the mode is keyed before it is known");

        Assert.True(asked < At(change, "Reset();"), "a repeat resets the match before it is held back");
        Assert.True(asked < At(change, "\"tv_broadcast 0\""), "a repeat stops the broadcast before it is held back");
        Assert.True(
            asked < At(change, "_gameServer.SendCommands([.. gameModeCommands, changeCommand]);"),
            "the change is sent before it is checked"
        );
    }

    [Fact]
    public void AnyMapLoadEndsTheChangeInFlight()
    {
        string load = Method(Code("FiveStack.Events", "MapChange.cs"), "public void ListenForMapChange(");

        Assert.True(
            At(load, "_matchService.MapLoaded();") < At(load, "await Task.Delay("),
            "the match refetched after the load is still held back"
        );
    }
}
