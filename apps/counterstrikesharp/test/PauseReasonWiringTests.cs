using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

// Pausing and resuming need the engine, so these read the plugin. What a reason
// lets end a pause is tested in MatchPhaseTests.
public class PauseReasonWiringTests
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

    [Theory]
    [InlineData("FiveStack.Events", "PlayerDisconnected.cs", "public HookResult OnPlayerDisconnect(", "Roster")]
    [InlineData("FiveStack.Events", "RoundStart.cs", "public HookResult OnRoundStart(", "Roster")]
    [InlineData("FiveStack.Services", "CameraSystem.cs", "private void OnCamerasLost(", "Camera")]
    [InlineData("FiveStack.Services", "GameBackUpRounds.cs", "public void RestoreRound(", "Restore")]
    [InlineData("FiveStack.Services", "TimeoutSystem.cs", "private void PauseTechMatch(", "Tech")]
    [InlineData("FiveStack.Services", "TimeoutSystem.cs", "private bool ArmBreak(", "Break")]
    public void Every_Pause_Says_Why(string folder, string file, string signature, string reason)
    {
        MatchCollection pauses = Regex.Matches(
            Method(Code(folder, file), signature),
            @"\.PauseMatch\(\s*([^,)]*)"
        );

        Assert.NotEmpty(pauses);
        Assert.All(pauses, pause => Assert.Equal($"ePauseReason.{reason}", pause.Groups[1].Value));
    }

    // match_state, or the status the api had when the plugin loaded, gives no
    // reason, so only a person ends it.
    [Fact]
    public void A_Pause_Set_From_The_Status_Alone_Is_An_Admin_Pause()
    {
        Assert.Matches(
            @"if \(kept == null \|\| kept == ePauseReason\.Break\)\s*\{\s*kept = ePauseReason\.Admin;\s*\}\s*PauseMatch\(_pauseReason \?\? kept\.Value, null, true\);",
            Method(Code("FiveStack.Services", "MatchManager.cs"), "public void UpdateMapStatus(")
        );
    }

    // A plugin that knows the map has its own reason, and what the api keeps can
    // be behind it.
    [Fact]
    public void Only_A_Plugin_That_Just_Loaded_Asks_Why_The_Map_Was_Paused()
    {
        string update = Method(Code("FiveStack.Services", "MatchManager.cs"), "public void UpdateMapStatus(");

        Assert.Matches(
            @"ePauseReason\? kept =\s*_currentMapStatus == eMapStatus\.Unknown\s*\? PauseReasonUtility\.Kept\(currentMap\?\.pause_reason\)\s*: null;",
            update
        );
        Before(update, "_currentMapStatus = status;", "_timeoutSystem.CameBackTo(_pauseReason);");
        Assert.Contains("if (previousStatus == eMapStatus.Unknown && IsPaused())", update);
    }

    [Fact]
    public void A_Pause_That_Changes_Hands_Is_Kept()
    {
        string manager = Code("FiveStack.Services", "MatchManager.cs");

        Assert.Matches(
            @"\{\s*_pauseReason = reason;\s*PauseTakenOver\(\);\s*\}",
            Method(manager, "private void HoldPauseFor(")
        );
        Assert.Matches(
            @"if \(_environmentService\.IsOfflineMode\(\) \|\| GetCurrentMap\(\)\?\.KeepsPauseReason\(\) == true\)\s*\{\s*RepublishPause\(takenOver: true\);",
            Method(manager, "public void PauseTakenOver()")
        );
        Assert.Contains(
            "OfflineMatchState.Record(currentMap, eMapStatus.Paused, null, _pauseReason);",
            Method(manager, "public void RepublishPause(")
        );
        Before(
            Method(Code("FiveStack.Services", "TimeoutSystem.cs"), "private bool ArmBreak("),
            "match.HandPauseTo(ePauseReason.Break);",
            "match.PauseTakenOver();"
        );
    }

    // A leaver whose seat a substitute filled is still gone, and is reported when
    // their timer runs out.
    [Fact]
    public void A_Reconnect_Only_Ends_A_Pause_The_Roster_Made_And_Keeps_The_Vote_And_Leavers_Timers()
    {
        string resume = Method(
            Code("FiveStack.Services", "SurrenderSystem.cs"),
            "public void ResumeIfRosterWhole()"
        );

        Before(resume, "timeoutSystem.RosterOwnsPause()", "ResumeMatch();");
        Assert.DoesNotContain("IsPaused()", resume);
        Assert.DoesNotContain("Reset();", resume);
        Assert.DoesNotContain("EndVote();", resume);
        Assert.DoesNotContain("KillDisconnectTimers();", resume);
    }

    // What it was paused for is read before the vote pauses it.
    [Fact]
    public void A_Declined_Restore_Only_Ends_Its_Own_Pause()
    {
        string request = Method(
            Code("FiveStack.Services", "GameBackUpRounds.cs"),
            "public void RequestRestoreBackupRound("
        );
        string declined = request[request.IndexOf("\"restore round vote failed\"", StringComparison.Ordinal)..];
        string end = Method(
            Code("FiveStack.Services", "MatchManager.cs"),
            "public void EndVotePause(bool pausedAlready)"
        );

        Assert.Matches(
            @"bool pausedAlready =\s*match\.IsPaused\(\) \|\| \(match\.IsHeldForResume\(\) && _restore\.PassedVote != false\);",
            request
        );
        Before(request, "bool pausedAlready =", "mp_pause_match");
        Before(declined, "if (recovering", "EndVotePause(pausedAlready);");
        Assert.DoesNotContain("ResumeMatch(", request);
        Assert.DoesNotContain("ResumeMatch(", end);
        Assert.DoesNotContain("Reset();", end);
        Before(end, "if (pausedAlready)", "mp_unpause_match");
        Before(end, "if (IsPaused())", "mp_unpause_match");
    }

    // Only staff and the console get past the camera gate, so play going on with a
    // camera still down is them overriding it.
    [Fact]
    public void Staff_Resuming_Over_A_Breach_Uses_Up_The_Camera_Pause()
    {
        string timeout = Code("FiveStack.Services", "TimeoutSystem.cs");
        string request = Method(timeout, "public void RequestResume(");

        Assert.Matches(
            @"ResumeMatch\(message\);\s*if \(!match\.IsPaused\(\) && _cameraSystem\.IsBlocking\(\)\)\s*\{\s*_cameraSystem\.Override\(\);\s*\}",
            Method(timeout, "private void Resume(")
        );
        Assert.Equal(2, Regex.Matches(request, @"\bResume\(match, resumeMessage, player\);").Count);
        Assert.Single(Regex.Matches(request, @"ResumeMatch\("));
    }

    // A vote started before the camera went down was voting to end a different
    // pause, and resuming over a camera is staff's call alone.
    [Fact]
    public void A_Lost_Camera_Ends_A_Resume_Vote_And_A_Passed_One_Never_Resumes_Over_A_Camera()
    {
        string lost = Method(Code("FiveStack.Services", "CameraSystem.cs"), "private void OnCamerasLost(");
        int inPlay = lost.IndexOf("eMatchPhase.InPlay", StringComparison.Ordinal);
        int abandoned = lost.IndexOf("match.timeoutSystem.resumeVote?.Abandon();", StringComparison.Ordinal);

        Assert.True(inPlay >= 0 && abandoned > inPlay, "a lost camera leaves a resume vote running");
        Before(lost, "match.timeoutSystem.resumeVote = null;", ".PauseMatch(");

        string request = Method(Code("FiveStack.Services", "TimeoutSystem.cs"), "public void RequestResume(");
        int passed = request.IndexOf("\"resume vote passed\"", StringComparison.Ordinal);

        Assert.True(passed >= 0, "the resume vote's success is gone");
        Assert.Matches(
            @"^""resume vote passed""\);\s*resumeVote = null;\s*if \(_cameraSystem\.IsBlocking\(\)\)\s*\{[^{}]*""camera\.cannot_resume""[^{}]*return;\s*\}\s*_matchService\s*\.GetCurrentMatch\(\)\s*\?\.ResumeMatch\(",
            request[passed..]
        );
    }

    // Behind a tactical timeout the pause is retried, and it can run out of
    // retries; a pause that never landed is still owed to the next round in play.
    [Fact]
    public void A_Camera_Pause_That_Never_Lands_Stays_Owed()
    {
        Assert.Matches(
            @"\.PauseMatch\(ePauseReason\.Camera, message, stillRequired: IsBlocking\);\s*_pauseOwed = !match\.IsPaused\(\);",
            Method(Code("FiveStack.Services", "CameraSystem.cs"), "private void OnCamerasLost(")
        );
    }

    [Fact]
    public void Cameras_Coming_Back_Only_Ask_For_A_Resume_While_Paused()
    {
        Before(
            Method(Code("FiveStack.Services", "CameraSystem.cs"), "private void OnCamerasRestored("),
            "IsPaused()",
            "\"camera.restored\""
        );
    }

    [Fact]
    public void An_Overtime_Round_End_Leaves_A_Pause_In_Place()
    {
        string ended = Method(Code("FiveStack.Events", "RoundEnd.cs"), "public HookResult OnRoundOfficiallyEnded(");

        Assert.Contains("match.MarkOvertime();", ended);
        Assert.DoesNotContain("UpdateMapStatus(eMapStatus.Overtime)", ended);
    }

    [Fact]
    public void A_New_Map_Owes_A_Pause_For_A_Camera_Still_Down()
    {
        Before(Code("FiveStack.Events", "MapChange.cs"), "EndPhase();", "_cameraSystem.NewMap();");
    }

    [Fact]
    public void A_Reconnect_Ends_A_Leavers_Vote_Once_Their_Lineup_Is_Whole()
    {
        string source = Code("FiveStack.Services", "SurrenderSystem.cs");
        string resume = Method(source, "public void ResumeIfRosterWhole()");

        Assert.Matches(
            @"if \(LeaverVoteLineupIsWhole\(match, connected\)\)\s*\{\s*surrenderingVote\?\.CancelVote\(\);\s*\}",
            resume
        );
        Before(resume, "LeaverVoteLineupIsWhole(", "RosterOwnsPause()");
        Assert.Contains(
            "_leaverVoteLineup = forLeaver ? surrenderingLineup : null;",
            Method(source, "public void SetupSurrender(")
        );
        Assert.Contains("forLeaver: true", Method(source, "private void OfferLeaverSurrender("));
        Assert.DoesNotContain("forLeaver", Code("FiveStack.Commands", "Surrender.cs"));
    }

    // The caller's side and the setting decide a tactical timeout: a playing
    // admin or organizer gets none their teammates lack, and a coach, who
    // watches from spectators, calls their own lineup's.
    [Fact]
    public void A_Tactical_Timeout_Goes_By_The_Callers_Side_And_The_Setting_Alone()
    {
        string timeout = Code("FiveStack.Services", "TimeoutSystem.cs");
        string call = Method(timeout, "public void CallTacTimeout(");

        Assert.Matches(
            @"TimeoutUtility\.TacticalTimeoutRefusal\(\s*GetTacticalTimeoutSetting\(\),\s*side == CsTeam\.Terrorist \|\| side == CsTeam\.CounterTerrorist,",
            call
        );
        Assert.DoesNotContain("CanPause(", call);
        Assert.DoesNotContain("IsAdminOrOrganizer(", call);
        Assert.DoesNotContain("player.Team ==", call);
        Before(call, "\"timeout.cannot_tac_not_live\"", "TacticalTimeoutRefusal(");
        Before(call, "IsTimeoutActive()", "TacticalTimeoutRefusal(");
        Before(call, "TacticalTimeoutRefusal(", "timeoutsAvailable == 0");

        string side = Method(timeout, "private CsTeam TimeoutSide(");

        Before(side, "_coachSystem.IsCoach(", "TeamUtility.GetLineupSide(");
        Assert.Contains("matchData.lineup_1.coach_steam_id", side);

        string resume = Method(timeout, "public void RequestResume(");

        Assert.Contains("_teamsPendingResume.Contains(side)", resume);
        Assert.Contains("_teamsPendingResume.Remove(side)", resume);
    }
}
