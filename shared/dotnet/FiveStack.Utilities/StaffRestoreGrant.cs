namespace FiveStack.Utilities;

// restore_round <round> staff skips the reconnect check, and the api marks the
// later rounds' stats deleted before it sends api_restore_round back, so that
// load gets the same skip once. Any other load in between ends the grant.
public class StaffRestoreGrant
{
    public const string Argument = "staff";

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    private readonly object _lock = new();
    private (int Round, Guid? MapId, DateTime Until)? _grant;

    public static bool IsStaff(string? argument)
    {
        return string.Equals(argument?.Trim(), Argument, StringComparison.OrdinalIgnoreCase);
    }

    public void Grant(int round, Guid? mapId, DateTime now)
    {
        lock (_lock)
        {
            _grant = (round, mapId, now + Lifetime);
        }
    }

    public bool Take(int round, Guid? mapId, DateTime now)
    {
        lock (_lock)
        {
            if (_grant is not { } grant)
            {
                return false;
            }

            _grant = null;

            return grant.Round == round && grant.MapId == mapId && now <= grant.Until;
        }
    }
}
