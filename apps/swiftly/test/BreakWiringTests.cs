using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

// The halftime and overtime break pauses through the engine, so these read the
// plugin. Which rounds are breaks and who readies is in BreakUtilityTests.
public class BreakWiringTests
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

    private static void Before(string method, string first, string then)
    {
        int at = method.IndexOf(first, StringComparison.Ordinal);

        Assert.True(at >= 0, $"no {first}");
        Assert.True(
            at < method.IndexOf(then, StringComparison.Ordinal),
            $"{first} is not before {then}"
        );
    }

    private static string Timeouts(string signature)
    {
        return Method(Code("FiveStack.Services", "TimeoutSystem.cs"), signature);
    }

    private static string Manager(string signature)
    {
        return Method(Code("FiveStack.Services", "MatchManager.cs"), signature);
    }

    // Out of play and while a round is restored the round start returns early,
    // and a missing player at the break is waited on without a reconnect timeout.
    [Fact]
    public void The_Break_Starts_With_A_Live_Round_Before_The_Roster_Check()
    {
        string roundStart = Method(
            Code("FiveStack.Events", "RoundStart.cs"),
            "public HookResult OnRoundStart("
        );

        Before(roundStart, "if (!isInPlay)", "timeoutSystem.StartBreak();");
        Before(roundStart, "HoldsRoundResults()", "timeoutSystem.StartBreak();");
        Before(roundStart, "ReconcileMemberTeams();", "timeoutSystem.StartBreak();");
        Before(roundStart, "timeoutSystem.StartBreak();", "HoldForRoster(");
    }

    [Fact]
    public void The_Break_Is_Skipped_On_A_Restore_A_Surrender_Or_When_Taken()
    {
        string start = Timeouts("private bool ArmBreak(");

        Assert.Contains("BreakUtility.BreakBefore(", start);
        Assert.Contains("BreakUtility.Owed(", start);
        Assert.Contains("matchData.options.halftime_pausematch", start);
        Assert.Contains("isSurrendered()", start);
        Assert.Contains("HoldsRoundResults()", start);
        Assert.Contains("IsResettingRound()", start);
        Assert.Contains("_breaksTaken.Contains(key)", start);
        Assert.Contains("ScoresTied()", start);
        Before(start, "_breaksTaken.Add(key);", ".PauseMatch(");
    }

    // Both teams owe a ready, and the queued retry behind a tactical timeout
    // drops once the break is over.
    [Fact]
    public void The_Break_Waits_For_Both_Teams()
    {
        string start = Timeouts("private bool ArmBreak(");

        Assert.Equal(2, Regex.Matches(start, @"_teamsPendingResume\.Add\(").Count);
        Before(start, "_teamsPendingResume.Clear();", "_teamsPendingResume.Add(");
        Assert.Contains("_requiresTeamResumeForCurrentPause = true;", start);
        Assert.Contains("_breakPause = true;", start);
        Assert.Contains("_breakPause && ShouldRequireTeamResume()", start);
        Assert.DoesNotContain("PhaseTimer(", start);
    }

    [Fact]
    public void A_New_Break_Is_Armed_Fresh()
    {
        Assert.Contains("ArmBreak(false);", Timeouts("public void StartBreak("));
        Assert.Contains("match.IsInPlay()", Timeouts("private bool ArmBreak("));
    }

    [Fact]
    public void Ending_The_Pause_Ends_The_Break()
    {
        Assert.Contains("_breakPause = false;", Timeouts("public void ClearPendingTeamResumes()"));
        Assert.Contains("ClearPendingTeamResumes();", Timeouts("public void Reset()"));
    }

    // A team readies by lineup, whatever the technical pause setting says, and
    // staff force the break past the camera and empty team holds.
    [Fact]
    public void A_Break_Is_Readied_Before_The_Technical_Pause_Setting_Is_Asked()
    {
        string resume = Timeouts("public void RequestResume(");

        Assert.Contains("BreakUtility.OverridesResume(", resume);
        Before(resume, "if (overrides)", "ReadyForBreak(match, matchData, player);");
        Before(resume, "ReadyForBreak(match, matchData, player);", "if (!CanPause(player))");
        Assert.Contains("&& !overrides\n            && _cameraSystem.IsBlocking()", resume);
        Assert.Contains("!overrides && IsATeamEmpty()", resume);
    }

    [Fact]
    public void A_Team_Is_Readied_By_Its_Lineup_Not_Where_The_Player_Stands()
    {
        string ready = Timeouts("private void ReadyForBreak(");

        Assert.Contains("BreakUtility.LineupOf(", ready);
        Assert.Contains("TeamUtility.GetLineupSide(", ready);
        Assert.Contains("\"break.not_in_lineup\"", ready);
        Assert.Contains("\"break.team_already_ready\"", ready);
        Assert.Contains("\"break.team_ready\"", ready);
        Assert.Contains("\"break.both_ready\"", ready);
        Before(ready, "_teamsPendingResume.Remove(side);", "Resume(match,");
    }

    [Fact]
    public void Ready_Readies_The_Team_During_A_Break()
    {
        string ready = Method(Code("FiveStack.Commands", "Ready.cs"), "public void OnReady(");
        string answer = Timeouts("public bool AnswerReady(");

        Assert.Matches(
            @"if \(player != null && match != null && match\.timeoutSystem\.AnswerReady\(player\)\)\s*\{\s*return;\s*\}\s*ToggleWarmupReady\(",
            ready
        );
        Assert.Matches(
            @"BreakUtility\.ReadyCommand\(\s*_breakPause,\s*_breakHeld,\s*_matchService\.GetCurrentMatch\(\)\?\.IsPaused\(\) == true\s*\)",
            answer
        );
        Assert.Matches(
            @"case eReadyCommand\.Break:\s*RequestResume\(player, readyCommand: true\);\s*return true;",
            answer
        );
        Assert.DoesNotContain(
            "AnswerReady(",
            Method(Code("FiveStack.Commands", "Ready.cs"), "public void OnUnready(")
        );
    }

    [Fact]
    public void The_Paused_Hint_Names_Who_The_Break_Waits_For()
    {
        Before(Manager("public void PauseMatch("), "BreakHint()", "ReconnectTimeoutSecondsLeft()");
    }

    // CS2's own halftime pause ends on any player's resume, so the plugin keeps
    // it off and pauses itself.
    [Fact]
    public void CS2s_Halftime_Pause_Stays_Off()
    {
        string live = Manager("private void StartLive()");
        string cvars = Manager("private void ApplyWorkshopBlockedCvars()");

        Assert.Matches(@"mp_halftime_pausematch""(\)\?\.SetValue\(|, )false\)", live);
        Assert.DoesNotContain("options.halftime_pausematch", live);
        Assert.Contains(
            "cvar.Key == \"mp_halftime_pausematch\" && _matchData.options.halftime_pausematch",
            cvars
        );
        Assert.Contains("[$\"{cvar.Key} 0\"]", cvars);
        Assert.DoesNotContain("halftime_pausematch ? \"1\"", cvars);
    }

    // A lineup player whose account is staff readies their own team like anyone.
    [Fact]
    public void Only_Connected_Staff_Force_A_Break()
    {
        Assert.Matches(
            @"BreakUtility\.OverridesResume\(\s*_breakPause,\s*_breakHeld,\s*ConnectedRole\(player, matchData\),\s*LineupRole\(player, matchData\),\s*InMatch\(player, matchData\),\s*readyCommand\s*\)",
            Timeouts("public void RequestResume(")
        );
        Assert.Contains(
            "TimeoutUtility.IsStaff(ConnectedRole(player, matchData), null)",
            Timeouts("private static bool IsBreakStaff(")
        );
    }

    // A held break waits on staff, so nothing tells the teams to type .resume or .r.
    [Fact]
    public void A_Held_Break_Says_An_Admin_Holds_It()
    {
        string hint = Timeouts("BreakHint()\n");

        Assert.Matches(
            @"case eReadyCommand\.Held:\s*TellHeld\(player\);\s*return true;",
            Timeouts("public bool AnswerReady(")
        );
        Before(hint, "if (_breakHeld)", "if (!_breakPause");
        Assert.Contains("\"break.held\"", hint);
        Assert.Contains("\"break.held\"", Timeouts("private void TellHeld("));
    }

    [Fact]
    public void Going_Back_To_Warmup_Gives_Every_Break_Back()
    {
        string status = Manager("public void UpdateMapStatus(");

        Before(status, "case eMapStatus.Warmup:", "_timeoutSystem.ForgetBreaks();");
        Before(status, "_timeoutSystem.ForgetBreaks();", "case eMapStatus.Knife:");
        Assert.Contains("_breaksTaken.Clear();", Timeouts("public void ForgetBreaks("));
    }

    // A player still gone when both teams are ready gets the alert any roster pause gets.
    [Fact]
    public void A_Break_Handed_To_The_Roster_Tells_The_Api()
    {
        Before(Timeouts("private bool HandBreakToRoster("), "HoldForRoster(players)", "match.RepublishPause();");
        Assert.Contains(
            "_matchEvents.PublishMapStatus(eMapStatus.Paused, null, false, _pauseReason, takenOver);",
            Manager("public void RepublishPause(")
        );
    }

    // The api skips its pause alert for a break, so the status has to say why.
    [Fact]
    public void The_Paused_Status_Says_Why()
    {
        Assert.Contains(
            "_matchEvents.PublishMapStatus(status, winningLineupId, replay, sent);",
            Manager("public void UpdateMapStatus(")
        );
        Assert.Contains(
            "ePauseReason? sent = _pauseReason == null ? null : kept ?? _pauseReason;",
            Manager("public void UpdateMapStatus(")
        );
    }

    // Whatever else the pause was, a break that could be owed at that round follows it.
    [Fact]
    public void A_Break_Owed_When_A_Plugin_Reloads_Follows_The_Pause_It_Comes_Back_To()
    {
        string back = Timeouts("public bool ComeBackTo(");
        string arm = Timeouts("private bool ArmBreak(");

        Assert.Matches(
            @"_breakHeld = kept == ePauseReason\.Hold;\s*return _matchService\.GetCurrentMatch\(\)\?\.IsFreezePeriod\(\) == true\s*&& ArmBreak\(true, kept: kept\);",
            back
        );
        Assert.Matches(
            @"if \(\s*\(kept != null && kept != ePauseReason\.Hold\)\s*\|\|[^{}]*\{\s*_breakAfterPause = key;\s*return false;\s*\}\s*_breaksTaken\.Add\(key\);\s*if \(kept == ePauseReason\.Hold\)\s*\{\s*return false;\s*\}",
            arm
        );
        Before(arm, "BreakUtility.Owed(", "kept != null");
    }

    [Fact]
    public void A_Tech_Or_Admin_Pause_At_The_Break_Is_Kept_And_The_Break_Owed()
    {
        string arm = Timeouts("private bool ArmBreak(");

        Assert.Contains("BreakUtility.WaitsFor(match.GetPauseReason())", arm);
        Before(arm, "_breakAfterPause = key;", "_breaksTaken.Add(key);");
        Before(arm, "BreakUtility.WaitsFor(", ".PauseMatch(");
        Assert.Contains("_breakAfterPause = null;", Timeouts("public void StartBreak("));
    }

    // The round starts with the players' vote holding it, and the vote may fail.
    [Fact]
    public void A_Break_Due_During_A_Players_Vote_Is_Owed_And_Starts_When_It_Ends()
    {
        string arm = Timeouts("private bool ArmBreak(");
        string end = Manager("public void EndVotePause(");

        Assert.Contains("bool votedOn = _backUpManagement.IsPlayersVoteOpen();", arm);
        Assert.Contains("!votedOn\n                    && (", arm);
        Assert.Contains("&& (votedOn || BreakUtility.WaitsFor(match.GetPauseReason()))", arm);
        Assert.Contains("if (owedAfterPause != null && match.IsPaused())", arm);
        Before(end, "!BreakUtility.WaitsFor(GetPauseReason())", "_timeoutSystem.StartBreakAfterPause()");
        Before(end, "_timeoutSystem.StartBreakAfterPause()", "if (pausedAlready)");
    }

    // At the round the break is due the roster is checked while the vote still holds it off.
    [Fact]
    public void A_Player_Missing_At_A_Break_A_Vote_Holds_Off_Costs_No_Timeout()
    {
        string hold = Timeouts("public bool HoldForRoster(");

        Before(hold, "if (_breakAfterPause != null)", "ChargeReconnectTimeout(");
    }

    // Resuming that pause starts the owed break instead, with the engine still paused.
    [Fact]
    public void Resuming_The_Kept_Pause_Starts_The_Break()
    {
        string resume = Manager("public void ResumeMatch(");
        string after = Timeouts("public bool StartBreakAfterPause(");
        string arm = Timeouts("private bool ArmBreak(");

        Assert.Matches(
            @"!skipUpdate\s*&& \(IsPaused\(\) \|\| _backUpManagement\.IsVotePauseOn\(\)\)\s*&& _timeoutSystem\.StartBreakAfterPause\(\)",
            resume
        );
        Before(resume, "IsResettingRound()", "StartBreakAfterPause()");
        Before(resume, "StartBreakAfterPause()", "mp_unpause_match");
        Assert.Contains("IsFreezePeriod()", after);
        Assert.Contains("ArmBreak(false, owed)", after);
        Before(arm, "match.HandPauseTo(ePauseReason.Break);", ".PauseMatch(");
    }

    // Staff .pause in a break holds it, as a broadcast waits on its own cue.
    [Fact]
    public void Staff_Pause_In_A_Break_Holds_It()
    {
        string pause = Timeouts("public void RequestPause(");

        Assert.Contains("IsBreak() && (player == null || IsBreakStaff(player, match.GetMatchData()))", pause);
        Before(pause, "HoldBreak(match);", "if (ShouldRequireTeamResume())");
        Before(pause, "HoldBreak(match);", "match.RepublishPause();");
        Before(pause, "match.RepublishPause();", "if (ShouldRequireTeamResume())");
        Assert.Contains("\"timeout.admin_paused\"", pause);
    }

    [Fact]
    public void Only_Staff_End_A_Held_Break()
    {
        string resume = Timeouts("public void RequestResume(");

        Before(resume, "if (overrides)", "if (_breakHeld)");
        Before(resume, "if (_breakHeld)", "TellHeld(player);");
        Before(resume, "TellHeld(player);", "if (!CanPause(player))");
        Assert.Contains("_breakHeld = false;", Timeouts("public void ClearPendingTeamResumes()"));
    }

    // ResumeMatch refuses during a tactical timeout or a restore, and the break
    // must not be cleared by a resume that never happened.
    [Fact]
    public void A_Break_Is_Not_Cleared_By_A_Refused_Resume()
    {
        string ready = Timeouts("private void ReadyForBreak(");
        string waits = Timeouts("private bool ResumeWaits(");
        string restoring = Timeouts("private bool RestoreWaits(");
        string resume = Timeouts("public void RequestResume(");

        Assert.Matches(
            @"\{\s*if \(RestoreWaits\(player\) \|\| ResumeWaits\(player\)\)\s*\{\s*return;\s*\}\s*ClearPendingTeamResumes\(\);\s*match\.ResumeMatch\(message\);",
            Timeouts("private void Resume(")
        );
        Before(ready, "ResumeWaits(player)", "_teamsPendingResume.Remove(side);");
        Assert.Matches(
            @"\{\s*if \(IsTimeoutActive\(\)\)\s*\{[^{}]*return true;\s*\}\s*return false;",
            waits
        );
        Assert.DoesNotContain("_breakPause", waits);
        Assert.Contains("_backUpManagement.TellWhyResumeWaits(player);", restoring);
        Before(ready, "RestoreWaits(player)", "_teamsPendingResume.Remove(side);");
        Before(resume, "if (RestoreWaits(player))", "_teamsPendingResume.Remove(side);");
    }

    [Fact]
    public void Both_Teams_Ready_With_A_Player_Gone_Hands_The_Pause_To_The_Roster()
    {
        string ready = Timeouts("private void ReadyForBreak(");
        string hand = Timeouts("private bool HandBreakToRoster(");

        Before(ready, "HandBreakToRoster(match, matchData)", "\"break.both_ready\"");
        Assert.Contains("ReconnectPauseUtility.ShouldPause(", hand);
        Before(hand, "EndBreakFor(ePauseReason.Roster);", "HoldForRoster(players)");
        Assert.Matches(
            @"if \(!HoldForRoster\(players\)\)\s*\{\s*return false;\s*\}\s*RosterPauseLanded\(\);",
            hand
        );
        Assert.Contains("match.waiting_reconnect", hand);
    }

    [Fact]
    public void A_Restore_Ends_The_Break_And_Gives_It_Back()
    {
        string restore = Method(
            Code("FiveStack.Services", "GameBackUpRounds.cs"),
            "public void RestoreRound("
        );
        string end = Timeouts("public void EndBreakFor(");

        Before(restore, "GiveBackBreaks(round);", "EndBreakFor(ePauseReason.Restore);");
        Before(restore, "EndBreakFor(ePauseReason.Restore);", "PauseMatch(ePauseReason.Restore);");
        Assert.Contains(
            "_breaksTaken.RemoveWhere(taken => taken.MapId == map && taken.Round >= round);",
            Timeouts("public void GiveBackBreaks(")
        );
        Assert.Contains("HandPauseTo(reason);", end);
    }

    [Fact]
    public void A_Restored_Round_Says_What_The_Timeouts_Say()
    {
        Assert.Matches(
            @"""backup\.round_restored""[\s\S]*_gameServer\.MessageEach\(\s*\w+\.Alert,\s*_matchService\.GetCurrentMatch\(\)\?\.timeoutSystem\.RestoredHint\(restored\) \?\? restored\s*\);",
            Method(Code("FiveStack.Services", "GameBackUpRounds.cs"), "public void RestoreRound(")
        );
    }

    [Fact]
    public void No_Tactical_Timeout_In_A_Break()
    {
        Assert.Matches(
            @"string\? blocked = TimeoutUtility\.TacticalTimeoutBlocked\(\s*IsTimeoutActive\(\),\s*_breakPause \|\| _breakHeld\s*\);\s*if \(blocked != null\)\s*\{\s*CannotPauseMessage\(player, blocked\);\s*return;\s*\}[\s\S]*TimeoutUtility\.TacticalTimeoutRefusal\(",
            Timeouts("public void CallTacTimeout(")
        );
    }

    [Fact]
    public void Ready_During_The_Timeout_A_Break_Waits_For_Says_When_To_Ready()
    {
        Assert.Matches(
            @"case eReadyCommand\.Queued:\s*_gameServer\.Message\([^;]*""break\.queued"", CommandUtility\.PublicChatTrigger[^;]*,\s*player\s*\);\s*return true;",
            Timeouts("public bool AnswerReady(")
        );
    }

    // The new plugin knows nothing of the break, only that the api says paused.
    [Fact]
    public void A_Plugin_Reload_In_A_Break_Rearms_It()
    {
        string status = Manager("public void UpdateMapStatus(");
        string rearm = Timeouts("public bool RearmBreak()");

        Before(
            status,
            "if (_pauseReason == null && _timeoutSystem.ComeBackTo(kept))",
            "?? (kept is null or ePauseReason.Break ? ePauseReason.Admin : kept.Value)"
        );
        Assert.Matches(
            @"if \(kept == null \|\| kept == ePauseReason\.Break\)\s*\{\s*return RearmBreak\(\);\s*\}",
            Timeouts("public bool ComeBackTo(")
        );
        Assert.Contains("IsFreezePeriod()", rearm);
        Assert.Contains("skipUpdate: reloaded", Timeouts("private bool ArmBreak("));
    }
}
