using FiveStack.Entities;
using FiveStack.Utilities;
using Xunit;

public class RoundTimersTests
{
    private static MatchOptions Options(int? freeze = null, int? restart = null) =>
        new() { freeze_time = freeze, round_restart_delay = restart };

    private static readonly string[] Cfgs =
    [
        "mp_freezetime\t\t\t20\nmp_round_restart_delay    7\n",
        "// mp_freezetime 3\nmp_freezetime 15 // stage\n",
    ];

    [Fact]
    public void Nothing_Set_Sends_Nothing()
    {
        Assert.Empty(RoundTimers.Commands(Options()));
    }

    [Fact]
    public void Sends_What_The_Match_Sets()
    {
        Assert.Equal(
            new[] { "mp_round_restart_delay 0", "mp_freezetime 30" },
            RoundTimers.Commands(Options(30, 0))
        );
    }

    [Fact]
    public void An_Unchanged_Match_Leaves_The_Server_Alone()
    {
        Assert.Empty(RoundTimers.Changes(Options(30, 5), Options(30, 5), () => Cfgs));
    }

    [Fact]
    public void Sends_Only_The_Timer_That_Changed()
    {
        Assert.Equal(
            new[] { "mp_freezetime 30" },
            RoundTimers.Changes(Options(null, 5), Options(30, 5), () => Cfgs)
        );
    }

    [Fact]
    public void A_Cleared_Timer_Goes_Back_To_The_Last_Cfg_That_Sets_It()
    {
        Assert.Equal(
            new[] { "mp_round_restart_delay 7", "mp_freezetime 15" },
            RoundTimers.Changes(Options(30, 5), Options(), () => Cfgs)
        );
    }

    [Fact]
    public void A_Cleared_Timer_No_Cfg_Sets_Stays()
    {
        Assert.Empty(RoundTimers.Changes(Options(30), Options(), () => []));
    }
}
