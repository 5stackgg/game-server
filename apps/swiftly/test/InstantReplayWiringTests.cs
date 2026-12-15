using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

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

    private static void Before(string source, string first, string then)
    {
        int at = source.IndexOf(first, StringComparison.Ordinal);
        int later = source.IndexOf(then, StringComparison.Ordinal);

        Assert.True(at >= 0, $"{first} is gone");
        Assert.True(later > at, $"{then} does not come after {first}");
    }

    private static string Relay()
    {
        return Method(Code("FiveStack.Services", "MatchManager.cs"), "private void ApplyReplayRelay(");
    }

    [Fact]
    public void OnlyTheServerCanStartTheRelay()
    {
        Assert.Matches(
            @"^public void OnReplayRelay\(ICommandContext context\)\s*\{\s*if \(context\.IsSentByPlayer\)\s*\{\s*return;",
            Method(Code("FiveStack.Commands", "ReplayRelay.cs"), "public void OnReplayRelay(")
        );
    }

    [Fact]
    public void TheCommandLocksAndStopsTheRelayWithNoMatch()
    {
        string handler = Method(
            Code("FiveStack.Commands", "ReplayRelay.cs"),
            "public void OnReplayRelay("
        );

        Before(handler, "if (match != null)", "LockReplayRelay();");
    }

    [Fact]
    public void TheLockIsTheRelayOffPlan()
    {
        string lockRelay = Method(
            Code("FiveStack.Commands", "ReplayRelay.cs"),
            "private void LockReplayRelay("
        );

        Assert.Matches(@"ReplayRelay\.Plan\(\s*false,", lockRelay);
        Before(lockRelay, "ReplayRelay.Plan(", "ReplayRelay.Password");
        Before(lockRelay, "ReplayRelay.Password", "_gameServer.SendCommands([ReplayRelay.StopCommand]);");
    }

    [Fact]
    public void InstanceOneIsLockedOnLoadAndEveryMapStart()
    {
        string load = Method(Code("FiveStack.cs"), "public override void Load(");

        Before(load, "_gameServer = _serviceProvider.GetRequiredService<GameServer>();", "LockReplayRelay();");
        Before(load, "LockReplayRelay();", "Core.Event.OnMapLoad += OnMapLoad;");
        Assert.Matches(
            @"^public async void OnMapLoad\(IOnMapLoadEvent @event\)\s*\{\s*LockReplayRelay\(\);",
            Method(Code("FiveStack.Events", "MapChange.cs"), "public async void OnMapLoad(")
        );
    }

    [Fact]
    public void EveryBroadcastSetupLocksInstanceOneFirst()
    {
        Before(
            Method(Code("FiveStack.Services", "MatchManager.cs"), "public void SetupBroadcast("),
            "ApplyReplayRelay();",
            "\"tv_delay\""
        );
    }

    [Fact]
    public void ThePasswordIsSetBeforeTheRelayCanStart()
    {
        Before(Relay(), "ReplayRelay.Password", "ReplayRelay.Delay");
        Before(Relay(), "ReplayRelay.Password", "ReplayRelay.StartCommand");
    }

    [Fact]
    public void AGotvMatchSetsUpTheRelayToo()
    {
        Before(
            Method(Code("FiveStack.Services", "MatchManager.cs"), "public void SetupBroadcast("),
            "ApplyReplayRelay();",
            "use_playcast"
        );
        Assert.DoesNotContain("use_playcast", Relay());
    }

    [Fact]
    public void TheRelayUrlItChecksIsTheOneItUses()
    {
        Assert.Matches(
            @"string relayUrl = _environmentService\.GetRelayUrl\(\);\s*ReplayRelayPlan plan = ReplayRelay\.Plan\(\s*ReplayRelay\.Wanted\(_matchData\),\s*relayUrl,",
            Relay()
        );
        Assert.Contains("ReplayRelay.Url(relayUrl, _matchData.id)", Relay());
    }

    [Fact]
    public void AFailedLockKeepsTheRelayOff()
    {
        Assert.Matches(
            @"if \(plan\.Stop \|\| \(plan\.Start && lockFailed\)\)\s*\{\s*_gameServer\.SendCommands\(\[ReplayRelay\.StopCommand\]\);",
            Relay()
        );
        Assert.Matches(
            @"if \(!plan\.Start \|\| lockFailed \|\| _matchData == null\)\s*\{\s*return;",
            Relay()
        );
    }

    [Fact]
    public void TheNextFrameChecksTheRelayIsStillWanted()
    {
        Assert.Matches(
            @"Next(Frame|Tick)\(\(\) =>\s*\{\s*if \(ReplayRelay\.Wanted\(_matchData\)\)\s*\{\s*_gameServer\.SendCommands\(\[ReplayRelay\.StartCommand\]\);",
            Relay()
        );
    }

    [Fact]
    public void AResetMatchStopsTheRelay()
    {
        Assert.Contains(
            "SetReplayRelay(false);",
            Method(Code("FiveStack.Services", "MatchManager.cs"), "public void Reset(")
        );
    }

    [Fact]
    public void AnUnloadStopsTheTimeoutWatchBeforeTheReset()
    {
        Before(
            Method(Code("FiveStack.cs"), "public override void Unload("),
            "timeoutSystem.StopWatchingTacticalTimeout();",
            "?.Reset();"
        );
    }

    [Fact]
    public void OnlyAnInPlayRoundGoesLive()
    {
        Before(
            Method(Code("FiveStack.Events", "RoundStart.cs"), "public HookResult OnRoundFreezeEnd("),
            "matchManager.IsInPlay()",
            "\"roundLive\""
        );
    }

    [Fact]
    public void TimeoutsAreWatchedFromAnInPlayRoundStart()
    {
        Before(
            Method(Code("FiveStack.Events", "RoundStart.cs"), "public HookResult OnRoundStart("),
            "if (!isInPlay)",
            "timeoutSystem.WatchTacticalTimeout();"
        );
    }

    [Fact]
    public void AKillSaysItsTick()
    {
        Assert.Contains("{ \"tick\", ", Code("FiveStack.Events", "PlayerKills.cs"));
    }

    [Fact]
    public void ARoundEndIsSentUnderTheRoundThatWentLive()
    {
        Before(
            Method(Code("FiveStack.Events", "RoundStart.cs"), "public HookResult OnRoundFreezeEnd("),
            "_liveRound = (mapId.Value, round);",
            "\"roundLive\""
        );

        string ended = Method(Code("FiveStack.Events", "RoundEnd.cs"), "public HookResult OnRoundEnd(");
        Before(ended, "_liveRound = null;", "HoldsRoundResults()");
        Before(ended, "#SFUI_Notice_Game_Commencing", "\"roundEnd\"");
        Assert.Contains("live.Value.Round", ended);
    }
}
