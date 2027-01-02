using FiveStack.Entities.PlayerManagement;

namespace FiveStack.Utilities;

// Hidden seats a community server keeps for Supporters and staff.
public sealed record ReservedSeatsConfig(
    int ReservedSlots,
    int MaxPlayers,
    int? VisibleMaxPlayers,
    IReadOnlySet<string> Priority
)
{
    public static ReservedSeatsConfig? From(ServerAccessList list)
    {
        if (list.reserved_slots <= 0 || list.max_players <= 0)
        {
            return null;
        }

        return new ReservedSeatsConfig(
            list.reserved_slots,
            list.max_players,
            list.visible_max_players,
            list.priority_steam_ids
                .Where(steamId => !string.IsNullOrWhiteSpace(steamId))
                .Select(steamId => steamId.Trim())
                .ToHashSet()
        );
    }

    public bool HasPriority(string? steamId) => steamId != null && Priority.Contains(steamId);
}

public enum eSeatDecision
{
    Admit,
    AdmitHidden,
    RefuseFull,
}

public enum eSeatAction
{
    KickNewcomer,
    KickRefused,
}

// A client as the tick sees it. ClaimedSteamId is what the client said at
// connect; AuthorizedSteamId is what Steam confirmed, null until it has.
public sealed record SeatClient(
    int PlayerId,
    string ClaimedSteamId,
    string? AuthorizedSteamId,
    bool InGame
);

public sealed record SeatAction(eSeatAction Action, int PlayerId);

// Who may take a seat. A Supporter joining a full server is let into a free
// hidden seat on the id they claim, and leaves again if Steam does not confirm
// it. Only a newcomer is ever refused: nobody already in makes room.
public class ReservedSeats
{
    public static readonly TimeSpan AuthWindow = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RefusedWindow = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan ReturnWindow = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan JustIn = TimeSpan.FromSeconds(5);
    // Right after a map loads, someone listed can still be about to reconnect.
    private static readonly TimeSpan Settling = TimeSpan.FromMinutes(1);
    // An empty server stops ticking, so what it saw last can be hours old.
    private static readonly TimeSpan Stale = TimeSpan.FromMinutes(1);

    private sealed class Pending
    {
        public required eSeatDecision Decision { get; init; }
        public required DateTime Deadline { get; init; }
        public int? PlayerId { get; set; }
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Pending> _pending = new();
    private readonly Dictionary<int, (string ClaimedSteamId, long Seq)> _seen = new();
    // Kicked and not gone yet: the engine can take a tick to drop them.
    private readonly HashSet<int> _kicked = new();
    // When Steam's confirmed players were last in, and who of them is still to
    // come back after a map change, which puts everyone through a new connect.
    private readonly Dictionary<string, DateTime> _lastIn = new();
    private readonly HashSet<string> _returning = new();
    private DateTime _returnBy = DateTime.MinValue + ReturnWindow;
    private DateTime _lastSettle;
    private long _seq;

    public static eSeatDecision Decide(
        ReservedSeatsConfig? seats,
        string steamId,
        int occupiedByOthers
    )
    {
        if (seats == null || occupiedByOthers < seats.MaxPlayers)
        {
            return eSeatDecision.Admit;
        }

        return seats.HasPriority(steamId) ? eSeatDecision.AdmitHidden : eSeatDecision.RefuseFull;
    }

    // The decision for a connect: whoever is in, or was in until the map changed,
    // keeps their seat, and it stays taken until they are back.
    public eSeatDecision DecideFor(
        ReservedSeatsConfig? seats,
        string steamId,
        IReadOnlyList<SeatClient> clients,
        DateTime now
    )
    {
        lock (_lock)
        {
            if (
                clients.Any(client => client.AuthorizedSteamId == steamId && !IsRefused(client))
                || (now <= _returnBy && _returning.Contains(steamId))
            )
            {
                return eSeatDecision.Admit;
            }

            List<SeatClient> others = clients
                .Where(client =>
                    client.ClaimedSteamId != steamId && client.AuthorizedSteamId != steamId
                )
                .ToList();

            return Decide(seats, steamId, others.Count + StillReturning(others, now));
        }
    }

    private bool IsRefused(SeatClient client) =>
        _kicked.Contains(client.PlayerId)
        || (
            client.AuthorizedSteamId != null
            && _pending.TryGetValue(client.AuthorizedSteamId, out Pending? pending)
            && pending.Decision == eSeatDecision.RefuseFull
        );

    public void MapLoaded(DateTime now)
    {
        lock (_lock)
        {
            // Whoever had not come back from the change before this one stays.
            if (now > _returnBy)
            {
                _returning.Clear();
            }

            foreach ((string steamId, DateTime at) in _lastIn)
            {
                if (now - _lastSettle <= Stale && _lastSettle - at <= JustIn)
                {
                    _returning.Add(steamId);
                }
            }

            _returnBy = now + ReturnWindow;
        }
    }

    private int StillReturning(IReadOnlyList<SeatClient> clients, DateTime now)
    {
        return now > _returnBy
            ? 0
            : _returning.Count(steamId =>
                !clients.Any(client =>
                    client.ClaimedSteamId == steamId || client.AuthorizedSteamId == steamId
                )
            );
    }

    // A refused player only lands here when there was no password to refuse
    // them at the door with, so they are let in and kicked with the reason.
    public void Connecting(string steamId, eSeatDecision decision, DateTime now)
    {
        lock (_lock)
        {
            if (decision == eSeatDecision.Admit)
            {
                _pending.Remove(steamId);
                return;
            }

            _pending[steamId] = new Pending
            {
                Decision = decision,
                Deadline = now + (decision == eSeatDecision.AdmitHidden ? AuthWindow : RefusedWindow),
            };
        }
    }

