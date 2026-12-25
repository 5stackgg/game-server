using FiveStack.Entities.Practice;
using FiveStack.Utilities;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.EntitySystem;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.ProtobufDefinitions;
using SwiftlyS2.Shared.SchemaDefinitions;

namespace UtilityPractice;

/// <summary>
/// The bots a flash preview shows being blinded. Before anything is filmed they
/// are stood where the other side tends to be, the lineup is thrown once, and
/// the game says who it caught. Those wait out of sight until the grenade is in
/// the air. Any trouble on the way ends in a preview without bots.
/// </summary>
public class RenderBots
{
    private sealed class Placed
    {
        public int Bot;
        public Vec3 Spot;
        public float Yaw;
        public Vec3 Waits;
        public float Seconds;
        public int BlindedAt;
        public CDynamicProp? Glow;
    }

    private const int RespawnTicks = 16;
    private const int StrayTicks = 16;
    private const int BenchTicks = 8;
    private const float UnderTheMap = -8000f;
    private const int PlacedAgain = 2;
    private const float SettledWithin = 24f;
    private const int GlowSteps = 24;
    private const float WhiteSeconds = 0.05f;
    private const float WhiteFadeSeconds = 0.45f;
    private const float FadeUnits = 512f;
    private const uint FadeIn = 0x0001;
    private const uint FadePurge = 0x0010;
    private const int GlowRange = 6000;
    private const float FollowedSeconds = 0.4f;

    public static readonly int WhiteAfterTicks = RenderDirectorUtility.Ticks(0.06f);

    private const string StandStill =
        "sv_cheats 1;bot_quota_mode normal;bot_join_after_player 0;bot_zombie 1;bot_stop 1;bot_freeze 1;"
        + "bot_chatter off;mp_limitteams 0;mp_autoteambalance 0";

    private readonly ISwiftlyCore _core;
    private readonly ILogger<RenderBots> _logger;
    private readonly PracticeReplay _replay;
    private readonly GrenadeEmitter _emitter;
    private readonly BotPlacing _placing;
    private readonly PracticeSystem _system;

    private readonly List<LineupBot> _spots = new();
    private readonly List<Placed> _placed = new();
    private readonly Dictionary<int, int> _respawned = new();
    private readonly HashSet<int> _leaving = new();
    private readonly Queue<Placed> _toStand = new();
    private readonly Queue<Placed> _toDress = new();
    private readonly List<CDynamicProp> _glows = new();

    private FlashRehearsal? _rehearsal;
    private Team _side;
    private int _tick;
    private int _roundWait;
    private int _nonePlaced;
    private LineupRecord? _lineup;
    private uint? _trial;
    private int _thrownAt;
    private int _flight;
    private Func<Vec3, Vec3, float, Vec3?> _hit;
    private FlashSpots.View? _view;
    private FlashSpots.View? _ground;
    private Vec3 _burst;
    private int _whiteAt;
    private IPlayer? _whiteFor;
    private bool _filming;
    private bool _failed;

    public RenderBots(
        ISwiftlyCore core,
        ILogger<RenderBots> logger,
        PracticeReplay replay,
        GrenadeEmitter emitter,
        BotPlacing placing,
        PracticeSystem system
    )
    {
        _core = core;
        _logger = logger;
        _replay = replay;
        _hit = replay.CameraHit;
        _emitter = emitter;
        _placing = placing;
        _system = system;
    }

    public bool Active => _rehearsal != null;

    // How many the film has to show. The pod films a flash again that shows none.
    public int Due { get; private set; }

    // Ticks from the throw to when the camera goes to the bots. The filmed
    // throw is the rehearsed one again, so it takes as long. With no time left
    // to follow the grenade properly, it goes as soon as the bots are stood.
    public int CutAt
    {
        get
        {
            int leaves = RenderDirectorUtility.Ticks(RenderDirectorUtility.DetachSeconds);
            int cut = _flight - RenderDirectorUtility.Ticks(FlashSpots.LeadSeconds);

            return cut - leaves >= RenderDirectorUtility.Ticks(FollowedSeconds)
                ? cut
                : leaves + (_placed.Count * 2) + 1;
        }
    }

