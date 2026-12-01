using FiveStack;
using FiveStack.Entities;
using FiveStack.Enums;
using SwiftlyS2.Shared.Players;
using Xunit;

// Anyone, spectators included, could open a .reset vote that paused the match for
// good: nothing ended it, and nobody could resume over it.
[Collection(FakeServerCollection.Name)]
public class RestoreVoteFlowTests : IDisposable
{
    private const string Spectator = "76561198000000009";
    private const float VoteSeconds = 30;

    private readonly FakeServer _server = new();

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

        AssertStillPaused(ePauseReason.Admin);
        Assert.True(_server.Timeouts.IsHeld());
        Assert.True(_server.Timeouts.ShouldRequireTeamResume());
    }

    // Held by the engine alone, as after a restore the api never answered.
    [Fact]
    public void A_Round_The_Engine_Already_Held_Stays_Held()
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
    public void The_Console_And_The_Web_Resume_Over_A_Vote()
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

        AssertStillPaused(ePauseReason.Admin);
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
        Assert.Contains(" backup.vote.open", _server.Told(player));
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
    public void A_Resume_In_A_Tactical_Timeout_Says_Why_Not()
    {
        IPlayer player = _server.Player(FakeServer.Player1);
        _server.TacticalTimeout = true;

        Resume(player);

        Assert.Contains("timeout.already_active", _server.Told(player));
    }

    [Fact]
    public void A_Resume_While_A_Round_Loads_Says_Why_Not()
    {
        IPlayer player = _server.Player(FakeServer.Player1);
        _server.PausedFor(ePauseReason.Restore);
        _server.Restore.StartLoad();

        Resume(player);

        AssertLoading(player);

        Resume(null);

        AssertLoading(player);
    }

    private void AssertLoading(IPlayer player)
    {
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
        Assert.Contains(" backup.vote.open", _server.Told(staff));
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

        _server.Backups.RestoreRound(4);

        SpinWait.SpinUntil(
            () =>
            {
                _server.Tick();
                return _server.Commands.Any(command =>
                    command.StartsWith("mp_backup_restore_load_file")
                );
            },
            TimeSpan.FromSeconds(10)
        );

        Assert.Empty(_server.BreaksTaken);
        Assert.Equal(ePauseReason.Restore, _server.Match.GetPauseReason());
    }
}
