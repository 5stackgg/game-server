namespace FiveStack.Utilities;

// restore_round <round> staff skips the reconnect check, and the api marks the
// later rounds' stats deleted before it sends api_restore_round back, so that
// load gets the same skip. No clock: the event can wait out an api outage in the
// retry queue, and refusing the late answer leaves the stats and the server apart.
// A map load ends it.
public class StaffRestoreGrant
{
    public const string Argument = "staff";

    private readonly object _lock = new();
    private (int Round, Guid? MapId)? _grant;

    public static bool IsStaff(string? argument)
    {
        return string.Equals(argument?.Trim(), Argument, StringComparison.OrdinalIgnoreCase);
    }

    public void Grant(int round, Guid? mapId)
    {
        lock (_lock)
        {
            _grant = (round, mapId);
        }
    }

    public void End()
    {
        lock (_lock)
        {
            _grant = null;
        }
    }

    // A grant made on another map ends here; one for another round of this map
    // waits for its own answer.
    public bool Take(int round, Guid? mapId)
    {
        lock (_lock)
        {
            if (_grant is not { } grant)
            {
                return false;
            }

            if (grant.MapId != mapId)
            {
                _grant = null;
                return false;
            }

            if (grant.Round != round)
            {
                return false;
            }

            _grant = null;

            return true;
        }
    }
}
