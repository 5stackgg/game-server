namespace FiveStack.Utilities;

// The server reports the old map until a level change has downloaded and loaded,
// and sending the same change again in that time drops CS2 onto its error map.
public class MapChangeGuard
{
    // Long enough for a large workshop download; a change that never loads, and
    // so never ends here, can be sent again after it.
    public static readonly TimeSpan Hold = TimeSpan.FromMinutes(3);

    private readonly object _lock = new();
    private string? _change;
    private DateTime _sentAt;

    public bool TryBegin(string change, DateTime now)
    {
        lock (_lock)
        {
            if (_change == change && now - _sentAt < Hold)
            {
                return false;
            }

            _change = change;
            _sentAt = now;

            return true;
        }
    }

    public void Loaded()
    {
        lock (_lock)
        {
            _change = null;
        }
    }
}
