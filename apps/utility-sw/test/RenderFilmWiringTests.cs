using System.Text.RegularExpressions;
using Xunit;

// What tells the pod to film a lineup again is plugin code that needs the engine,
// so this reads the source.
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
    public void FlashBotsAreBenchedBetweenTakesAndOnlyKickedBeforeTheMapChanges()
    {
        string bots = Code("Services", "RenderBots.cs");

        Assert.DoesNotContain(".Kick(", bots);
        Assert.Single(Regex.Matches(bots, "bot_kick"));
        Assert.Contains("bot_kick", Method(bots, "public void SendAway()"));
        Assert.Contains("Bench(bot);", Method(bots, "public void Clear()"));
        Assert.Contains("Bench(bot);", Method(bots, "private void Settle()"));
        Assert.Matches(
            @"if \(_config\.RenderMode\)\s*\{\s*_director\.LeaveMap\(\);",
            Code("Commands", "Practice.cs")
        );
    }

    [Fact]
    public void ABotNobodyCanHideIsLeftOutAndTheRestAreFilmed()
    {
        string bots = Code("Services", "RenderBots.cs");
        string hide = Method(bots, "private bool Hide()");

        Assert.Contains("_system.SpawnPoints(int.MaxValue)", hide);
        Assert.Contains("FlashSpots.Walked(stance, _lineup.approach)", hide);
        Assert.Contains("return _placed.Count > 0;", hide);
        Assert.DoesNotContain("return false;", hide);
        Assert.Contains("FlashSpots.Ground(", Method(bots, "private void GiveUp("));
    }

    [Fact]
    public void TheFlashBotsAreLookedForThroughClipsOnlyWhenNothingElseIsFound()
    {
        string bots = Code("Services", "RenderBots.cs");
        string replay = Code("Services", "PracticeReplay.cs");
        string sight = Method(replay, "public Vec3? SightHit(");

        Assert.Contains("parameters.InteractExclude = (MaskTrace)FlashSpots.SeenThrough;", sight);
        Assert.Contains("return Stopped(from, to, half, parameters);", sight);
        Assert.Contains("SightHit(eye, point, 0f)", Method(replay, "public bool InSight("));
        Assert.Matches(
            @"\(List<LineupBot> tried, _hit\) = FlashSpots\.Tried\([^;]*_replay\.CameraHit,\s*_replay\.SightHit\s*\);",
            Method(bots, "public bool Start(")
        );
        Assert.Matches(@"FlashSpots\.Vantage\([^;]*_hit, _replay\.SightHit,", Method(bots, "private void Settle()"));
        Assert.Matches(@"FlashSpots\.Ground\([^;]*_hit,\s*_replay\.SightHit,", Method(bots, "private void GiveUp("));
        Assert.Contains("_replay.InSight", Method(bots, "private bool Hide()"));
        Assert.DoesNotContain("_replay.Sees", bots);
    }

    [Fact]
    public void TheChaseCameraAndThePracticeHudAreStillStoppedByClips()
    {
        string director = Code("Services", "RenderDirector.cs");
        string replay = Code("Services", "PracticeReplay.cs");
        string sees = Method(replay, "public bool Sees(");

        Assert.Single(Regex.Matches(replay, "InteractExclude"));
        Assert.Contains("return Stopped(from, to, half, SkipMarkersAndPlayers());", Method(replay, "public Vec3? CameraHit("));
        Assert.Contains("SkipMarkersAndPlayers()", sees);
        Assert.DoesNotContain("SightHit", sees);
        Assert.Contains("new RenderChase(seedAt, _replay.CameraHit)", director);
        Assert.DoesNotContain("SightHit", director);
    }

    [Fact]
    public void ABenchedBotIsOutOfSightAndEarshotBeforeItChangesTeam()
    {
        string bench = Method(Code("Services", "RenderBots.cs"), "private void Bench(IPlayer bot)");

        Assert.Matches(@"UnderTheMap[^;]*;\s*\}\s*_core\.Scheduler\.Delay\(\s*BenchTicks,[\s\S]*ChangeTeam\(Team\.Spectator\)", bench);
    }

    [Fact]
    public void ABotOfAFilmDiesAndChangesTeamWithoutANoticeAndOnlyOnARenderServer()
    {
        string quiet = @"\(@event =>\s*\{\s*@event\.DontBroadcast \|= @event\.UserIdPlayer is \{ IsFakeClient: true \};[^}]*\}\);\s*";

        Assert.Matches(
            @"if \(_config\.RenderMode\)\s*\{\s*Core\.GameEvent\.HookPre<EventPlayerDeath>"
                + quiet
                + @"Core\.GameEvent\.HookPre<EventPlayerTeam>"
                + quiet
                + @"\}",
            Code("UtilityPracticePlugin.cs")
        );
    }

    [Fact]
    public void ThePodIsToldHowLongTheServerStoodStillFromTheThrowOn()
    {
        string director = Code("Services", "RenderDirector.cs");

        Assert.Matches(@"take\.GoTicks\+\+;\s*CountStall\(take\);", director);
        Assert.Matches(@"take\.StallMs = 0;\s*Tell\(\s*take,\s*player,\s*""act"",", director);
        Assert.Matches(
            @"""detonated"",[^;]*\(""stall"", \(int\)Math\.Round\(take\.StallMs\)\)\s*\);",
            Method(director, "private void Landed(Take take, IPlayer player, Vec3 at)")
        );
    }

    [Fact]
    public void ThePlayerIsOnTheLineupsSideBeforeTheyAreRespawnedOnTheSpot()
    {
        string director = Code("Services", "RenderDirector.cs");

        Assert.Matches(
            @"TakeTheSide\(player, lineup\);\s*_system\.RespawnAt\(",
            Method(director, "public void Stage(IPlayer player, string lineupId, bool refreshed = false)")
        );
        Assert.Matches(
            @"if \(OnTheWrongSide\(take, player\)\)\s*\{\s*Fail\(take, player, ""wrong_side""\);\s*return;",
            Method(director, "private void Staging(Take take, IPlayer player, CCSPlayerPawn pawn)")
        );
    }

    [Fact]
    public void APlayerPutBackOnTheOtherSideIsSwitchedOnceMoreBeforeTheFilmIsGivenUp()
    {
        string director = Code("Services", "RenderDirector.cs");
        string again = Method(director, "private void SwitchAgain(Take take, IPlayer player)");

        Assert.Matches(
            @"\{\s*if \(!take\.SwitchedAgain && OnTheWrongSide\(take, player\)\)\s*\{\s*SwitchAgain\(take, player\);\s*return;",
            Method(director, "private void Staging(Take take, IPlayer player, CCSPlayerPawn pawn)")
        );
        Assert.Contains("take.SwitchedAgain = true;", again);
        Assert.Contains("take.Cleared = false;", again);
        Assert.Matches(@"_bots\.Clear\(\);\s*TakeTheSide\(player, take\.Lineup\);\s*Restage\(take, player\);", again);
    }

    [Fact]
    public void OnlyARenderServerPicksThePlayersTeam()
    {
        string plugin = Code("UtilityPracticePlugin.cs");

        Assert.Matches(@"if \(_config\.RenderMode\)\s*\{\s*_director\.JoinATeam\(\);", plugin);
        Assert.Single(Regex.Matches(plugin, @"JoinATeam\("));
    }
}