    // False when this lineup is filmed without bots.
    public bool Start(IPlayer player, LineupRecord lineup)
    {
        Clear();

        CCSPlayerPawn? pawn = player.PlayerPawn;

        if (
            lineup.flash_spots.Count == 0
            || !RenderDirectorUtility.SameUtility("Flash", lineup.utility_type)
            || pawn == null
            || !pawn.IsValid
        )
        {
            return false;
        }

        int others = _core.PlayerManager.GetAllPlayers().Count(other =>
            other?.Controller is CCSPlayerController controller
            && controller.IsValid
            && (controller.IsHLTV || !other.IsFakeClient)
        );
        int room = FlashSpots.Room(_core.Engine.GlobalVars.MaxClients, others);

        foreach (LineupBot spot in lineup.flash_spots)
        {
            Vec3? feet = _replay.RoomToStand(FlashSpots.At(spot));

            if (feet != null)
            {
                _spots.Add(
                    new LineupBot { x = feet.Value.x, y = feet.Value.y, z = feet.Value.z, yaw = spot.yaw }
                );
            }
        }

        (List<LineupBot> tried, _hit) = FlashSpots.Tried(
            _spots,
            room,
            lineup.detonation_position,
            _replay.CameraHit,
            _replay.SightHit
        );

        _spots.Clear();
        _spots.AddRange(tried);

        if (_spots.Count == 0)
        {
            _logger.LogInformation("none of the {sent} flash spots has room for a bot and sees the burst", lineup.flash_spots.Count);
            return false;
        }

        _side = pawn.TeamNum == 3 ? Team.T : Team.CT;
        string side = _side == Team.T ? "t" : "ct";

        _core.Engine.ExecuteCommand($"{StandStill};bot_join_team {side}");
        _placing.MakeRoomOn(_side, _spots.Count);

        List<IPlayer> here = Bots().ToList();
        int missing = Math.Max(0, _spots.Count - here.Count);

        foreach (IPlayer bot in here.Take(_spots.Count))
        {
            Fetch(bot);
        }

        // The quota said outright: one more than are here, and the engine tops
        // the bots up itself, on whichever side it likes. One fewer, and it
        // kicks one a tick.
        _core.Engine.ExecuteCommand(
            string.Join(
                ";",
                Enumerable.Repeat($"bot_add_{side}", missing).Append($"bot_quota {here.Count + missing}")
            )
        );

        _lineup = lineup;
        _rehearsal = new FlashRehearsal(_spots.Count);

        return true;
    }

    /// <summary>
    /// A tick of finding out who the flash blinds. True once it is known, or
    /// given up on.
    /// </summary>
    public bool Rehearse(IPlayer player)
    {
        try
        {
            return NextStep(player);
        }
        catch (Exception error)
        {
            _logger.LogWarning(error, "the flash bots failed");
            GiveUp("the bots failed");

            return true;
        }
    }

    private bool NextStep(IPlayer player)
    {
        FlashRehearsal? rehearsal = _rehearsal;

        if (rehearsal == null)
        {
            return true;
        }

        if (rehearsal.Step == eRehearsalStep.Joining)
        {
            StandUp();
        }

        switch (rehearsal.Next(Standing().Count))
        {
            case eRehearsalAct.Place:
                Place();
                break;
            case eRehearsalAct.Throw:
                Throw(player);
                break;
            case eRehearsalAct.Read:
                Settle();
                break;
            case eRehearsalAct.GiveUp:
                GiveUp(rehearsal.Why);
                break;
        }

        return rehearsal.Over || _rehearsal == null;
    }

    public void OnRoundStarted()
    {
        if (_rehearsal == null)
        {
            return;
        }

        _logger.LogInformation("a round started under the flash bots ({step})", _rehearsal.Step);

        if (!_rehearsal.Over)
        {
            StartOver();
            return;
        }

        _roundWait = FlashRehearsal.RoundTicks;
    }

    private void StartOver()
    {
        _rehearsal!.RoundStarted();
        _placed.Clear();
        _respawned.Clear();
        _trial = null;
    }

    /// <summary>
    /// Every tick of the take. One bot stood or dressed in each, so
    /// no frame of the film waits for all of them.
    /// </summary>
    public void Tick()
    {
        if (_rehearsal == null)
        {
            return;
        }

        _tick++;

        try
        {
            LookAfterThem();
        }
        catch (Exception error)
        {
            if (!_failed)
            {
                _logger.LogWarning(error, "the flash bots failed");
            }

            _failed = true;

            if (!_rehearsal.Over)
            {
                GiveUp("the bots failed");
            }
        }
    }

