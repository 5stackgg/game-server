using System.Linq;
using FiveStack.Entities.Practice;
using FiveStack.Utilities;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SchemaDefinitions;

namespace UtilityPractice;

public class PracticeState
{
    public LineupRecord? Loaded { get; set; }

    // The last query's matches, so .next and .prev walk them in place.
    public List<LineupRecord> Results { get; } = new List<LineupRecord>();
    public int Index { get; set; } = -1;

    public Dictionary<string, ThrowSnapshot> Positions { get; } =
        new Dictionary<string, ThrowSnapshot>(StringComparer.OrdinalIgnoreCase);

    // Which colour the NEXT grenade off this player will wear. Cycled on every
    // throw so ten smokes in a row are ten different arcs -- without it a
    // player rehearsing the same lineup cannot tell their last throw from the
    // one before it, which is the only thing they are trying to compare.
    // On by default -- telling your throws apart is the point of the feature.
    // Off is for somebody judging a smoke's coverage, where a cyan cloud is a
    // distraction and vanilla is the thing being practised against.
    public bool Colors { get; set; } = true;

    // On by default. Off is how you find out whether you actually know a
    // lineup: the crosshair is the answer written on the wall, and a throw made
    // with it up says nothing about whether you could make it without.
    public bool Crosshair { get; set; } = true;

    public int ThrowColorIndex { get; set; }

    // The colour of the throw currently in the air, captured when the pin left
    // rather than read back later: the cursor above has already moved on to the
    // next one by the time a projectile exists, so re-deriving it would paint
    // the arc and the smoke in a colour the player was never promised.
    public int InFlightColorIndex { get; set; }

    // Where .spawn next/prev has walked to. Separate from Index because that
    // one walks lineups and a spawn is not one.
    public int SpawnIndex { get; set; } = -1;

    public bool Noclip { get; set; }

    // On by default: somebody practising a molotov stands in their own fire
    // a dozen times an hour. It has no bearing on what a grenade bounces off
    // -- a grenade passes through its thrower and their side whether or not
    // they can be hurt, which was measured rather than assumed.
    public bool God { get; set; } = true;

    // On by default: a lineup preview is one player's working note, not
    // something the rest of the server asked to look at.
    public bool Solo { get; set; } = true;

    // Off by default: the bloom outline is dozens of entities, and a player who
    // has not asked for it should not be paying for it.
    public bool Bloom { get; set; }


    // Lineups this player has already been told are not exact. Said once per
    // lineup: a warning repeated on every .rethrow is a warning nobody reads.
    public HashSet<string> WarnedInexact { get; } = new HashSet<string>();
}

// Per-player practice state, plus the one repeating job the whole plugin
// shares. One timer iterating players, never a timer per player: a practice
// server with ten people on it would otherwise be running ten of everything.
public class PracticeSystem
{
    private const int MaxSavedPositions = 32;

    private readonly ISwiftlyCore _core;
    private readonly UtilityConfig _config;
    private readonly PracticeReplay _replay;
    private readonly ILogger<PracticeSystem> _logger;

    private readonly Dictionary<ulong, PracticeState> _states = new();
    private readonly List<(ulong steamId, string weapon)> _regive = new();

    // A thrown grenade on its way back into the hand.
    private class Reselect
    {
        public required ulong SteamId;
        public required string Weapon;
        public required int Until;
        public bool Restored;
    }

    private readonly List<Reselect> _reselect = new();
    private int _tick;

    // The game takes the thrown grenade away and puts something else in the
    // hand a beat after release. The moment it does, the grenade is given back
    // and selected, on the same tick -- waiting for a slower job is what had a
    // rifle come up first. Watched for this long after release, and no longer
    // once the grenade is back: past that, a player choosing another weapon
    // has to win.
    private const int ReselectTicks = 96;

    // Who a solve made invulnerable who had not asked for it, so the flag is
    // handed back rather than left on.
    private readonly HashSet<ulong> _shielded = new();

