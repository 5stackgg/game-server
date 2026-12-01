using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FiveStack.Utilities;
using Xunit;

// Overtime is never capped by the match type's mp_maxmoney (Duel 8000, Wingman 8000).
public class OvertimeMoneyTests
{
    [Theory]
    [InlineData(23, 12, true, false)]
    [InlineData(24, 12, true, true)]
    [InlineData(31, 12, true, true)]
    [InlineData(16, 8, true, true)]
    [InlineData(15, 8, true, false)]
    [InlineData(24, 12, false, false)]
    [InlineData(5, 0, true, false)]
    public void Overtime_Starts_After_Both_Regulation_Halves(
        int roundsPlayed,
        int mr,
        bool overtime,
        bool expected
    )
    {
        Assert.Equal(expected, OvertimeMoney.InOvertime(roundsPlayed, mr, overtime));
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(10000)]
    public void Overtime_Lifts_A_Mode_Cap_Under_16000(int cap)
    {
        Assert.Equal(OvertimeMoney.MaxMoney, OvertimeMoney.NextCap(true, cap, null));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16000)]
    [InlineData(60000)]
    public void Overtime_Leaves_No_Cap_And_Caps_Of_16000_Or_More_Alone(int cap)
    {
        Assert.Null(OvertimeMoney.NextCap(true, cap, null));
    }

    [Fact]
    public void Back_In_Regulation_The_Replaced_Cap_Returns()
    {
        Assert.Equal(8000, OvertimeMoney.NextCap(false, OvertimeMoney.MaxMoney, 8000));
        Assert.Equal(10000, OvertimeMoney.NextCap(false, OvertimeMoney.MaxMoney, 10000));
    }

    [Theory]
    [InlineData(16000, null)]
    [InlineData(8000, 8000)]
    [InlineData(12000, 8000)]
    public void Regulation_Leaves_A_Cap_The_Plugin_Did_Not_Raise(int current, int? replaced)
    {
        Assert.Null(OvertimeMoney.NextCap(false, current, replaced));
    }

    private static string Code(string folder, string file, [CallerFilePath] string testFile = "")
    {
        string source = File.ReadAllText(
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFile)!, "..", "src", folder, file))
        );
        return Regex.Replace(source, @"//[^\n]*", "");
    }

    [Fact]
    public void The_Cap_Is_Raised_At_Round_Prestart_And_Rechecked_At_Round_Start()
    {
        string events = Code("FiveStack.Events", "RoundStart.cs");

        Assert.Contains("OnRoundPrestart(EventRoundPrestart", events);
        Assert.Contains(
            "GetCurrentMatch()?.ApplyOvertimeMoney(_gameServer.GetTotalRoundsPlayed())",
            events
        );
        Assert.True(
            events.IndexOf("matchManager.ApplyOvertimeMoney(totalRoundsPlayed);", StringComparison.Ordinal)
                < events.IndexOf("if (!isInPlay)", StringComparison.Ordinal)
        );

        string manager = Code("FiveStack.Services", "MatchManager.cs");

        Assert.Contains("public void ApplyOvertimeMoney(int roundsPlayed)", manager);
        Assert.Contains("_matchData.options.OvertimeEnabled()", manager);
        Assert.Contains("OvertimeMoney.NextCap(inOvertime, current, _regulationMaxMoney)", manager);
    }

    private static string Body(string source, string signature)
    {
        int from = source.IndexOf(signature, StringComparison.Ordinal);

        Assert.True(from >= 0, $"{signature} is gone");

        return source[from..source.IndexOf("\n    }\n", from, StringComparison.Ordinal)];
    }

    // A cfg exec puts the mode's cap back, a reloaded plugin included, so the cap is
    // decided again once the cfgs have run.
    [Fact]
    public void A_Cfg_Exec_In_Overtime_Decides_The_Cap_Again_Once_It_Has_Run()
    {
        string exec = Body(
            Code("FiveStack.Services", "MatchManager.cs"),
            "public string[] MatchConfigExecCommands()"
        );
        string reapply = Body(Code("FiveStack.Commands", "Match.cs"), "(OvertimeMoney.ReapplyCommand");

        Assert.Contains("InOvertime(_gameServer.GetTotalRoundsPlayed())", exec);
        Assert.Contains("[.. commands, OvertimeMoney.ReapplyCommand]", exec);
        Assert.DoesNotContain("_regulationMaxMoney", exec);
        Assert.Contains("ApplyOvertimeMoney(_gameServer.GetTotalRoundsPlayed())", reapply);
        Assert.Matches("SERVER_ONLY|IsSentByPlayer", reapply);
    }

    [Fact]
    public void A_Restore_Sets_The_Restored_Rounds_Cap_Before_It_Loads()
    {
        string restore = Body(Code("FiveStack.Services", "GameBackUpRounds.cs"), "public void RestoreRound(");
        int applied = restore.IndexOf("ApplyOvertimeMoney(round);", StringComparison.Ordinal);

        Assert.True(applied >= 0, "a restore leaves the cap as it was");
        Assert.True(applied < restore.IndexOf("mp_backup_restore_load_file", StringComparison.Ordinal));
        Assert.DoesNotContain("OvertimeMoney.", restore);
    }
}
