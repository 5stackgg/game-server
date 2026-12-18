using FiveStack;
using FiveStack.Entities;
using FiveStack.Enums;
using FiveStack.Utilities;
using SwiftlyS2.Shared.Players;
using Xunit;

// Anyone, spectators included, could open a .reset vote that paused the match for
// good: nothing ended it, and nobody could resume over it.
[Collection(FakeServerCollection.Name)]
public class RestoreVoteFlowTests : IDisposable
{
    private const string Spectator = "76561198000000009";
    private const float VoteSeconds = 30;

    private FakeServer _server = new();

    public void Dispose()
    {
        _server.Dispose();
    }

    private void Reset(IPlayer player)
    {
        _server.Backups.RequestRestoreBackupRound(3, player);
        _server.Tick();
    }

    private void OpenVote()
    {
        Reset(_server.Player(FakeServer.Player1));

        Assert.True(_server.Restore.Voting, "no vote was opened");
        Assert.True(_server.EnginePaused, "the vote did not pause the match");
    }

    private void Answer(string player, bool vote)
    {
        _server.Backups.restoreRoundVote?.CastVote(_server.Player(player), vote);
        _server.Tick();
    }

    private void VoteDown()
    {
        Answer(FakeServer.Player2, false);
        Answer(FakeServer.Player3, false);
        Answer(FakeServer.Player4, false);
    }

    private void Resume(IPlayer? player)
    {
        _server.Timeouts.RequestResume(player);
        _server.Tick();
    }

    private void AssertPlaysOn()
    {
        Assert.False(_server.Backups.IsResettingRound());
        Assert.False(_server.EnginePaused, "the engine is still paused");
        Assert.Equal(eMapStatus.Live, _server.Match.GetCurrentMapStatus());
    }

    private void AssertStillPaused(ePauseReason reason)
    {
        Assert.False(_server.Backups.IsResettingRound());
        Assert.True(_server.EnginePaused, "the engine plays on");
        Assert.Equal(eMapStatus.Paused, _server.Match.GetCurrentMapStatus());
        Assert.Equal(reason, _server.Match.GetPauseReason());
    }

    [Theory]
    [InlineData(Team.Spectator)]
    [InlineData(Team.None)]
    public void Nobody_Off_The_Two_Sides_Opens_A_Vote_And_Is_Told_Why(Team team)
    {
        IPlayer spectator = _server.Join(Spectator, team);

        Reset(spectator);

        Assert.False(_server.Backups.IsResettingRound());
        Assert.Null(_server.Backups.restoreRoundVote);
        Assert.DoesNotContain("mp_pause_match", _server.Commands);
        Assert.Contains("backup.vote.not_allowed", _server.Told(spectator));
        Assert.DoesNotContain(
            "backup.vote.not_allowed",
            _server.Told(_server.Player(FakeServer.Player1))
        );
    }

    [Fact]
    public void Staff_In_Spectators_Open_No_Vote_Either()
    {
        IPlayer staff = _server.Staff(Spectator, Team.Spectator);

        Reset(staff);

        Assert.False(_server.Backups.IsResettingRound());
        Assert.Contains("backup.vote.not_allowed", _server.Told(staff));
    }

    [Theory]
    [InlineData(FakeServer.Player1)]
    [InlineData(FakeServer.Player3)]
    public void A_Player_On_Either_Side_Opens_A_Vote(string player)
    {
        Reset(_server.Player(player));

        Assert.True(_server.Restore.PlayersVoting);
        Assert.DoesNotContain("backup.vote.not_allowed", _server.Told(_server.Player(player)));
    }

    [Fact]
    public void A_Coach_Opens_A_Vote_From_Spectators()
    {
        IPlayer coach = _server.Join(FakeServer.Coach, Team.Spectator);

        Reset(coach);

        Assert.True(_server.Restore.PlayersVoting);
        Assert.True(_server.EnginePaused);
    }

    [Fact]
    public void The_Console_Restores_Without_A_Vote()
    {
        _server.Backups.RequestRestoreBackupRound(3);
        _server.Tick();

        Assert.Null(_server.Backups.restoreRoundVote);
        Assert.Single(_server.Published("restoreRound"));
    }

    [Fact]
    public void The_Web_Restores_Without_A_Vote()
    {
        Assert.Null(_server.Backups.RestoreRefusal(3));

        _server.Backups.SendRestoreRoundToBackend(3);

        Assert.Null(_server.Backups.restoreRoundVote);
        Assert.Single(_server.Published("restoreRound"));
    }

    [Fact]
    public void A_Vote_Nobody_Answers_Ends_And_Play_Goes_On()
    {
        OpenVote();

        _server.Elapse(VoteSeconds);

        AssertPlaysOn();
        Assert.Null(_server.Backups.restoreRoundVote);
    }

    [Fact]
    public void A_Vote_Voted_Down_Ends_And_Play_Goes_On()
    {
        OpenVote();

        VoteDown();

        AssertPlaysOn();
    }

    [Fact]
    public void A_Vote_In_Overtime_Goes_Back_To_Overtime()
    {
        FakeServer.Set(_server.Match, "_currentMapStatus", eMapStatus.Overtime);
        OpenVote();

        _server.Elapse(VoteSeconds);

        Assert.False(_server.EnginePaused);
        Assert.Equal(eMapStatus.Overtime, _server.Match.GetCurrentMapStatus());
    }

    // The restore's own pause included: it was there before the second vote was.
    [Theory]
    [InlineData(ePauseReason.Roster)]
    [InlineData(ePauseReason.Restore)]
    [InlineData(ePauseReason.Camera)]
    [InlineData(ePauseReason.Tech)]
    [InlineData(ePauseReason.Admin)]
    public void A_Match_Already_Paused_Stays_Paused_For_The_Same_Reason(ePauseReason reason)
    {
        _server.PausedFor(reason);
        OpenVote();

        _server.Elapse(VoteSeconds);

        AssertStillPaused(reason);
        Assert.DoesNotContain("mp_unpause_match", _server.Commands);
    }

