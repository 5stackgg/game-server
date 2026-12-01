namespace FiveStack.Utilities;

// Overtime lifts a mode's own cap under 16000, like Duel's and Wingman's 8000; 0 and 16000 or more stay as set.
public static class OvertimeMoney
{
    public const int MaxMoney = 16000;

    // Runs after the cfgs exec'd before it, so it reads the cap they set.
    public const string ReapplyCommand = "overtime_money";

    public static bool InOvertime(int roundsPlayed, int mr, bool overtime)
    {
        return overtime && mr > 0 && roundsPlayed >= mr * 2;
    }

    // The cap to set, or null to leave mp_maxmoney as it is.
    public static int? NextCap(bool inOvertime, int current, int? replaced)
    {
        if (inOvertime)
        {
            return current > 0 && current < MaxMoney ? MaxMoney : null;
        }

        return replaced != null && current == MaxMoney ? replaced : null;
    }
}
