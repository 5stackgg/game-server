using FiveStack.Entities;
using FiveStack.Enums;

namespace FiveStack.Utilities;

// Breaks fall at regulation halftime and before each overtime, never at an overtime's side swap.
public static class BreakUtility
{
    public const int Halftime = 0;

    // Halftime, the number of the overtime about to start, or null for no break.
    public static int? BreakBefore(
        int roundsPlayed,
        int mr,
        int overtimeMaxRounds,
        bool swapsSides,
        bool overtime
    )
    {
        if (mr <= 0 || roundsPlayed <= 0)
        {
            return null;
        }

        if (roundsPlayed == mr)
        {
            return swapsSides ? Halftime : null;
        }

        if (!overtime || overtimeMaxRounds <= 0 || roundsPlayed < mr * 2)
        {
            return null;
        }

        int intoOvertime = roundsPlayed - mr * 2;

        return intoOvertime % overtimeMaxRounds == 0
            ? intoOvertime / overtimeMaxRounds + 1
            : null;
    }

    // An overtime only starts from a tied score; any other score at that round count means the map is decided.
    public static bool Owed(
        bool optionOn,
        bool inPlay,
        bool restoring,
        bool taken,
        bool tied,
        int? breakNumber
    )
    {
        if (!optionOn || !inPlay || restoring || taken || breakNumber == null)
        {
            return false;
        }

        return breakNumber == Halftime || tied;
    }

    // A technical or admin pause already running keeps going, and the break starts when it is resumed.
    public static bool WaitsFor(ePauseReason? running)
    {
        return running == ePauseReason.Tech
            || running == ePauseReason.Admin
            || running == ePauseReason.Hold;
    }

    // Staff force the break only with .resume, so a spectating admin's .r readies nobody.
    public static eBreakReady WhoReadies(bool staff, bool inMatch, bool readyCommand)
    {
        if (inMatch && (readyCommand || !staff))
        {
            return eBreakReady.Team;
        }

        return staff && !readyCommand ? eBreakReady.Force : eBreakReady.Refused;
    }

    // A lineup player's own staff role ends neither the other team's break nor a hold.
    public static bool OverridesResume(
        bool onBreak,
        bool held,
        ePlayerRoles? connectedRole,
        ePlayerRoles? lineupRole,
        bool inMatch,
        bool readyCommand
    )
    {
        if (onBreak)
        {
            return WhoReadies(TimeoutUtility.IsStaff(connectedRole, null), inMatch, readyCommand)
                == eBreakReady.Force;
        }

        if (held)
        {
            return !readyCommand && TimeoutUtility.IsStaff(connectedRole, null);
        }

        return TimeoutUtility.IsStaff(connectedRole, lineupRole);
    }

    // Behind a tactical timeout the break is armed before it can pause, and is readied only once it has.
    public static eReadyCommand ReadyCommand(bool onBreak, bool held, bool paused)
    {
        if (!paused)
        {
            return onBreak ? eReadyCommand.Queued : eReadyCommand.Warmup;
        }

        if (onBreak)
        {
            return eReadyCommand.Break;
        }

        return held ? eReadyCommand.Held : eReadyCommand.Warmup;
    }

    public static Guid? LineupOf(MatchData matchData, string steamId)
    {
        if (string.IsNullOrEmpty(steamId))
        {
            return null;
        }

        Guid? lineupId = LineupMembership.LineupOf(matchData, steamId, "");

        if (lineupId != null || !matchData.options.coaches)
        {
            return lineupId;
        }

        if (steamId == matchData.lineup_1.coach_steam_id)
        {
            return matchData.lineup_1_id;
        }

        if (steamId == matchData.lineup_2.coach_steam_id)
        {
            return matchData.lineup_2_id;
        }

        return null;
    }
}