    [Fact]
    public void A_Vote_Voted_Down_In_A_Pause_Leaves_It()
    {
        _server.PausedFor(ePauseReason.Restore);
        OpenVote();

        VoteDown();

        AssertStillPaused(ePauseReason.Restore);
    }

    [Fact]
    public void A_Tech_Pause_Still_Waits_On_Both_Teams()
    {
        _server.PausedFor(ePauseReason.Tech);
        _server.TeamsOweAResume();
        OpenVote();

        Resume(_server.Player(FakeServer.Player1));
        Resume(_server.Player(FakeServer.Player3));
        _server.Elapse(VoteSeconds);

        AssertStillPaused(ePauseReason.Tech);
        Assert.Equal(2, _server.Pending.Count);
    }

    [Fact]
    public void A_Break_Still_Waits_On_Both_Teams()
    {
        _server.OnABreak();
        OpenVote();

        _server.Timeouts.AnswerReady(_server.Player(FakeServer.Player1));
        _server.Timeouts.AnswerReady(_server.Player(FakeServer.Player3));
        _server.Elapse(VoteSeconds);

        AssertStillPaused(ePauseReason.Break);
        Assert.True(_server.Timeouts.IsBreak());
        Assert.Equal(2, _server.Pending.Count);
    }

    [Fact]
    public void A_Hold_Is_Still_A_Hold()
    {
        _server.OnAHold();
        OpenVote();

        _server.Elapse(VoteSeconds);

        AssertStillPaused(ePauseReason.Hold);
        Assert.True(_server.Timeouts.IsHeld());
        Assert.True(_server.Timeouts.ShouldRequireTeamResume());
    }

    // Held from the console, which the map's status never hears of.
    [Fact]
    public void A_Round_Paused_From_The_Console_Stays_Paused()
    {
        _server.EnginePaused = true;
        OpenVote();

        _server.Elapse(VoteSeconds);

        Assert.True(_server.EnginePaused);
        Assert.Equal(eMapStatus.Live, _server.Match.GetCurrentMapStatus());
    }

    [Fact]
    public void A_Pause_That_Lands_During_The_Vote_Outlasts_It()
    {
        OpenVote();
        _server.Match.PauseMatch(ePauseReason.Camera);

        _server.Elapse(VoteSeconds);

        AssertStillPaused(ePauseReason.Camera);
    }

    [Fact]
    public void A_Player_Missing_When_The_Vote_Ends_Is_Still_Waited_On()
    {
        OpenVote();
        _server.Match.PauseMatch(ePauseReason.Roster);
        _server.Leave(FakeServer.Player4);

        _server.Elapse(VoteSeconds);

        AssertStillPaused(ePauseReason.Roster);
    }

    // Their reconnect could not resume over the vote, and nothing else would.
    [Fact]
    public void A_Player_Who_Left_And_Came_Back_During_The_Vote_Holds_Nothing_Up()
    {
        OpenVote();
        _server.Match.PauseMatch(ePauseReason.Roster);

        _server.Elapse(VoteSeconds);

        AssertPlaysOn();
    }

    // Queued behind a tactical timeout: what it waits for is not the vote's to drop.
    [Fact]
    public void A_Break_Queued_Behind_A_Timeout_Outlasts_The_Vote()
    {
        _server.TacticalTimeout = true;
        _server.RoundsPlayed = 12;
        _server.Timeouts.StartBreak();
        OpenVote();

        _server.Elapse(VoteSeconds);
        _server.TacticalTimeout = false;
        _server.Elapse(1);

        Assert.True(_server.Timeouts.IsBreak());
        AssertStillPaused(ePauseReason.Break);
    }

    [Fact]
    public void A_Vote_That_Ends_After_The_Map_Touches_Nothing()
    {
        OpenVote();
        FakeServer.Set(_server.Match, "_currentMapStatus", eMapStatus.Finished);

        _server.Elapse(VoteSeconds);

        Assert.DoesNotContain("mp_unpause_match", _server.Commands);
        Assert.False(_server.Backups.IsResettingRound());
    }

    [Fact]
    public void A_Passed_Vote_That_Can_No_Longer_Restore_Plays_On()
    {
        OpenVote();
        _server.Map.rounds = [];

        Answer(FakeServer.Player3, true);

        AssertPlaysOn();
        Assert.Empty(_server.Published("restoreRound"));
    }

    [Fact]
    public void A_Passed_Vote_Restores()
    {
        OpenVote();

        Answer(FakeServer.Player3, true);

        Assert.Single(_server.Published("restoreRound"));
        Assert.True(_server.EnginePaused);
    }

    [Fact]
    public void A_Passed_Vote_Offline_Refuses_Plays_On()
    {
        _server.Offline();
        _server.Map.rounds = _server
            .Map.rounds.Select(backup => new BackupRound
            {
                round = backup.round,
                backup_file = backup.backup_file,
                deleted_at = "2026-12-01T00:00:00Z",
            })
            .ToArray();
        OpenVote();

        Answer(FakeServer.Player3, true);

        AssertPlaysOn();
    }

    [Fact]
    public void The_Console_Resumes_Over_A_Vote()
    {
        OpenVote();

        Resume(null);

        AssertPlaysOn();
        Assert.Null(_server.Backups.restoreRoundVote);
        Assert.False(_server.Waits(VoteSeconds), "the vote can still end");
        Assert.Contains(" timeout.admin_resumed", _server.Told(_server.Player(FakeServer.Player1)));
    }

    [Fact]
    public void Staff_Resume_Over_A_Vote()
    {
        IPlayer staff = _server.Staff(Spectator, Team.Spectator);
        OpenVote();

        Resume(staff);

        AssertPlaysOn();
    }