    public PracticeSystem(
        ISwiftlyCore core,
        UtilityConfig config,
        PracticeReplay replay,
        ILogger<PracticeSystem> logger
    )
    {
        _core = core;
        _config = config;
        _replay = replay;
        _logger = logger;
    }

    // Wired by the plugin rather than injected, the same way the replay's solo
    // check is: the solver already depends on this service's siblings, and
    // asking for it back would close the cycle.
    public Func<bool> SolveRunning { get; set; } = () => false;

    public PracticeState StateFor(ulong steamId)
    {
        if (!_states.TryGetValue(steamId, out PracticeState? state))
        {
            state = new PracticeState();
            _states[steamId] = state;
        }

        return state;
    }

    // Defaults to true for a player with no state yet, so a preview is never
    // broadcast to the server on the strength of a missing dictionary entry.
    public bool IsSolo(ulong steamId)
    {
        return !_states.TryGetValue(steamId, out PracticeState? state) || state.Solo;
    }

    public void Forget(ulong steamId)
    {
        _states.Remove(steamId);
        _shielded.Remove(steamId);
        _replay.ClearGhosts(steamId);
        _regive.RemoveAll(pending => pending.steamId == steamId);
        _reselect.RemoveAll(pending => pending.SteamId == steamId);
    }

    public void Reset()
    {
        _states.Clear();
        _regive.Clear();
        _reselect.Clear();
        _shielded.Clear();
        _replay.ClearAll();
    }

    // The shared second: re-assert the flags the engine keeps resetting, show
    // whoever is timing themselves how long they have been at it, and retire
    // expired previews.
    public void Tick()
    {
        bool solving = SolveRunning();

        foreach (IPlayer player in _core.PlayerManager.GetAllPlayers())
        {
            if (player == null || !player.IsValid || player.IsFakeClient)
            {
                continue;
            }

            CCSPlayerPawn? pawn = player.PlayerPawn;

            if (pawn == null || !pawn.IsValid || !player.IsAlive)
            {
                continue;
            }

            if (!_states.TryGetValue(player.SteamID, out PracticeState? state))
            {
                Shield(player.SteamID, pawn, solving);
                continue;
            }

            ApplyFlags(pawn, state, solving);
        }

        _replay.Sweep();
    }

    // The once-a-second pass is there to put flags back after a respawn. It
    // is the wrong clock for a key press: somebody who asked for noclip asked
    // for it now.
    public void ApplyNow(IPlayer player)
    {
        CCSPlayerPawn? pawn = player.PlayerPawn;

        if (pawn == null || !pawn.IsValid || !player.IsAlive)
        {
            return;
        }

        ApplyFlags(pawn, StateFor(player.SteamID), SolveRunning());
    }

    // Called on the release edge, so a thrown grenade is in the player's hand
    // again a tick or two later.
    // Set by the plugin to the drill's Waiting check. A player mid-drill who
    // has thrown and not been scored yet gets nothing back until the panel has
    // answered -- otherwise three smokes are in the air before the first is
    // judged and the run is measuring nothing.
    public Func<ulong, bool>? HoldUtility { get; set; }

    public void OnThrown(ulong steamId, string utilityType)
    {
        if (!_config.InfiniteUtility)
        {
            return;
        }

        if (HoldUtility?.Invoke(steamId) == true)
        {
            return;
        }

        string? weapon = PracticeLineupUtility.WeaponForUtilityType(
            utilityType,
            Find(steamId)?.Controller.Team == Team.CT
        );

        if (weapon == null)
        {
            return;
        }

        _regive.Add((steamId, weapon));
    }

    // sv_infinite_ammo also freezes the throw animation and the pin, which
    // makes every recorded release strength wrong; handing the grenade back is
    // the only version that leaves the throw itself alone.
    // Every game tick.
    public void RefillUtility()
    {
        _tick++;

        if (_regive.Count > 0)
        {
            foreach ((ulong steamId, string weapon) in _regive)
            {
                _reselect.RemoveAll(entry => entry.SteamId == steamId);
                _reselect.Add(
                    new Reselect
                    {
                        SteamId = steamId,
                        Weapon = weapon,
                        Until = _tick + ReselectTicks,
                    }
                );
            }

            _regive.Clear();
        }

        KeepInHand();
    }

