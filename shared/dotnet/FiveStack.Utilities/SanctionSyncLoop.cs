using FiveStack.Entities.PlayerManagement;

namespace FiveStack.Utilities;

// On its own timer, not a game one: a community server hibernates when empty,
// which stops every frame-driven timer, and this sync is also the heartbeat the
// panel reads to show the plugin as active. A frame timer also replays every
// second it missed on waking, which would hammer the panel.
public sealed class SanctionSyncLoop : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);

    private readonly SanctionBook _book;
    private readonly ServerAccessBook _access;
    private readonly PlayerRoster _roster;
    private readonly SanctionsClient _client;
    private readonly Func<PlayerManagementSettings> _settings;
    private readonly string _version;
    private readonly string _runtime;
    private readonly Func<SteamRelayReport> _relay;
    private readonly Func<bool> _hibernating;
    private readonly Action<string> _warn;
    private readonly Action<string> _info;

    private readonly object _lock = new();
    private List<string> _present = new();
    private bool _syncing;
    private bool _requested;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _lastSyncAt;
    private string? _lastError;
    private Timer? _timer;

    public SanctionSyncLoop(
        SanctionBook book,
        ServerAccessBook access,
        PlayerRoster roster,
        SanctionsClient client,
        Func<PlayerManagementSettings> settings,
        string version,
        string runtime,
        Func<SteamRelayReport> relay,
        Func<bool> hibernating,
        Action<string> warn,
        Action<string> info
    )
    {
        _book = book;
        _access = access;
        _roster = roster;
        _client = client;
        _settings = settings;
        _version = version;
        _runtime = runtime;
        _relay = relay;
        _hibernating = hibernating;
        _warn = warn;
        _info = info;
    }

    public void Start()
    {
        _timer = new Timer(_ => _ = Tick(DateTimeOffset.UtcNow), null, TimeSpan.Zero, Poll);
    }

    public void Dispose()
    {
        Timer? timer = _timer;
        _timer = null;
        timer?.Dispose();
    }

    // Only the game thread can read the player list, so it hands it over here.
    // Every human is asked about, verified or not, and before the roster sees
    // them, so a roster that fails never costs a ban check.
    public void Observe(IEnumerable<ObservedPlayer> players, DateTimeOffset now)
    {
        List<ObservedPlayer> observed = players.ToList();
        List<string> snapshot = observed.Select(player => player.SteamId).Distinct().ToList();

        lock (_lock)
        {
            _present = snapshot;
        }

        DateTimeOffset? due = _roster.Observe(observed, now);

        if (due == null)
        {
            return;
        }

        lock (_lock)
        {
            // Never pushed back past a sync already asked for: that one is what
            // gets a joining player's ban enforced.
            if (!_requested)
            {
                Wake(due.Value - now);
            }
        }
    }

    // A sync already in flight predates whatever asked for this one, so the
    // ask is kept and served by the next sync rather than dropped.
    public void Request()
    {
        lock (_lock)
        {
            _requested = true;
            Wake(TimeSpan.Zero);
        }
    }

    public (DateTimeOffset? LastSyncAt, string? LastError) Status()
    {
        lock (_lock)
        {
            return (_lastSyncAt, _lastError);
        }
    }

    public async Task Tick(DateTimeOffset now)
    {
        List<string> queried;

        lock (_lock)
        {
            DateTimeOffset? rosterDue = _roster.DueAt(now);
            bool due =
                _requested
                || _startedAt == null
                || now - _startedAt >= Interval
                || (rosterDue != null && now >= rosterDue);

            if (_syncing || !due)
            {
                return;
            }

            _syncing = true;
            _requested = false;
            _startedAt = now;
            queried = _present.Concat(_book.Awaiting()).Distinct().ToList();
        }

        try
        {
            RosterReport roster = _roster.Report(now);
            PlayerManagementSettings settings = _settings();
            SteamRelayReport relay = _relay();

            if (!settings.IsConnected())
            {
                _book.Unanswered(queried);
                return;
            }

            SanctionSync result = await _client.Sync(
                settings,
                new PlayerSanctionsRequest
                {
                    steam_ids = queried,
                    plugin_version = _version,
                    plugin_runtime = _runtime,
                    on_steam_relay = relay.OnRelay,
                    steam_relay = relay.Address,
                    hibernating = _hibernating(),
                    players = roster.Players,
                    departed = roster.Departed,
                    map = roster.Map,
                }
            );

            if (result.Sanctions == null)
            {
                Failed(queried, result.Error ?? "unknown error");
                return;
            }

            _roster.Delivered(roster, result.RosterRecorded);

            // Ahead of the sanctions: recording those ends the joining players'
            // wait, and their access has to be known by then.
            if (result.Access != null)
            {
                _access.Answered(queried, result.Access.denied ?? [], result.Access.message);
            }

            _book.Record(queried, result.Sanctions);

            bool recovered;

            lock (_lock)
            {
                recovered = _lastError != null;
                _lastError = null;
                _lastSyncAt = now;
            }

            if (recovered)
            {
                _info("sanction sync recovered");
            }

            if (result.Access != null)
            {
                await RefreshAccess(settings, result.Access);
            }
        }
        catch (Exception error)
        {
            Failed(queried, error.Message);
        }
        finally
        {
            lock (_lock)
            {
                _syncing = false;
            }
        }
    }

    // Every sync names the access list's version, so the list itself is only
    // fetched when that changes. An open server has no list to fetch.
    private async Task RefreshAccess(PlayerManagementSettings settings, ServerAccessSync access)
    {
        string version = access.version ?? "";

        if (!access.restricted && access.reserved_slots <= 0)
        {
            if (_access.Load(false, version, []))
            {
                _info("server access is open to everyone");
            }

            return;
        }

        if (_access.IsCurrent(version))
        {
            return;
        }

        ServerAccessFetch fetched = await _client.Access(settings);

        if (fetched.List == null)
        {
            string error = fetched.Error ?? "unknown error";

            if (_access.FetchFailed(error))
            {
                _warn($"unable to fetch the access list: {error}");
            }

            return;
        }

        ReservedSeatsConfig? seats = ReservedSeatsConfig.From(fetched.List);

        if (
            _access.Load(
                fetched.List.restricted,
                fetched.List.version,
                fetched.List.steam_ids,
                seats
            )
        )
        {
            _info(
                fetched.List.restricted
                    ? $"access list {fetched.List.version} loaded: {_access.Snapshot().Allowed} steam id(s) allowed"
                    : "server access is open to everyone"
            );

            if (seats != null)
            {
                _info(
                    $"{seats.ReservedSlots} reserved seat(s) over {seats.MaxPlayers}, {seats.Priority.Count} steam id(s) with priority"
                );
            }
        }
    }

    private void Wake(TimeSpan after)
    {
        try
        {
            _timer?.Change(after < TimeSpan.Zero ? TimeSpan.Zero : after, Poll);
        }
        catch (ObjectDisposedException)
        {
            // Unloading.
        }
    }

    private void Failed(List<string> queried, string error)
    {
        _book.Unanswered(queried);

        bool changed;

        lock (_lock)
        {
            changed = _lastError != error;
            _lastError = error;
        }

        if (changed)
        {
            _warn($"unable to sync sanctions: {error}");
        }
    }
}