    private void LookAfterThem()
    {
        if (_tick % StrayTicks == 0)
        {
            BenchStrays();
        }

        if (_roundWait > 0 && --_roundWait == 0)
        {
            StandUp();

            foreach (Placed placed in _placed)
            {
                _toStand.Enqueue(placed);
                _toDress.Enqueue(placed);
            }
        }

        if (_toStand.TryDequeue(out Placed? next))
        {
            Stand(next, _filming ? next.Spot : next.Waits);
        }
        else if (_toDress.TryDequeue(out Placed? bare))
        {
            Dress(bare);
        }

        if (_whiteFor != null && _tick >= _whiteAt)
        {
            WhiteOut(_whiteFor);
            _whiteFor = null;
        }

        if (_tick % (RenderDirectorUtility.TickRate / GlowSteps) == 0)
        {
            FadeGlows();
        }
    }

    // The engine adds bots of its own when it thinks a side is short.
    private void BenchStrays()
    {
        bool ready = _rehearsal!.Step == eRehearsalStep.Ready;

        foreach (IPlayer bot in Bots().Where(bot => bot.Controller.Team is Team.CT or Team.T).ToList())
        {
            if (
                _leaving.Contains(bot.PlayerID)
                || (bot.Controller.Team == _side && (!ready || _placed.Any(placed => placed.Bot == bot.PlayerID)))
            )
            {
                continue;
            }

            _logger.LogInformation("a bot nobody asked for is on {team}; benching it", bot.Controller.Team);
            Bench(bot);
        }
    }

    // To the spectators, not kicked: after a take that kicked its bots, the
    // engine kicks every bot of the next one. Changing team kills them, so they
    // go under the map first, where the film neither sees nor hears it.
    private void Bench(IPlayer bot)
    {
        int id = bot.PlayerID;

        if (bot.Controller.Team is not (Team.CT or Team.T) || !_leaving.Add(id))
        {
            return;
        }

        if (bot.IsAlive && Feet(bot) is Vec3 at)
        {
            bot.Teleport(new Vector(at.x, at.y, UnderTheMap), null, new Vector(0, 0, 0));
        }

        _core.Scheduler.Delay(
            BenchTicks,
            () =>
            {
                if (!_leaving.Remove(id))
                {
                    return;
                }

                Bots().FirstOrDefault(other => other.PlayerID == id)?.ChangeTeam(Team.Spectator);
            }
        );
    }

    private void Fetch(IPlayer bot)
    {
        _leaving.Remove(bot.PlayerID);
        _respawned[bot.PlayerID] = _tick;

        if (bot.Controller.Team != _side)
        {
            bot.ChangeTeam(_side);
            return;
        }

        bot.Respawn();
    }

    private List<IPlayer> Standing()
    {
        return Bots().Where(bot => bot.IsAlive && bot.Controller.Team == _side).ToList();
    }

    private void StandUp()
    {
        foreach (IPlayer bot in Bots())
        {
            if (bot.IsAlive || bot.Controller.Team != _side)
            {
                continue;
            }

            // Asked again too soon, a respawn starts over.
            if (!_respawned.TryGetValue(bot.PlayerID, out int at) || _tick - at >= RespawnTicks)
            {
                _respawned[bot.PlayerID] = _tick;
                bot.Respawn();
            }
        }
    }

    private void Place()
    {
        _placed.Clear();

        foreach ((IPlayer bot, LineupBot spot) in Standing().Zip(_spots))
        {
            _placed.Add(
                new Placed
                {
                    Bot = bot.PlayerID,
                    Spot = FlashSpots.At(spot),
                    Yaw = spot.yaw,
                    Waits = Feet(bot) ?? FlashSpots.At(spot),
                }
            );
        }

        foreach (Placed placed in _placed)
        {
            Stand(placed, placed.Spot);
        }
    }