    private void KeepInHand()
    {
        for (int index = _reselect.Count - 1; index >= 0; index--)
        {
            Reselect entry = _reselect[index];
            IPlayer? player = Find(entry.SteamId);
            CCSPlayerPawn? pawn = player?.PlayerPawn;

            if (player == null || !player.IsAlive || pawn == null || !pawn.IsValid || _tick > entry.Until)
            {
                _reselect.RemoveAt(index);

                continue;
            }

            try
            {
                CBasePlayerWeapon? active = pawn.WeaponServices?.ActiveWeapon.Value;
                bool inHand = active != null && active.IsValid && active.DesignerName == entry.Weapon;

                // Still the thrown one, mid-throw: nothing to do yet. Or the
                // new one, back where it belongs: done.
                if (inHand)
                {
                    if (entry.Restored)
                    {
                        _reselect.RemoveAt(index);
                    }

                    continue;
                }

                if (!HasWeapon(pawn, entry.Weapon))
                {
                    pawn.ItemServices?.GiveItem(entry.Weapon);
                }

                pawn.WeaponServices?.SelectWeaponByDesignerName(entry.Weapon);
                entry.Restored = true;
            }
            catch (Exception error)
            {
                _logger.LogWarning(error, "unable to put {weapon} back in hand", entry.Weapon);
                _reselect.RemoveAt(index);
            }
        }
    }

    // The whole bag, every time somebody is alive without it. A practice
    // server that makes you buy your utility before every throw is a practice
    // server nobody uses; mp_maxmoney only helps if you remember to go and buy.
    private static readonly string[] Loadout = new[]
    {
        "weapon_smokegrenade",
        "weapon_flashbang",
        "weapon_hegrenade",
        "weapon_molotov",
        "weapon_incgrenade",
        "weapon_decoy",
    };

    public void GiveUtility(IPlayer player)
    {
        CCSPlayerPawn? pawn = player.PlayerPawn;

        if (pawn == null || !pawn.IsValid || !player.IsAlive)
        {
            return;
        }

        bool isCt = player.Controller.Team == Team.CT;

        foreach (string weapon in Loadout)
        {
            // One firebomb per side, and it is not the same one.
            if (weapon == "weapon_molotov" && isCt)
            {
                continue;
            }

            if (weapon == "weapon_incgrenade" && !isCt)
            {
                continue;
            }

            if (HasWeapon(pawn, weapon))
            {
                continue;
            }

            pawn.ItemServices?.GiveItem(weapon);
        }
    }

    public IPlayer? Find(ulong steamId)
    {
        foreach (IPlayer player in _core.PlayerManager.GetAllPlayers())
        {
            if (player != null && player.IsValid && player.SteamID == steamId)
            {
                return player;
            }
        }

        return null;
    }

    public List<ulong> ConnectedSteamIds()
    {
        return _core
            .PlayerManager.GetAllPlayers()
            .Where(player => player != null && player.IsValid && !player.IsFakeClient)
            .Select(player => player.SteamID)
            .ToList();
    }

    public bool SavePosition(IPlayer player, string name)
    {
        PracticeState state = StateFor(player.SteamID);

        if (
            state.Positions.Count >= MaxSavedPositions
            && !state.Positions.ContainsKey(name)
        )
        {
            return false;
        }

        ThrowSnapshot? here = Where(player);

        if (here == null)
        {
            return false;
        }

        state.Positions[name] = here;
        return true;
    }

    public static ThrowSnapshot? Where(IPlayer player)
    {
        CCSPlayerPawn? pawn = player.PlayerPawn;
        Vector? origin = pawn?.AbsOrigin;

        if (pawn == null || origin == null)
        {
            return null;
        }

        return new ThrowSnapshot
        {
            feet_position = new Vec3(origin.Value.X, origin.Value.Y, origin.Value.Z),
            pitch = pawn.EyeAngles.X,
            yaw = pawn.EyeAngles.Y,
        };
    }

