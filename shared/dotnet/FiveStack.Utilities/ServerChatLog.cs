using FiveStack.Entities.PlayerManagement;

namespace FiveStack.Utilities;

// What players say, on its way to the panel. Apart from the sanction sync, and
// never throwing at the chat hook that feeds it: a panel that cannot take a
// line costs that line and nothing else.
public sealed class ServerChatLog : IDisposable
{
    public const int MaxWaiting = 500;
    public const int MaxPerSend = 50;
    public const int MaxMessageLength = 256;

    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(1);

    private readonly SanctionsClient _client;
    private readonly Func<PlayerManagementSettings> _settings;
    private readonly Action<string> _warn;

    private readonly object _lock = new();
    private readonly LinkedList<ServerChatLine> _waiting = new();
    private bool _sending;
    private int _failures;
    private DateTimeOffset _notBefore = DateTimeOffset.MinValue;
    private long _lastAt;
    private Timer? _timer;

    public ServerChatLog(
        SanctionsClient client,
        Func<PlayerManagementSettings> settings,
        Action<string> warn
    )
    {
        _client = client;
        _settings = settings;
        _warn = warn;
    }

    public void Start()
    {
        _timer = new Timer(_ => _ = Tick(DateTimeOffset.UtcNow), null, Poll, Poll);
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }

    public int Waiting()
    {
        lock (_lock)
        {
            return _waiting.Count;
        }
    }

    // A "/" line is a command nobody else on the server sees.
    public void Said(string steamId, string? name, bool team, string? text, DateTimeOffset now)
    {
        string message = (text ?? "").Trim();

        if (message.Length == 0 || message.StartsWith('/'))
        {
            return;
        }

        lock (_lock)
        {
            _lastAt = Math.Max(_lastAt + 1, now.ToUnixTimeMilliseconds());

            _waiting.AddLast(
                new ServerChatLine
                {
                    steam_id = steamId,
                    name = name ?? "",
                    team = team,
                    message =
                        message.Length > MaxMessageLength ? message[..MaxMessageLength] : message,
                    at = _lastAt,
                }
            );

            while (_waiting.Count > MaxWaiting)
            {
                _waiting.RemoveFirst();
            }
        }
    }

    public async Task Tick(DateTimeOffset now)
    {
        List<ServerChatLine> lines;

        lock (_lock)
        {
            if (_sending || _waiting.Count == 0 || now < _notBefore)
            {
                return;
            }

            _sending = true;
            lines = _waiting.Take(MaxPerSend).ToList();
        }

        string? error = null;
        bool connected = false;

        try
        {
            PlayerManagementSettings settings = _settings();
            connected = settings.IsConnected();

            if (connected)
            {
                error = await _client.Chat(settings, new ServerChatRequest { lines = lines });
            }
        }
        catch (Exception failure)
        {
            error = failure.Message;
        }

        bool first;

        lock (_lock)
        {
            _sending = false;

            if (error == null)
            {
                // Some may have been dropped for newer ones while this was sent.
                HashSet<ServerChatLine> sent = new(lines);
                while (_waiting.First != null && sent.Contains(_waiting.First.Value))
                {
                    _waiting.RemoveFirst();
                }

                _failures = 0;
                return;
            }

            first = _failures == 0;
            _failures = Math.Min(_failures + 1, 6);
            double seconds = Math.Min(MaxBackoff.TotalSeconds, Math.Pow(2, _failures));
            _notBefore = now + TimeSpan.FromSeconds(seconds);
        }

        if (first)
        {
            _warn($"unable to send chat to the panel: {error}");
        }
    }
}
