using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SchemaDefinitions;

namespace UtilityPractice;

public class BotPlacing
{
    private readonly ISwiftlyCore _core;
    private readonly ILogger<BotPlacing> _logger;

    public BotPlacing(ISwiftlyCore core, ILogger<BotPlacing> logger)
    {
        _core = core;
        _logger = logger;
    }

    // The engine turns a bot away once its side holds as many players as the
    // side has room for, and after a map change it can count no room at all:
    // "Team is full" on an empty side. Nothing here plays a real round, so the
    // side is given room for every bot it may be asked for.
    public void MakeRoomOn(Team team, int bots)
    {
        CCSGameRules? rules = _core.EntitySystem.GetGameRules();

        if (rules == null)
        {
            return;
        }

        bool ct = team == Team.CT;
        int players = ct ? rules.NumCT : rules.NumTerrorist;
        int room = players + bots;

        _logger.LogInformation(
            "room on {team} before a bot: {players} on it, max {max}, spawns {spawns}",
            team,
            players,
            ct ? rules.MaxNumCTs : rules.MaxNumTerrorists,
            ct ? rules.SpawnPointCount_CT : rules.SpawnPointCount_Terrorist
        );

        if (ct)
        {
            rules.MaxNumCTs = Math.Max(rules.MaxNumCTs, room);
            rules.SpawnPointCount_CT = Math.Max(rules.SpawnPointCount_CT, room);
        }
        else
        {
            rules.MaxNumTerrorists = Math.Max(rules.MaxNumTerrorists, room);
            rules.SpawnPointCount_Terrorist = Math.Max(rules.SpawnPointCount_Terrorist, room);
        }
    }

    // A bot is put where the player is standing, so it starts inside them,
    // and one on the other side is solid whatever mp_solid_teammates says.
    // Debris stands on the world and is in nobody's way. A respawn undoes it,
    // so it is set every time a bot is stood on its spot.
    public void Unblock(CCSPlayerPawn pawn)
    {
        try
        {
            CCollisionProperty collision = pawn.Collision;

            collision.CollisionGroup = (byte)CollisionGroup.Debris;
            collision.CollisionGroupUpdated();
            collision.CollisionAttribute.CollisionGroup = (byte)CollisionGroup.Debris;
            collision.CollisionAttribute.CollisionGroupUpdated();
            pawn.CollisionRulesChanged();
        }
        catch (Exception error)
        {
            _logger.LogWarning(error, "unable to make a placed bot non-solid");
        }
    }
}