    private void Throw(IPlayer player)
    {
        // Pushed out of a wall, fallen off a ledge or gone.
        _placed.RemoveAll(placed =>
        {
            Vec3? feet = Feet(Find(placed.Bot));

            return feet == null || (feet.Value - placed.Spot).Length() > SettledWithin;
        });

        if (_placed.Count == 0 && _nonePlaced++ < PlacedAgain)
        {
            _logger.LogInformation("no flash bot stayed where it was put; placing them again");
            StartOver();
            return;
        }

        if (_placed.Count == 0)
        {
            GiveUp("no bot stayed where it was put");
            return;
        }

        _trial = _emitter.Emit(
            "Flash",
            new LaunchSeed { position = _lineup!.initial_position, velocity = _lineup.initial_velocity },
            player
        );

        _thrownAt = _tick;

        if (_trial == null)
        {
            GiveUp("the trial throw could not be made");
        }
    }

    public void OnDetonated(uint entityIndex, Vec3 at)
    {
        if (_rehearsal?.Step != eRehearsalStep.Flying || _trial != entityIndex)
        {
            return;
        }

        _burst = at;
        _flight = _tick - _thrownAt;
        _rehearsal.Burst();
    }

    // The blinding is announced before the burst is, so both steps listen.
    // Answers with where to write how long, for one the film shows.
    public (float x, float y)? OnBlinded(IPlayer bot, float seconds)
    {
        Placed? placed = _placed.FirstOrDefault(placed => placed.Bot == bot.PlayerID);

        if (placed == null)
        {
            return null;
        }

        if (_filming)
        {
            placed.Seconds = seconds;
            placed.BlindedAt = _tick;
            Light(placed);

            return _view == null || seconds < FlashSpots.ShortestBlind
                ? null
                : FlashSpots.OnScreen(_view.Value, placed.Spot + new Vec3(0f, 0f, FlashSpots.BodyHeight));
        }

        if (_rehearsal?.Step is eRehearsalStep.Flying or eRehearsalStep.Reading)
        {
            placed.Seconds = MathF.Max(placed.Seconds, seconds);
        }

        // Still blind from the trial, the filmed one would add to it.
        CCSPlayerPawn? pawn = bot.PlayerPawn;

        if (pawn != null && pawn.IsValid)
        {
            pawn.FlashDuration = 0f;
        }

        return null;
    }

    private void Settle()
    {
        // Gone since they were placed: what was read of them says nothing.
        int gone = _placed.RemoveAll(placed => Find(placed.Bot) == null);

        if (gone > 0)
        {
            _logger.LogInformation("{gone} flash bots left during the trial throw, {here} are still here", gone, _placed.Count);
        }

        List<FlashSpots.Blinded> readings = _placed
            .Select(placed => new FlashSpots.Blinded(placed.Bot, placed.Spot, placed.Yaw, placed.Seconds))
            .ToList();

        _view = FlashSpots.Vantage(readings, _burst, _hit, _replay.SightHit, _replay.FloorUnder);

        HashSet<int> kept = (_view?.Bots ?? []).Select(bot => bot.Bot).ToHashSet();

        string shown = _view == null
            ? "nobody can be shown"
            : $"showing {kept.Count} from {_view.Value.Eye.x:0},{_view.Value.Eye.y:0},{_view.Value.Eye.z:0}, "
                + $"burst {(_view.Value.ShowsBurst ? "in" : "out of")} the picture";

        _logger.LogInformation(
            "flash bots blinded for {seconds}; {shown}",
            string.Join(" ", readings.Select(reading => FlashSpots.Label(reading.Seconds))),
            shown
        );

        _placed.RemoveAll(placed => !kept.Contains(placed.Bot));

        if (_placed.Count == 0)
        {
            GiveUp("nobody it blinds for long can be shown", missed: gone > 0);
            return;
        }

        foreach (IPlayer bot in Bots().Where(bot => !kept.Contains(bot.PlayerID)).ToList())
        {
            Bench(bot);
        }

        if (!Hide())
        {
            GiveUp("there is nowhere for a bot to wait unseen", missed: false);
            return;
        }

        Due = _placed.Count;

        foreach (Placed placed in _placed)
        {
            _toDress.Enqueue(placed);
        }
    }

