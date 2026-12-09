using FiveStack.Entities;
using FiveStack.Utilities;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SchemaDefinitions;

namespace FiveStack;

// The Studio radar's feed: where everyone is, four times a second, over the
// match socket. Sent for every match while a map is played; the api keeps only
// the matches a studio shows.
public class RadarFeed
{
    private const long BombLookupEveryMs = 1000;

    private readonly ISwiftlyCore _core;
    private readonly MatchService _matchService;
    private readonly MatchEvents _matchEvents;
    private readonly GameServer _gameServer;
    private readonly EnvironmentService _environmentService;

    private readonly RadarFrameWriter _writer = new();
    private readonly RadarPlayer[] _players = new RadarPlayer[RadarFrameWriter.MaxPlayers];
    private readonly RadarKills _kills = new();
    private readonly RadarBombState _bomb = new();

    private CancellationTokenSource? _timer;
    private Guid _mapId = Guid.Empty;
    private string _mapName = "";
    private uint _bombIndex;
    private long _nextBombLookupMs;

    public RadarFeed(
        ISwiftlyCore core,
        MatchService matchService,
        MatchEvents matchEvents,
        GameServer gameServer,
        EnvironmentService environmentService
    )
    {
        _core = core;
        _matchService = matchService;
        _matchEvents = matchEvents;
        _gameServer = gameServer;
        _environmentService = environmentService;
    }

    public void Start()
    {
        if (_timer != null || _environmentService.IsOfflineMode())
        {
            return;
        }

        _timer = TimerUtility.Repeat(RadarFrameWriter.IntervalSeconds, Tick);
    }

    public void RoundStarted()
    {
        _bomb.RoundStarted();
        _bombIndex = 0;
        _kills.Clear();
    }

    public void RecordKill(IPlayer? attacker, IPlayer victim, string? weapon, bool headshot)
    {
        Vector? from = attacker?.PlayerPawn?.AbsOrigin;
        Vector? to = victim.PlayerPawn?.AbsOrigin;

        _kills.Add(
            new RadarKill
            {
                Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Attacker = attacker?.SteamID ?? 0,
                Victim = victim.SteamID,
                Weapon = weapon,
                Headshot = headshot,
                HasAttackerPosition = from != null,
                AttackerX = from?.X ?? 0,
                AttackerY = from?.Y ?? 0,
                AttackerZ = from?.Z ?? 0,
                VictimX = to?.X ?? 0,
                VictimY = to?.Y ?? 0,
                VictimZ = to?.Z ?? 0,
            }
        );
    }

    public void BombPlanted(IPlayer planter)
    {
        CBaseEntity? planted = _core
            .EntitySystem.GetAllEntitiesByDesignerName<CBaseEntity>("planted_c4")
            .FirstOrDefault();
        Vector? at = planted?.AbsOrigin ?? planter.PlayerPawn?.AbsOrigin;

        _bomb.Planted(at?.X ?? 0, at?.Y ?? 0, at?.Z ?? 0);
        _bombIndex = 0;
    }

    public void BombDefused()
    {
        _bomb.Defused();
    }

    public void BombExploded()
    {
        _bomb.Exploded();
    }

    private void Tick()
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        MatchData? matchData = match?.GetMatchData();
        Guid? mapId = match?.GetActiveMapId();

        if (
            match == null
            || matchData == null
            || mapId == null
            || match.gameEnded
            || !RadarFrameWriter.Streams(match.GetCurrentMapStatus())
            || !_matchEvents.IsConnected()
        )
        {
            _kills.Clear();
            return;
        }

        if (mapId.Value != _mapId)
        {
            _mapId = mapId.Value;
            _mapName = _core.Engine.GlobalVars.MapName.ToString();
            RoundStarted();
        }

        uint carrier = TrackBomb();
        int count = CollectPlayers(carrier);

        _matchEvents.PublishRadarFrame(
            _writer.Write(
                matchData.id,
                mapId.Value,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                _gameServer.GetCurrentRound(),
                matchData.options.tv_delay,
                _mapName,
                _players.AsSpan(0, count),
                _bomb,
                _kills.Pending
            )
        );

        _kills.Clear();
    }

    private uint TrackBomb()
    {
        if (_bomb.Settled)
        {
            return 0;
        }

        CBaseEntity? bomb = FindBomb();

        if (bomb == null)
        {
            _bomb.Missing();
            return 0;
        }

        CBaseEntity? owner = bomb.OwnerEntity.Value;

        if (owner != null && owner.IsValid)
        {
            Vector? held = owner.AbsOrigin;
            _bomb.Carried(held?.X ?? 0, held?.Y ?? 0, held?.Z ?? 0);
            return owner.Index;
        }

        Vector? lying = bomb.AbsOrigin;
        _bomb.Dropped(lying?.X ?? 0, lying?.Y ?? 0, lying?.Z ?? 0);
        return 0;
    }

    // The C4 keeps its entity from pickup to plant, so it is looked up by name
    // only when the one we know is gone, and then at most once a second.
    private CBaseEntity? FindBomb()
    {
        if (_bombIndex != 0)
        {
            CBaseEntity? known = BombAt(_bombIndex);

            if (known != null && known.IsValid && known.DesignerName == "weapon_c4")
            {
                return known;
            }

            _bombIndex = 0;
        }

        long now = Environment.TickCount64;

        if (now < _nextBombLookupMs)
        {
            return null;
        }

        _nextBombLookupMs = now + BombLookupEveryMs;

        CBaseEntity? found = _core
            .EntitySystem.GetAllEntitiesByDesignerName<CBaseEntity>("weapon_c4")
            .FirstOrDefault();

        if (found != null && found.IsValid)
        {
            _bombIndex = found.Index;
            return found;
        }

        return null;
    }

    private CBaseEntity? BombAt(uint index)
    {
        try
        {
            return _core.EntitySystem.GetEntityByIndex<CBaseEntity>(index);
        }
        catch
        {
            return null;
        }
    }

    private int CollectPlayers(uint carrier)
    {
        int count = 0;

        foreach (IPlayer player in _core.PlayerManager.GetAllPlayers())
        {
            if (count >= _players.Length)
            {
                break;
            }

            if (player == null || !player.IsValid || player.IsFakeClient || player.Controller == null)
            {
                continue;
            }

            CCSPlayerController controller = player.Controller;
            int team = controller.TeamNum;

            if (team != 2 && team != 3)
            {
                continue;
            }

            CCSPlayerPawn? pawn = player.PlayerPawn;
            bool hasPawn = pawn != null && pawn.IsValid;
            Vector? origin = hasPawn ? pawn!.AbsOrigin : null;
            CBasePlayerWeapon? weapon = hasPawn ? pawn!.WeaponServices?.ActiveWeapon.Value : null;

            _players[count++] = new RadarPlayer
            {
                SteamId = player.SteamID,
                Team = team,
                Alive = hasPawn && controller.PawnIsAlive,
                Health = (int)controller.PawnHealth,
                X = origin?.X ?? 0,
                Y = origin?.Y ?? 0,
                Z = origin?.Z ?? 0,
                Yaw = hasPawn ? pawn!.EyeAngles.Y : 0,
                Weapon = weapon != null && weapon.IsValid ? weapon.DesignerName : null,
                Bomb = carrier != 0 && hasPawn && pawn!.Index == carrier,
                Defuser = controller.PawnHasDefuser,
            };
        }

        return count;
    }
}