    // A reconnect counts as a new join.
    public void Left(int playerId)
    {
        lock (_lock)
        {
            _seen.Remove(playerId);
            _kicked.Remove(playerId);

            foreach ((string steamId, Pending pending) in _pending.ToList())
            {
                if (pending.PlayerId == playerId)
                {
                    _pending.Remove(steamId);
                }
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _pending.Clear();
            _seen.Clear();
            _kicked.Clear();
            _lastIn.Clear();
            _returning.Clear();
        }
    }

    public List<SeatAction> Settle(
        ReservedSeatsConfig? seats,
        IReadOnlyList<SeatClient> clients,
        DateTime now
    )
    {
        List<SeatAction> actions = new();

        lock (_lock)
        {
            Observe(clients);

            if (seats == null)
            {
                _pending.Clear();
                return actions;
            }

            int returning = StillReturning(clients, now);
            Dictionary<int, SeatClient> byId = clients.ToDictionary(client => client.PlayerId);
            HashSet<int> leaving = new(_kicked);

            foreach ((string steamId, Pending pending) in _pending.ToList())
            {
                SeatClient? client = Bind(pending, steamId, clients, byId);

                if (client == null)
                {
                    if (pending.PlayerId != null || now > pending.Deadline)
                    {
                        _pending.Remove(steamId);
                    }

                    continue;
                }

                if (pending.Decision == eSeatDecision.RefuseFull)
                {
                    if (client.InGame)
                    {
                        _pending.Remove(steamId);

                        if (clients.Count + returning - leaving.Count > seats.MaxPlayers)
                        {
                            actions.Add(new SeatAction(eSeatAction.KickRefused, client.PlayerId));
                            leaving.Add(client.PlayerId);
                        }
                    }

                    // Still loading: bound, so it waits however long the map takes.
                    continue;
                }

                if (client.AuthorizedSteamId == null)
                {
                    if (now <= pending.Deadline)
                    {
                        continue;
                    }

                    _pending.Remove(steamId);

                    if (clients.Count + returning - leaving.Count > seats.MaxPlayers)
                    {
                        actions.Add(new SeatAction(eSeatAction.KickNewcomer, client.PlayerId));
                        leaving.Add(client.PlayerId);
                    }

                    continue;
                }

                _pending.Remove(steamId);

                // Steam confirmed someone other than the claimed Supporter.
                if (
                    client.AuthorizedSteamId != steamId
                    || !seats.HasPriority(client.AuthorizedSteamId)
                )
                {
                    if (clients.Count + returning - leaving.Count > seats.MaxPlayers)
                    {
                        actions.Add(new SeatAction(eSeatAction.KickNewcomer, client.PlayerId));
                        leaving.Add(client.PlayerId);
                    }
                }
            }

            Remember(actions);
            Note(clients, now);
        }

        return actions;
    }

    // Someone refused and not gone yet has no seat to come back to.
    private void Note(IReadOnlyList<SeatClient> clients, DateTime now)
    {
        _lastSettle = now;

        foreach (string gone in _lastIn.Keys.Where(id => now - _lastIn[id] > JustIn).ToList())
        {
            _lastIn.Remove(gone);
        }

        foreach (SeatClient client in clients)
        {
            // Steam can be slow to confirm someone who is already playing.
            string? steamId =
                client.AuthorizedSteamId ?? (client.InGame ? client.ClaimedSteamId : null);

            if (
                steamId == null
                || _kicked.Contains(client.PlayerId)
                || _pending.Values.Any(pending => pending.PlayerId == client.PlayerId)
            )
            {
                continue;
            }

            _lastIn[steamId] = now;

            if (client.InGame && now > _returnBy - ReturnWindow + Settling)
            {
                _returning.Remove(steamId);
            }
        }
    }

    private void Remember(List<SeatAction> actions)
    {
        foreach (SeatAction action in actions)
        {
            _kicked.Add(action.PlayerId);
        }
    }

    private SeatClient? Bind(
        Pending pending,
        string steamId,
        IReadOnlyList<SeatClient> clients,
        Dictionary<int, SeatClient> byId
    )
    {
        if (pending.PlayerId != null)
        {
            return byId.GetValueOrDefault(pending.PlayerId.Value);
        }

        // The newest client on that claimed id is the one that just connected.
        SeatClient? client = clients
            .Where(candidate => candidate.ClaimedSteamId == steamId)
            .OrderByDescending(candidate => _seen[candidate.PlayerId].Seq)
            .FirstOrDefault();

        if (client != null)
        {
            pending.PlayerId = client.PlayerId;
        }

        return client;
    }

    private void Observe(IReadOnlyList<SeatClient> clients)
    {
        HashSet<int> present = clients.Select(client => client.PlayerId).ToHashSet();

        foreach (int gone in _seen.Keys.Where(playerId => !present.Contains(playerId)).ToList())
        {
            _seen.Remove(gone);
        }

        _kicked.RemoveWhere(playerId => !present.Contains(playerId));

        foreach (SeatClient client in clients)
        {
            if (
                !_seen.TryGetValue(client.PlayerId, out var seen)
                || seen.ClaimedSteamId != client.ClaimedSteamId
            )
            {
                _seen[client.PlayerId] = (client.ClaimedSteamId, ++_seq);
                _kicked.Remove(client.PlayerId);
            }
        }
    }
}