    public static void TeleportTo(IPlayer player, ThrowSnapshot position)
    {
        // Yaw only for the body. A pawn's rotation is which way it faces, and
        // a lineup's pitch is where the player is LOOKING -- feeding -63 into
        // the body lies the model on its back. The aim goes on the eyes below.
        player.Teleport(
            new Vector(
                position.feet_position.x,
                position.feet_position.y,
                position.feet_position.z
            ),
            new QAngle(0, position.yaw, 0),
            new Vector(0, 0, 0)
        );

        CCSPlayerPawn? pawn = player.PlayerPawn;

        if (pawn != null && pawn.IsValid)
        {
            pawn.EyeAngles = new QAngle(position.pitch, position.yaw, 0);
        }
    }

    /// <summary>
    /// The spawns this game mode actually uses.
    ///
    /// Every info_player_* on the map is NOT the answer: Mirage ships dozens
    /// of them for deathmatch and casual, and showing all of them buries the
    /// ten a competitive round can start from. The game has already made this
    /// choice -- game rules keep the selected list separately from the master
    /// list of every spawn entity -- so this reads the selection rather than
    /// re-deriving it from priorities and guessing at the mode.
    ///
    /// Empty rather than everything when the rules are not populated yet. There
    /// used to be a fall back to enumerating info_player_* here, which on Mirage
    /// is the same unreadable pile of dozens this method exists to avoid, shown
    /// with nothing to say it had fallen back. A caller that gets none can say
    /// so and be asked again a moment later.
    /// </summary>
    public List<ThrowSnapshot> SpawnPoints(int eachSide = CompetitiveTeamSize)
    {
        var spawns = new List<ThrowSnapshot>();

        CCSGameRules? rules = _core
            .EntitySystem.GetAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules")
            .FirstOrDefault()
            ?.GameRules;

        if (rules != null)
        {
            Collect(spawns, rules.TerroristSpawnPoints, eachSide);
            Collect(spawns, rules.CTSpawnPoints, eachSide);
        }

        return spawns;
    }

    /// <summary>
    /// Spawns a player on a spot, facing `yaw`, the way the game spawns anyone:
    /// their side's spawn points are moved onto it for the respawn and put back
    /// a moment later. A teleport alone turns the upper body and leaves the
    /// legs facing wherever they were, which films as a twisted stance; a
    /// spawn starts the whole body square. Answers whether it respawned.
    /// </summary>
    public bool RespawnAt(IPlayer player, Vec3 at, float yaw)
    {
        try
        {
            CCSGameRules? rules = _core
                .EntitySystem.GetAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules")
                .FirstOrDefault()
                ?.GameRules;

            if (rules == null || player.Controller.Team is not (Team.CT or Team.T))
            {
                return false;
            }

            CUtlVector<CHandle<SpawnPoint>> team =
                player.Controller.Team == Team.CT ? rules.CTSpawnPoints : rules.TerroristSpawnPoints;
            var moved = new List<(SpawnPoint point, Vector origin, QAngle angles)>();
            var onSpot = new Vector(at.x, at.y, at.z + SpawnLift);
            var facing = new QAngle(0, yaw, 0);

            for (int index = 0; index < team.Count; index++)
            {
                SpawnPoint? point = team[index].Value;

                if (point == null || !point.IsValid || point.AbsOrigin is not Vector origin)
                {
                    continue;
                }

                moved.Add((point, origin, point.AbsRotation ?? new QAngle(0, 0, 0)));
                point.Teleport(onSpot, facing, null);
            }

            if (moved.Count == 0)
            {
                return false;
            }

            player.Respawn();

            _core.Scheduler.NextTick(() =>
            {
                foreach ((SpawnPoint point, Vector origin, QAngle angles) in moved)
                {
                    if (point.IsValid)
                    {
                        point.Teleport(origin, angles, null);
                    }
                }
            });

            return true;
        }
        catch (Exception error)
        {
            _logger.LogWarning(error, "unable to respawn {steam} on a spot", player.SteamID);
            return false;
        }
    }