    // At a spawn of either side the film does not see before the throw, or else
    // on a flash spot. Only those left without a place are left out, the
    // shortest blinded first.
    private bool Hide()
    {
        Vec3 stance = _lineup!.release.feet_position;
        List<Vec3> walked = FlashSpots.Walked(stance, _lineup.approach);
        List<Vec3> watching = FlashSpots.Watching(walked, _lineup.release.yaw, _replay.CameraClear);
        IEnumerable<Vec3> places = _placed
            .Select(placed => placed.Waits)
            .Concat(_system.SpawnPoints(int.MaxValue).Select(spawn => spawn.feet_position))
            .OrderByDescending(place => (place - walked[0]).Length())
            .Concat(_spots.Select(FlashSpots.At));
        List<Vec3> unseen = FlashSpots.WaitingPlaces(places, _placed.Count, walked, watching, _replay.InSight);
        List<Placed> longestFirst = _placed.OrderByDescending(placed => placed.Seconds).ToList();

        foreach ((Placed placed, Vec3 place) in longestFirst.Zip(unseen))
        {
            placed.Waits = place;
            Stand(placed, place);
        }

        foreach (Placed placed in longestFirst.Skip(unseen.Count))
        {
            _logger.LogInformation("a flash bot has nowhere to wait unseen; leaving it out");
            _placed.Remove(placed);

            if (Find(placed.Bot) is IPlayer bot)
            {
                Bench(bot);
            }
        }

        return _placed.Count > 0;
    }

    public FlashSpots.View? FindView()
    {
        return _rehearsal?.Step == eRehearsalStep.Ready ? _view : _ground;
    }

    public void TakeTheirPlaces()
    {
        foreach (Placed placed in _placed)
        {
            _toStand.Enqueue(placed);
        }

        _filming = true;
    }

    private void Stand(Placed placed, Vec3 at)
    {
        IPlayer? bot = Find(placed.Bot);
        CCSPlayerPawn? pawn = bot?.PlayerPawn;

        if (bot == null || pawn == null || !pawn.IsValid)
        {
            return;
        }

        bot.Teleport(new Vector(at.x, at.y, at.z + 1f), new QAngle(0, placed.Yaw, 0), new Vector(0, 0, 0));
        _placing.Unblock(pawn);
    }

    // A flash shows for a few frames before anybody it catches goes blind, and
    // so it does here: the burst first, then white. Clear again well before the
    // landing still is taken.
    public void Burst(IPlayer player)
    {
        _whiteFor = player;
        _whiteAt = _tick + WhiteAfterTicks;
    }

    private void WhiteOut(IPlayer player)
    {
        try
        {
            using var fade = _core.NetMessage.Create<CUserMessageFade>();

            fade.Duration = (uint)(WhiteFadeSeconds * FadeUnits);
            fade.HoldTime = (uint)(WhiteSeconds * FadeUnits);
            fade.Flags = FadeIn | FadePurge;
            fade.Color = 0xFFFFFFFF;
            fade.SendToPlayer(player.PlayerID);
        }
        catch (Exception error)
        {
            _logger.LogWarning(error, "unable to white the picture out");
        }
    }

    // A player's own model shows no glow. A copy of it that follows theirs
    // does, through a second one: glowing hides the one that is followed. Both
    // are made while nothing is filmed, and only lit once it is blind.
    private void Dress(Placed placed)
    {
        CCSPlayerPawn? pawn = Find(placed.Bot)?.PlayerPawn;

        if (pawn == null || !pawn.IsValid)
        {
            return;
        }

        try
        {
            string? model = pawn.CBodyComponent?.SceneNode?.GetSkeletonInstance().ModelState.ModelName;

            if (string.IsNullOrEmpty(model))
            {
                return;
            }

            CDynamicProp? relay = Copy(model, pawn);
            CDynamicProp? glow = relay == null ? null : Copy(model, relay);

            if (relay == null || glow == null)
            {
                return;
            }

            relay.RenderMode = RenderMode_t.kRenderNone;
            relay.RenderModeUpdated();
            glow.Render = new Color(1, 1, 1, 1);
            glow.RenderUpdated();
            glow.Glow.GlowRange = GlowRange;
            glow.Glow.GlowRangeMin = 0;
            glow.Glow.GlowTeam = -1;
            glow.Glow.EligibleForScreenHighlight = true;
            placed.Glow = glow;
        }
        catch (Exception error)
        {
            _logger.LogWarning(error, "unable to make the glow of a bot");
        }
    }

