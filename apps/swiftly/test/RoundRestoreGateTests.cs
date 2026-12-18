using FiveStack.Entities;
using FiveStack.Enums;
using FiveStack.Utilities;
using Xunit;

public class RoundRestoreGateTests
{
    [Fact]
    public void LetsARestoreThroughWithEveryoneIn()
    {
        Assert.Null(
            RoundRestoreGateUtility.Refusal(
                false,
                false,
                eMapStatus.Live,
                4,
                true,
                10,
                10,
                "Competitive"
            )
        );
    }

    [Fact]
    public void RefusesWhilePlayersAreMissing()
    {
        Assert.Equal(
            "waiting for all players to reconnect (3/10)",
            RoundRestoreGateUtility.Refusal(
                false,
                false,
                eMapStatus.Live,
                4,
                true,
                3,
                10,
                "Competitive"
            )
        );
    }

    [Theory]
    [InlineData(9)]
    [InlineData(1)]
    public void StaffRestoreWithAPlayerGoneForGood(int connected)
    {
        Assert.Null(
            RoundRestoreGateUtility.Refusal(
                false,
                false,
                eMapStatus.Live,
                4,
                true,
                connected,
                10,
                "Competitive",
                staff: true
            )
        );
    }

    [Fact]
    public void StaffNeverRestoreWithNobodyConnected()
    {
        Assert.Equal(
            "no players are connected",
            RoundRestoreGateUtility.Refusal(
                false,
                false,
                eMapStatus.Live,
                4,
                true,
                0,
                10,
                "Competitive",
                staff: true
            )
        );
    }

    [Theory]
    [InlineData(true, false, eMapStatus.Live, true, "round restores are disabled in Competitive")]
    [InlineData(false, true, eMapStatus.Live, true, "a round restore is already in progress")]
    [InlineData(false, false, eMapStatus.Warmup, true, "the map isn't live yet")]
    [InlineData(false, false, eMapStatus.Finished, true, "the map is already over")]
    [InlineData(false, false, eMapStatus.Live, false, "the server has no backup for the start of round 5")]
    public void StaffSkipOnlyTheReconnectCheck(
        bool disabled,
        bool restoring,
        eMapStatus status,
        bool hasBackup,
        string refusal
    )
    {
        Assert.Equal(
            refusal,
            RoundRestoreGateUtility.Refusal(
                disabled,
                restoring,
                status,
                4,
                hasBackup,
                9,
                10,
                "Competitive",
                staff: true
            )
        );
    }

    [Fact]
    public void RefusesWhileAnotherRestoreIsRunning()
    {
        Assert.Equal(
            "a round restore is already in progress",
            RoundRestoreGateUtility.Refusal(
                false,
                true,
                eMapStatus.Live,
                4,
                true,
                10,
                10,
                "Competitive"
            )
        );
    }

    [Fact]
    public void RefusesWhereRestoresAreDisabled()
    {
        Assert.Equal(
            "round restores are disabled in Rush",
            RoundRestoreGateUtility.Refusal(true, false, eMapStatus.Live, 4, true, 6, 6, "Rush")
        );
    }

    [Theory]
    [InlineData(eMapStatus.Warmup)]
    [InlineData(eMapStatus.Knife)]
    public void RefusesUntilTheMapIsLive(eMapStatus status)
    {
        Assert.Equal(
            "the map isn't live yet",
            RoundRestoreGateUtility.Refusal(false, false, status, 4, true, 10, 10, "Competitive")
        );
    }

    [Theory]
    [InlineData(eMapStatus.WaitingForTV)]
    [InlineData(eMapStatus.UploadingDemo)]
    [InlineData(eMapStatus.Finished)]
    [InlineData(eMapStatus.Surrendered)]
    public void RefusesOnAMapThatIsOver(eMapStatus status)
    {
        Assert.Equal(
            "the map is already over",
            RoundRestoreGateUtility.Refusal(false, false, status, 4, true, 10, 10, "Competitive")
        );
    }

    // A server that reloads mid-map offers its restore before it has a status,
    // and the vote passes once it is back on the api's Live or Paused.
    [Theory]
    [InlineData(eMapStatus.Unknown)]
    [InlineData(eMapStatus.Live)]
    [InlineData(eMapStatus.Paused)]
    [InlineData(eMapStatus.Overtime)]
    public void LetsARestoreThroughOnALiveMap(eMapStatus status)
    {
        Assert.Null(
            RoundRestoreGateUtility.Refusal(false, false, status, 4, true, 10, 10, "Competitive")
        );
    }