    [Fact]
    public void Staff_In_A_Lineup_Resume_Over_A_Vote_As_They_Resume_Over_The_Teams()
    {
        _server.Data.lineup_2.lineup_players[0].role = "administrator";
        _server.Data.options.tech_timeout_setting = "Coach";
        OpenVote();

        Resume(_server.Player(FakeServer.Player3));

        AssertPlaysOn();
        Assert.Null(_server.Timeouts.resumeVote);
    }

    // From the web too, which only offers a resume of a map that reads Paused.
    [Theory]
    [InlineData(ePauseReason.Tech)]
    [InlineData(ePauseReason.Restore)]
    [InlineData(ePauseReason.Admin)]
    public void Resuming_Over_A_Vote_Ends_The_Pause_Under_It_Too(ePauseReason reason)
    {
        _server.PausedFor(reason);
        OpenVote();

        Resume(null);

        AssertPlaysOn();
    }

    [Fact]
    public void Connected_Staff_End_A_Hold_Under_A_Vote()
    {
        IPlayer staff = _server.Staff(Spectator, Team.Spectator);
        _server.OnAHold();
        OpenVote();

        Resume(staff);

        AssertPlaysOn();
        Assert.False(_server.Timeouts.IsHeld());
    }

    [Theory]
    [InlineData("administrator")]
    [InlineData("match_organizer")]
    [InlineData("tournament_organizer")]
    public void A_Lineup_Role_Ends_Neither_A_Hold_Nor_The_Vote_Over_It(string role)
    {
        IPlayer player = _server.Player(FakeServer.Player3);
        _server.Data.lineup_2.lineup_players[0].role = role;
        _server.OnAHold();
        OpenVote();

        Resume(player);

        Assert.True(_server.Restore.PlayersVoting);
        Assert.True(_server.Timeouts.IsHeld());

        _server.Elapse(VoteSeconds);
        Resume(player);

        AssertStillPaused(ePauseReason.Hold);
        Assert.True(_server.Timeouts.IsHeld());
    }

    [Fact]
    public void A_Lineup_Role_Ends_Neither_A_Break_Nor_The_Vote_Over_It()
    {
        _server.Data.lineup_2.lineup_players[0].role = "administrator";
        _server.OnABreak();
        OpenVote();

        Resume(_server.Player(FakeServer.Player3));

        Assert.True(_server.Restore.PlayersVoting);
        Assert.True(_server.Timeouts.IsBreak());
        Assert.Equal(2, _server.Pending.Count);
    }

    [Theory]
    [InlineData(FakeServer.Player1)]
    [InlineData(FakeServer.Player3)]
    public void A_Player_Never_Resumes_Over_A_Vote_And_Is_Told_Why(string steamId)
    {
        IPlayer player = _server.Player(steamId);
        OpenVote();
        _server.Told(player);

        Resume(player);

        Assert.True(_server.Restore.PlayersVoting);
        Assert.True(_server.EnginePaused);
        Assert.Null(_server.Timeouts.resumeVote);
        Assert.Contains("backup.vote.open", _server.Told(player));
        AssertNobodyElseWasTold("backup.vote.open", steamId);
    }

    private void AssertNobodyElseWasTold(string line, string steamId)
    {
        foreach (
            string other in new[]
            {
                FakeServer.Player1,
                FakeServer.Player2,
                FakeServer.Player3,
                FakeServer.Player4,
            }.Where(other => other != steamId)
        )
        {
            Assert.DoesNotContain(
                _server.Told(_server.Player(other)),
                told => told.Contains(line)
            );
        }
    }

    // A spectator's .resume put the line on every player's screen.
    [Fact]
    public void A_Spectator_Puts_No_Line_On_The_Players_Screens()
    {
        IPlayer spectator = _server.Join(Spectator, Team.Spectator);
        OpenVote();

        Resume(spectator);

        Assert.Contains("backup.vote.open", _server.Told(spectator));
        AssertNobodyElseWasTold("backup.vote.open", Spectator);

        _server.Elapse(VoteSeconds);
        _server.Restore.StartLoad();
        Resume(spectator);

        Assert.Contains("backup.loading", _server.Told(spectator));
        AssertNobodyElseWasTold("backup.loading", Spectator);

        _server.Restore.End();
        _server.Restore.Hold(4, _server.Map.id);
        Resume(spectator);

        Assert.Contains("backup.waiting_for_vote", _server.Told(spectator));
        AssertNobodyElseWasTold("backup.waiting_for_vote", Spectator);
    }

    // Who may ask comes first.
    [Fact]
    public void A_Player_Who_May_Not_Resume_Is_Told_That_And_Not_Of_The_Vote()
    {
        IPlayer player = _server.Player(FakeServer.Player3);
        _server.Data.options.tech_timeout_setting = "Coach";
        _server.PausedFor(ePauseReason.Tech);
        _server.TeamsOweAResume();
        OpenVote();

        Resume(player);

        List<string> told = _server.Told(player);
        Assert.Contains("timeout.not_allowed.resume.coach", told);
        Assert.DoesNotContain("backup.vote.open", told);
        Assert.Equal(2, _server.Pending.Count);
    }

    // Nobody typed it, so there is nobody to tell alone.
    [Fact]
    public void A_Resume_From_The_Console_Or_The_Web_Is_Refused_To_Everyone()
    {
        OpenRecoveryVote();

        Resume(null);

        Assert.Contains(" backup.vote.open", _server.Told(_server.Player(FakeServer.Player1)));
        Assert.Contains(" backup.vote.open", _server.Told(_server.Player(FakeServer.Player3)));
    }

