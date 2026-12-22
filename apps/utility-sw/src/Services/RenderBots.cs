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
    private enum Step
    {
        Idle,
        Joining,
        Settling,
        Flying,
        Reading,
        Ready,
    }

    private sealed class Placed
    {
        public int Bot;
        public Vec3 Spot;
        public float Yaw;
        public Vec3 Waits;
        public float Seconds;
    }

    private static readonly int JoinTicks = RenderDirectorUtility.Ticks(3f);
    private static readonly int SettleTicks = RenderDirectorUtility.Ticks(0.4f);
    private static readonly int FlightTicks = RenderDirectorUtility.Ticks(5f);
    private static readonly int ReadTicks = RenderDirectorUtility.Ticks(0.15f);
    private const int RespawnTicks = 16;
    private const float SettledWithin = 24f;
    private const float LabelRise = 26f;
    private const float OpeningShotHeight = 150f;

    private const string StandStill =
        "sv_cheats 1;bot_quota_mode normal;bot_join_after_player 0;bot_zombie 1;bot_stop 1;bot_freeze 1;"
        + "bot_chatter off;mp_limitteams 0;mp_autoteambalance 0";

    private readonly ISwiftlyCore _core;
    private readonly ILogger<RenderBots> _logger;
    private readonly PracticeReplay _replay;
    private readonly GrenadeEmitter _emitter;
    private readonly BotPlacing _placing;

    private readonly List<LineupBot> _spots = new();
    private readonly List<Placed> _placed = new();
    private readonly Dictionary<int, int> _respawned = new();
    private readonly List<CPointWorldText> _labels = new();

    private Step _step = Step.Idle;
    private int _tick;
    private LineupRecord? _lineup;
    private uint? _trial;
    private Vec3 _burst;
    private Vec3? _labelledFor;
    private bool _filming;

    public RenderBots(
        ISwiftlyCore core,
        ILogger<RenderBots> logger,
        PracticeReplay replay,
        GrenadeEmitter emitter,
        BotPlacing placing
    )
    {
        _core = core;
        _logger = logger;
        _replay = replay;
        _emitter = emitter;
        _placing = placing;
    }

    public bool Active => _step != Step.Idle;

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

        int people = _core.PlayerManager.GetAllPlayers().Count(other =>
            other != null && other.IsValid && !other.IsFakeClient
        );
        int room = _core.Engine.GlobalVars.MaxClients - people;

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

        List<LineupBot> tried = FlashSpots.Tried(_spots, room);

        _spots.Clear();
        _spots.AddRange(tried);

        if (_spots.Count == 0)
        {
            _logger.LogInformation("none of the {sent} flash spots has room for a bot", lineup.flash_spots.Count);
            return false;
        }

        string side = pawn.TeamNum == 3 ? "t" : "ct";

        _core.Engine.ExecuteCommand(StandStill);
        _placing.MakeRoomOn(side == "ct" ? Team.CT : Team.T, _spots.Count);
        _core.Engine.ExecuteCommand(string.Join(";", _spots.Select(_ => $"bot_add_{side}")));

        _lineup = lineup;
        Enter(Step.Joining);

        return true;
    }

    /// <summary>
    /// A tick of finding out who the flash blinds. True once it is known.
    /// </summary>
    public bool Rehearse(IPlayer player)
    {
        _tick++;

        switch (_step)
        {
            case Step.Joining:
                Join();
                break;
            case Step.Settling:
                if (_tick >= SettleTicks)
                {
                    Throw(player);
                }
                break;
            case Step.Flying:
                if (_tick >= FlightTicks)
                {
                    GiveUp("the trial throw never burst");
                }
                break;
            case Step.Reading:
                if (_tick >= ReadTicks)
                {
                    Settle();
                }
                break;
        }

        return _step is Step.Ready or Step.Idle;
    }

    private void Join()
    {
        List<IPlayer> standing = Bots().Where(bot => bot.IsAlive).ToList();

        foreach (IPlayer bot in Bots())
        {
            if (bot.IsAlive || bot.Controller.Team is not (Team.CT or Team.T))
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

        if (standing.Count < _spots.Count && _tick < JoinTicks)
        {
            return;
        }

        if (standing.Count == 0)
        {
            GiveUp("no bot joined");
            return;
        }

        foreach ((IPlayer bot, LineupBot spot) in standing.Zip(_spots))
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

        TakeTheirPlaces();
        _filming = false;
        Enter(Step.Settling);
    }

    private void Throw(IPlayer player)
    {
        // Pushed out of a wall, fallen off a ledge or gone.
        _placed.RemoveAll(placed =>
        {
            Vec3? feet = Feet(Find(placed.Bot));

            return feet == null || (feet.Value - placed.Spot).Length() > SettledWithin;
        });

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

        if (_trial == null)
        {
            GiveUp("the trial throw could not be made");
            return;
        }

        Enter(Step.Flying);
    }

    public void OnDetonated(uint entityIndex, Vec3 at)
    {
        if (_step != Step.Flying || _trial != entityIndex)
        {
            return;
        }

        _burst = at;
        Enter(Step.Reading);
    }

    // The blinding is announced before the burst is, so both steps listen.
    public void OnBlinded(IPlayer bot, float seconds)
    {
        Placed? placed = _placed.FirstOrDefault(placed => placed.Bot == bot.PlayerID);

        if (placed == null)
        {
            return;
        }

        if (_filming)
        {
            placed.Seconds = seconds;
            _core.Scheduler.NextTick(() => Label(placed));
            return;
        }

        if (_step is Step.Flying or Step.Reading)
        {
            placed.Seconds = MathF.Max(placed.Seconds, seconds);
        }

        // Still blind from the trial, the filmed one would add to it.
        CCSPlayerPawn? pawn = bot.PlayerPawn;

        if (pawn != null && pawn.IsValid)
        {
            pawn.FlashDuration = 0f;
        }
    }

    private void Settle()
    {
        List<FlashSpots.Blinded> readings = _placed
            .Select(placed => new FlashSpots.Blinded(placed.Bot, placed.Spot, placed.Seconds))
            .ToList();
        HashSet<int> kept = FlashSpots.Kept(readings).Select(reading => reading.Bot).ToHashSet();

        _logger.LogInformation(
            "flash bots: blinded for {seconds}, keeping {kept}",
            string.Join(" ", readings.Select(reading => FlashSpots.Label(reading.Seconds))),
            kept.Count
        );

        _placed.RemoveAll(placed => !kept.Contains(placed.Bot));

        if (_placed.Count == 0)
        {
            GiveUp("the flash blinds nobody");
            return;
        }

        foreach (IPlayer bot in Bots())
        {
            if (!kept.Contains(bot.PlayerID))
            {
                bot.Kick("not in this preview", ENetworkDisconnectionReason.NETWORK_DISCONNECT_KICKED);
            }
        }

        _core.Engine.ExecuteCommand($"bot_quota {kept.Count}");

        if (!Hide())
        {
            GiveUp("a bot would be seen waiting");
            return;
        }

        Enter(Step.Ready);
    }

    // Back where they spawned, unless that is in sight of the throw.
    private bool Hide()
    {
        Vec3 feet = _lineup!.release.feet_position;
        Vec3[] watching =
        {
            feet + new Vec3(0f, 0f, RenderDirectorUtility.StandingEyeHeight),
            feet + new Vec3(0f, 0f, OpeningShotHeight),
        };
        List<Vec3> places = _placed.Select(placed => placed.Waits).Concat(_spots.Select(FlashSpots.At)).ToList();
        var taken = new List<Vec3>();

        foreach (Placed placed in _placed)
        {
            int free = places.FindIndex(place =>
                taken.All(other => (other - place).Length() >= FlashSpots.Apart)
                && !watching.Any(eye =>
                    _replay.Sees(eye, place + new Vec3(0f, 0f, FlashSpots.HeadHeight))
                    || _replay.Sees(eye, place + new Vec3(0f, 0f, 8f))
                )
            );

            if (free < 0)
            {
                return false;
            }

            placed.Waits = places[free];
            taken.Add(places[free]);
            Stand(placed, placed.Waits);
        }

        return true;
    }

    public FlashSpots.View? FindView(Vec3 stance)
    {
        if (_step != Step.Ready)
        {
            return null;
        }

        FlashSpots.View? view = FlashSpots.Vantage(
            _placed.Select(placed => new FlashSpots.Blinded(placed.Bot, placed.Spot, placed.Seconds)).ToList(),
            _burst,
            stance,
            _replay.CameraHit,
            _replay.FloorUnder
        );

        if (view == null)
        {
            GiveUp("nowhere to film the bots from");
            return null;
        }

        _logger.LogInformation(
            "flash bots: {shown} of {kept} in the picture, burst {burst}, from {x},{y},{z}",
            view.Value.Shown,
            _placed.Count,
            view.Value.ShowsBurst ? "too" : "not",
            view.Value.Eye.x,
            view.Value.Eye.y,
            view.Value.Eye.z
        );

        return view;
    }

    public void TakeTheirPlaces()
    {
        foreach (Placed placed in _placed)
        {
            Stand(placed, placed.Spot);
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

    public void LabelFor(Vec3 eye)
    {
        _labelledFor = eye;
    }

    private void Label(Placed placed)
    {
        if (!_filming || _labelledFor == null || placed.Seconds < FlashSpots.ShortestBlind)
        {
            return;
        }

        try
        {
            CPointWorldText text = _core.EntitySystem.CreateEntityByDesignerName<CPointWorldText>("point_worldtext");

            if (!text.IsValid)
            {
                return;
            }

            Vec3 at = placed.Spot + new Vec3(0f, 0f, FlashSpots.HeadHeight + LabelRise);
            (float pitch, float yaw) = RenderDirectorUtility.LookAt(_labelledFor.Value, at);

            text.MessageText = FlashSpots.Label(placed.Seconds);
            text.FontName = "Arial Black";
            text.FontSize = 120f;
            text.WorldUnitsPerPx = 0.22f;
            text.Color = new Color(255, 255, 255, 255);
            text.Enabled = true;
            text.Fullbright = true;
            text.JustifyHorizontal = PointWorldTextJustifyHorizontal_t.POINT_WORLD_TEXT_JUSTIFY_HORIZONTAL_CENTER;
            text.JustifyVertical = PointWorldTextJustifyVertical_t.POINT_WORLD_TEXT_JUSTIFY_VERTICAL_BOTTOM;
            text.ReorientMode = PointWorldTextReorientMode_t.POINT_WORLD_TEXT_REORIENT_NONE;
            text.DispatchSpawn(PracticeReplay.MarkerKeys());

            // Text is laid along its own x and up its own y; this stands it up
            // square to the camera.
            text.Teleport(
                new Vector(at.x, at.y, at.z),
                new QAngle(0, yaw + 270f, 90f - pitch),
                new Vector(0, 0, 0)
            );

            _labels.Add(text);
        }
        catch (Exception error)
        {
            _logger.LogWarning(error, "unable to write how long a bot was blinded");
        }
    }

    public void Clear()
    {
        foreach (CPointWorldText label in _labels)
        {
            if (label.IsValid)
            {
                label.Despawn();
            }
        }

        _labels.Clear();
        _spots.Clear();
        _placed.Clear();
        _respawned.Clear();
        _lineup = null;
        _trial = null;
        _labelledFor = null;
        _filming = false;

        if (_step == Step.Idle)
        {
            return;
        }

        Enter(Step.Idle);
        _core.Engine.ExecuteCommand("bot_quota 0;bot_kick");
    }

    private void GiveUp(string why)
    {
        _logger.LogInformation("filming this flash without bots: {why}", why);
        Clear();
    }

    private void Enter(Step step)
    {
        _step = step;
        _tick = 0;
    }

    private IEnumerable<IPlayer> Bots()
    {
        return _core.PlayerManager.GetAllPlayers().Where(player =>
            player != null && player.IsValid && player.IsFakeClient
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