    [Fact]
    public void RefusesARoundTheServerHasNoBackupOf()
    {
        Assert.Equal(
            "the server has no backup for the start of round 5",
            RoundRestoreGateUtility.Refusal(
                false,
                false,
                eMapStatus.Live,
                4,
                false,
                10,
                10,
                "Competitive"
            )
        );
    }

    [Fact]
    public void LoadsTheNewerBackupOfARoundPlayedAgain()
    {
        var rounds = new[]
        {
            new BackupRound
            {
                round = 6,
                backup_file = "first",
                deleted_at = null!,
            },
            new BackupRound { round = 7, backup_file = "seven" },
            new BackupRound { round = 6, backup_file = "replayed" },
        };

        Assert.Equal("replayed", RoundRestoreGateUtility.LatestBackup(rounds, 6)?.backup_file);
    }

    [Fact]
    public void StillLoadsARoundARestoreUndid()
    {
        var rounds = new[]
        {
            new BackupRound
            {
                round = 6,
                backup_file = "undone",
                deleted_at = "2026-10-19T09:00:00Z",
            },
        };

        Assert.Equal("undone", RoundRestoreGateUtility.LatestBackup(rounds, 6)?.backup_file);
    }

    [Fact]
    public void SkipsABackupWithNothingInIt()
    {
        var rounds = new[]
        {
            new BackupRound { round = 6, backup_file = "kept" },
            new BackupRound { round = 6, backup_file = "" },
        };

        Assert.Equal("kept", RoundRestoreGateUtility.LatestBackup(rounds, 6)?.backup_file);
    }

    [Fact]
    public void TellsAnUndoneRoundFromOnePlayedAgain()
    {
        var rounds = new[]
        {
            new BackupRound
            {
                round = 6,
                backup_file = "undone",
                deleted_at = "2026-10-19T09:00:00Z",
            },
            new BackupRound
            {
                round = 7,
                backup_file = "undone",
                deleted_at = "2026-10-19T09:00:00Z",
            },
            new BackupRound { round = 7, backup_file = "replayed" },
        };

        Assert.True(RoundRestoreGateUtility.IsUndone(rounds, 6));
        Assert.False(RoundRestoreGateUtility.IsUndone(rounds, 7));
        Assert.False(RoundRestoreGateUtility.IsUndone(rounds, 8));
    }

    // Round 5 was gone back to with rounds 6 and 7 undone. Playing round 6 again
    // deletes them, and a round is only ever undone past the one restored.
    [Theory]
    [InlineData(5, true)]
    [InlineData(7, false)]
    public void UndoneRoundsMeanTheRestoreWasDecided(int round, bool decided)
    {
        BackupRound[] rounds =
        [
            new() { round = 5, backup_file = "5" },
            new() { round = 6, backup_file = "6", deleted_at = "2026-12-17" },
            new() { round = 7, deleted_at = "2026-12-17" },
        ];

        Assert.Equal(decided, RoundRestoreGateUtility.AlreadyDecided(rounds, round));
        Assert.False(RoundRestoreGateUtility.AlreadyDecided(rounds[..1], 5));
    }

    [Fact]
    public void OffersTheBackendsNewestBackupOnAServerWithNone()
    {
        var rounds = new[]
        {
            new BackupRound { round = 1, backup_file = "one" },
            new BackupRound { round = 2, backup_file = "two" },
            new BackupRound { round = 7, backup_file = "seven" },
        };

        Assert.Equal(7, RoundRestoreGateUtility.HighestRestorableRound(rounds, 0));
    }

    [Fact]
    public void OffersTheDisksBackupWhenItIsNewer()
    {
        var rounds = new[] { new BackupRound { round = 7, backup_file = "seven" } };

        Assert.Equal(9, RoundRestoreGateUtility.HighestRestorableRound(rounds, 9));
    }

    [Fact]
    public void OffersNoRoundARestoreUndidOrOneWithNoBackup()
    {
        var rounds = new[]
        {
            new BackupRound { round = 5, backup_file = "kept" },
            new BackupRound
            {
                round = 6,
                backup_file = "undone",
                deleted_at = "2026-10-19T09:00:00Z",
            },
            new BackupRound { round = 7 },
        };

        Assert.Equal(5, RoundRestoreGateUtility.HighestRestorableRound(rounds, 0));
        Assert.Equal(0, RoundRestoreGateUtility.HighestRestorableRound([], 0));
    }

