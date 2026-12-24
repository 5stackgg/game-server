using System.Text.RegularExpressions;
using Xunit;

// What keeps CS2's own "Slow server frame" off a film, and what tells the pod to
// film a lineup again, is plugin code that needs the engine, so these read the source.
public class RenderFilmWiringTests
{
    private static string Code(params string[] path)
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null)
        {
            string candidate = Path.Combine(
                new[] { directory.FullName, "apps", "utility-sw", "src" }.Concat(path).ToArray()
            );

            if (File.Exists(candidate))
            {
                return Regex.Replace(File.ReadAllText(candidate), @"//[^\n]*", "");
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"{path[^1]} was not found above the test output");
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
    public void ARenderServerNeverTellsItsClientAboutASlowFrame()
    {
        string plugin = Code("UtilityPracticePlugin.cs");

        Assert.Matches(
            @"if \(_config\.RenderMode\)\s*\{\s*HoldFrameWarningsBack\(\);",
            Method(plugin, "public override void Load(bool hotReload)")
        );
        string hold = Method(plugin, "private void HoldFrameWarningsBack()");
        Assert.Contains("HookServerMessage<CUserMessageServerFrameTime>", hold);
        Assert.Contains("HookServerMessageInternal<CUserMessageServerFrameTime>", hold);
        Assert.Contains(
            "return HookResult.Stop;",
            Method(plugin, "private HookResult HoldBack(CUserMessageServerFrameTime message)")
        );
        Assert.Contains("LetFrameWarningsThrough();", Method(plugin, "private void TearDown()"));
    }

    [Fact]
    public void ThePodIsToldHowLongTheServerStoodStillInTheFlight()
    {
        string director = Code("Services", "RenderDirector.cs");

        Assert.Matches(@"take\.GoTicks\+\+;\s*CountStall\(take\);", director);
        Assert.Contains("take.StallMs = 0;", Method(director, "public bool ClaimProjectile(CEntityInstance entity)"));
        Assert.Matches(
            @"""detonated"",[^;]*\(""stall"", \(int\)Math\.Round\(take\.StallMs\)\)\s*\);",
            Method(director, "private void Landed(Take take, IPlayer player, Vec3 at)")
        );
    }
}