    private static void Light(Placed placed)
    {
        if (placed.Glow == null || !placed.Glow.IsValid || placed.Seconds < FlashSpots.ShortestBlind)
        {
            return;
        }

        Shine(placed.Glow, 3, 1f);
    }

    // Field by field: the engine cannot send the glow as a whole, and says so
    // at length in the middle of the take.
    private static void Shine(CDynamicProp glow, int type, float strength)
    {
        glow.Glow.GlowType = type;
        glow.Glow.GlowTypeUpdated();
        glow.Glow.GlowColorOverride = new Color(255, 255, 255, (int)(255f * strength));
        glow.Glow.GlowColorOverrideUpdated();
    }

    private CDynamicProp? Copy(string model, CEntityInstance of)
    {
        CDynamicProp prop = _core.EntitySystem.CreateEntityByDesignerName<CDynamicProp>("prop_dynamic");

        if (!prop.IsValid)
        {
            return null;
        }

        var keys = PracticeReplay.MarkerKeys();

        keys.SetString("model", model);
        keys.SetString("solid", "0");
        keys.SetString("spawnflags", "256");
        prop.DispatchSpawn(keys);
        prop.AcceptInput("FollowEntity", "!activator", of, prop, 0);
        _glows.Add(prop);

        return prop;
    }

    private void FadeGlows()
    {
        foreach (Placed placed in _placed)
        {
            if (!_filming || placed.BlindedAt == 0 || placed.Glow == null || !placed.Glow.IsValid)
            {
                continue;
            }

            float since = (_tick - placed.BlindedAt) / (float)RenderDirectorUtility.TickRate;
            float left = FlashSpots.Glow(placed.Seconds, since);

            if (left <= 0f)
            {
                Shine(placed.Glow, 0, 0f);
                placed.Glow = null;
                continue;
            }

            Shine(placed.Glow, 3, left);
        }
    }

    public void Clear()
    {
        foreach (CDynamicProp glow in _glows)
        {
            if (glow.IsValid)
            {
                glow.Despawn();
            }
        }

        _glows.Clear();
        _view = null;
        _ground = null;
        _flight = 0;
        _spots.Clear();
        _placed.Clear();
        _respawned.Clear();
        _toStand.Clear();
        _toDress.Clear();
        _tick = 0;
        _roundWait = 0;
        _nonePlaced = 0;
        _lineup = null;
        _trial = null;
        _whiteFor = null;
        _filming = false;
        _failed = false;
        Due = 0;

        if (_rehearsal == null)
        {
            return;
        }

        _rehearsal = null;

        foreach (IPlayer bot in Bots().ToList())
        {
            Bench(bot);
        }
    }

    // Before the level changes, a tick with no bot added in it.
    public void SendAway()
    {
        Clear();
        _leaving.Clear();
        _core.Engine.ExecuteCommand("bot_quota 0;bot_kick;bot_join_team any");
    }

    // Missed: there was somebody to show, and it went wrong.
    private void GiveUp(string why, bool missed = true)
    {
        int due = missed ? _spots.Count : 0;
        int flight = _flight;
        FlashSpots.View? ground = FlashSpots.Ground(
            _spots,
            _lineup!.detonation_position,
            _hit,
            _replay.SightHit,
            _replay.FloorUnder
        );

        _logger.LogInformation("filming this flash without bots: {why}", why);
        Clear();
        Due = due;
        _flight = flight;

        // How long it flies is only known from the trial throw.
        _ground = flight > 0 ? ground : ground is FlashSpots.View view ? view with { ShowsBurst = false } : null;
    }

    private IEnumerable<IPlayer> Bots()
    {
        return _core.PlayerManager.GetAllPlayers().Where(player =>
            player != null && player.IsValid && player.IsFakeClient && !player.Controller.IsHLTV
        );
    }

    private IPlayer? Find(int bot)
    {
        return Bots().FirstOrDefault(player => player.PlayerID == bot && player.IsAlive);
    }

    private static Vec3? Feet(IPlayer? bot)
    {
        return bot?.PlayerPawn is CCSPlayerPawn pawn && pawn.IsValid && pawn.AbsOrigin is Vector at
            ? new Vec3(at.X, at.Y, at.Z)
            : null;
    }
}