    [Fact]
    public void An_Abandoned_Vote_Never_Ends_A_Second_Time()
    {
        OpenVote();
        Resume(null);
        _server.Match.PauseMatch(ePauseReason.Camera);
        _server.Tick();

        _server.Elapse(VoteSeconds);

        AssertStillPaused(ePauseReason.Camera);
    }

    [Fact]
    public void A_Resume_Over_A_Vote_Waits_Out_A_Tactical_Timeout_And_Says_So()
    {
        IPlayer staff = _server.Staff(Spectator, Team.Spectator);
        OpenVote();
        _server.TacticalTimeout = true;

        Resume(staff);

        Assert.False(_server.Backups.IsResettingRound());
        Assert.DoesNotContain("mp_unpause_match", _server.Commands);
        Assert.Contains("timeout.already_active", _server.Told(staff));
    }

    [Fact]
    public void A_Resume_While_A_Round_Loads_Says_Why_Not()
    {
        IPlayer player = _server.Player(FakeServer.Player1);
        _server.PausedFor(ePauseReason.Restore);
        _server.Restore.StartLoad();

        Resume(player);

        Assert.True(_server.Restore.LoadingBackup);
        Assert.Contains("backup.loading", _server.Told(player));

        Resume(null);

        Assert.True(_server.Restore.LoadingBackup);
        Assert.Contains(" backup.loading", _server.Told(player));
    }

    [Fact]
    public void A_Resume_While_The_Round_Waits_For_Its_Vote_Says_Why_Not()
    {
        IPlayer player = _server.Player(FakeServer.Player1);
        _server.Restore.Hold(4, _server.Map.id);

        Resume(null);

        Assert.Equal(4, _server.Restore.HeldRound);
        Assert.Contains(" backup.waiting_for_vote", _server.Told(player));
    }

    private void OpenRecoveryVote()
    {
        _server.Backups.RequestRestoreBackupRound(9, null, true, recovering: true);
        _server.Tick();

        Assert.True(_server.Restore.Voting);
    }

    // A fresh server given a map whose round 24 an organizer took back after the match.
    private void ComeBackToRound23(string? undone = "2026-12-17", string? missing = null)
    {
        _server.Dispose();
        _server = new FakeServer(eMapStatus.Unknown);
        _server.RoundsPlayed = 0;
        _server.Map.status = eMapStatus.Paused.ToString();
        _server.Map.rounds = Enumerable
            .Range(0, 24)
            .Select(round => new BackupRound { round = round, backup_file = $"round {round}" })
            .Append(new BackupRound { round = 24, deleted_at = undone })
            .Where(backup => undone != null || backup.round < 24)
            .ToArray();

        if (missing != null)
        {
            _server.Leave(missing);
        }

        _server.Match.UpdateMapStatus(eMapStatus.Paused);
        _server.Tick();
    }

    private void AssertLoads23()
    {
        Assert.Equal("23", Assert.Single(_server.Published("restoreRound"))["round"].ToString());
        Assert.Equal(23, _server.Restore.OwedRound);
        Assert.Null(_server.Backups.restoreRoundVote);
    }

    [Fact]
    public void A_Round_An_Organizer_Took_Back_Loads_Without_A_Vote()
    {
        ComeBackToRound23();

        AssertLoads23();
        Assert.Equal(eMapStatus.Paused, _server.Match.GetCurrentMapStatus());
    }

    [Fact]
    public void It_Waits_For_Every_Player_And_Says_So()
    {
        ComeBackToRound23(missing: FakeServer.Player4);

        List<string> told = _server.Told(_server.Player(FakeServer.Player1));
        Assert.Empty(_server.Published("restoreRound"));
        Assert.Equal(23, _server.Restore.HeldRound);
        Assert.Contains(" backup.refused.reconnect", told);
        Assert.DoesNotContain(" backup.waiting_for_vote", told);

        _server.Join(FakeServer.Player4, Team.T);
        _server.Backups.OfferPendingRestore();
        _server.Tick();

        AssertLoads23();
    }

    [Fact]
    public void A_Player_Leaving_Before_It_Loads_Is_Waited_For_And_No_Vote_Opens()
    {
        ComeBackToRound23();
        AssertLoads23();

        _server.Leave(FakeServer.Player4);
        _server.Backups.RestoreRound(23);
        _server.Tick();

        Assert.Equal(23, _server.Restore.HeldRound);
        Assert.Null(_server.Backups.restoreRoundVote);
        Assert.Empty(_server.Published("restoreRound"));

        _server.Join(FakeServer.Player4, Team.T);
        _server.Backups.OfferPendingRestore();
        _server.Tick();

        AssertLoads23();
    }

    // Going live starts the demo and sets the rounds a map is played to.
    [Fact]
    public void A_Server_That_Takes_A_Map_Over_In_Overtime_Goes_Live_On_It_Once()
    {
        int WentLive() => _server.Commands.Count(command => command.StartsWith("exec 5stack."));
        _server.PausedFor(ePauseReason.Restore);
        _server.Overtime = 1;

        _server.Match.ResumeMatch();
        _server.Tick();

        Assert.Equal(eMapStatus.Overtime, _server.Match.GetCurrentMapStatus());
        int execs = WentLive();
        Assert.True(execs > 0, "the map never went live");

        _server.PausedFor(ePauseReason.Admin);
        _server.Match.ResumeMatch();
        _server.Tick();

        Assert.Equal(eMapStatus.Overtime, _server.Match.GetCurrentMapStatus());
        Assert.Equal(execs, WentLive());
    }

    // Sent over and over, a round that never loads would never let go.
    [Fact]
    public void One_That_Never_Loads_Goes_To_A_Vote()
    {
        ComeBackToRound23();

        _server.Elapse(RoundRestoreState.OwedSeconds);

        Assert.True(_server.Restore.Voting);
        Assert.Single(_server.Published("restoreRound"));
    }

