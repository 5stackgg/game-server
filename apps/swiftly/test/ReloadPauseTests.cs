using FiveStack;
using FiveStack.Entities;
using FiveStack.Enums;
using SwiftlyS2.Shared.Players;
using Xunit;

// A plugin that reloads mid-pause knows only that the map is paused, and the
// reason kept with it.
[Collection(FakeServerCollection.Name)]
public class ReloadPauseTests : IDisposable
{
    private const string Admin = "76561198000000009";
    private const int Halftime = 12;

    private FakeServer _server = null!;

    public void Dispose()
    {
        _server?.Dispose();
    }

    private void Reload(string? kept, int roundsPlayed = 5, Action? before = null)
    {
        _server?.Dispose();
        _server = new FakeServer(eMapStatus.Unknown);
        _server.EnginePaused = true;
        _server.RoundsPlayed = roundsPlayed;
        _server.Map.status = eMapStatus.Paused.ToString();
        _server.Map.pause_reason = kept;
        _server.Map.rounds = _server
            .Map.rounds.Where(backup => backup.round <= roundsPlayed)
            .ToArray();
        before?.Invoke();

        _server.Match.UpdateMapStatus(eMapStatus.Paused);
        _server.Tick();
    }

    private void AssertPaused(ePauseReason reason)
    {
        Assert.Equal(eMapStatus.Paused, _server.Match.GetCurrentMapStatus());
        Assert.Equal(reason, _server.Match.GetPauseReason());
        Assert.True(_server.EnginePaused);
    }

    private void AssertPlaying()
    {
        Assert.Equal(eMapStatus.Live, _server.Match.GetCurrentMapStatus());
        Assert.False(_server.EnginePaused);
    }

    private void Resume(string? steamId)
    {
        _server.Timeouts.RequestResume(steamId == null ? null : _server.Player(steamId));
        _server.Tick();
    }

    [Fact]
    public void A_Break_Comes_Back_As_A_Break()
    {
        Reload("Break", Halftime);

        AssertPaused(ePauseReason.Break);
        Assert.True(_server.Timeouts.IsBreak());
        Assert.Equal(2, _server.Pending.Count);

        _server.Timeouts.AnswerReady(_server.Player(FakeServer.Player1));

        Assert.True(_server.Timeouts.IsBreak());

        _server.Timeouts.AnswerReady(_server.Player(FakeServer.Player3));
        _server.Tick();

        AssertPlaying();
    }

    [Fact]
    public void A_Break_That_Came_Back_Is_Not_Taken_Twice()
    {
        Reload("Break", Halftime);
        Resume(null);

        _server.Timeouts.StartBreak();

        Assert.False(_server.Timeouts.IsBreak());
    }

    // The match has moved on from the break the reason is from.
    [Theory]
    [InlineData(5)]
    [InlineData(13)]
    public void A_Break_That_Is_None_Here_Is_An_Admin_Pause(int roundsPlayed)
    {
        Reload("Break", roundsPlayed);

        AssertPaused(ePauseReason.Admin);
        Assert.False(_server.Timeouts.IsBreak());
        Assert.False(_server.Timeouts.ShouldRequireTeamResume());
    }

    [Theory]
    [InlineData(Halftime)]
    [InlineData(5)]
    public void A_Hold_Comes_Back_As_A_Hold(int roundsPlayed)
    {
        Reload("Hold", roundsPlayed);

        AssertPaused(ePauseReason.Hold);
        Assert.True(_server.Timeouts.IsHeld());
        Assert.False(_server.Timeouts.IsBreak());
        Assert.DoesNotContain(
            "break.halftime",
            _server.Told(_server.Player(FakeServer.Player1))
        );
    }

    [Fact]
    public void Players_Never_End_A_Hold_That_Came_Back()
    {
        Reload("Hold", Halftime);

        Resume(FakeServer.Player1);
        Resume(FakeServer.Player3);

        AssertPaused(ePauseReason.Hold);
        Assert.True(_server.Timeouts.IsHeld());
        Assert.Contains("break.held", _server.Told(_server.Player(FakeServer.Player3)));
    }

    // The hold is the break, so it is not owed another.
    [Theory]
    [InlineData(Admin)]
    [InlineData(null)]
    public void Staff_End_A_Hold_That_Came_Back_And_No_Break_Follows(string? staff)
    {
        Reload("Hold", Halftime);
        _server.Staff(Admin, Team.Spectator);

        Resume(staff);
        AssertPlaying();

        _server.Timeouts.StartBreak();

        AssertPlaying();
        Assert.False(_server.Timeouts.IsHeld());
        Assert.False(_server.Timeouts.IsBreak());
    }

