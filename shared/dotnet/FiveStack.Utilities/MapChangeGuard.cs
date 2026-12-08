namespace FiveStack.Utilities;

// The server reports the old map until a level change has downloaded and loaded,
// and sending the same change again in that time drops CS2 onto its error map.
public class MapChangeGuard
{
    // Long enough for a large workshop download; a change that never loads, and
    // so never ends here, can be sent again after it.
    public static readonly TimeSpan Hold = TimeSpan.FromMinutes(3);

    private readonly object _lock = new();
    private string? _command;
    private DateTime _sentAt;

    public bool TryBegin(string command, DateTime now)
    {
        lock (_lock)
        {
            if (_command == command && now - _sentAt < Hold)
            {
                return false;
            }

            _command = command;
            _sentAt = now;

            return true;
        }
    }

    public void Loaded()
    {
        lock (_lock)
        {
            _command = null;
        }
    }
}
