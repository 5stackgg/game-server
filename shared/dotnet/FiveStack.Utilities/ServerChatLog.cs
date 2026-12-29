using System.Net;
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

    // How often the same lines may be refused before the ones behind them go.
    public const int MaxRefused = 10;

    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(1);

    private readonly SanctionsClient _client;
    private readonly Func<PlayerManagementSettings> _settings;
    private readonly Action<string> _warn;

    private readonly object _lock = new();
    private readonly LinkedList<ServerChatLine> _waiting = new();
    private bool _sending;
    private int _failures;
    private int _refused;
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
        HttpStatusCode? status = null;
        bool connected = false;

        try
        {
            PlayerManagementSettings settings = _settings();
            connected = settings.IsConnected();

            if (connected)
            {
                (error, status) = await _client.Chat(
                    settings,
                    new ServerChatRequest { lines = lines }
                );
            }
        }
        catch (Exception failure)
        {
            error = failure.Message;
        }

        bool first;
        bool gaveUp = false;

        lock (_lock)
        {
            _sending = false;

            if (error != null && Refused(status))
            {
                _refused++;
                gaveUp =
                    status is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge
                    || _refused >= MaxRefused;
            }

            if (error == null || gaveUp)
            {
                // Some may have been dropped for newer ones while this was sent.
                HashSet<ServerChatLine> sent = new(lines);
                while (_waiting.First != null && sent.Contains(_waiting.First.Value))
                {
                    _waiting.RemoveFirst();
                }

                first = false;
                _failures = 0;
                _refused = 0;
            }
            else
            {
                first = _failures == 0;
                _failures = Math.Min(_failures + 1, 6);
                double seconds = Math.Min(MaxBackoff.TotalSeconds, Math.Pow(2, _failures));
                _notBefore = now + TimeSpan.FromSeconds(seconds);
            }
        }

        if (gaveUp)
        {
            _warn($"the panel refused {lines.Count} chat lines: {error}");
        }
        else if (first)
        {
            _warn($"unable to send chat to the panel: {error}");
        }
    }

    // Away, busy or a wrong password says nothing about these lines.
    private static bool Refused(HttpStatusCode? status)
    {
        return status is not null
            && (int)status is not (401 or 429 or 502 or 503 or 504 or (>= 520 and <= 530));
    }
}