    // Players end an admin pause, so it never comes back as a hold only staff end.
    [Theory]
    [InlineData(5)]
    [InlineData(Halftime)]
    public void An_Admin_Pause_Comes_Back_As_One_Players_End(int roundsPlayed)
    {
        Reload("Admin", roundsPlayed);

        AssertPaused(ePauseReason.Admin);
        Assert.False(_server.Timeouts.IsHeld());
        Assert.False(_server.Timeouts.IsBreak());
        Assert.False(_server.Timeouts.ShouldRequireTeamResume());

        Resume(FakeServer.Player1);

        if (roundsPlayed == Halftime)
        {
            AssertBreak();
        }
        else
        {
            AssertPlaying();
        }
    }

    private void AssertBreak()
    {
        AssertPaused(ePauseReason.Break);
        Assert.True(_server.Timeouts.IsBreak());
        Assert.Equal(2, _server.Pending.Count);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(Halftime)]
    public void A_Tech_Pause_Waits_On_Both_Teams_Again(int roundsPlayed)
    {
        Reload("Tech", roundsPlayed);

        AssertPaused(ePauseReason.Tech);
        Assert.False(_server.Timeouts.IsBreak());
        Assert.Equal(2, _server.Pending.Count);

        Resume(FakeServer.Player1);

        AssertPaused(ePauseReason.Tech);

        Resume(FakeServer.Player3);

        if (roundsPlayed == Halftime)
        {
            AssertBreak();
        }
        else
        {
            AssertPlaying();
        }
    }

