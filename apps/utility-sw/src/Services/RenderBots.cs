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
    private const int PlacedAgain = 2;
    private const float SettledWithin = 24f;
    private const float OpeningShotHeight = 150f;
    private const int GlowSteps = 24;
    private const float WhiteSeconds = 0.08f;
    private const float WhiteFadeSeconds = 0.45f;
    private const float FadeUnits = 512f;
    private const uint FadeIn = 0x0001;
    private const uint FadePurge = 0x0010;
    private const int GlowRange = 6000;
    private const int LayersPerTick = 6;
    private const float LabelFontSize = 120f;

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
    private readonly Queue<Placed> _toStand = new();
    private readonly Queue<Placed> _toLabel = new();
    private readonly Queue<Action> _layers = new();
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
    private FlashSpots.View? _view;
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

    public bool Active => _rehearsal != null;

    // Ticks from the throw to when the camera goes to the bots. The filmed
    // throw is the rehearsed one again, so it takes as long.
    public int CutAt => _flight - RenderDirectorUtility.Ticks(FlashSpots.LeadSeconds);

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

        _side = pawn.TeamNum == 3 ? Team.T : Team.CT;
        string side = _side == Team.T ? "t" : "ct";

        _core.Engine.ExecuteCommand($"{StandStill};bot_join_team {side}");
        _placing.MakeRoomOn(_side, _spots.Count);

        // The quota said outright: one more than were added, and the engine
        // tops the bots up itself, on whichever side it likes.
        _core.Engine.ExecuteCommand(
            string.Join(";", _spots.Select(_ => $"bot_add_{side}").Append($"bot_quota {_spots.Count}"))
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
    /// Every tick of the take. One bot stood or one label written in each, so
    /// no frame of the film waits for all of them.
    /// </summary>
    public void Tick()
    {
        if (_rehearsal == null)
        {
            return;
        }

        _tick++;

        if (_tick % StrayTicks == 0)
        {
            KickStrays();
        }

        if (_roundWait > 0 && --_roundWait == 0)
        {
            StandUp();

            foreach (Placed placed in _placed)
            {
                _toStand.Enqueue(placed);
            }
        }

        if (_toStand.TryDequeue(out Placed? next))
        {
            Stand(next, _filming ? next.Spot : next.Waits);
        }
        else if (_layers.Count > 0)
        {
            for (int layer = 0; layer < LayersPerTick && _layers.TryDequeue(out Action? write); layer++)
            {
                write();
            }
        }
        else if (_labelledFor != null && _toLabel.TryDequeue(out Placed? blinded))
        {
            Light(blinded);
            Label(blinded);
        }

        if (_tick % (RenderDirectorUtility.TickRate / GlowSteps) == 0)
        {
            FadeGlows();
        }
    }

    // The engine adds bots of its own when it thinks a side is short.
    private void KickStrays()
    {
        bool ready = _rehearsal!.Step == eRehearsalStep.Ready;

        foreach (IPlayer bot in Bots().Where(bot => bot.Controller.Team is Team.CT or Team.T).ToList())
        {
            if (bot.Controller.Team == _side && (!ready || _placed.Any(placed => placed.Bot == bot.PlayerID)))
            {
                continue;
            }

            _logger.LogInformation("a bot nobody asked for joined {team}; kicking it", bot.Controller.Team);
            Kick(bot);
        }
    }

    private static void Kick(IPlayer bot)
    {
        bot.Kick("not in this preview", ENetworkDisconnectionReason.NETWORK_DISCONNECT_KICKED);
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
            placed.BlindedAt = _tick;
            _toLabel.Enqueue(placed);
            return;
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
    }

    private void Settle()
    {
        List<FlashSpots.Blinded> readings = _placed
            .Select(placed => new FlashSpots.Blinded(placed.Bot, placed.Spot, placed.Yaw, placed.Seconds))
            .ToList();

        _view = FlashSpots.Vantage(readings, _burst, _replay.CameraHit, _replay.FloorUnder);

        HashSet<int> kept = (_view?.Bots ?? []).Select(bot => bot.Bot).ToHashSet();

        _logger.LogInformation(
            "flash bots: blinded for {seconds}, filming {kept}, burst {burst} after {flight} ticks, from {eye}",
            string.Join(" ", readings.Select(reading => FlashSpots.Label(reading.Seconds))),
            kept.Count,
            _view?.ShowsBurst == true ? "in the picture" : "not in the picture",
            _flight,
            _view == null ? "nowhere" : $"{_view.Value.Eye.x:0},{_view.Value.Eye.y:0},{_view.Value.Eye.z:0}"
        );

        _placed.RemoveAll(placed => !kept.Contains(placed.Bot));

        if (_placed.Count == 0)
        {
            GiveUp("nobody it blinds for long can be shown");
            return;
        }

        foreach (IPlayer bot in Bots())
        {
            if (!kept.Contains(bot.PlayerID))
            {
                Kick(bot);
            }
        }

        _core.Engine.ExecuteCommand($"bot_quota {kept.Count}");

        if (!Hide())
        {
            GiveUp("a bot would be seen waiting");
        }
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

    public FlashSpots.View? FindView()
    {
        return _rehearsal?.Step == eRehearsalStep.Ready ? _view : null;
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

    // The camera is stood beside somebody being blinded, so it is too, for a
    // moment. Clear again well before the landing still is taken.
    public void WhiteOut(IPlayer player)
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

    public void LabelFor(Vec3 eye)
    {
        _labelledFor = eye;
    }

    // One text is a thin line on whatever wall is behind it. Several, a little
    // apart, are bold, and dark ones behind them are an edge.
    private void Label(Placed placed)
    {
        if (!_filming || _labelledFor == null || placed.Seconds < FlashSpots.ShortestBlind)
        {
            return;
        }

        Vec3 eye = _labelledFor.Value;
        float height = FlashSpots.LabelHeight(eye, placed.Spot);
        Vec3 at = placed.Spot + new Vec3(0f, 0f, FlashSpots.HeadHeight + FlashSpots.LabelRise);
        (float pitch, float yaw) = RenderDirectorUtility.LookAt(eye, at);
        Vec3 right = RenderDirectorUtility.Forward(0f, yaw - 90f);
        Vec3 up = RenderDirectorUtility.Forward(pitch - 90f, yaw);
        Vec3 behind = RenderDirectorUtility.Forward(pitch, yaw);
        string words = FlashSpots.Label(placed.Seconds);

        void Layer(float across, float rise, float back, Color color)
        {
            Vec3 layer = at + (right * (across * height)) + (up * (rise * height)) + (behind * back);

            _layers.Enqueue(() => Write(words, layer, pitch, yaw, height, color));
        }

        for (int turn = 0; turn < 360; turn += 45)
        {
            (float sin, float cos) = MathF.SinCos(turn * MathF.PI / 180f);

            Layer(cos * 0.09f, sin * 0.09f, 1.5f, new Color(10, 10, 10, 255));
        }

        foreach ((float across, float rise) in new[] { (-0.03f, -0.03f), (0.03f, -0.03f), (-0.03f, 0.03f), (0.03f, 0.03f) })
        {
            Layer(across, rise, 0f, new Color(255, 255, 255, 255));
        }
    }

    private void Write(string words, Vec3 at, float pitch, float yaw, float height, Color color)
    {
        try
        {
            CPointWorldText text = _core.EntitySystem.CreateEntityByDesignerName<CPointWorldText>("point_worldtext");

            if (!text.IsValid)
            {
                return;
            }

            text.MessageText = words;
            text.FontName = "Arial Black";
            text.FontSize = LabelFontSize;
            text.WorldUnitsPerPx = height / LabelFontSize;
            text.Color = color;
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

    // A player's own model shows no glow. A copy of it that follows theirs
    // does, through a second one: glowing hides the one that is followed.
    private void Light(Placed placed)
    {
        CCSPlayerPawn? pawn = Find(placed.Bot)?.PlayerPawn;

        if (!_filming || placed.Seconds < FlashSpots.ShortestBlind || pawn == null || !pawn.IsValid)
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
            glow.Glow.GlowType = 3;
            glow.Glow.GlowColorOverride = new Color(255, 255, 255, 255);
            glow.Glow.GlowRange = GlowRange;
            glow.Glow.GlowRangeMin = 0;
            glow.Glow.GlowTeam = -1;
            glow.Glow.EligibleForScreenHighlight = true;
            glow.Glow.Glowing = true;
            placed.Glow = glow;
        }
        catch (Exception error)
        {
            _logger.LogWarning(error, "unable to light up a blinded bot");
        }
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
            if (placed.Glow == null || !placed.Glow.IsValid)
            {
                continue;
            }

            float since = (_tick - placed.BlindedAt) / (float)RenderDirectorUtility.TickRate;
            float left = FlashSpots.Glow(placed.Seconds, since);

            if (left <= 0f)
            {
                placed.Glow.Glow.Glowing = false;
                placed.Glow.Glow.GlowType = 0;
                placed.Glow.GlowUpdated();
                placed.Glow = null;
                continue;
            }

            placed.Glow.Glow.GlowColorOverride = new Color(255, 255, 255, (int)(255f * left));
            placed.Glow.GlowUpdated();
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

        foreach (CDynamicProp glow in _glows)
        {
            if (glow.IsValid)
            {
                glow.Despawn();
            }
        }

        _labels.Clear();
        _layers.Clear();
        _glows.Clear();
        _view = null;
        _flight = 0;
        _spots.Clear();
        _placed.Clear();
        _respawned.Clear();
        _toStand.Clear();
        _toLabel.Clear();
        _tick = 0;
        _roundWait = 0;
        _nonePlaced = 0;
        _lineup = null;
        _trial = null;
        _labelledFor = null;
        _filming = false;

        if (_rehearsal == null)
        {
            return;
        }

        _rehearsal = null;
        _core.Engine.ExecuteCommand("bot_quota 0;bot_kick;bot_join_team any");
    }

    private void GiveUp(string why)
    {
        _logger.LogInformation("filming this flash without bots: {why}", why);
        Clear();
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