    [Fact]
    public void CountsARecordedRoundWithNoBackupAsBehind()
    {
        var rounds = new[]
        {
            new BackupRound { round = 3, backup_file = "three" },
            new BackupRound { round = 5 },
            new BackupRound
            {
                round = 6,
                backup_file = "undone",
                deleted_at = "2026-10-19T09:00:00Z",
            },
        };

        Assert.Equal(3, RoundRestoreGateUtility.HighestRestorableRound(rounds, 0));
        Assert.Equal(5, RoundRestoreGateUtility.HighestRecordedRound(rounds, 0));
        Assert.Equal(8, RoundRestoreGateUtility.HighestRecordedRound(rounds, 8));
    }

    [Theory]
    [InlineData(eMapStatus.Live, true)]
    [InlineData(eMapStatus.Overtime, true)]
    [InlineData(eMapStatus.Paused, true)]
    [InlineData(eMapStatus.Warmup, false)]
    [InlineData(eMapStatus.Knife, false)]
    [InlineData(eMapStatus.WaitingForTV, false)]
    [InlineData(eMapStatus.Finished, false)]
    public void HoldsOnlyAMapBeingPlayedForARestore(eMapStatus status, bool held)
    {
        Assert.Equal(held, RoundRestoreGateUtility.IsInPlay(status));
    }

    [Fact]
    public void RefusesWarmupWithoutAMatch()
    {
        Assert.Equal(
            "no match is loaded",
            RoundRestoreGateUtility.WarmupRefusal(false, eMapStatus.Unknown)
        );
    }

    [Theory]
    [InlineData(eMapStatus.WaitingForTV)]
    [InlineData(eMapStatus.UploadingDemo)]
    [InlineData(eMapStatus.Finished)]
    [InlineData(eMapStatus.Surrendered)]
    public void RefusesWarmupOnAMapThatIsOver(eMapStatus current)
    {
        Assert.Equal(
            "the map is already over",
            RoundRestoreGateUtility.WarmupRefusal(true, current)
        );
    }

    [Theory]
    [InlineData(eMapStatus.Warmup)]
    [InlineData(eMapStatus.Knife)]
    [InlineData(eMapStatus.Live)]
    [InlineData(eMapStatus.Overtime)]
    [InlineData(eMapStatus.Paused)]
    public void SendsAMapBeingPlayedBackToWarmup(eMapStatus current)
    {
        Assert.Null(RoundRestoreGateUtility.WarmupRefusal(true, current));
    }

    [Theory]
    [InlineData(0, false, 0)]
    [InlineData(7, false, 7)]
    [InlineData(8, true, 7)]
    [InlineData(1, true, 0)]
    [InlineData(0, true, 0)]
    public void StopGoesBackToTheStartOfTheRoundBeingPlayed(
        int totalRoundsPlayed,
        bool roundOver,
        int expected
    )
    {
        Assert.Equal(expected, RoundRestoreGateUtility.StopRound(totalRoundsPlayed, roundOver));
    }

    [Theory]
    [InlineData(eMapStatus.Live)]
    [InlineData(eMapStatus.Overtime)]
    [InlineData(eMapStatus.Paused)]
    public void TheFirstRoundsBackupIsReadOffDiskInPlay(eMapStatus status)
    {
        Assert.True(RoundRestoreGateUtility.ReadsBackupFromDisk(0, status));
    }

    [Theory]
    [InlineData(eMapStatus.Warmup)]
    [InlineData(eMapStatus.Knife)]
    [InlineData(eMapStatus.Finished)]
    [InlineData(eMapStatus.Unknown)]
    public void TheFirstRoundsBackupIsNotReadOffDiskOutOfPlay(eMapStatus status)
    {
        Assert.False(RoundRestoreGateUtility.ReadsBackupFromDisk(0, status));
    }

    [Fact]
    public void OnlyTheFirstRoundsBackupIsReadOffDisk()
    {
        Assert.False(RoundRestoreGateUtility.ReadsBackupFromDisk(1, eMapStatus.Live));
    }

    [Theory]
    [InlineData("1", 0)]
    [InlineData("6", 5)]
    [InlineData("13", 12)]
    public void ResetTakesTheRoundTheRestoreStarts(string round, int backup)
    {
        Assert.Equal(backup, RoundRestoreGateUtility.ResetBackup(round));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-2")]
    [InlineData("")]
    [InlineData("six")]
    public void ResetRefusesARoundBeforeTheFirst(string round)
    {
        Assert.Null(RoundRestoreGateUtility.ResetBackup(round));
    }

    [Fact]
    public void TheVoteForAResetNamesTheRoundThePlayerTyped()
    {
        Assert.Equal(
            6,
            RoundRestoreGateUtility.StartOfRound(RoundRestoreGateUtility.ResetBackup("6")!.Value)
        );
    }
}
