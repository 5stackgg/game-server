using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

// The two plugins share RoundRestoreState, but each has its own copy of the code
// that acts on it, and a restore has to behave the same on both.
public class RestoreParityTests
{
    private static string Apps([CallerFilePath] string testFile = "")
    {
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFile)!, "..", ".."));
    }

    private static string Method(
        string app,
        string signature,
        string file = "GameBackUpRounds.cs"
    )
    {
        string source = File.ReadAllText(
            Path.Combine(Apps(), app, "src", "FiveStack.Services", file)
        );

        int from = source.IndexOf(signature, StringComparison.Ordinal);

        Assert.True(from >= 0, $"{app} has no {signature}");

        int to = source.IndexOf("\n    }\n", from, StringComparison.Ordinal);

        return Regex.Replace(source[from..to], @"\s+", " ").Replace("HudDestination.", "MessageType.");
    }

    // Only this plugin reads backups off disk. The api raises P0002 for a round it
    // has no row for and answers nothing, so offering one could never load.
    [Fact]
    public void OnlyDiskRoundsTheBackendHasARowForAreOffered()
    {
        string source = File.ReadAllText(
            Path.Combine(Apps(), "swiftly", "src", "FiveStack.Services", "GameBackUpRounds.cs")
        );

        Assert.Contains("RoundRestoreGateUtility.IsUsableOnDisk(", source);
        Assert.DoesNotContain("from_disk", source);
    }

    [Theory]
    [InlineData("private void HoldForRestore(int round, bool decided = false)")]
    [InlineData("private bool HoldStaysOn(int round)")]
    [InlineData("private void ReturnToHold(int round, bool decided = false)")]
    [InlineData("private void ReturnOwedToHold()")]
    [InlineData("private void FailLoad()")]
    [InlineData("private void OweLoad(int round)")]
    [InlineData("private void OwedLoadTimedOut(int owing)")]
    [InlineData("public void AbandonRestore()")]
    [InlineData("private Guid? ActiveMapId()")]
    [InlineData("public void ForgetOtherMaps(Guid? map)")]
    [InlineData("public bool IsResettingRound()")]
    [InlineData("public bool IsHoldingForRestore()")]
    [InlineData("public bool HoldsRoundResults()")]
    [InlineData("private bool RestoreRoundOffline(int round)")]
    [InlineData("private void FinishRestore(int round)")]
    [InlineData("public bool IsPlayersVoteOpen()")]
    [InlineData("public bool AbandonPlayersVote()")]
    [InlineData("public bool IsLoadExpected()")]
    [InlineData("public bool HoldsTheMatch()")]
    public void BothPluginsActTheSame(string signature)
    {
        Assert.Equal(Method("swiftly", signature), Method("counterstrikesharp", signature));
    }

    // What a vote does to a pause is run against the real classes on this plugin
    // only, as the other's players and timers are native handles.
    [Theory]
    [InlineData("MatchManager.cs", "public bool IsHeldForResume()")]
    [InlineData("MatchManager.cs", "public void EndVotePause(bool pausedAlready)")]
    [InlineData("MatchManager.cs", "public int? MapStatusAsOf()")]
    [InlineData("MatchManager.cs", "public bool MissesOurStatus(int? asOf)")]
    [InlineData("MatchManager.cs", "public void TakeStatus(eMapStatus reported, bool missesOurs)")]
    [InlineData("TimeoutSystem.cs", "public void GiveBackBreaks(int round)")]
    [InlineData("TimeoutSystem.cs", "public void EndBreakFor(ePauseReason reason)")]
    [InlineData("TimeoutSystem.cs", "public void StartBreak()")]
    [InlineData("TimeoutSystem.cs", "public bool StartBreakAfterPause()")]
    [InlineData("MatchManager.cs", "public void HandPauseTo(ePauseReason reason)")]
    [InlineData("MatchManager.cs", "public void RepublishPause(bool takenOver = false)")]
    [InlineData("MatchManager.cs", "public void PauseTakenOver()")]
    [InlineData("MatchManager.cs", "private void HoldPauseFor(ePauseReason reason)")]
    [InlineData("TimeoutSystem.cs", "public bool ComeBackTo(ePauseReason? kept)")]
    [InlineData("TimeoutSystem.cs", "public void CameBackTo(ePauseReason? reason)")]
    [InlineData("TimeoutSystem.cs", "public bool RearmBreak()")]
    public void BothPluginsPauseTheSame(string file, string signature)
    {
        Assert.Equal(
            Method("swiftly", signature, file),
            Method("counterstrikesharp", signature, file)
        );
    }

    // The two differ in their types and in how they word a line for a player.
    private static string Neutral(string app, string signature, string file)
    {
        string source = File.ReadAllText(
            Path.Combine(Apps(), app, "src", "FiveStack.Services", file)
        );
        int from = source.IndexOf(signature, StringComparison.Ordinal);

        Assert.True(from >= 0, $"{app} has no {signature}");

        int to = source.IndexOf("\n    }\n", from, StringComparison.Ordinal);
        string code = Regex.Replace(
            Regex.Replace(source[from..to], @"//[^\n]*", ""),
            @"\s+",
            " "
        );
        (string Pattern, string Same)[] rewrites =
        [
            (@"\bHudDestination\.", "MessageType."),
            (@"\bCsTeam\.CounterTerrorist\b", "Team.CT"),
            (@"\bCsTeam\.Terrorist\b", "Team.T"),
            (@"\bCsTeam\b", "Team"),
            (@"\bCCSPlayerController\?, string", "ILocalizer, string"),
            (@"\bCCSPlayerController\b", "IPlayer"),
            (@"\.Controller\.(Team|PlayerName)\b", ".$1"),
            (@"player\.Name\b", "player.PlayerName"),
            (@"_gameServer\.LocalizerFor\(player\)\[([^\]]*)\]", "_gameServer.Localize(player, $1)"),
            (@"GameServer\.Render\(_gameServer\.LocalizerFor\(player\), refusal\)", "_gameServer.Localize(player, refusal)"),
            (@"viewer => _gameServer\.Localize\(viewer, ([^()]*)\)", "localizer => localizer[$1]"),
            (@"viewer => _gameServer\.Localize\( viewer, ([^()]*) \)", "localizer => localizer[$1]"),
        ];

        foreach ((string pattern, string same) in rewrites)
        {
            code = Regex.Replace(code, pattern, same);
        }

        return Regex.Replace(code, @"\s+", "");
    }

    [Theory]
    [InlineData("private static bool CanOpenVote(")]
    [InlineData("public void TellWhyResumeWaits(")]
    [InlineData("public void RequestRestoreBackupRound(")]
    public void BothPluginsOpenAndEndAVoteTheSame(string signature)
    {
        Assert.Equal(
            Neutral("swiftly", signature, "GameBackUpRounds.cs")
                .Replace(
                    "if(recovering&&declined!=null){ReplayMap(BackupDirectory,MatchUtility.GetSafeMatchPrefix(declined),fromWarmup:false);return;}",
                    "if(recovering){ReplayMap(fromWarmup:false);return;}"
                )
                .Replace("MatchData?declined=_matchService.GetCurrentMatch()?.GetMatchData();", ""),
            Neutral("counterstrikesharp", signature, "GameBackUpRounds.cs")
        );
    }

    [Theory]
    [InlineData("private void ResumeOverVote(")]
    [InlineData("private void WaitForRosterAgain(")]
    [InlineData("private void WaitForBothTeams(")]
    [InlineData("private bool RestoreWaits(")]
    [InlineData("private bool ResumeWaits(")]
    [InlineData("private void Resume(")]
    public void BothPluginsResumeTheSame(string signature)
    {
        Assert.Equal(
            Neutral("swiftly", signature, "TimeoutSystem.cs"),
            Neutral("counterstrikesharp", signature, "TimeoutSystem.cs")
        );
    }

    // Up to the first line it words for a player, which is who ends a vote and
    // what a restore refuses.
    [Fact]
    public void BothPluginsAnswerAResumeTheSame()
    {
        string signature = "public void RequestResume(";
        string[] answers = new[] { "swiftly", "counterstrikesharp" }
            .Select(app => Neutral(app, signature, "TimeoutSystem.cs"))
            .Select(code => code[..code.IndexOf("\"timeout.not_paused\"", StringComparison.Ordinal)])
            .ToArray();

        Assert.Contains("AbandonPlayersVote()", answers[0]);
        Assert.Equal(answers[0], answers[1]);
    }
}
