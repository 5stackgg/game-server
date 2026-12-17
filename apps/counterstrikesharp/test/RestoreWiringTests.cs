using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

// What the state decides is tested in RoundRestoreStateTests. Calling it needs
// the engine, so these read the plugin.
public class RestoreWiringTests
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

    private static string Backups()
    {
        return Code("FiveStack.Services", "GameBackUpRounds.cs");
    }

    private static string Method(string source, string signature)
    {
        int from = source.IndexOf(signature, StringComparison.Ordinal);

        Assert.True(from >= 0, $"{signature} is gone");

        int to = source.IndexOf("\n    }\n", from, StringComparison.Ordinal);

        Assert.True(to > from, $"the end of {signature} was not found");

        return source[from..to];
    }

    private static string Between(string source, string start, string end)
    {
        int from = source.IndexOf(start, StringComparison.Ordinal);
        int to = source.IndexOf(end, from + 1, StringComparison.Ordinal);

        Assert.True(from >= 0 && to > from, $"{start} has moved");

        return source[from..to];
    }

    private static string PassedVote()
    {
        return Between(
            Method(Backups(), "public void RequestRestoreBackupRound("),
            "\"restore round vote passed\"",
            "\"restore round vote failed\""
        );
    }

    [Fact]
    public void AnOnlineServerReadsTheFirstRoundsBackupOffDisk()
    {
        string backupOf = Method(Backups(), "private BackupRound? BackupOf(");

        Assert.Contains("RoundRestoreGateUtility.ReadsBackupFromDisk(round, status)", backupOf);
        Assert.DoesNotContain("IsOfflineMode", backupOf);
        Assert.Contains("BackupOf(match, matchMap, round)", Method(Backups(), "public void RestoreRound(int round)"));
        Assert.Contains("BackupOf(match, matchMap, round)", Method(Backups(), "public PlayerLine? RestoreRefusal(int round, bool staff = false)"));
    }

    [Fact]
    public void MovingAPlayerToTheirSideForALoadDoesNotStartWarmupAgain()
    {
        Match warmup = Regex.Match(
            Method(
                Code("FiveStack.Events", "PlayerConnected.cs"),
                "public HookResult OnPlayerJoinTeam("
            ),
            @"if \(([^{]*)\)\s*\{\s*_gameServer\.SendCommands\(\[""mp_warmup_start""\]\);"
        );

        Assert.True(warmup.Success, "joining a team no longer starts warmup");
        Assert.Contains("!_gameBackupRounds.IsResettingRound()", warmup.Groups[1].Value);
    }

    [Fact]
    public void ALoadCancelsARestartThatIsStillToCome()
    {
        Assert.Matches(
            @"""mp_restartgame 0"",\s*\$""mp_backup_restore_load_file",
            Method(Backups(), "public void RestoreRound(int round)")
        );
    }

    [Fact]
    public void AnOrganizerRestoreIsOnlyRefusedForAVoteOrALoadAsOnMain()
    {
        string refusal = Method(Backups(), "public PlayerLine? RestoreRefusal(int round, bool staff = false)");

        Assert.Contains("_restore.VotingOrLoading,", refusal);
        Assert.DoesNotContain("_restore.InProgress", refusal);
    }

    [Fact]
    public void AVoteIsLetGoAsSoonAsItPasses()
    {
        string passed = PassedVote();

        Assert.Contains("restoreRoundVote = null;", Between(passed, "passed", "RestoreRefusal(round)"));
    }

    [Fact]
    public void APassedVoteAsksWhetherItOwesALoadBeforeSendingIt()
    {
        string passed = PassedVote();
        Match owes = Regex.Match(
            passed,
            @"RoundRestoreGateUtility\.OwesLoad\(\s*recovering,\s*_environmentService\.IsOfflineMode\(\)\s*\)"
        );
        int sent = passed.IndexOf("SendRestoreRoundToBackend(round);", StringComparison.Ordinal);

        Assert.True(owes.Success, "a passed vote does not ask");
        Assert.True(sent > owes.Index, "the answer can beat the debt");
    }

    // A result captured during the vote is from a round the restore is about to
    // undo, and it would publish at the next round start, before the load begins.
    // A refused restore undoes nothing, so its result is real and stays.
    [Fact]
    public void APassedVoteForgetsTheResultOfARoundItIsAboutToUndo()
    {
        string passed = PassedVote();
        int refused = passed.IndexOf("return;", StringComparison.Ordinal);
        int forgotten = passed.IndexOf("_matchEvents.ClearPendingRoundResult();", StringComparison.Ordinal);
        int sent = passed.IndexOf("SendRestoreRoundToBackend(round);", StringComparison.Ordinal);

        Assert.True(forgotten >= 0, "a passed vote leaves the result to publish");
        Assert.True(forgotten > refused, "a refused restore throws away a real result");
        Assert.True(forgotten < sent, "the result can publish after the restore is sent");
    }

    [Fact]
    public void AnOfflineRecoveryTurnsBackupsBackOnAndDeletesNothing()
    {
        string passed = PassedVote();

        Assert.Matches(
            @"\{\s*OweLoad\(round\);\s*\}\s*else if \(recovering\)\s*\{\s*SetBackupWriting\(true\);\s*\}",
            passed
        );
        Assert.DoesNotContain("ReplayMap", passed);
        Assert.DoesNotContain("File.Delete", passed);
        Assert.DoesNotContain("Backups(", passed);
    }

    [Fact]
    public void OnlyADeclinedVoteReplaysTheMap()
    {
        string vote = Method(Backups(), "public void RequestRestoreBackupRound(");
        string declined = vote[vote.IndexOf("\"restore round vote failed\"", StringComparison.Ordinal)..];

        Assert.Contains("ReplayMap(", declined);
        Assert.DoesNotContain("ReplayMap", Method(Backups(), "private void OwedLoadTimedOut(int owing)"));
        Assert.DoesNotContain("ReplayMap", Method(Backups(), "private void ReturnToHold(int round, bool decided = false)"));
        Assert.DoesNotContain("ReplayMap", Method(Backups(), "public void RestoreRound(int round)"));
    }

    [Fact]
    public void AnOwedLoadIsTimedFromTheMomentItIsOwed()
    {
        string owe = Method(Backups(), "private void OweLoad(int round)");

        Assert.Contains("_restore.StartOwing(round, ActiveMapId())", owe);
        Assert.Contains("RoundRestoreState.OwedSeconds", owe);
    }

    [Fact]
    public void TheAnswerIsNotGatedOnWhatWasAskedFor()
    {
        string restore = Method(Backups(), "public void RestoreRound(int round)");
        string opening = restore[restore.IndexOf('{')..restore.IndexOf("if (!CanRestoreRound(round, staff))", StringComparison.Ordinal)];

        Assert.Contains("if (_restore.VotingOrLoading)", opening);
        Assert.Single(Regex.Matches(opening, @"\bif\s*\("));
        Assert.DoesNotContain("OwedRound", restore);
        Assert.DoesNotMatch(@"\bround\s*(==|!=|<|>)", restore);
    }

    [Fact]
    public void EveryWayOutOfRestoreRoundSettlesAnOwedLoad()
    {
        string restore = Method(Backups(), "public void RestoreRound(int round)");
        string guarded = Between(restore, "CanRestoreRound(round, staff)", "_restore.StartLoad(");

        MatchCollection exits = Regex.Matches(guarded, @"[^\n]*\n\s*return;");

        Assert.Equal(3, exits.Count);
        Assert.All(exits.Select(exit => exit.Value), exit => Assert.Contains("ReturnOwedToHold();", exit));
    }

    [Fact]
    public void AHoldAsksWhereToGoAndOnlySpeaksWhenItMoves()
    {
        string check = Method(Backups(), "private bool HoldStaysOn(int round)");
        int asked = check.IndexOf("RoundRestoreGateUtility.RoundToHold(", StringComparison.Ordinal);
        int stays = check.IndexOf("if (next == round)", StringComparison.Ordinal);
        int told = check.IndexOf("RoundRestoreGateUtility.WhyTheHoldMovedLine(round, next)", StringComparison.Ordinal);
        int moved = check.IndexOf("HoldForRestore(moved);", StringComparison.Ordinal);
        int writing = check.IndexOf("SetBackupWriting(!IsHoldingForRestore());", StringComparison.Ordinal);

        Assert.Contains("_gameServer.GetTotalRoundsPlayed()", check);
        Assert.True(asked >= 0 && stays > asked, "a hold stays on a round that can't load");
        Assert.True(told > stays, "players are told again by a hold that didn't move");
        Assert.True(moved > told, "a new hold is offered before players hear why");
        Assert.True(writing > moved, "backups come on with a hold still in place");
        Assert.DoesNotContain("ReplayMap", check);
    }

    [Fact]
    public void EveryHoldThatComesBackAsksWhereItBelongs()
    {
        string hold = Method(Backups(), "private void ReturnToHold(int round, bool decided = false)");
        string offer = Method(Backups(), "public void OfferPendingRestore()");
        string vote = Method(Backups(), "public void RequestRestoreBackupRound(");

        Assert.True(
            hold.IndexOf("HoldStaysOn(round)", StringComparison.Ordinal) >= 0
                && hold.IndexOf("HoldStaysOn(round)", StringComparison.Ordinal)
                    < hold.IndexOf("HoldForRestore(round, decided);", StringComparison.Ordinal),
            "a hold comes back for a round that can't load"
        );
        Assert.Matches(@"HoldStaysOn\(round\)\s*\)\s*\{\s*_restore\.Hold\(", offer);
        Assert.Matches(@"HoldStaysOn\(round\)\s*\)\s*\{\s*_restore\.Hold\(", vote);
    }

    [Fact]
    public void AResumeOnNothingToLoadSaysWhy()
    {
        Assert.Matches(
            @"ResumeRefusalLine\(\s*_restore,\s*connectedPlayers,\s*expectedPlayers\s*\)",
            Method(Backups(), "public void TellWhyResumeWaits(")
        );
    }

    [Fact]
    public void AnOpenVoteIsAbandonedWithItsMap()
    {
        string forget = Method(Backups(), "public void ForgetOtherMaps(Guid? map)");
        int left = forget.IndexOf("_restore.LeaveMap(map)", StringComparison.Ordinal);
        int abandoned = forget.IndexOf("restoreRoundVote?.Abandon();", StringComparison.Ordinal);
        int cleared = forget.IndexOf("restoreRoundVote = null;", StringComparison.Ordinal);
        int writing = forget.IndexOf("SetBackupWriting(!IsHoldingForRestore());", StringComparison.Ordinal);

        Assert.True(abandoned > left, "a vote outlives its map");
        Assert.True(cleared > abandoned && writing > cleared, "backups are put right too early");
        Assert.DoesNotContain("Withdraw", forget);
    }

    [Fact]
    public void AVoteRemembersItsMap()
    {
        Assert.Contains("_restore.StartVote(recovering, ActiveMapId());", Backups());
    }

    [Fact]
    public void AnOwedLoadOnAnotherMapTurnsBackupsBackOnIfNothingHolds()
    {
        Assert.Contains(
            "SetBackupWriting(!IsHoldingForRestore());",
            Method(Backups(), "private void OwedLoadTimedOut(int owing)")
        );
    }

    [Fact]
    public void AnOwedLoadThatTimedOutStopsBeingResentBeforeTheHoldReturns()
    {
        string timedOut = Method(Backups(), "private void OwedLoadTimedOut(int owing)");
        int withdrawn = timedOut.IndexOf("_matchEvents.WithdrawRestoreRequests();", StringComparison.Ordinal);
        int held = timedOut.IndexOf("ReturnToHold(", StringComparison.Ordinal);

        Assert.True(withdrawn >= 0, "the request can land after a declined vote");
        Assert.True(withdrawn < held, "the hold can be offered with the request still going out");
    }

    [Fact]
    public void TheNextMatchLeavesWhatTheLastOneHeldAndPutsBackupsRight()
    {
        string forget = Method(Backups(), "public void ForgetOtherMaps(Guid? map)");
        int left = forget.IndexOf("_restore.LeaveMap(map)", StringComparison.Ordinal);
        int writing = forget.IndexOf("SetBackupWriting(!IsHoldingForRestore());", StringComparison.Ordinal);

        Assert.True(left >= 0 && writing > left, "backups stay off with nothing holding them");
    }

    [Fact]
    public void AMatchIsSetUpBeforeAnythingElseLooksAtItsHold()
    {
        string setup = Method(Code("FiveStack.Services", "MatchManager.cs"), "public void SetupMatch(");
        int active = setup.IndexOf("_activeMapId = _currentMap.id;", StringComparison.Ordinal);
        int forgotten = setup.IndexOf("_backUpManagement.ForgetOtherMaps(_activeMapId);", StringComparison.Ordinal);
        int waiting = setup.IndexOf("eMapStatus.WaitingForTV", active, StringComparison.Ordinal);

        Assert.True(active >= 0 && forgotten > active, "a hold outlives its match");
        Assert.True(forgotten < waiting, "an early return skips it");
    }

    [Fact]
    public void AHoldRemembersItsMapEverywhereItIsSet()
    {
        MatchCollection holds = Regex.Matches(Backups(), @"_restore\.Hold\(([^;]*)\);");

        Assert.Equal(3, holds.Count);
        Assert.All(holds.Select(hold => hold.Groups[1].Value), hold => Assert.Contains(", ActiveMapId()", hold));
    }

    [Fact]
    public void AHoldIsOnlyOfferedThroughTheState()
    {
        string offer = Method(Backups(), "public void OfferPendingRestore()");
        int asked = offer.IndexOf("_restore.CanOfferVote", StringComparison.Ordinal);
        int taken = offer.IndexOf("_restore.ReleaseHold()", StringComparison.Ordinal);

        Assert.True(asked >= 0 && taken > asked, "a hold can be taken during a load");
    }

    [Fact]
    public void RestartMapAbandonsTheRestore()
    {
        string abandon = Method(Backups(), "public void AbandonRestore()");

        Assert.Contains("_restore.Abandon();", abandon);
        Assert.Contains("SetBackupWriting(true);", abandon);
        Assert.Contains(".Abandon();", abandon.Replace("_restore.Abandon();", ""));
        Assert.DoesNotContain("CancelVote", abandon);
    }

    [Fact]
    public void RestartMapOnlyAbandonsOnceItWasAccepted()
    {
        string state = Between(Code("FiveStack.Commands", "Match.cs"), "SetMatchState(", "match?.UpdateMapStatus(status);");
        int refused = state.IndexOf("refusal != null", StringComparison.Ordinal);
        int abandoned = state.IndexOf("_gameBackupRounds.AbandonRestore();", StringComparison.Ordinal);

        Assert.True(abandoned > refused, "a refused restart can drop a hold");
    }

    [Fact]
    public void OnlySomeoneWhoCouldVoteOpensAVote()
    {
        string request = Method(Backups(), "public void RequestRestoreBackupRound(");
        int asked = request.IndexOf(
            "if (player != null && !CanOpenVote(match?.GetMatchData(), player))",
            StringComparison.Ordinal
        );
        int told = request.IndexOf("\"backup.vote.not_allowed\"", StringComparison.Ordinal);
        int restoring = request.IndexOf("if (IsResettingRound())", StringComparison.Ordinal);
        int paused = request.IndexOf("mp_pause_match", StringComparison.Ordinal);

        Assert.True(asked >= 0 && told > asked, "anyone can open a vote");
        Assert.True(restoring > told && paused > restoring, "the match is paused before it is asked");
        Assert.Matches(
            @"RoundRestoreGateUtility\.CanOpenVote\(\s*match,\s*player\.SteamID\.ToString\(\),\s*player\.Team == CsTeam\.Terrorist \|\| player\.Team == CsTeam\.CounterTerrorist\s*\)",
            Method(Backups(), "private static bool CanOpenVote(")
        );
    }

    [Fact]
    public void AVoteEndsOnTheClockUnlessItIsARecoveryVote()
    {
        Assert.Matches(
            @"true,\s*RoundRestoreGateUtility\.VoteTimeout\(recovering\)\s*\);",
            Method(Backups(), "public void RequestRestoreBackupRound(")
        );
    }

    [Fact]
    public void AVoteThatPassesWithNothingToRestoreGivesItsPauseBack()
    {
        string passed = PassedVote();

        Assert.Matches(@"if \(!recovering\)\s*\{[^{}]*EndVotePause\(pausedAlready\);\s*\}", passed);
        Assert.Matches(
            @"if \(recovering\)\s*\{\s*return;\s*\}\s*if \(!sent\)\s*\{[^{}]*EndVotePause\(pausedAlready\);\s*return;\s*\}",
            passed
        );
    }

    // The api undoes the rounds before it asks for the load, and the load may never come.
    [Fact]
    public void AVoteThatPassedPausesTheMapOnceItsRestoreIsSent()
    {
        string passed = PassedVote();
        int sent = passed.IndexOf("bool sent = SendRestoreRoundToBackend(round);", StringComparison.Ordinal);
        int recovering = passed.LastIndexOf("if (recovering)", StringComparison.Ordinal);
        int unsent = passed.IndexOf("if (!sent)", StringComparison.Ordinal);
        int paused = passed.IndexOf("PauseMatch(ePauseReason.Restore);", StringComparison.Ordinal);

        Assert.True(sent >= 0 && recovering > sent, "a vote is paused for before it is sent");
        Assert.True(unsent > recovering && paused > unsent, "a vote that sent nothing is paused for");
    }

    // Resuming before the load is only undone by it.
    [Fact]
    public void TheResumeHintWaitsForALoadOnItsWay()
    {
        string pause = Method(Code("FiveStack.Services", "MatchManager.cs"), "public void PauseMatch(");
        string passed = PassedVote();
        int expected = passed.IndexOf("_restore.ExpectLoad(DateTime.UtcNow);", StringComparison.Ordinal);

        Assert.Matches(
            @"!IsFreezePeriod\(\)\s*\|\| !IsPaused\(\)\s*\|\| _backUpManagement\.IsResettingRound\(\)\s*\|\| _backUpManagement\.IsLoadExpected\(\)\s*\)\s*\{\s*return;",
            pause
        );
        Assert.True(expected > passed.IndexOf("if (!sent)", StringComparison.Ordinal));
        Assert.True(
            expected < passed.IndexOf("PauseMatch(ePauseReason.Restore);", StringComparison.Ordinal),
            "the hint can run before the load is expected"
        );
    }

    [Fact]
    public void ALoadThatIsRefusedOrFailsResumesNothing()
    {
        foreach (string signature in new[] { "private void ReturnOwedToHold()", "private void FailLoad()" })
        {
            string refused = Method(Backups(), signature);

            Assert.DoesNotContain("EndVotePause", refused);
            Assert.DoesNotContain("ResumeMatch", refused);
            Assert.DoesNotContain("unpause", refused);
        }
    }

    [Fact]
    public void OnlyARestoreThatWentOutCountsAsSent()
    {
        string online = Method(Backups(), "public bool SendRestoreRoundToBackend(");
        string offline = Method(Backups(), "private bool RestoreRoundOffline(int round)");

        Assert.Matches(@"return false;\s*\}\s*Guid mapId", online);
        Assert.Matches(@"MatchEventPayloads\.RestoreRound\(round, mapId, replay\)\s*\);\s*return true;", online);
        Assert.Matches(@"TellBlocked\(refusal\);\s*return false;", offline);
        Assert.Matches(@"_matchService\.SaveOfflineProgress\(\);\s*return true;", offline);
    }

    // Only whoever typed it, or any spectator could put a line on every screen.
    [Fact]
    public void ARefusedResumeIsToldToWhoeverAsked()
    {
        string tell = Method(Backups(), "public void TellWhyResumeWaits(");

        Assert.Matches(@"if \(player == null\)\s*\{\s*TellEveryone\(refusal\);\s*return;\s*\}\s*_gameServer\.Message\(\s*\w+\.Chat,[\s\S]*, player\);", tell);
        Assert.DoesNotContain(
            "TellWhyResumeWaits()",
            Code("FiveStack.Services", "TimeoutSystem.cs")
        );
    }

    // Before any pause is asked for: the vote's own never reaches the map's status.
    [Fact]
    public void OnlyWhoeverResumesOverTheTeamsEndsTheirVote()
    {
        string resume = Method(Code("FiveStack.Services", "TimeoutSystem.cs"), "public void RequestResume(");
        int overrides = resume.IndexOf("BreakUtility.OverridesResume(", StringComparison.Ordinal);
        int ended = resume.IndexOf(
            "bool endedVote = (player == null || overrides) && _backUpManagement.AbandonPlayersVote();",
            StringComparison.Ordinal
        );
        int waits = resume.IndexOf("if (RestoreWaits(player))", StringComparison.Ordinal);
        int over = resume.IndexOf("if (endedVote && !match.IsPaused())", StringComparison.Ordinal);
        int paused = resume.IndexOf("TimeoutUtility.HasPauseToResume(", StringComparison.Ordinal);

        Assert.True(overrides >= 0 && ended > overrides, "a vote ends before it is known who asked");
        Assert.True(over > ended && paused > over, "a resume answers the pause first");
        Assert.True(waits > paused, "a refusal comes before the checks for who may ask");
        Assert.Single(
            Regex.Matches(Code("FiveStack.Services", "TimeoutSystem.cs"), @"AbandonPlayersVote\(\)")
        );
    }

    [Fact]
    public void ResumingOverAVoteStartsTheBreakItHeldOff()
    {
        Assert.Matches(
            @"if \(StartBreakAfterPause\(\) \|\| ResumeWaits\(player\)\)\s*\{\s*return;\s*\}[\s\S]*""timeout\.admin_resumed""[\s\S]*Resume\(match, resumed, player\);",
            Method(Code("FiveStack.Services", "TimeoutSystem.cs"), "private void ResumeOverVote(")
        );
    }

    [Fact]
    public void ResumingNoLongerReachesARestoreVote()
    {
        Assert.DoesNotContain("restoreRoundVote", Code("FiveStack.Services", "MatchManager.cs"));
    }

    [Fact]
    public void ResumeSaysWhyItIsWaiting()
    {
        string resume = Method(Code("FiveStack.Services", "MatchManager.cs"), "public void ResumeMatch(");

        Assert.Contains("TellWhyResumeWaits();", Between(resume, "IsResettingRound()", "return;"));
    }

    [Fact]
    public void AnOpenVoteStillRunsItsFailure()
    {
        string cancel = Method(Code("FiveStack.Services", "VoteSystem.cs"), "public void CancelVote()");
        int guarded = cancel.IndexOf("if (!IsVoteActive())", StringComparison.Ordinal);
        int failed = cancel.IndexOf("_voteFailedCallback?.Invoke();", StringComparison.Ordinal);

        Assert.True(guarded >= 0 && failed > guarded, "CancelVote no longer fails an open vote");
    }
}
