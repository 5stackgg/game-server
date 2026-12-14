using FiveStack.Enums;

namespace FiveStack.Utilities;

public static class MatchPhaseUtility
{
    public static eMatchPhase PhaseOf(eMapStatus status)
    {
        switch (status)
        {
            case eMapStatus.Scheduled:
            case eMapStatus.Warmup:
                return eMatchPhase.Warmup;
            case eMapStatus.Knife:
                return eMatchPhase.Knife;
            case eMapStatus.Live:
            case eMapStatus.Overtime:
            case eMapStatus.Paused:
                return eMatchPhase.InPlay;
            case eMapStatus.WaitingForTV:
            case eMapStatus.UploadingDemo:
            case eMapStatus.Finished:
            case eMapStatus.Surrendered:
                return eMatchPhase.Over;
            default:
                return eMatchPhase.None;
        }
    }

    // Only a new map leaves the end of one: a vote or a stale status from the api
    // must not take a map that is over back into play, or surrender it.
    public static bool Reopens(eMapStatus current, eMapStatus next)
    {
        if (PhaseOf(current) != eMatchPhase.Over || current == next)
        {
            return false;
        }

        eMatchPhase nextPhase = PhaseOf(next);

        return next == eMapStatus.Surrendered
            || nextPhase == eMatchPhase.Warmup
            || nextPhase == eMatchPhase.Knife
            || nextPhase == eMatchPhase.InPlay;
    }

    // The same statuses the api calls in play when it ends a match mid-map.
    public static bool CanBeCutShort(eMapStatus status)
    {
        return PhaseOf(status) is eMatchPhase.Knife or eMatchPhase.InPlay;
    }

    // CS2's GAMEPHASE_MATCH_ENDED, set on the last round's round_end, a few seconds
    // before the win panel tells the plugin the map is over.
    private const int GamePhaseMatchEnded = 5;

    public static bool MatchOver(int? gamePhase)
    {
        return gamePhase == GamePhaseMatchEnded;
    }

    // CS2 fires the win panel, which sends the last round and ends the map, about
    // 3s after game over, and the plugin then waits tv_delay and changes the map
    // itself. CS2's own restart has to stay behind all of that, or the map
    // restarts into warmup with its last round never sent.
    public static int MatchRestartDelay(int tvDelay, bool onGameNode)
    {
        return System.Math.Max(tvDelay, 0) + (onGameNode ? 30 : 300);
    }

    // The wait for the broadcast is a timer in the process that ended the map,
    // so a server that starts into that wait has nothing to finish the map.
    public static bool StartsIntoTvWait(eMapStatus known, eMapStatus reported)
    {
        return known == eMapStatus.Unknown && reported == eMapStatus.WaitingForTV;
    }
}