    private const float SpawnLift = 2f;

    // A competitive side starts five players. The team lists hold every spawn
    // the map registers for that side -- Mirage has thirty-three across both --
    // because casual and deathmatch draw from the same pool.
    private const int CompetitiveTeamSize = 5;

    // The game picks by priority: enabled spawns sorted ascending, and it takes
    // as many as the mode seats. Anything past that is filler for larger modes,
    // which is what buried the five that a competitive round can actually use.
    private static void Collect(
        List<ThrowSnapshot> spawns,
        CUtlVector<CHandle<SpawnPoint>> team,
        int most
    )
    {
        var usable = new List<SpawnPoint>();

        for (int index = 0; index < team.Count; index++)
        {
            SpawnPoint? point = team[index].Value;

            if (point != null && point.IsValid && point.Enabled)
            {
                usable.Add(point);
            }
        }

        foreach (SpawnPoint point in usable.OrderBy(p => p.Priority).Take(most))
        {
            Add(spawns, point);
        }
    }

    private static void Add(List<ThrowSnapshot> spawns, CBaseEntity? spawn)
    {
        if (spawn == null || !spawn.IsValid)
        {
            return;
        }

        Vector? origin = spawn.AbsOrigin;

        if (origin == null)
        {
            return;
        }

        spawns.Add(
            new ThrowSnapshot
            {
                feet_position = new Vec3(origin.Value.X, origin.Value.Y, origin.Value.Z),
                yaw = spawn.AbsRotation?.Y ?? 0f,
            }
        );
    }

    // Somebody who has never run a practice command still gets caught by a
    // solve's HE and molotovs. Only players this shielded are ever handed back
    // to the engine's own answer, so a flag somebody else owns is left alone.
    private void Shield(ulong steamId, CCSPlayerPawn pawn, bool solving)
    {
        if (solving)
        {
            if (pawn.TakesDamage)
            {
                pawn.TakesDamage = false;
                _shielded.Add(steamId);
            }

            return;
        }

        if (_shielded.Remove(steamId) && !pawn.TakesDamage)
        {
            pawn.TakesDamage = true;
        }
    }

    // Re-asserted every second because respawning resets both. Only a move
    // type this plugin set is ever undone: forcing MOVETYPE_WALK on everyone
    // would break ladders and spectating for players who never asked for it.
    private static void ApplyFlags(CCSPlayerPawn pawn, PracticeState state, bool solving)
    {
        if (state.Noclip && pawn.MoveType != MoveType_t.MOVETYPE_NOCLIP)
        {
            SetMoveType(pawn, MoveType_t.MOVETYPE_NOCLIP);
        }
        else if (!state.Noclip && pawn.MoveType == MoveType_t.MOVETYPE_NOCLIP)
        {
            SetMoveType(pawn, MoveType_t.MOVETYPE_WALK);
        }

        // A solve throws hundreds of live grenades at a point somebody may be
        // standing near. Being blown up by the tool you asked for help from is
        // not a practice outcome.
        bool takesDamage = !state.God && !solving;

        if (pawn.TakesDamage != takesDamage)
        {
            pawn.TakesDamage = takesDamage;
        }
    }

    private static void SetMoveType(CCSPlayerPawn pawn, MoveType_t moveType)
    {
        pawn.MoveType = moveType;
        // m_MoveType alone is cosmetic; the engine reads m_nActualMoveType.
        pawn.ActualMoveType = moveType;
        pawn.MoveTypeUpdated();
    }

    private static bool HasWeapon(CCSPlayerPawn pawn, string designerName)
    {
        CPlayer_WeaponServices? weapons = pawn.WeaponServices;

        if (weapons == null)
        {
            return false;
        }

        foreach (CBasePlayerWeapon weapon in weapons.MyValidWeapons)
        {
            if (weapon.DesignerName == designerName)
            {
                return true;
            }
        }

        return false;
    }
}