    [Fact]
    public void A_Server_That_Only_Crashed_Still_Asks()
    {
        ComeBackToRound23(undone: null);

        Assert.True(_server.Restore.Voting);
        Assert.Empty(_server.Published("restoreRound"));
    }

    // Failing, it plays the map again from 0-0.
    [Fact]
    public void A_Recovery_Vote_Has_No_End()
    {
        OpenRecoveryVote();

        Assert.False(_server.Waits(VoteSeconds));

        _server.Elapse(VoteSeconds);

        Assert.True(_server.Restore.Voting);
        Assert.Empty(_server.Published("restoreRound"));
    }

    [Fact]
    public void Nobody_Resumes_Over_A_Recovery_Vote()
    {
        IPlayer staff = _server.Staff(Spectator, Team.Spectator);
        OpenRecoveryVote();

        Resume(staff);
        Resume(null);

        Assert.True(_server.Restore.Voting);
        Assert.NotNull(_server.Backups.restoreRoundVote);
        Assert.Contains("backup.vote.open", _server.Told(staff));
    }

    private void PassVote()
    {
        Answer(FakeServer.Player3, true);

        Assert.Null(_server.Backups.restoreRoundVote);
        Assert.False(_server.Restore.Voting, "the vote did not pass");
    }

    private void RestoreIsRefused()
    {
        _server.Map.rounds = [];
        _server.Backups.RestoreRound(3);
        _server.Tick();
    }

    // Once a vote's restore is sent the api has undone its rounds, and play going
    // past them deletes them for good, so nothing here may resume it but a person.
    private void AssertWaitsForSomeone(ePauseReason reason = ePauseReason.Restore)
    {
        _server.ElapseAll();

        AssertStillPaused(reason);
        Assert.DoesNotContain("mp_unpause_match", _server.Commands);
    }

    private void AssertTheApiHeardOnce()
    {
        Dictionary<string, object> status = Assert.Single(_server.Published("mapStatus"));

        Assert.Equal("Paused", status["status"]);
        Assert.Equal("Restore", status["pause_reason"]);
    }

    [Theory]
    [InlineData(eMapStatus.Live)]
    [InlineData(eMapStatus.Overtime)]
    public void A_Passed_Vote_Pauses_The_Map_For_Its_Restore(eMapStatus status)
    {
        FakeServer.Set(_server.Match, "_currentMapStatus", status);
        OpenVote();
        PassVote();

        AssertStillPaused(ePauseReason.Restore);
        AssertTheApiHeardOnce();
    }

    // Ten rounds in, .reset 5: the api undoes rounds 5 to 10 when it hears of it, and
    // the score of round 12 would delete them.
    [Fact]
    public void Rounds_The_Api_Undid_Are_Not_Played_Over_When_A_Player_Drops_Before_The_Load()
    {
        _server.RoundsPlayed = 10;
        _server.Backups.RequestRestoreBackupRound(4, _server.Player(FakeServer.Player1));
        _server.Tick();
        PassVote();

        Assert.Single(_server.Published("restoreRound"));

        _server.Leave(FakeServer.Player4);
        _server.Backups.RestoreRound(4);
        _server.Tick();

        AssertWaitsForSomeone();

        _server.Join(FakeServer.Player4, Team.T);
        _server.Surrender.ResumeIfRosterWhole();
        _server.Tick();

        AssertWaitsForSomeone();
    }

    // The api refused it, or could not reach the server: neither says anything.
    [Fact]
    public void A_Passed_Vote_Whose_Restore_Never_Comes_Waits_For_Someone()
    {
        OpenVote();
        PassVote();
        _server.Unacknowledged("restoreRound");

        AssertWaitsForSomeone();
        Assert.True(_server.Events.IsPending("restoreRound"), "it can no longer come late");
    }

    [Fact]
    public void A_Restore_Refused_For_Its_Backup_Waits_For_Someone()
    {
        OpenVote();
        PassVote();

        RestoreIsRefused();

        AssertWaitsForSomeone();
    }

    private void WaitFor(Func<bool> done)
    {
        Assert.True(
            SpinWait.SpinUntil(
                () =>
                {
                    _server.Tick();
                    return done();
                },
                TimeSpan.FromSeconds(10)
            )
        );
    }

    private void WaitForTheLoad()
    {
        WaitFor(() =>
            _server.Commands.Any(command => command.StartsWith("mp_backup_restore_load_file"))
        );
    }

    private void Loaded(int round)
    {
        _server.Backups.RestoreRound(round);
        WaitForTheLoad();
    }