    // With no reason to go by a reload here was the break, whatever it really was.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Break")]
    [InlineData("Admin")]
    [InlineData("Tech")]
    [InlineData("Roster")]
    [InlineData("Camera")]
    [InlineData("Restore")]
    public void A_Reload_In_A_Break_Round_Never_Loses_The_Break(string? kept)
    {
        Reload(
            kept,
            Halftime,
            () =>
            {
                CameraDown();
                _server.Data.options.camera_required = kept == "Camera";
                if (kept == "Roster")
                {
                    _server.Leave(FakeServer.Player4);
                }
            }
        );

        if (!_server.Timeouts.IsBreak())
        {
            AssertPaused(Enum.Parse<ePauseReason>(kept!));
            Resume(null);
        }

        AssertBreak();

        Resume(null);
        _server.Timeouts.StartBreak();

        Assert.False(_server.Timeouts.IsBreak());
        AssertPlaying();
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Tech")]
    [InlineData("Restore")]
    public void With_Breaks_Off_No_Break_Follows(string kept)
    {
        Reload(kept, Halftime, () => _server.Data.options.halftime_pausematch = false);

        AssertPaused(Enum.Parse<ePauseReason>(kept));

        Resume(null);

        AssertPlaying();
    }

    [Fact]
    public void Before_Overtime_The_Break_Follows_Only_A_Tied_Score()
    {
        Reload("Tech", 24);
        Resume(null);

        AssertBreak();
    }

    // Called after halftime was over, in the same freeze time. What was taken went
    // with the old plugin, so the break is given again, as it was with no reason.
    [Fact]
    public void A_Tech_Pause_Called_After_Halftime_Gives_A_Second_One()
    {
        _server = new FakeServer { RoundsPlayed = Halftime };
        _server.Timeouts.StartBreak();
        Resume(null);
        _server.Timeouts.RequestPause(_server.Player(FakeServer.Player1));
        _server.Tick();

        ReloadFromWhatWasSent(Halftime);
        AssertPaused(ePauseReason.Tech);

        Resume(null);

        AssertBreak();
    }

    // Read as no break at all, and an admin pause to the players. It is still the
    // break to the next reload.
    [Theory]
    [InlineData("Break", ePauseReason.Admin)]
    [InlineData("Hold", ePauseReason.Hold)]
    [InlineData("Admin", ePauseReason.Admin)]
    [InlineData("Tech", ePauseReason.Tech)]
    [InlineData("Restore", ePauseReason.Restore)]
    public void Rules_That_Cannot_Be_Read_Yet_Change_No_Kept_Reason(
        string kept,
        ePauseReason reason
    )
    {
        Reload(
            kept,
            Halftime,
            () =>
            {
                _server.Map.rounds = [];
                _server.RulesReadable = false;
            }
        );

        AssertPaused(reason);
        Assert.Equal(kept == "Hold", _server.Timeouts.IsHeld());
        Assert.Equal(new[] { $"Paused {kept}" }, Sent().ToArray());
    }

    [Fact]
    public void Rules_That_Cannot_Be_Read_Yet_Change_No_Reason_Kept_Offline()
    {
        Reload(
            "Break",
            Halftime,
            () =>
            {
                _server.Offline();
                _server.Map.rounds = [];
                _server.RulesReadable = false;
            }
        );

        Assert.Equal("Paused", _server.Map.status);
        Assert.Equal("Break", _server.Map.pause_reason);
    }

    [Fact]
    public void A_Roster_Pause_Waits_For_The_Player_Still_Missing()
    {
        Reload("Roster", before: () => _server.Leave(FakeServer.Player4));

        AssertPaused(ePauseReason.Roster);
        Assert.True(_server.Timeouts.HoldsForRoster());
        Assert.NotNull(_server.Timeouts.ReconnectTimeoutSecondsLeft());

        _server.Elapse(120);
        AssertPaused(ePauseReason.Roster);

        _server.Elapse(120);
        AssertPlaying();
    }

    [Fact]
    public void A_Roster_Pause_Ends_When_Its_Player_Is_Back()
    {
        Reload("Roster", before: () => _server.Leave(FakeServer.Player4));

        _server.Join(FakeServer.Player4, Team.T);
        _server.Surrender.ResumeIfRosterWhole();
        _server.Tick();

        AssertPlaying();
    }

    [Fact]
    public void A_Roster_Pause_Whose_Player_Came_Back_During_The_Reload_Is_Over()
    {
        Reload("Roster");

        AssertPlaying();
    }

    [Fact]
    public void A_Lan_Roster_Pause_Waits_For_Someone_At_The_Table()
    {
        Reload("Roster", before: () => _server.Data.is_lan = true);

        AssertPaused(ePauseReason.Roster);
    }

    [Fact]
    public void A_Roster_Pause_In_A_Break_Round_Comes_Before_The_Break()
    {
        Reload("Roster", Halftime, () => _server.Leave(FakeServer.Player4));

        AssertPaused(ePauseReason.Roster);
        Assert.False(_server.Timeouts.IsBreak());

        _server.Join(FakeServer.Player4, Team.T);
        _server.Surrender.ResumeIfRosterWhole();
        _server.Tick();

        AssertBreak();
    }

    private void CameraDown()
    {
        _server.Data.options.camera_required = true;
        _server.Data.lineup_2.lineup_players[0].camera_ok = false;
    }

    [Fact]
    public void A_Camera_Pause_Still_Waits_On_The_Camera()
    {
        Reload("Camera", before: CameraDown);

        AssertPaused(ePauseReason.Camera);

        Resume(FakeServer.Player1);

        AssertPaused(ePauseReason.Camera);
        Assert.Contains("camera.cannot_resume", _server.Told(_server.Player(FakeServer.Player1)));

        Resume(null);
        _server.Cameras.PauseIfOwed();

        AssertPlaying();
    }

    // Its reminder went with the plugin that was sending it.
    [Fact]
    public void A_Camera_Pause_Tells_The_Players_Again_Whose_Camera_It_Waits_On()
    {
        Reload("Camera", before: CameraDown);

        Assert.Contains(" camera.paused", _server.Told(_server.Player(FakeServer.Player1)));
        Assert.Equal(new[] { "Paused Camera" }, Sent().ToArray());
    }

    [Fact]
    public void A_Camera_Pause_Whose_Camera_Is_Back_Waits_For_A_Resume()
    {
        Reload("Camera", before: () => _server.Data.options.camera_required = true);

        AssertPaused(ePauseReason.Camera);

        Resume(FakeServer.Player1);

        AssertPlaying();
    }

    [Fact]
    public void A_Camera_Pause_In_A_Break_Round_Comes_Before_The_Break()
    {
        Reload("Camera", Halftime, CameraDown);

        AssertPaused(ePauseReason.Camera);
        Assert.False(_server.Timeouts.IsBreak());

        Resume(null);

        AssertBreak();
    }

    [Theory]
    [InlineData(5)]
    [InlineData(Halftime)]
    public void A_Restored_Round_Still_Waits_For_A_Resume(int roundsPlayed)
    {
        Reload("Restore", roundsPlayed);

        AssertPaused(ePauseReason.Restore);
        Assert.False(_server.Timeouts.IsBreak());
        Assert.False(_server.Timeouts.ShouldRequireTeamResume());

        Resume(FakeServer.Player1);

        if (roundsPlayed == Halftime)
        {
            AssertBreak();
        }
        else
        {
            AssertPlaying();
        }
    }

    // An api that keeps no reasons, a pause that came with none, and a reason only
    // a newer plugin knows.
    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Halftime")]
    [InlineData("4")]
    public void With_No_Reason_Kept_A_Reload_Is_As_It_Was(string? kept)
    {
        Reload(kept, Halftime);

        AssertPaused(ePauseReason.Break);
        Assert.True(_server.Timeouts.IsBreak());

        Reload(kept);

        AssertPaused(ePauseReason.Admin);
        Assert.False(_server.Timeouts.IsHeld());
        Assert.False(_server.Timeouts.ShouldRequireTeamResume());
    }

    [Fact]
    public void An_Api_That_Keeps_No_Reasons_Sends_No_Key()
    {
        Assert.False(new MatchMap().KeepsPauseReason());
        Assert.True(new MatchMap { pause_reason = null }.KeepsPauseReason());
        Assert.True(new MatchMap { pause_reason = "Tech" }.KeepsPauseReason());
    }

    // A match_state, or a fetch that is behind the plugin.
    [Fact]
    public void A_Plugin_That_Knows_The_Map_Asks_For_No_Kept_Reason()
    {
        _server = new FakeServer(eMapStatus.Live);
        _server.Map.pause_reason = "Tech";

        _server.Match.UpdateMapStatus(eMapStatus.Paused);
        _server.Tick();

        AssertPaused(ePauseReason.Admin);
        Assert.False(_server.Timeouts.ShouldRequireTeamResume());
    }

    // The rounds it is behind by come first, and the restore has its own pause.
    [Fact]
    public void A_Server_Behind_The_Api_Is_Held_For_Its_Restore_And_Not_For_The_Break()
    {
        Reload(
            "Break",
            Halftime,
            () =>
                _server.Map.rounds =
                [
                    .. _server.Map.rounds,
                    new BackupRound { round = 14, backup_file = "round 14" },
                ]
        );

        Assert.True(_server.Backups.IsResettingRound());
        Assert.False(_server.Timeouts.IsBreak());
        Assert.Null(_server.Match.GetPauseReason());
    }

    private List<string> Sent()
    {
        return _server
            .Published("mapStatus")
            .Select(status =>
                $"{status["status"]} {status.GetValueOrDefault("pause_reason")}"
                + (status.ContainsKey("pause_taken_over") ? " taken over" : "")
            )
            .ToList();
    }

    [Theory]
    [InlineData("Break", Halftime)]
    [InlineData("Hold", Halftime)]
    [InlineData("Admin", Halftime)]
    [InlineData("Admin", 5)]
    [InlineData("Tech", 5)]
    [InlineData("Restore", Halftime)]
    public void The_Reason_A_Reload_Came_Back_To_Is_Sent_Again(string kept, int roundsPlayed)
    {
        Reload(kept, roundsPlayed);

        Assert.Equal(new[] { $"Paused {kept}" }, Sent().ToArray());
    }

    [Fact]
    public void A_Pause_That_Takes_Over_Another_Is_Kept_By_An_Api_That_Keeps_Reasons()
    {
        _server = new FakeServer();
        _server.Map.pause_reason = null;

        _server.Match.PauseMatch(ePauseReason.Roster);
        _server.Match.PauseMatch(ePauseReason.Camera);
        _server.Match.PauseMatch(ePauseReason.Roster);
        _server.Match.PauseMatch(ePauseReason.Camera);

        Assert.Equal(new[] { "Paused Roster", "Paused Camera taken over" }, Sent().ToArray());
    }

    [Fact]
    public void An_Api_That_Keeps_No_Reasons_Hears_Of_A_Pause_Once()
    {
        _server = new FakeServer();

        _server.Match.PauseMatch(ePauseReason.Roster);
        _server.Match.PauseMatch(ePauseReason.Camera);

        Assert.Equal(new[] { "Paused Roster" }, Sent().ToArray());
    }

    [Fact]
    public void A_Pause_That_Becomes_The_Break_It_Held_Off_Is_Kept_As_The_Break()
    {
        _server = new FakeServer();
        _server.Map.pause_reason = null;
        _server.Match.PauseMatch(ePauseReason.Tech);
        _server.RoundsPlayed = Halftime;
        _server.Timeouts.StartBreak();
        Sent();

        Resume(null);

        AssertPaused(ePauseReason.Break);
        Assert.Equal(new[] { "Paused Break taken over" }, Sent().ToArray());
    }

    [Fact]
    public void A_Break_Held_By_Staff_Alerts_As_It_Always_Has()
    {
        _server = new FakeServer();
        _server.Map.pause_reason = null;
        _server.RoundsPlayed = Halftime;
        _server.Timeouts.StartBreak();

        _server.Timeouts.RequestPause(null);

        Assert.Equal(new[] { "Paused Break", "Paused Hold" }, Sent().ToArray());
    }

    // Whatever was sent last, as the api would hand it back.
    private void ReloadFromWhatWasSent(int roundsPlayed)
    {
        Dictionary<string, object> last = _server.Published("mapStatus").Last();

        Reload((string?)last.GetValueOrDefault("pause_reason"), roundsPlayed);
    }

    [Fact]
    public void A_Break_Survives_A_Reload()
    {
        _server = new FakeServer { RoundsPlayed = Halftime };
        _server.Timeouts.StartBreak();

        ReloadFromWhatWasSent(Halftime);

        Assert.True(_server.Timeouts.IsBreak());
    }

    [Fact]
    public void A_Hold_Survives_Two_Reloads()
    {
        _server = new FakeServer { RoundsPlayed = Halftime };
        _server.Timeouts.StartBreak();
        _server.Timeouts.RequestPause(null);

        ReloadFromWhatWasSent(Halftime);
        ReloadFromWhatWasSent(Halftime);

        Assert.True(_server.Timeouts.IsHeld());
    }

    [Fact]
    public void A_Tech_Pause_Called_By_A_Player_Survives_A_Reload()
    {
        _server = new FakeServer();
        _server.Timeouts.RequestPause(_server.Player(FakeServer.Player1));

        ReloadFromWhatWasSent(5);

        AssertPaused(ePauseReason.Tech);
        Assert.Equal(2, _server.Pending.Count);
    }

    private void PassRestoreVote()
    {
        _server.Backups.RequestRestoreBackupRound(3, _server.Player(FakeServer.Player1));
        _server.Tick();
        _server.Backups.restoreRoundVote!.CastVote(_server.Player(FakeServer.Player3), true);
        _server.Tick();
    }

    // The api has undone the rounds by then, and Live would play on over them. A roster
    // pause it took over would too, once its player is back.
    [Theory]
    [InlineData(null)]
    [InlineData(ePauseReason.Roster)]
    public void A_Passed_Restore_Vote_Survives_A_Reload(ePauseReason? over)
    {
        _server = new FakeServer();
        _server.Map.pause_reason = null;

        if (over != null)
        {
            _server.Match.PauseMatch(over.Value);
        }

        PassRestoreVote();

        ReloadFromWhatWasSent(5);

        AssertPaused(ePauseReason.Restore);

        _server.Surrender.ResumeIfRosterWhole();
        _server.Tick();

        AssertPaused(ePauseReason.Restore);

        Resume(FakeServer.Player1);

        AssertPlaying();
    }

    [Fact]
    public void Offline_A_Passed_Restore_Vote_Is_Kept()
    {
        _server = new FakeServer();
        _server.Offline();

        PassRestoreVote();

        Assert.Equal("Paused", _server.Map.status);
        Assert.Equal("Restore", _server.Map.pause_reason);
        Assert.True(
            SpinWait.SpinUntil(
                () =>
                {
                    _server.Tick();
                    return _server.Commands.Any(command =>
                        command.StartsWith("mp_backup_restore_load_file")
                    );
                },
                TimeSpan.FromSeconds(10)
            )
        );
    }

    [Fact]
    public void Offline_The_Reason_Is_Kept_With_The_Status()
    {
        _server = new FakeServer();
        _server.Offline();

        _server.Match.PauseMatch(ePauseReason.Roster);

        Assert.Equal("Paused", _server.Map.status);
        Assert.Equal("Roster", _server.Map.pause_reason);

        _server.Match.PauseMatch(ePauseReason.Tech);

        Assert.Equal("Tech", _server.Map.pause_reason);

        Resume(null);

        Assert.Equal("Live", _server.Map.status);
        Assert.Null(_server.Map.pause_reason);
    }

    [Fact]
    public void Offline_A_Hold_Is_Kept()
    {
        _server = new FakeServer { RoundsPlayed = Halftime };
        _server.Offline();
        _server.Timeouts.StartBreak();

        Assert.Equal("Break", _server.Map.pause_reason);

        _server.Timeouts.RequestPause(null);

        Assert.Equal("Hold", _server.Map.pause_reason);
    }
}
