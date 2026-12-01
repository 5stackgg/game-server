using FiveStack.Enums;

namespace FiveStack.Utilities;

// Who a player management plugin is kicking. A player only counts as kicked
// once the kick is sent: a denial that clears while a refused player reads
// why leaves them open to a later ban or a newer denial.
public class KickLedger
{
    private readonly HashSet<ulong> _kicked = new();
    private readonly Dictionary<ulong, DateTimeOffset> _refusing = new();

    // A ban comes before the access list: it holds on every server and only
    // its kick arms the refusal of a rejoin at the door. A rejoin the door let
    // through, still banned in the cache, is kicked without waiting for the
    // panel, as the door would have refused it.
    public static eEnforceStep Step(
        bool awaiting,
        eSanctionChange changes,
        bool denied,
        bool bannedRejoin
    )
    {
        if (bannedRejoin || (!awaiting && changes.HasFlag(eSanctionChange.Banned)))
        {
            return eEnforceStep.KickBanned;
        }

        if (denied)
        {
            return eEnforceStep.Refuse;
        }

        return awaiting ? eEnforceStep.Await : eEnforceStep.Apply;
    }

    // Each tick a refused player is still here: warned once, held for the
    // wait, then kicked.
    public eAccessRefusal Refused(ulong steamId, DateTimeOffset now, TimeSpan wait)
    {
        if (_kicked.Contains(steamId))
        {
            return eAccessRefusal.Done;
        }

        if (!_refusing.TryGetValue(steamId, out DateTimeOffset due))
        {
            _refusing[steamId] = now + wait;
            return eAccessRefusal.Warn;
        }

        if (now < due)
        {
            return eAccessRefusal.Hold;
        }

        _refusing.Remove(steamId);
        _kicked.Add(steamId);

        return eAccessRefusal.Kick;
    }

    public void NotRefused(ulong steamId)
    {
        _refusing.Remove(steamId);
    }

    // True the first time, when the caller sends the kick.
    public bool Kick(ulong steamId)
    {
        _refusing.Remove(steamId);

        return _kicked.Add(steamId);
    }

    public void KeepOnly(HashSet<ulong> present)
    {
        _kicked.RemoveWhere(steamId => !present.Contains(steamId));

        foreach (ulong gone in _refusing.Keys.Where(steamId => !present.Contains(steamId)).ToList())
        {
            _refusing.Remove(gone);
        }
    }

    // A refusal is kept while another session with the same id is in, as after
    // a crash and a quick reconnect, but the kick was the leaving session's:
    // the one still in is kicked on the next tick.
    public void Left(ulong steamId, bool stillHere)
    {
        _kicked.Remove(steamId);

        if (!stillHere)
        {
            _refusing.Remove(steamId);
        }
    }
}