    [Fact]
    public void A_Load_Cancels_A_Restart_That_Is_Still_To_Come()
    {
        _server.Commands.Add("mp_restartgame 1");

        Loaded(3);

        int load = _server.Commands.FindIndex(command =>
            command.StartsWith("mp_backup_restore_load_file")
        );
        string last = _server.Commands.Take(load).Last(command => command.StartsWith("mp_restartgame"));

        Assert.Equal("mp_restartgame 0", last);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_Backup_That_Cannot_Be_Written_Waits_For_Someone(bool offline)
    {
        if (offline)
        {
            _server.Offline();
        }

        OpenVote();
        Directory.Delete(Path.Join(_server.GameDirectory, "csgo"), true);
        PassVote();

        if (!offline)
        {
            _server.Backups.RestoreRound(3);
        }

        WaitFor(() => !_server.Restore.LoadingBackup);

        AssertWaitsForSomeone();
    }

    [Fact]
    public void A_Passed_Vote_Offline_Loads_And_Waits_For_Someone()
    {
        _server.Offline();
        OpenVote();
        PassVote();
        WaitForTheLoad();

        AssertWaitsForSomeone();
    }

    [Theory]
    [InlineData(ePauseReason.Restore)]
    [InlineData(ePauseReason.Camera)]
    [InlineData(ePauseReason.Tech)]
    [InlineData(ePauseReason.Admin)]
    public void A_Pause_That_Was_There_Keeps_Its_Reason(ePauseReason reason)
    {
        _server.PausedFor(reason);
        OpenVote();
        PassVote();

        RestoreIsRefused();

        AssertWaitsForSomeone(reason);
    }

    [Fact]
    public void A_Break_A_Vote_Passed_In_Still_Waits_On_Both_Teams()
    {
        _server.OnABreak();
        OpenVote();
        PassVote();

        RestoreIsRefused();

        AssertWaitsForSomeone(ePauseReason.Break);
        Assert.True(_server.Timeouts.IsBreak());
        Assert.Equal(2, _server.Pending.Count);
    }

    [Fact]
    public void A_Hold_A_Vote_Passed_In_Is_Still_A_Hold()
    {
        _server.OnAHold();
        OpenVote();
        PassVote();

        RestoreIsRefused();

        AssertWaitsForSomeone(ePauseReason.Hold);
        Assert.True(_server.Timeouts.IsHeld());
    }

    // A roster pause ends by itself, and the console's is one the map never hears of.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_Pause_Nobody_Would_Have_To_End_Is_The_Restores(bool roster)
    {
        if (roster)
        {
            _server.PausedFor(ePauseReason.Roster);
        }

        _server.EnginePaused = true;
        OpenVote();
        PassVote();
        RestoreIsRefused();

        _server.Surrender.ResumeIfRosterWhole();
        _server.Tick();

        AssertWaitsForSomeone();
    }

    [Theory]
    [InlineData(ePauseReason.Camera)]
    [InlineData(ePauseReason.Tech)]
    [InlineData(ePauseReason.Admin)]
    public void A_Pause_That_Lands_After_The_Vote_Keeps_Its_Reason(ePauseReason reason)
    {
        OpenVote();
        PassVote();
        _server.Match.PauseMatch(reason);

        RestoreIsRefused();

        AssertWaitsForSomeone(reason);
    }

    [Fact]
    public void A_Player_Who_Drops_And_Comes_Back_After_The_Vote_Resumes_Nothing()
    {
        OpenVote();
        PassVote();
        _server.Leave(FakeServer.Player4);
        _server.Match.PauseMatch(ePauseReason.Roster);

        _server.Join(FakeServer.Player4, Team.T);
        _server.Surrender.ResumeIfRosterWhole();
        _server.Tick();

        AssertWaitsForSomeone();
    }

    // The round started, so the break armed itself over the restore's pause.
    [Fact]
    public void A_Break_That_Started_After_The_Vote_Is_Left_Alone()
    {
        OpenVote();
        PassVote();
        _server.RoundsPlayed = 12;
        _server.Timeouts.StartBreak();
        _server.Tick();

        RestoreIsRefused();

        AssertWaitsForSomeone(ePauseReason.Break);
        Assert.True(_server.Timeouts.IsBreak());
    }

    // CS2 drops any pause it was given during a tactical timeout when that ends.
    [Fact]
    public void A_Vote_Passed_In_A_Tactical_Timeout_Is_Paused_For_Once_It_Ends()
    {
        _server.TacticalTimeout = true;
        OpenVote();
        PassVote();

        _server.TacticalTimeout = false;
        _server.EnginePaused = false;

        AssertWaitsForSomeone();
        AssertTheApiHeardOnce();
    }

    [Fact]
    public void A_Second_Vote_That_Fails_Leaves_The_First_Ones_Pause()
    {
        OpenVote();
        PassVote();
        OpenVote();

        AssertWaitsForSomeone();
        Assert.Null(_server.Backups.restoreRoundVote);
    }

    [Fact]
    public void A_Restore_That_Comes_Late_Loads_And_Ends_Like_Any_Other()
    {
        OpenVote();
        PassVote();
        _server.ElapseAll();

        Loaded(3);

        AssertWaitsForSomeone();
        AssertTheApiHeardOnce();

        Resume(_server.Player(FakeServer.Player1));

        AssertPlaysOn();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(FakeServer.Player1)]
    [InlineData(Spectator)]
    public void The_Console_A_Player_And_Staff_Each_End_A_Passed_Votes_Pause(string? steamId)
    {
        IPlayer staff = _server.Staff(Spectator, Team.Spectator);
        OpenVote();
        PassVote();
        RestoreIsRefused();

        Resume(steamId == null ? null : _server.Player(steamId));

        AssertPlaysOn();
    }

    [Fact]
    public void A_Round_Is_Restored_Again_From_A_Passed_Votes_Pause()
    {
        OpenVote();
        PassVote();
        _server.Leave(FakeServer.Player4);
        _server.Backups.RestoreRound(3);
        _server.Tick();
        _server.Join(FakeServer.Player4, Team.T);
        Assert.Single(_server.Published("restoreRound"));

        _server.Backups.RequestRestoreBackupRound(3);
        _server.Tick();

        Assert.Single(_server.Published("restoreRound"));

        Loaded(3);

        AssertWaitsForSomeone();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(FakeServer.Player1)]
    public void A_Break_Owed_To_A_Passed_Vote_Starts_When_It_Is_Resumed(string? steamId)
    {
        OpenVote();
        _server.RoundsPlayed = 12;
        _server.Timeouts.StartBreak();
        PassVote();

        RestoreIsRefused();

        AssertWaitsForSomeone();
        Assert.False(_server.Timeouts.IsBreak());

        Resume(steamId == null ? null : _server.Player(steamId));

        Assert.True(_server.Timeouts.IsBreak());
        AssertStillPaused(ePauseReason.Break);
    }

    private bool HintShows()
    {
        IPlayer player = _server.Player(FakeServer.Player1);
        _server.Told(player);
        _server.Repeat();

        return _server.Told(player).Any(line => line.Contains("match.resume_hint"));
    }

    [Fact]
    public void No_Resume_Hint_While_The_Restore_Is_On_Its_Way()
    {
        OpenVote();
        PassVote();

        Assert.False(HintShows(), "players are told to resume before the load");

        Loaded(3);

        Assert.False(HintShows(), "players are told to resume while it loads");

        _server.Elapse(5);

        Assert.True(HintShows());
    }

    [Fact]
    public void No_Resume_Hint_Over_A_Pause_That_Was_There_Either()
    {
        _server.Match.PauseMatch(ePauseReason.Tech);
        _server.Tick();

        Assert.True(HintShows());

        OpenVote();
        PassVote();

        Assert.False(HintShows());
    }

    [Fact]
    public void The_Resume_Hint_Shows_Once_The_Restore_Is_Refused()
    {
        OpenVote();
        PassVote();
        RestoreIsRefused();

        Assert.True(HintShows());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_Resume_Hint_Shows_Once_The_Load_Fails(bool offline)
    {
        if (offline)
        {
            _server.Offline();
        }

        OpenVote();
        Directory.Delete(Path.Join(_server.GameDirectory, "csgo"), true);
        PassVote();

        if (!offline)
        {
            _server.Backups.RestoreRound(3);
        }

        WaitFor(() => !_server.Restore.LoadingBackup);

        Assert.True(HintShows());
    }

    [Fact]
    public void The_Resume_Hint_Shows_By_Itself_When_The_Restore_Does_Not_Come()
    {
        OpenVote();
        PassVote();

        _server.Restore.ExpectLoad(
            DateTime.UtcNow.AddSeconds(1 - RoundRestoreState.ExpectedSeconds)
        );
        Assert.False(HintShows());

        _server.Restore.ExpectLoad(DateTime.UtcNow.AddSeconds(-RoundRestoreState.ExpectedSeconds));
        Assert.True(HintShows());
    }

    [Fact]
    public void A_Player_Can_Resume_While_The_Restore_Is_On_Its_Way()
    {
        OpenVote();
        PassVote();

        Resume(_server.Player(FakeServer.Player1));

        AssertPlaysOn();
    }

    // What a refetch does with the status the api answered.
    private void Refetched(eMapStatus status, int? asOf, bool sameMap = true)
    {
        _server.Match.TakeStatus(status, _server.Match.MissesOurStatus(asOf) && sameMap);
        _server.Tick();
        _server.Tick();
    }

    // The socket was down when the vote passed, so the api still has the map Live.
    [Theory]
    [InlineData(eMapStatus.Live)]
    [InlineData(eMapStatus.Overtime)]
    public void A_Refetch_Behind_On_The_Pause_Leaves_It(eMapStatus stale)
    {
        OpenVote();
        PassVote();
        _server.Unacknowledged("mapStatus");

        Refetched(stale, _server.Match.MapStatusAsOf());

        AssertWaitsForSomeone();
    }

    // Answered as the api was before the status reached it, and applied after.
    [Fact]
    public void A_Refetch_That_Comes_After_The_Acknowledgement_Leaves_It_Too()
    {
        OpenVote();
        PassVote();
        _server.Unacknowledged("mapStatus");
        int? asOf = _server.Match.MapStatusAsOf();

        _server.Acknowledge();
        Refetched(eMapStatus.Live, asOf);

        AssertWaitsForSomeone();
    }

    [Fact]
    public void A_Refetch_Asked_For_Before_The_Pause_Leaves_It()
    {
        int? asOf = _server.Match.MapStatusAsOf();
        OpenVote();
        PassVote();

        Refetched(eMapStatus.Live, asOf);

        AssertWaitsForSomeone();
    }

    [Fact]
    public void A_Refetch_Behind_On_A_Resume_Pauses_Nothing()
    {
        _server.PausedFor(ePauseReason.Tech);
        Resume(null);
        _server.Unacknowledged("mapStatus");

        Refetched(eMapStatus.Paused, _server.Match.MapStatusAsOf());

        AssertPlaysOn();
    }

    [Fact]
    public void A_Refetch_That_Has_Our_Status_Is_Taken()
    {
        OpenVote();
        PassVote();

        Refetched(eMapStatus.Live, _server.Match.MapStatusAsOf());

        Assert.Equal(eMapStatus.Live, _server.Match.GetCurrentMapStatus());
    }

    // Ended, forfeited or started over while the socket was down.
    [Theory]
    [InlineData(eMapStatus.Finished)]
    [InlineData(eMapStatus.WaitingForTV)]
    [InlineData(eMapStatus.Surrendered)]
    [InlineData(eMapStatus.Warmup)]
    public void What_The_Api_Decided_Wins_Over_A_Status_Of_Ours(eMapStatus decided)
    {
        OpenVote();
        PassVote();
        _server.Unacknowledged("mapStatus");

        _server.Match.TakeStatus(
            decided,
            _server.Match.MissesOurStatus(_server.Match.MapStatusAsOf())
        );

        Assert.Equal(decided, _server.Match.GetCurrentMapStatus());
    }

    [Fact]
    public void Another_Maps_Status_Wins_Too()
    {
        OpenVote();
        PassVote();
        _server.Unacknowledged("mapStatus");

        Refetched(eMapStatus.Live, _server.Match.MapStatusAsOf(), sameMap: false);

        Assert.Equal(eMapStatus.Live, _server.Match.GetCurrentMapStatus());
    }

    // Round 13 starts with the vote still open and a player gone.
    [Fact]
    public void A_Player_Missing_At_A_Break_A_Vote_Holds_Off_Is_Charged_Once_It_Is_Over()
    {
        OpenVote();
        _server.RoundsPlayed = 12;
        _server.Leave(FakeServer.Player4);
        _server.Timeouts.StartBreak();

        Assert.True(_server.Timeouts.HoldForRoster(_server.Connected));
        _server.Match.PauseMatch(ePauseReason.Roster);
        Assert.Equal(0, _server.TimeoutsUsed(_server.Data.lineup_2_id));

        _server.Elapse(VoteSeconds);

        Assert.True(_server.Timeouts.IsBreak());
        Assert.Equal(0, _server.TimeoutsUsed(_server.Data.lineup_2_id));

        _server.Timeouts.AnswerReady(_server.Player(FakeServer.Player1));
        _server.Timeouts.AnswerReady(_server.Player(FakeServer.Player3));
        _server.Tick();

        AssertStillPaused(ePauseReason.Roster);
        Assert.Equal(1, _server.TimeoutsUsed(_server.Data.lineup_2_id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Restart_Map_Takes_A_Votes_Pause_Off(bool passed)
    {
        OpenVote();

        if (passed)
        {
            PassVote();
        }

        _server.RestartMap();

        Assert.True(_server.Match.IsWarmup());
        Assert.False(_server.EnginePaused);
    }

    [Fact]
    public void A_Break_Due_During_A_Vote_Starts_When_It_Ends()
    {
        OpenVote();
        _server.RoundsPlayed = 12;
        _server.Timeouts.StartBreak();

        Assert.False(_server.Timeouts.IsBreak());

        _server.Elapse(VoteSeconds);

        Assert.True(_server.Timeouts.IsBreak());
        AssertStillPaused(ePauseReason.Break);
        Assert.Equal(2, _server.Pending.Count);
    }

    [Fact]
    public void A_Break_Due_During_A_Vote_Starts_When_It_Is_Resumed_Over()
    {
        OpenVote();
        _server.RoundsPlayed = 12;
        _server.Timeouts.StartBreak();

        Resume(null);

        Assert.True(_server.Timeouts.IsBreak());
        AssertStillPaused(ePauseReason.Break);
    }

    [Fact]
    public void A_Break_Due_During_A_Vote_In_A_Tech_Pause_Waits_For_The_Pause()
    {
        _server.PausedFor(ePauseReason.Tech);
        OpenVote();
        _server.RoundsPlayed = 12;
        _server.Timeouts.StartBreak();

        _server.Elapse(VoteSeconds);

        AssertStillPaused(ePauseReason.Tech);

        Resume(null);

        Assert.True(_server.Timeouts.IsBreak());
        AssertStillPaused(ePauseReason.Break);
    }

    private void TakeBreak(int round)
    {
        _server.RoundsPlayed = round;
        _server.Timeouts.StartBreak();
        _server.Tick();

        Assert.True(_server.Timeouts.IsBreak(), $"no break before round {round + 1}");

        Resume(null);
        _server.Timeouts.StartBreak();

        Assert.False(_server.Timeouts.IsBreak(), $"two breaks before round {round + 1}");
    }

    // The engine's and the plugin's share of a loaded backup.
    private void Load(int round)
    {
        _server.Timeouts.GiveBackBreaks(round);
        _server.Timeouts.EndBreakFor(ePauseReason.Restore);
        _server.Match.PauseMatch(ePauseReason.Restore);
        _server.RoundsPlayed = round;
        Resume(null);
    }

    [Theory]
    [InlineData(13)]
    [InlineData(20)]
    public void A_Half_Played_Again_Gets_Its_Break_Again_Once(int restoredFrom)
    {
        TakeBreak(12);
        _server.RoundsPlayed = restoredFrom;

        Load(4);

        TakeBreak(12);
    }

    [Fact]
    public void A_Restore_From_Overtime_Into_The_First_Half_Gives_Back_Every_Break()
    {
        TakeBreak(12);
        TakeBreak(24);
        TakeBreak(30);

        Load(4);

        TakeBreak(12);
        TakeBreak(24);
        TakeBreak(30);
    }

    [Fact]
    public void A_Restore_After_A_Break_Leaves_It_Taken()
    {
        TakeBreak(12);
        TakeBreak(24);
        _server.RoundsPlayed = 26;

        Load(14);

        _server.RoundsPlayed = 12;
        _server.Timeouts.StartBreak();

        Assert.False(_server.Timeouts.IsBreak());
        TakeBreak(24);
    }

    [Fact]
    public void A_Restore_Gives_Back_No_Other_Maps_Breaks()
    {
        (Guid, int) elsewhere = (Guid.NewGuid(), 12);
        _server.BreaksTaken.Add(elsewhere);

        Load(4);

        Assert.Contains(elsewhere, _server.BreaksTaken);
    }

    [Fact]
    public void The_Load_Itself_Gives_The_Breaks_Back()
    {
        TakeBreak(12);
        _server.RoundsPlayed = 20;

        Loaded(4);

        Assert.Empty(_server.BreaksTaken);
        Assert.Equal(ePauseReason.Restore, _server.Match.GetPauseReason());
    }

    // .reset 13, from later in the half. The key is freed, but CS2 starts the round
    // while the backup still loads, and that start is skipped: the match goes on
    // from round 13 with no second halftime, as it did before.
    [Fact]
    public void A_Restore_To_The_Round_After_The_Break_Frees_It_And_Starts_No_Second_One()
    {
        TakeBreak(12);
        _server.RoundsPlayed = 15;

        Loaded(12);

        Assert.Empty(_server.BreaksTaken);

        _server.RoundsPlayed = 12;

        Assert.True(_server.Backups.HoldsRoundResults(), "the round start is not skipped");

        _server.Timeouts.StartBreak();
        _server.Elapse(5);

        Assert.False(_server.Timeouts.IsBreak());
        AssertStillPaused(ePauseReason.Restore);

        Resume(null);

        AssertPlaysOn();
        Assert.False(_server.Timeouts.IsBreak());
        Assert.Empty(_server.BreaksTaken);
    }
}
