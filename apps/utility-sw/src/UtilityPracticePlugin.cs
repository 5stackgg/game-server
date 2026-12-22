using System.Reflection;
using System.Runtime.CompilerServices;
using FiveStack.Entities.Practice;
using FiveStack.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.Plugins;
using static SwiftlyS2.Shared.Helper;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;

namespace UtilityPractice;

// Standalone plugin, installed through the 5stack game-plugin registry and
// bound to the utility-practice game mode. It is only ever loaded on a practice
// server, so nothing here checks whether practice is "enabled" -- being loaded
// at all is the gate.
[PluginMetadata(
    Id = "UtilityPractice",
    Version = "__RELEASE_VERSION__",
    Name = "utility-practice",
    Author = "5Stack.gg",
    Description = "Records grenade lineups in game and replays saved lineups back to the thrower"
)]
public partial class UtilityPracticePlugin : BasePlugin
{
    private ILogger<UtilityPracticePlugin> _logger = null!;
    private IServiceProvider _serviceProvider = null!;
    private UtilityConfig _config = null!;
    private UtilityApiClient _api = null!;
    private PracticeSession _session = null!;
    private PracticeRecorder _recorder = null!;
    private PracticeLibrary _library = null!;
    private PracticeReplay _replay = null!;
    private PracticeSystem _system = null!;
    private PracticeScore _score = null!;
    private PracticeRelay _relay = null!;
    private PracticePlaybook _playbook = null!;
    private PracticeDrill _drill = null!;
    private MapCalloutsReporter _callouts = null!;
    private PracticeSolver _solver = null!;
    private PracticeDiscovery _discovery = null!;
    private RenderDirector _director = null!;
    private SmokeVoxelRecorder _voxels = null!;

    private CancellationTokenSource? _secondTimer;
    private CancellationTokenSource? _refillTimer;

    private EventDelegates.OnTick? _tickHandler;
    private EventDelegates.OnEntityCreated? _entityCreatedHandler;
    private EventDelegates.OnEntitySpawned? _entitySpawnedHandler;
    private readonly HashSet<ulong> _welcomed = new();

    // A load waiting for the far side of a changelevel. Deliberately a plain
    // field: the plugin instance survives a map change, which is the only
    // reason this works at all.
    private PracticeMapChangePending? _pendingMapLoad;

    // What the drain knows about one player's library. The map is held rather
    // than cleared on a change, so a fetch that lands on the wrong side of a
    // changelevel does not count as done.
    private sealed class LibraryLoad
    {
        public string? LoadedFor;

        public DateTime? FetchingSince;

        // A panel that cannot be reached stays unreachable for minutes, so the
        // drain widens the gap between attempts rather than asking every second
        // for the life of the server.
        public int Failures;
        public DateTime? RetryAt;

        // A refresh the panel pushed while a fetch was already out. That fetch
        // predates whatever was edited on the website, so its answer is stale
        // by definition and the ask is re-issued rather than dropped.
        public bool Requeue;
    }

    private readonly Dictionary<ulong, LibraryLoad> _libraryLoads = new();
    private EventDelegates.OnMapLoad? _mapLoadHandler;
    private EventDelegates.OnClientDisconnected? _disconnectHandler;
    private EventDelegates.OnPrecacheResource? _precacheHandler;
    private EventDelegates.OnClientSteamAuthorize? _authorizeHandler;
    private EventDelegates.OnClientPutInServer? _putInServerHandler;
    private EventDelegates.OnSteamAPIActivated? _steamActivatedHandler;
    private EventDelegates.OnCustomHudClicked? _hudClickHandler;

    public UtilityPracticePlugin(ISwiftlyCore core)
        : base(core) { }

    public string ModuleVersion =>
        typeof(UtilityPracticePlugin).GetCustomAttribute<PluginMetadata>()?.Version ?? "unknown";

    public override void Load(bool hotReload)
    {
        ServiceCollection services = new();
        services
            .AddSwiftly(Core)
            .AddSingleton<UtilityConfig>()
            .AddSingleton<UtilityApiClient>()
            .AddSingleton<PracticeSession>()
            .AddSingleton<PracticeRecorder>()
            .AddSingleton<PracticeLibrary>()
            .AddSingleton<PracticeReplay>()
            .AddSingleton<PracticeSystem>()
            .AddSingleton<PracticeScore>()
            .AddSingleton<PracticeRelay>()
            .AddSingleton<PracticePlaybook>()
            .AddSingleton<PracticeDrill>()
            .AddSingleton<GrenadeEmitter>()
            .AddSingleton<PracticeSolver>()
            .AddSingleton<PracticeDiscovery>()
            .AddSingleton<RenderDirector>()
            .AddSingleton<SmokeVoxelRecorder>()
            .AddSingleton<HudKit>()
            .AddSingleton<HudPrompt>()
            .AddSingleton<MapCalloutsReporter>();

        _serviceProvider = services.BuildServiceProvider();
        _logger = _serviceProvider.GetRequiredService<ILogger<UtilityPracticePlugin>>();
        _config = _serviceProvider.GetRequiredService<UtilityConfig>();
        _api = _serviceProvider.GetRequiredService<UtilityApiClient>();
        _session = _serviceProvider.GetRequiredService<PracticeSession>();
        _recorder = _serviceProvider.GetRequiredService<PracticeRecorder>();
        _library = _serviceProvider.GetRequiredService<PracticeLibrary>();
        _replay = _serviceProvider.GetRequiredService<PracticeReplay>();
        _system = _serviceProvider.GetRequiredService<PracticeSystem>();
        _score = _serviceProvider.GetRequiredService<PracticeScore>();
        _relay = _serviceProvider.GetRequiredService<PracticeRelay>();
        _playbook = _serviceProvider.GetRequiredService<PracticePlaybook>();
        _drill = _serviceProvider.GetRequiredService<PracticeDrill>();
        _callouts = _serviceProvider.GetRequiredService<MapCalloutsReporter>();
        _solver = _serviceProvider.GetRequiredService<PracticeSolver>();
        _discovery = _serviceProvider.GetRequiredService<PracticeDiscovery>();
        _director = _serviceProvider.GetRequiredService<RenderDirector>();
        _voxels = _serviceProvider.GetRequiredService<SmokeVoxelRecorder>();
        _hud = ResolveHud();
        _prompt = _serviceProvider.GetRequiredService<HudPrompt>();
        _prompt.Start();

        // addons/swiftlys2/configs is two levels up from
        // addons/swiftlys2/plugins/UtilityPractice.
        //
        // Core.PluginPath rather than Assembly.Location: plugins are loaded from
        // bytes so hot reload can replace the file on disk, which leaves Location
        // empty and resolves both of these against the server's working
        // directory instead. Env vars were masking it here.
        string pluginDirectory = Core.PluginPath;
        _config.Load(Path.Join(pluginDirectory, "../../configs"), pluginDirectory);

        _replay.IsSolo = _system.IsSolo;
        _replay.AnnouncesLoad = steamId => !UseHud(steamId);
        _replay.Shown = Shown;
        // A solve rains live HE and molotovs on a map people are standing in.
        _system.SolveRunning = () => _solver.IsBusy || _discovery.IsBusy;
        _session.Refreshed += OnSessionRefreshed;
        _recorder.Thrown += _system.OnThrown;
        _recorder.Finalized += _score.OnFinalized;
        _recorder.Thrown += _drill.OnThrown;

        // The flight, in the colour that throw was promised. The engine's own
        // practice trail is coloured by TEAM, so on a server where everybody is
        // on the same side every arc looks the same.
        _recorder.Sampled += (steamId, at) =>
        {
            if (_system.StateFor(steamId).Colors)
            {
                _replay.TrailPoint(steamId, InFlightColor(steamId), at);
            }
        };
        _recorder.Ended += _replay.TrailEnded;

        // The promised colour is claimed by the throw and the cursor moves on,
        // so what the player was shown before pulling the pin is what the arc
        // and the smoke actually come out in.
        _recorder.Thrown += (steamId, _) =>
        {
            PracticeState state = _system.StateFor(steamId);

            state.InFlightColorIndex = state.ThrowColorIndex;
            state.ThrowColorIndex++;
        };
        _system.HoldUtility = _drill.Waiting;
        _score.Scored += _drill.OnScored;
        _score.Scored += OnScoredHint;
        _score.Scored += OnThrowScored;
        _score.Attempted += OnAttempted;
        _score.Shown = UseHud;
        _drill.Finished = OnDrillFinished;
        _drill.Shown = UseHud;
        _api.LibraryProgress += OnLibraryProgress;
        _api.SaveRetried += OnSaveRetried;
        _api.WithdrawnDeleteFailed += OnWithdrawnDeleteFailed;

        WirePlaybook();
        WireDrill();

        _tickHandler = OnGameTick;
        Core.Event.OnTick += _tickHandler;
        WireKeys();
        WireAfk();

        if (_hud != null)
        {
            _hud.Clicked += OnHudClicked;
            WireHudClicks();
        }

        // A grenade's thrower and initial velocity are not populated at the
        // moment the entity is created -- read them there and every throw is
        // dropped for having no thrower. One tick later they are set.
        _entityCreatedHandler = @event =>
        {
            CEntityInstance entity = @event.Entity;
            Core.Scheduler.NextTick(() =>
            {
                if (!entity.IsValid)
                {
                    return;
                }

                if (_config.RenderMode && _director.ClaimProjectile(entity))
                {
                    return;
                }

                _recorder.OnProjectileCreated(entity);
                TintSmoke(entity);
                TrackFlight(entity);
            });
        };
        Core.Event.OnEntityCreated += _entityCreatedHandler;

        _entitySpawnedHandler = @event => _callouts.OnSpawned(@event.Entity);
        Core.Event.OnEntitySpawned += _entitySpawnedHandler;

        _mapLoadHandler = @event => OnMapLoad(@event.MapName);
        Core.Event.OnMapLoad += _mapLoadHandler;

        Core.GameEvent.HookPre<EventRoundStart>(_ =>
        {
            KeepRoundsMoving();

            return HookResult.Continue;
        });

        // The grenade models floated over each lineup have to be in the map's
        // precache list or they render as ERROR. This fires at map load, which
        // is why a plugin hot-reloaded mid-map cannot show them until the next
        // map change.
        _precacheHandler = @event =>
        {
            foreach (string model in PracticeLineupUtility.AllUtilityModels())
            {
                @event.AddItem(model);
            }
        };
        Core.Event.OnPrecacheResource += _precacheHandler;

        _disconnectHandler = @event =>
        {
            // Outside ForPlayer: somebody left either way, and a player we
            // cannot resolve is exactly when the roster most needs re-reading.
            _occupancyDirty = true;
            _prompt?.Cancel(@event.PlayerId);
            _replay.ForgetViewer(@event.PlayerId);
            _hud?.Forget(@event.PlayerId);

            ForPlayer(
                @event.PlayerId,
                steamId =>
                {
                    _welcomed.Remove(steamId);
                    // Best effort only -- a player the engine has already
                    // invalidated never reaches this at all, which is why the
                    // drain prunes off the roster as well.
                    _libraryLoads.Remove(steamId);
                    ForgetHud(steamId);
                    OnPlayerGone(steamId);
                }
            );
        };
        Core.Event.OnClientDisconnected += _disconnectHandler;

        // Deliberately does not fetch the library: this fires before the map is
        // known on a cold boot, which asked the panel for the lineups on map ""
        // and then recorded that as the player's answer. The drain picks them up
        // off the roster on the next second tick instead -- see DrainLibraryLoads.
        _authorizeHandler = @event =>
        {
            _occupancyDirty = true;
        };
        Core.Event.OnClientSteamAuthorize += _authorizeHandler;

        // Only the slot: ForgetHud also clears settings that outlive a map change.
        _putInServerHandler = @event =>
        {
            _hud?.Forget(@event.PlayerId);
        };
        Core.Event.OnClientPutInServer += _putInServerHandler;

        _steamActivatedHandler = _relay.SteamActivated;
        Core.Event.OnSteamAPIActivated += _steamActivatedHandler;

        if (hotReload)
        {
            _relay.SteamActivated();
        }

        InitializeConnectClientHook();
        InitializeTerminateRoundHook();

        // One repeating job for the whole plugin, not one per player. These
        // deliberately do not get StopOnMapChange: the plugin is not reloaded
        // on a map change, so a timer that stopped there would never come back.
        _secondTimer = Core.Scheduler.RepeatBySeconds(1, Surviving(1, OnSecond));
        _refillTimer = Core.Scheduler.RepeatBySeconds(0.1f, Surviving(0.1f, OnFastTick));

        // Only on a hot reload. A cold boot has no engine globals yet -- asking
        // for the map here is what stopped the plugin loading at all -- and the
        // map arrives moments later with OnMapLoad, which does both of these.
        // A hot reload has already missed that event, so this is its only chance.
        // Whatever the last instance drew is still in the world and nothing in
        // this one has a handle to it.
        //
        // Deferred: Load runs on the plugin manager's thread, and the entity
        // system only answers on the game's.
        Core.Scheduler.NextTick(() =>
        {
            int swept = _replay.SweepMarkers();

            if (swept > 0)
            {
                _logger.LogInformation("swept {swept} marker(s) left by a previous load", swept);
            }
        });

        if (hotReload)
        {
            string current = Core.Engine.GlobalVars.MapName.ToString();
            _api.Map = current;
            _library.SetMap(current);
            _session.WorkshopId = Core.Engine.WorkshopId;
            _session.Map = current;
            ApplyPracticeCfg();
            RefreshEverything();
            // Not left to the timer: an empty server may be hibernating, and
            // one that is never ticks.
            ReportOccupancy();
        }

        _logger.LogInformation(
            "utility practice {version} loaded (connected: {connected}) [{switches}]",
            ModuleVersion,
            _config.IsConnected(),
            PracticeReplay.SwitchState()
        );
    }

    private bool _tornDown;

    // SwiftlyS2 never reschedules a repeating timer whose callback throws,
    // still runs a timer's first pass if it was cancelled before then, and
    // after a spell without ticks replays every run it missed, one a tick. The
    // gap check turns that replay into at most twice the usual rate.
    private Action Surviving(float interval, Action callback)
    {
        long lastRunMs = 0;
        long minimumGapMs = (long)(interval * 500);

        return () =>
        {
            if (_tornDown)
            {
                return;
            }

            long nowMs = Environment.TickCount64;

            if (nowMs - lastRunMs < minimumGapMs)
            {
                return;
            }

            lastRunMs = nowMs;

            try
            {
                callback();
            }
            catch (Exception error)
            {
                _logger.LogError(error, "repeating timer callback failed");
            }
        };
    }

    // SwiftlyS2 hot reloads a plugin from a thread pool thread -- its file
    // watcher schedules the reload through Task.Run -- and the game thread is
    // never one of those. Every native call throws off the game thread, so the
    // teardown below has to be handed back to it, and waited for: the moment
    // this returns the reload puts a second instance in the world.
    public override void Unload()
    {
        if (!Thread.CurrentThread.IsThreadPoolThread)
        {
            // An exception out of Unload stops SwiftlyS2 tearing this instance
            // down, which leaves its timers and handlers running.
            try
            {
                TearDown();
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "teardown failed");
            }

            return;
        }

        try
        {
            if (!Core.Scheduler.NextTickAsync(TearDown).Wait(TearDownWait))
            {
                // The queued call holds the assembly load context open, so it
                // still runs -- just late, next to whatever the new instance
                // has already drawn.
                _logger.LogWarning(
                    "teardown did not reach the game thread within {seconds}s",
                    TearDownWait.TotalSeconds
                );
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "teardown failed");
        }
    }

    // A tick is milliseconds away. Only a server that has stopped running them
    // waits this out, and nothing was coming down cleanly there anyway.
    private static readonly TimeSpan TearDownWait = TimeSpan.FromSeconds(5);

    private void TearDown()
    {
        _tornDown = true;

        _director.Reset(null);

        // Any save still waiting on its smoke goes without it, rather than
        // with the instance that was holding it.
        _voxels.Reset();

        // Drawn entities are not the plugin's to leave behind: without this a
        // hot reload orphans every beam, label and model in the world, with no
        // instance left holding a reference to any of them.
        _replay.SweepMarkers();

        _session.Refreshed -= OnSessionRefreshed;
        _recorder.Thrown -= _system.OnThrown;
        _recorder.Finalized -= _score.OnFinalized;
        _recorder.Ended -= _replay.TrailEnded;
        _recorder.Thrown -= _drill.OnThrown;
        _score.Scored -= _drill.OnScored;
        _score.Scored -= OnScoredHint;
        _score.Scored -= OnThrowScored;
        _score.Attempted -= OnAttempted;
        _score.Shown = null;
        _drill.Finished = null;
        _drill.Shown = null;
        _api.LibraryProgress -= OnLibraryProgress;
        _api.SaveRetried -= OnSaveRetried;
        _api.WithdrawnDeleteFailed -= OnWithdrawnDeleteFailed;
        if (_hud != null)
        {
            _hud.Clicked -= OnHudClicked;
            UnwireHudClicks();

            // Before anything else tears down: a panel left on screen with the
            // cursor still captured survives the reload and needs a map change
            // to clear.
            _hud.Shutdown();
        }

        _prompt?.Stop();
        UnwireKeys();
        UnwireAfk();

        if (_tickHandler != null)
        {
            Core.Event.OnTick -= _tickHandler;
        }

        if (_entityCreatedHandler != null)
        {
            Core.Event.OnEntityCreated -= _entityCreatedHandler;
        }

        if (_entitySpawnedHandler != null)
        {
            Core.Event.OnEntitySpawned -= _entitySpawnedHandler;
        }

        if (_mapLoadHandler != null)
        {
            Core.Event.OnMapLoad -= _mapLoadHandler;
        }

        if (_disconnectHandler != null)
        {
            Core.Event.OnClientDisconnected -= _disconnectHandler;

            if (_precacheHandler != null)
            {
                Core.Event.OnPrecacheResource -= _precacheHandler;
            }
        }

        if (_authorizeHandler != null)
        {
            Core.Event.OnClientSteamAuthorize -= _authorizeHandler;
        }

        if (_putInServerHandler != null)
        {
            Core.Event.OnClientPutInServer -= _putInServerHandler;
        }

        if (_steamActivatedHandler != null)
        {
            Core.Event.OnSteamAPIActivated -= _steamActivatedHandler;
        }

        UninstallConnectClientHook();
        UninstallTerminateRoundHook();

        _secondTimer?.Cancel();
        _secondTimer = null;
        _refillTimer?.Cancel();
        _refillTimer = null;

        _playbook.Reset();
        _drill.Reset();
        _system.Reset();
        _solver.Reset();
        _discovery.Abort("the server shut down");
    }

    // The plugin's one line to a machine. Written straight to the server
    // console rather than through the logger, so the text an external recorder
    // greps for is the text this repo wrote, with no level, category or colour
    // in front of it.
    private void Signal(string? line)
    {
        if (!string.IsNullOrEmpty(line))
        {
            Core.ConsoleOutput.WriteToServerConsole(line + "\n");
        }
    }

    // The recorder and the solver both sample projectiles, and both have to do
    // it on the game tick: a grenade that vanishes between two slower polls
    // takes its landing point with it.
    private void OnGameTick()
    {
        // Ahead of the render branch, so a smoke once being read always finishes
        // and nothing held on it is left waiting.
        _voxels.OnTick();

        if (_config.RenderMode)
        {
            _director.OnTick();
            _discovery.OnTick();
            return;
        }

        _recorder.OnTick();
        _solver.OnTick();
        AimFeedback();
        CompassTick();
        FollowTick();
        StackTick();
        HurryBots();
        UseWatch();
        _system.RefillUtility();

        // Cheap: it only redraws when the set of lineups under the player's
        // feet actually changes, which is when they step onto or off a spot.
        if (_aimTick % SpotWatchEveryTicks == 0)
        {
            SpotWatch();
        }
    }

    // What LINED UP means is the lineup's own business -- the same number that
    // turns its crosshair green, so the two can never disagree.
    private static float ToleranceFor(LineupRecord lineup)
    {
        return lineup.aim_tolerance > 0f
            ? lineup.aim_tolerance
            : PracticeLineupUtility.DefaultAimTolerance;
    }

    // Centre text has to be re-sent to stay on screen. Four ticks is sixteen
    // updates a second, which is fast enough that a hundredth-of-a-degree
    // readout tracks the mouse instead of lagging behind it.
    private const int AimFeedbackEveryTicks = 4;

    // Walking pace does not need sixty-four checks a second.
    private const int SpotWatchEveryTicks = 16;

    // How near the crosshair has to be to a ring to count as pointing at it.
    // Tight enough that two rings a stride apart are separable at the distance
    // you would stand to look at them.
    private const double RingHoverDegrees = 7.0;

    // Below this a ring is under the player's feet, and the angle to it says
    // nothing about which way they are facing.
    private const float RingHoverMinDistance = 96f;

    // How near the crosshair has to be to a throw's recorded aim to count as
    // meaning that throw. Generous: this is "which of these did you mean", not
    // the tenth-of-a-degree check that says you are on the line.
    private const float AimPickDegrees = 25f;

    private int _aimTick;

    // Lining a crosshair up is the part of a lineup that cannot be shown by
    // standing somewhere, so the moment it IS lined up is the moment to say
    // how to throw -- while they are still looking at the reticle.
    // Which spot each player is standing in, so walking into a stance ring can
    // light up everything throwable from it without redrawing every tick.
    private readonly Dictionary<ulong, string> _standingIn = new();

    // What the watcher believes is drawn for a player. Anything that wipes the
    // world without moving them has to say so here: left stale, the key matches
    // on the next pass and suppresses the redraw that was supposed to follow.
    private void ForgetSpot(ulong steamId)
    {
        _standingIn.Remove(steamId);
    }

    // IN_USE. Read every tick rather than on the 4Hz spot sweep because a tap
    // is shorter than a quarter of a second and a walk-up that does nothing is
    // worse than not offering it.
    private const uint InUse = 1 << 5;

    // How far from a stance the offer still stands. Near enough that pressing
    // use plainly means "put me on that", far enough to be worth doing -- and
    // bounded, because use is also how a player picks a weapon up and being
    // teleported across a room for that would be a bug rather than a feature.
    private const float UseReachUnits = 220f;

    private readonly HashSet<ulong> _useHeld = new();

    // Bots that have been placed, and where they were asked to stand. Kept so
    // a reload of the map or a cfg re-run can put them back rather than leaving
    // the player with a bot standing in a spawn.
    private readonly List<ThrowSnapshot> _bots = new();

    /// <summary>
    /// Put a bot where the caller is standing, facing the way they face, on
    /// the other team.
    ///
    /// The point is something to flash and to blow up that does not move, so
    /// it is frozen where it lands rather than allowed to play the round.
    /// bot_add alone brings it in and raises the quota itself: setting the
    /// quota as well was a second bot per press, and the quota on its own
    /// adds nobody until something else makes the engine look at it.
    /// </summary>
    public bool AddBot(IPlayer player)
    {
        CCSPlayerPawn? pawn = player.PlayerPawn;

        if (pawn == null || !pawn.IsValid)
        {
            return false;
        }

        Vector origin = pawn.AbsOrigin ?? new Vector(0, 0, 0);
        QAngle angles = pawn.EyeAngles;

        var spot = new ThrowSnapshot
        {
            feet_position = new Vec3(origin.X, origin.Y, origin.Z),
            yaw = angles.Y,
        };

        AskForBots(player, pawn, new[] { spot });

        return true;
    }

    private void AskForBots(IPlayer player, CCSPlayerPawn pawn, IReadOnlyList<ThrowSnapshot> spots)
    {
        _bots.AddRange(spots);
        _botsAskedBy = player.SteamID;

        // The other side, which is what utility is thrown at.
        string side = pawn.TeamNum == 3 ? "t" : "ct";

        Core.Engine.ExecuteCommand("sv_cheats 1;" + string.Join(";", BotsCfg));
        MakeRoomOn(side == "ct" ? Team.CT : Team.T);
        Core.Engine.ExecuteCommand(string.Join(";", spots.Select(_ => $"bot_add_{side}")));

        _logger.LogInformation(
            "asked for a bot on {side}: {placed} placed, {joined} in game",
            side,
            _bots.Count,
            BotsInGame()
        );

        // The bot does not exist on the tick it is asked for, and it spawns
        // wherever the map puts it. Placing it is a second step, taken on the
        // first tick there is a bot to place.
        _botsDueBy = _aimTick + BotHurryTicks;
    }

    // Five is a site's worth of defenders; past that a team is full before the
    // server is, and the press silently does nothing.
    public const int MaxBots = 5;

    private ulong _botsAskedBy;

    // The engine turns a bot away once its side holds as many players as the
    // side has room for, and after a map change it can count no room at all:
    // "Team is full" on an empty side. Nothing here plays a real round, so the
    // side is given room for every bot it may be asked for.
    private void MakeRoomOn(Team team)
    {
        CCSGameRules? rules = Core.EntitySystem.GetGameRules();

        if (rules == null)
        {
            return;
        }

        bool ct = team == Team.CT;
        int players = ct ? rules.NumCT : rules.NumTerrorist;
        int room = players + MaxBots;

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

    private int BotsInGame()
    {
        return Core.PlayerManager.GetAllPlayers().Count(player =>
            player != null && player.IsValid && player.IsFakeClient && player.Controller.Team is Team.CT or Team.T
        );
    }

    // A spot only counts once a bot has joined for it. A press the engine
    // ignored used to keep its spot, and five of those read as five bots on
    // an empty server.
    private void DropBotsThatNeverCame()
    {
        int joined = BotsInGame();

        if (joined >= _bots.Count)
        {
            return;
        }

        int missing = _bots.Count - joined;

        _bots.RemoveRange(joined, missing);
        _logger.LogWarning("{missing} bot(s) asked for never joined; {joined} in game", missing, joined);

        IPlayer? asker = _system.Find(_botsAskedBy);

        if (asker != null && asker.IsValid)
        {
            Toast(asker, "The bot did not join");
        }
    }

    // Every slot is a person or a bot, so a small server runs out sooner.
    public int BotSlotsLeft()
    {
        int people = Core.PlayerManager.GetAllPlayers().Count(player => player != null && player.IsValid && !player.IsFakeClient);
        int free = Core.Engine.GlobalVars.MaxClients - people - _bots.Count;

        return Math.Max(0, Math.Min(MaxBots - _bots.Count, free));
    }

    // A bot asked for is watched for until this tick, rather than waited on
    // for a fixed time: it turns up, dead, a tick or two after the command,
    // and every tick spent waiting past that is the player looking at nothing.
    private int _botsDueBy = -1;
    private const int BotHurryTicks = 3 * 64;

    // Asking twice for the same respawn restarts it, so each bot is asked
    // once and given this long to stand up.
    private readonly Dictionary<int, int> _botAsked = new();
    private const int BotRespawnTicks = 16;

    private void HurryBots()
    {
        if (_botsDueBy < 0)
        {
            return;
        }

        if (_bots.Count == 0)
        {
            _botsDueBy = -1;

            return;
        }

        // Out of time: the slow path that was the only path still gets there.
        if (_aimTick > _botsDueBy)
        {
            _botsDueBy = -1;
            _botAsked.Clear();
            DropBotsThatNeverCame();
            PlaceBots();

            return;
        }

        int ready = 0;

        foreach (IPlayer player in Core.PlayerManager.GetAllPlayers())
        {
            if (player == null || !player.IsValid || !player.IsFakeClient)
            {
                continue;
            }

            if (!player.IsAlive)
            {
                bool asked =
                    _botAsked.TryGetValue(player.PlayerID, out int at)
                    && _aimTick - at < BotRespawnTicks;

                if (!asked && player.Controller.Team is Team.CT or Team.T)
                {
                    _botAsked[player.PlayerID] = _aimTick;
                    player.Respawn();
                }

                continue;
            }

            CCSPlayerPawn? pawn = player.PlayerPawn;

            if (pawn != null && pawn.IsValid)
            {
                ready++;
            }
        }

        if (ready >= _bots.Count)
        {
            _botsDueBy = -1;
            _botAsked.Clear();
            StandBotsOnSpots();
        }
    }

    public int ClearBots()
    {
        int had = _bots.Count;

        _bots.Clear();
        Core.Engine.ExecuteCommand(string.Join(";", NoBotsCfg));

        return had;
    }

    // Walks the bots that exist and stands each one on the spot it was asked
    // for, in the order they were asked for. Bots have no identity worth
    // tracking across a respawn, so position is assigned by order rather than
    // by remembering which bot was which.
    private void PlaceBots()
    {
        if (_bots.Count == 0)
        {
            return;
        }

        // A bot added to a live round never gets a spawn of its own: nothing
        // here ends a round (mp_ignore_round_win_conditions), so the second
        // .bot only ever added a dead name to the scoreboard. The same call
        // brings back one a practice HE killed outright.
        //
        // Placed a beat later when anything was revived: a respawn has no pawn
        // until the engine has run a tick, and the spots are handed out in
        // order -- standing up only the bots that are already alive would give
        // one of them the spot belonging to the bot still on its way back.
        if (ReviveBots())
        {
            Core.Scheduler.DelayBySeconds(BotPlaceDelaySeconds, StandBotsOnSpots);

            return;
        }

        StandBotsOnSpots();
    }

    // A bot on no team cannot be spawned, and asking would put the engine in
    // the position of choosing one -- which is how a bot ends up playing the
    // round it was placed to stand still through.
    private bool ReviveBots()
    {
        bool revived = false;

        foreach (IPlayer player in Core.PlayerManager.GetAllPlayers())
        {
            if (player == null || !player.IsValid || !player.IsFakeClient || player.IsAlive)
            {
                continue;
            }

            if (player.Controller.Team is not (Team.CT or Team.T))
            {
                continue;
            }

            player.Respawn();
            revived = true;
        }

        return revived;
    }

    // Nothing here brings a bot back on its own -- see PlaceBots -- so a dead
    // one is a target that has quietly stopped being one. Checked rather than
    // run blind: with every bot up this is one loop and no teleports.
    private void KeepBotsStanding()
    {
        if (_bots.Count == 0)
        {
            return;
        }

        foreach (IPlayer player in Core.PlayerManager.GetAllPlayers())
        {
            if (player != null && player.IsValid && player.IsFakeClient && !player.IsAlive)
            {
                PlaceBots();

                return;
            }
        }
    }

    private void StandBotsOnSpots()
    {
        int index = 0;

        foreach (IPlayer player in Core.PlayerManager.GetAllPlayers())
        {
            if (player == null || !player.IsValid || !player.IsFakeClient)
            {
                continue;
            }

            if (index >= _bots.Count)
            {
                break;
            }

            CCSPlayerPawn? pawn = player.PlayerPawn;

            if (pawn == null || !pawn.IsValid)
            {
                continue;
            }

            ThrowSnapshot spot = _bots[index++];
            Vec3 feet = spot.feet_position;

            player.Teleport(
                new Vector(feet.x, feet.y, feet.z),
                new QAngle(0, spot.yaw, 0),
                new Vector(0, 0, 0)
            );

            Unblock(pawn);
        }
    }

    // A bot is put where the player is standing, so it starts inside them,
    // and one on the other side is solid whatever mp_solid_teammates says.
    // Debris stands on the world and is in nobody's way. A respawn undoes it,
    // so it is set every time a bot is stood on its spot.
    private void Unblock(CCSPlayerPawn pawn)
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

    private const float BotPlaceDelaySeconds = 0.5f;

    private void UseWatch()
    {
        foreach (IPlayer player in Core.PlayerManager.GetAllPlayers())
        {
            if (player == null || !player.IsValid || player.IsFakeClient)
            {
                continue;
            }

            CCSPlayerPawn? pawn = player.PlayerPawn;

            if (pawn == null || !pawn.IsValid)
            {
                continue;
            }

            uint buttons = 0;

            try
            {
                buttons = (uint)(pawn.MovementServices?.Buttons.ButtonStates[0] ?? 0);
            }
            catch
            {
                continue;
            }

            if (buttons != 0 && player.IsAlive)
            {
                Stir(player.PlayerID);
            }

            bool down = (buttons & InUse) != 0;

            // The edge, not the state: holding use must not teleport once a
            // tick.
            if (!down)
            {
                _useHeld.Remove(player.SteamID);
                continue;
            }

            if (!_useHeld.Add(player.SteamID))
            {
                continue;
            }

            UsePressed(player, pawn);
        }
    }

    private void StandOnNearest(IPlayer player, CCSPlayerPawn pawn)
    {
        Vector origin = pawn.AbsOrigin ?? new Vector(0, 0, 0);
        var at = new Vec3(origin.X, origin.Y, origin.Z);

        IReadOnlyList<LineupRecord> library = Shown(player.SteamID);

        if (library.Count == 0)
        {
            return;
        }

        // What they are pointing at wins over what they are near: with two
        // stances in reach, the crosshair is the only thing that says which.
        LineupRecord? target =
            LookingAt(
                pawn,
                at,
                library,
                PracticeReplay.SpotAt(library, at),
                _system.StateFor(player.SteamID).Loaded
            )
            ?? Nearest(library, at);

        if (target == null)
        {
            return;
        }

        Vec3 feet = target.release.feet_position;
        float away = new Vec3(feet.x - at.x, feet.y - at.y, 0f).LengthXY();

        if (away > UseReachUnits)
        {
            return;
        }

        // Already on it. Teleporting somebody onto the spot they are standing
        // on reads as the key doing nothing, and costs them their run-up.
        if (away <= PracticeLineupUtility.StanceToleranceUnits)
        {
            return;
        }

        if (_replay.StandOn(player, target))
        {
            _system.StateFor(player.SteamID).Loaded = target;

            // The grenade the throw is made with, in the hand: snapping onto a
            // molotov spot holding a smoke is half an answer.
            _replay.GiveUtility(player, target.utility_type);

            // Walking onto a spot on purpose is asking to see it again.
            _replay.Unhide(player.SteamID);
            _standingIn.Remove(player.SteamID);
            ShowWorldFor(player.SteamID);
        }
    }

    private static LineupRecord? Nearest(IReadOnlyList<LineupRecord> library, Vec3 at)
    {
        LineupRecord? best = null;
        float bestAway = float.MaxValue;

        foreach (LineupRecord lineup in library)
        {
            Vec3 feet = lineup.release.feet_position;
            float away = new Vec3(feet.x - at.x, feet.y - at.y, 0f).LengthXY();

            if (away < bestAway)
            {
                bestAway = away;
                best = lineup;
            }
        }

        return best;
    }

    // A spot is identified by the set of lineups thrown from it, so stepping
    // between two overlapping spots counts as a change.
    private void SpotWatch()
    {
        foreach (IPlayer player in Core.PlayerManager.GetAllPlayers())
        {
            if (player == null || !player.IsValid || player.IsFakeClient)
            {
                continue;
            }

            CCSPlayerPawn? pawn = player.PlayerPawn;

            if (pawn == null || !pawn.IsValid)
            {
                continue;
            }

            // .clear asked for an empty world, and this is the loop that would
            // otherwise hand it straight back: both the markers and the
            // Loaded assignment below.
            if (_replay.IsHidden(player.SteamID))
            {
                continue;
            }

            Vector origin = pawn.AbsOrigin ?? new Vector(0, 0, 0);
            var at = new Vec3(origin.X, origin.Y, origin.Z);

            // .clear asked for an empty world, and this is the loop that would
            // otherwise hand it straight back.
            if (_replay.IsHidden(player.SteamID))
            {
                continue;
            }

            IReadOnlyList<LineupRecord> library = Shown(player.SteamID);
            List<LineupRecord> here = PracticeReplay.SpotAt(library, at);

            _replay.WatchSpots(player, at);

            // Which ring the player is LOOKING at. Where two stances overlap,
            // walking in cannot say which throw is meant -- and picking one by
            // arrival order means the aim marker changes depending on which
            // side you stepped in from. Pointing at a ring is unambiguous.
            LineupRecord? aimedAt = LookingAt(
                pawn,
                at,
                library,
                here,
                _system.StateFor(player.SteamID).Loaded
            );

            // Standing on a spot shows every throw off it -- you cannot choose
            // between options you cannot see. Looking toward one only decides
            // which is drawn heavy. Off a spot, pointing at a ring across the
            // room still shows that one on its own.
            List<LineupRecord> show =
                here.Count > 0
                    ? here
                    : aimedAt != null
                        ? new List<LineupRecord> { aimedAt }
                        : new List<LineupRecord>();

            // A drill asks for ONE throw, so it draws one. Showing the other
            // lineups off the same spot leaves the player picking between
            // crosshairs when the whole point is that the run has already
            // chosen for them.
            LineupRecord? drilling = _drill.Current(player.SteamID);

            if (drilling != null)
            {
                show = new List<LineupRecord> { drilling };
                aimedAt = drilling;
            }

            string key = string.Join(
                ",",
                show.Select(entry => entry.client_id)
                    .OrderBy(id => id)
                    .Append(aimedAt?.client_id ?? "-")
            );

            if (_standingIn.TryGetValue(player.SteamID, out string? was) && was == key)
            {
                continue;
            }

            _standingIn[player.SteamID] = key;

            // The library is already drawn; only this player's selection moves.
            _replay.ShowSelection(player, show, at, aimedAt);

            // Looking at a ring IS choosing it: the crosshair, the name and the
            // angular guidance have to describe one throw, and they read the
            // loaded lineup. Only while standing on a spot, so glancing across
            // the map at a distant ring cannot silently retarget the loaded one.
            if (aimedAt != null && here.Count > 0)
            {
                _system.StateFor(player.SteamID).Loaded = aimedAt;
            }
        }
    }

    // The stance ring the player's crosshair is nearest to, by angle rather
    // than distance so a ring across the room can be picked as easily as one
    // underfoot.
    // Which throw the player means, decided by where they are LOOKING rather
    // than which ring they are nearest.
    //
    // Two candidates, in order:
    //   - the throw whose recorded aim is closest to the player's current view,
    //     which is what "look toward the smoke" means when several throws share
    //     one spot and every ring is under your feet;
    //   - failing that, a ring they are pointing at from a distance, which is
    //     how you pick a spot across the room.
    private LineupRecord? LookingAt(
        CCSPlayerPawn pawn,
        Vec3 at,
        IReadOnlyList<LineupRecord> library,
        IReadOnlyList<LineupRecord> here,
        LineupRecord? loaded
    )
    {
        QAngle eyes = pawn.EyeAngles;

        if (here.Count > 0)
        {
            LineupRecord? bestAim = null;
            float bestOff = AimPickDegrees;

            foreach (LineupRecord lineup in here)
            {
                float off = PracticeLineupUtility.AimError(
                    eyes.Y,
                    eyes.X,
                    lineup.release.yaw,
                    lineup.release.pitch
                );

                if (off < bestOff)
                {
                    bestOff = off;
                    bestAim = lineup;
                }
            }

            if (bestAim != null)
            {
                return PracticeMarkerUtility.Chosen(
                    bestAim,
                    here.FirstOrDefault(lineup => lineup.client_id == loaded?.client_id)
                );
            }

            // Standing on a spot but looking nowhere near any of its throws:
            // naming one anyway would be the arbitrary pick this replaced.
            if (here.Count > 1)
            {
                return null;
            }
        }

        double yaw = eyes.Y * Math.PI / 180.0;
        double pitch = eyes.X * Math.PI / 180.0;
        double flat = Math.Cos(pitch);

        var view = new Vec3(
            (float)(Math.Cos(yaw) * flat),
            (float)(Math.Sin(yaw) * flat),
            (float)(-Math.Sin(pitch))
        );

        var eye = new Vec3(at.x, at.y, at.z + 64f);

        var pointed = new List<(double Angle, LineupRecord Lineup, Vec3 At)>();

        foreach (LineupRecord lineup in library)
        {
            Vec3 feet = lineup.release.feet_position;

            // The floating grenade is the spot's face, so pointing at it has
            // to count the same as pointing at the ground under it: the model
            // is what a player actually aims at to ask "what is this one".
            foreach (
                float lift in new[] { 0f, PracticeReplay.UtilityModelHeight }
            )
            {
                var point = new Vec3(feet.x, feet.y, feet.z + lift);
                var toRing = new Vec3(point.x - eye.x, point.y - eye.y, point.z - eye.z);
                float length = toRing.Length();

                // A ring you are standing on is straight down from the eye,
                // which is never what "looking at" means.
                if (length < RingHoverMinDistance)
                {
                    continue;
                }

                double dot =
                    (view.x * toRing.x + view.y * toRing.y + view.z * toRing.z)
                    / length;

                double angle =
                    Math.Acos(Math.Clamp(dot, -1.0, 1.0)) * 180.0 / Math.PI;

                if (angle < RingHoverDegrees)
                {
                    pointed.Add((angle, lineup, point));
                }
            }
        }

        // Nearest the crosshair first, and only one that is actually in view:
        // the crosshair passes over a great many spots that are behind a wall.
        foreach ((double _, LineupRecord lineup, Vec3 point) in pointed.OrderBy(entry => entry.Angle))
        {
            if (_replay.Sees(eye, point))
            {
                return lineup;
            }
        }

        return null;
    }

    private void AimFeedback()
    {
        if (++_aimTick % AimFeedbackEveryTicks != 0)
        {
            return;
        }

        foreach (IPlayer player in Core.PlayerManager.GetAllPlayers())
        {
            if (player == null || !player.IsValid || player.IsFakeClient)
            {
                continue;
            }

            CCSPlayerPawn? pawn = player.PlayerPawn;

            if (pawn == null || !pawn.IsValid)
            {
                continue;
            }

            QAngle eyes = pawn.EyeAngles;

            Vector standing = pawn.AbsOrigin ?? new Vector(0, 0, 0);

            _replay.TintAim(
                player,
                eyes.Y,
                eyes.X,
                new Vec3(standing.X, standing.Y, standing.Z),
                PracticeReplay.EyeOf(pawn)
            );

            Panels(player, pawn);
            ZoomWatch(player, pawn);
            HudBar(player, pawn);
        }
    }

    // First match wins. The order is the order a player needs the answer in:
    // how to throw it once they are on the angle, otherwise what they are
    // pointing at, otherwise what they are standing on.
    // Two panels, deliberately: the card (centre HTML) answers "what is this
    // and how do I throw it", the steps line (centre text) answers "what have
    // I not done yet". One channel had to keep swapping between the two, so
    // reading the instructions meant losing the guidance and back again.
    // Chat rather than a HUD panel, precisely BECAUSE chat stacks: a line that
    // scrolls away with the rest of the log is the right home for a tip. On a
    // panel it would either sit there forever or fight the three that are
    // already earning their place.
    private readonly Dictionary<ulong, int> _hintedAt = new();

    // Long enough that nobody reads it twice in a practice run they are
    // concentrating on.
    private const int HintCooldownTicks = 180 * 64;

    // A landed throw is the moment .next actually means something, so the tip
    // gets a much shorter gap there -- but not none, or a player working one
    // spot hard would be told the same thing after every smoke.
    private const int HintAfterHitTicks = 30 * 64;

    private void Hint(IPlayer player, int cooldown)
    {
        // Where the HUD is up, its key legend and the menu already say all of
        // this, and a line in chat every few minutes is only noise.
        if (UseHud(player.SteamID))
        {
            return;
        }

        if (
            _hintedAt.TryGetValue(player.SteamID, out int last)
            && _aimTick - last < cooldown
        )
        {
            return;
        }

        _hintedAt[player.SteamID] = _aimTick;

        Tell(
            player.SteamID,
            $" {ChatColors.Grey}tip: {ChatColors.Default}.next{ChatColors.Grey} and "
                + $"{ChatColors.Default}.prev{ChatColors.Grey} walk through the lineups"
        );
    }

    // The library answers on a worker thread, and the progress book is read
    // by the game's.
    private void OnLibraryProgress(
        ulong steamId,
        Dictionary<string, UtilityPracticeResult> progress,
        int? masteryStreak
    )
    {
        Core.Scheduler.NextTick(() => _drill.Seed(steamId, progress, masteryStreak));
    }

    // Landing one is the natural point to move on, so that is where the nudge
    // to do so belongs.
    private void OnScoredHint(ulong steamId, string lineupId, UtilityPracticeResult? result)
    {
        if (result?.success != true || UseHud(steamId))
        {
            return;
        }

        IPlayer? player = _system.Find(steamId);

        if (player != null && player.IsValid)
        {
            Hint(player, HintAfterHitTicks);
        }
    }

    private void Panels(IPlayer player, CCSPlayerPawn pawn)
    {

        (LineupRecord? lineup, bool onSpot, bool onAngle) = Focused(player, pawn);

        if (HudPanels(player, pawn, lineup, onSpot, onAngle))
        {
            if (lineup != null)
            {
                Hint(player, HintCooldownTicks);
            }

            return;
        }

        // Null, not "": an empty string is CONTENT to Send, and the title would
        // never clear.
        Send(player, PanelKind.Title, lineup == null ? null : Title(player, lineup));
        if (lineup != null)
        {
            Hint(player, HintCooldownTicks);
        }

        // The colour is only worth saying while there is a grenade in hand: it
        // answers "which arc is about to be mine", and that is not a question
        // anybody is asking while walking around with a rifle out. Said before
        // the throw on purpose -- afterwards it is just a label on something
        // already in the air.
        string? colour =
            HoldingUtility(pawn) && _system.StateFor(player.SteamID).Colors
                ? $"NEXT: {ThrowColor(player.SteamID).Name.ToUpperInvariant()}"
                : null;

        string? card = lineup == null
            ? colour
            : Card(lineup, _drill.Progress(player.SteamID))
                + (colour == null ? "" : $"\n{colour}");

        Send(player, PanelKind.Card, card);
        Send(
            player,
            PanelKind.Steps,
            lineup == null ? null : Headline(lineup, onSpot, onAngle)
        );
    }

    // "[3/24] Shorta". Where you are in the walk is the one thing .next and
    // .prev cannot tell you themselves -- without it there is no way to know
    // whether you have seen everything on the map or how far round you are.
    // Only shown while a walk is actually loaded and the focused lineup is the
    // one it is pointing at; drifting onto a neighbour's spot must not label it
    // with somebody else's position.
    // A grenade in hand, which is the only time the next colour matters. Read
    // the same way the recorder reads it, so the panel and the recording never
    // disagree about whether somebody is holding one.
    private static bool HoldingUtility(CCSPlayerPawn pawn)
    {
        try
        {
            CBasePlayerWeapon? active = pawn.WeaponServices?.ActiveWeapon.Value;

            if (active == null || !active.IsValid)
            {
                return false;
            }

            string designer = active.Entity?.DesignerName ?? "";

            return designer.StartsWith("weapon_")
                && (
                    designer.Contains("grenade")
                    || designer.Contains("flashbang")
                    || designer.Contains("molotov")
                    || designer.Contains("incgrenade")
                    || designer.Contains("decoy")
                );
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// The colour the next grenade off this player will wear.
    ///
    /// In a running execute the step owns the colour -- it is a fact about the
    /// throw everybody is rehearsing, and it has to stay the same across
    /// attempts. Everywhere else the player's own cycle owns it, so ten smokes
    /// in a row come out as ten different arcs instead of ten identical ones.
    /// </summary>
    /// <summary>
    /// The colour the NEXT grenade off this player will wear. Public because
    /// anything showing a player their own colour -- centre text, a HUD panel,
    /// chat -- has to get it from one place: the step-beats-cycle rule below is
    /// the sort of thing that silently drifts once it exists twice.
    /// </summary>
    public PracticeStepColors.StepColor ThrowColor(ulong steamId)
    {
        return ColorFor(steamId, _system.StateFor(steamId).ThrowColorIndex);
    }

    // Done after the recorder has seen the projectile, because that is what
    // claims the colour for this throw. Before it, the cursor still points at
    // the colour the NEXT grenade will be.
    private void TintSmoke(CEntityInstance entity)
    {
        if (_config.RenderMode || (entity.DesignerName ?? "") != "smokegrenade_projectile")
        {
            return;
        }

        try
        {
            CBaseEntity? thrower = entity.As<CBaseCSGrenadeProjectile>().Thrower.Value;

            if (thrower == null || !thrower.IsValid)
            {
                return;
            }

            IPlayer? player = Core.PlayerManager.GetPlayerFromPawn(
                thrower.As<CBasePlayerPawn>()
            );

            if (player == null || !player.IsValid)
            {
                return;
            }

            if (_system.StateFor(player.SteamID).Colors)
            {
                _replay.TintSmoke(entity, InFlightColor(player.SteamID));
            }
        }
        catch
        {
            // A projectile whose thrower cannot be read is one the recorder
            // has already dropped; a grey smoke is not worth a log line.
        }
    }

    /// <summary>The colour of the throw already in the air.</summary>
    public PracticeStepColors.StepColor InFlightColor(ulong steamId)
    {
        return ColorFor(steamId, _system.StateFor(steamId).InFlightColorIndex);
    }

    /// <summary>
    /// A running execute owns the colour, because it is a fact about the throw
    /// everybody is rehearsing and has to mean the same thing across attempts
    /// and across players. Everywhere else the player's own cycle owns it.
    /// </summary>
    private PracticeStepColors.StepColor ColorFor(ulong steamId, int cycle)
    {
        LineupRecord? loaded = _system.StateFor(steamId).Loaded;

        if (loaded != null)
        {
            PracticeStepColors.StepColor? step = _replay.StepColorFor(loaded.client_id);

            if (step != null)
            {
                return step.Value;
            }
        }

        return PracticeStepColors.For(cycle);
    }

    private string Title(IPlayer player, LineupRecord lineup)
    {
        string name = PracticeLineupUtility.TitleCase(lineup.name);

        // In an execute the colour beats the position in the library walk.
        // Several grenades are up at once and they all look the same in the
        // air, so "you are throwing the cyan one" is the thing that lets a
        // player find their own smoke on the ground afterwards.
        PracticeStepColors.StepColor? step = _replay.StepColorFor(lineup.client_id);

        if (step != null)
        {
            return $"{step.Value.Name.ToUpperInvariant()} - {name}";
        }

        PracticeState state = _system.StateFor(player.SteamID);

        if (state.Results.Count < 2 || state.Index < 0 || state.Index >= state.Results.Count)
        {
            return name;
        }

        if (!PracticeSaveUtility.SameLineup(lineup)(state.Results[state.Index]))
        {
            return name;
        }

        return $"[{state.Index + 1}/{state.Results.Count}] {name}";
    }

    private enum PanelKind
    {
        Title,
        Card,
        Steps,
    }

    // What each panel is currently showing, so an unchanged panel is left
    // alone. Re-sending centre HTML restarts its fade-in, which at sixteen
    // times a second is a strobe rather than a message -- the panel has to be
    // written only when what it says actually changes.
    private readonly Dictionary<(ulong, PanelKind), string> _showing = new();

    // The HTML panel holds for as long as it is told to, so its keepalive can
    // be rare -- and it needs to be, because every write restarts its fade-in.
    private const int PanelHoldMilliseconds = 60000;

    // Half the hold, in ticks, so the two can never drift into a gap.
    private const int StepsKeepAliveTicks = (PanelHoldMilliseconds / 1000 / 2) * 64;

    // Centre text expires on the game's own short schedule and takes no
    // duration, so the card has to be re-sent often to stay up at all. This is
    // only safe because that channel does not animate on write: the same rate
    // on the HTML panel is exactly the strobe this arrangement was made to fix.
    private const int CardKeepAliveTicks = 64;

    private void Send(IPlayer player, PanelKind kind, string? content)
    {
        (ulong, PanelKind) key = (player.SteamID, kind);
        bool had = _showing.TryGetValue(key, out string? showing);

        if (content == null)
        {
            // Cleared the moment it stops being true, rather than left to time
            // out: a stale instruction is worse than no instruction.
            if (had)
            {
                _showing.Remove(key);
                Clear(player, kind);
            }

            return;
        }

        int keepAlive = kind == PanelKind.Steps ? StepsKeepAliveTicks : CardKeepAliveTicks;

        if (had && showing == content && _aimTick % keepAlive != 0)
        {
            return;
        }

        _showing[key] = content;
        Write(player, kind, content);
    }

    private static void Write(IPlayer player, PanelKind kind, string content)
    {
        // Steps take the animating HTML panel, the card takes the quiet one.
        // The panel that flashes on every write is the one whose message is
        // supposed to be changing, and the panel that can be killed in a
        // millisecond is the one that has to vanish the instant it comes true.
        if (kind == PanelKind.Steps)
        {
            player.SendCenterHTML(content, PanelHoldMilliseconds);

            return;
        }

        // Alert is the third place on screen that holds still. It is why the
        // name, the throw details and the outstanding step can sit apart from
        // each other rather than stacking into one block.
        if (kind == PanelKind.Title)
        {
            player.SendAlert(content);

            return;
        }

        player.SendCenter(content);
    }

    // Clearing is a WRITE with the shortest possible life, not a write with the
    // panel's usual hold: sending blank content on the sixty-second hold left
    // an empty panel sitting on screen for a minute.
    private const int PanelClearMilliseconds = 1;

    private void Clear(IPlayer player, PanelKind kind)
    {
        if (kind == PanelKind.Steps)
        {
            player.SendCenterHTML("", PanelClearMilliseconds);

            return;
        }

        // Neither the card nor the title is written blank. Those channels take
        // no duration, so a blank write just starts another full-length message
        // that happens to be empty -- slower to clear than the line it
        // replaced. Writing nothing lets them lapse on the game's schedule.
    }

    private (LineupRecord? lineup, bool onSpot, bool onAngle) Focused(
        IPlayer player,
        CCSPlayerPawn pawn
    )
    {
        Vector origin = pawn.AbsOrigin ?? new Vector(0, 0, 0);
        var at = new Vec3(origin.X, origin.Y, origin.Z);

        IReadOnlyList<LineupRecord> library = Shown(player.SteamID);
        List<LineupRecord> here = PracticeReplay.SpotAt(library, at);
        LineupRecord? loaded = _system.StateFor(player.SteamID).Loaded;
        LineupRecord? aimedAt = LookingAt(pawn, at, library, here, loaded);

        // A drill has already decided what the player is working on, and it
        // stays decided even when they walk off the spot -- the panels are how
        // they find their way back to it, so dropping them there would be
        // exactly backwards.
        LineupRecord? drilling = _drill.Current(player.SteamID);

        if (drilling != null)
        {
            loaded = drilling;
        }

        // Otherwise a loaded lineup only owns the panels while the player is
        // actually at its spot or looking at it. Walk away and the panels go:
        // instructions for a throw you are nowhere near are just something
        // stuck to the screen, and .load is not a commitment to read about it
        // forever.
        if (loaded != null && (drilling != null || here.Contains(loaded) || aimedAt == loaded))
        {
            QAngle eyes = pawn.EyeAngles;
            Vec3 spot = loaded.release.feet_position;

            bool onAngle =
                _replay.AimErrorFrom(loaded, PracticeReplay.EyeOf(pawn), eyes.Y, eyes.X)
                <= ToleranceFor(loaded);

            // Both halves, not just the angle. Saying you are lined up while
            // you stand in the wrong place is worse than saying nothing -- the
            // throw misses and the lineup gets blamed.
            bool onSpot =
                PracticeLineupUtility.StanceMiss(
                    new Vec3(spot.x - origin.X, spot.y - origin.Y, 0f).LengthXY()
                ) == 0f;

            return (loaded, onSpot, onAngle);
        }

        // Nothing loaded here, so nothing is done yet: the panels describe what
        // the player is pointing at or standing on, and the steps line gives
        // them the first thing to do about it.
        if (aimedAt != null)
        {
            return (aimedAt, here.Contains(aimedAt), false);
        }

        if (here.Count == 1)
        {
            return (here[0], true, false);
        }

        return (null, false, false);
    }

    // The reference card: what this throw is and how it is thrown. Stays up
    // the whole time a lineup is in focus, because it is the thing a player
    // reads once and glances back at -- never the thing that nags.
    // Plain text, because the card sits on the channel that does not animate.
    // No escaping needed here for the same reason -- a lineup name is user text
    // and this channel renders it literally, which is exactly what we want.
    // How the throw is made, and whether there is more to read about it. The
    // name is not here -- it has its own channel, which is the whole reason
    // these ended up in three places instead of one.
    private static string Card(LineupRecord lineup, string? drill)
    {
        string details = string.IsNullOrWhiteSpace(lineup.description)
            ? ""
            : "\nWrite-up on the web";

        // While a drill is running, where you are in it belongs next to the
        // throw you are being asked to make -- not in chat, where it scrolls
        // away between attempts.
        string progress = drill == null ? "" : $"\n{drill}";

        return $"{PracticeLineupUtility.TitleCase(PracticeReplay.ThrowHint(lineup))}"
            + $"{details}{progress}";
    }

    // The one step that is not done yet, on the animating channel -- where a
    // flash on each change reads as the instruction CHANGING rather than as the
    // reference card blinking at you. It closes the moment the player is lined
    // up: silence, alongside the crosshair fading out, IS the success signal.
    // CS2 offers exactly two persistent on-screen text channels: centre text
    // and centre HTML. The third (CUserMessageHudMsg, the positioned game_text
    // element) compiles and sends but never renders, so the name takes its own
    // line at the top of the HTML panel rather than a channel of its own.
    // Throw details stay on the other channel entirely, which was the point.
    // How to throw it, and what is left to do. Both belong on the animating
    // panel: they are the lines that CHANGE, so a flash on write reads as the
    // instruction moving on rather than as the title blinking.
    // The step and nothing else. This panel exists to nag and then get out of
    // the way, so it carries only what is still undone.
    private static string? Headline(LineupRecord lineup, bool onSpot, bool onAngle)
    {
        return Steps(onSpot, onAngle);
    }

    private static string? Steps(bool onSpot, bool onAngle)
    {
        if (!onSpot)
        {
            return Instruction("stand in the circle", "#f99e2f");
        }

        if (!onAngle)
        {
            return Instruction("match the crosshair", "#f99e2f");
        }

        return null;
    }

    private static string Instruction(string text, string color)
    {
        return $"<font class='fontSize-m' color='{color}'>"
            + $"{PracticeLineupUtility.TrackedHtml(text)}</font>";
    }

    // Shortest way round the circle, so 359 and 1 are two degrees apart.

    private void OnSecond()
    {
        // Until the session is known, the door policy is "nobody" -- so this
        // comes before everything else that assumes people can get in.
        _session.RetryIfMissing(TimeSpan.FromSeconds(15));
        EndWarmup();
        KeepTheRoundClock();
        RespawnTheDead();
        KeepBotsStanding();
        PruneLive();
        KeepEveryoneStocked();
        ReportOccupancy();
        _system.Tick();
        _playbook.Second();
        _drill.Second();
        _solver.RefreshVisibility();
        // A no-op once the map has answered; see MapCalloutsReporter.Report.
        _callouts.Report(_session.Map);
        DrainLibraryLoads();
        DrainPendingMapLoad();
        KeepWorldsCurrent();
        AfkWatch();
        _ = _api.Second();
    }

    // Nobody stays dead on a practice server. Rejoining while dead, falling off
    // something, or a stray molotov all leave a player spectating a map they
    // came here to throw on -- and no round ever ends to bring them back.
    private void RespawnTheDead()
    {
        foreach (IPlayer player in Core.PlayerManager.GetAllPlayers())
        {
            if (player == null || !player.IsValid || player.IsFakeClient || player.IsAlive)
            {
                continue;
            }

            if (player.Controller.Team is Team.CT or Team.T)
            {
                player.Respawn();
            }
        }
    }

    // Every second rather than only on spawn: a respawn, a team switch and a
    // round reset all hand a player an empty bag, and the cost of checking is
    // one loop over the weapons they already have.
    private int _occupancyTicks;

    // Set by the connect and disconnect hooks, cleared by the send.
    //
    // The hooks flag rather than send because at OnClientDisconnected the
    // leaving player is STILL in Core.PlayerManager.GetAllPlayers() -- a
    // snapshot taken there would report them as present, which is the exact
    // staleness this exists to remove. Waiting for the next tick lets the
    // engine drop them first, and folds a burst of joins into one post.
    //
    // Starts set: the first report is also where this server says whether it
    // is on the relay, and the panel hands out a connect string before then.
    private bool _occupancyDirty = true;

    // On the next tick after somebody comes or goes; otherwise a slow
    // reconciler, because the snapshot is idempotent and the reaper's clocks
    // are measured in minutes.
    private void ReportOccupancy()
    {
        if (!_occupancyDirty && ++_occupancyTicks < OccupancySeconds)
        {
            return;
        }

        SteamRelayReport relay = _relay.Report();

        // This report also tells the panel the server is up. Left dirty rather
        // than dropped, so it goes out the second the relay address exists and
        // not a minute later.
        if (relay.Pending)
        {
            _occupancyDirty = true;
            return;
        }

        _occupancyDirty = false;
        _occupancyTicks = 0;

        var present = new List<ulong>();

        foreach (IPlayer player in Core.PlayerManager.GetAllPlayers())
        {
            if (player != null && player.IsValid && !player.IsFakeClient)
            {
                present.Add(player.SteamID);
            }
        }

        _ = Task.Run(() => _api.Occupancy(present, relay));
    }

    private int _warmupTicks;

    // A practice server is never in warmup. Enforced rather than set once:
    // mp_warmup_end at map load runs before warmup has begun, and the game
    // starts one of its own whenever it feels like it -- on the first connect,
    // on a restart, after a mode cfg lands.
    private void EndWarmup()
    {
        if (--_warmupTicks > 0)
        {
            return;
        }

        CCSGameRules? rules = Core
            .EntitySystem.GetAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules")
            .FirstOrDefault()
            ?.GameRules;

        if (rules == null || !rules.WarmupPeriod)
        {
            return;
        }

        // Not every tick: the command takes a moment to land, and re-issuing it
        // in the meantime achieves nothing.
        _warmupTicks = WarmupRetrySeconds;
        Core.Engine.ExecuteCommand("mp_warmup_end");
    }

    private void KeepEveryoneStocked()
    {
        foreach (IPlayer player in Core.PlayerManager.GetAllPlayers())
        {
            if (player == null || !player.IsValid || player.IsFakeClient)
            {
                continue;
            }

            _system.GiveUtility(player);
        }
    }

    private void OnFastTick()
    {
        _playbook.Tick();
        _solver.Pump();
        _discovery.Pump();
    }

    // A step stands a player on its lineup by the same path .load does, so the
    // teleport, the utility and the preview cannot drift apart.
    private void WirePlaybook()
    {
        _playbook.Load = (steamId, lineup) =>
        {
            IPlayer? player = _system.Find(steamId);

            if (player != null && player.IsValid)
            {
                Apply(player, lineup);
            }
        };

        _playbook.Restrict = only => _replay.LibraryRestriction = only;

        // Off means off, and a drill fades it out across its reps so the last
        // one is thrown off what the player has actually learned.
        _replay.AimVisibility = steamId =>
            _system.StateFor(steamId).Crosshair ? _drill.Assist(steamId) : 0f;

        _playbook.Chat = message =>
            Core.PlayerManager.SendChat($" {ChatColors.Green}{message}".Colored());

        _playbook.Tell = (steamId, message) => Tell(steamId, $" {ChatColors.Green}{message}");

        _playbook.Center = (steamId, message) =>
        {
            IPlayer? player = _system.Find(steamId);

            if (player != null && player.IsValid)
            {
                player.SendCenter(message);
            }
        };
    }

    // A drill stands a player on its lineup by the same path .load does, and
    // says so only to them: several people drill in one server.
    private void WireDrill()
    {
        _drill.Load = (steamId, lineup) =>
        {
            IPlayer? player = _system.Find(steamId);

            if (player == null || !player.IsValid || !_config.ReplayEnabled)
            {
                return false;
            }

            Apply(player, lineup);

            return true;
        };

        _drill.Rearm = (steamId, lineup) =>
        {
            IPlayer? player = _system.Find(steamId);

            if (player != null && player.IsValid)
            {
                _replay.GiveUtility(player, lineup.utility_type);
            }
        };

        _drill.Tell = (steamId, message) => Tell(steamId, $" {ChatColors.Green}{message}");

        _drill.Note = (steamId, message) => Tell(steamId, $" {ChatColors.Grey}{message}");

        _drill.Center = (steamId, message) =>
        {
            IPlayer? player = _system.Find(steamId);

            if (player != null && player.IsValid)
            {
                player.SendCenter(message);
            }
        };
    }

    // A run ends with the player who was in it: the map is still standing, but
    // nobody is left to be teleported or told anything.
    private void OnPlayerGone(ulong steamId)
    {
        SendHeldSaves(steamId);
        _drill.Forget(steamId);
        _system.Forget(steamId);
        _afk.Forget(steamId);

        _replay.ForgetPlayer(steamId);
        _shown.Remove(steamId);
        _standingIn.Remove(steamId);
        _hintedAt.Remove(steamId);
        _showing.Remove((steamId, PanelKind.Title));
        _showing.Remove((steamId, PanelKind.Card));
        _showing.Remove((steamId, PanelKind.Steps));
    }

    // Isolated and never inlined so the JIT resolves OnCustomHudClicked only
    // here: on a SwiftlyS2 older than 1.4.6-beta.9 the type does not exist, and
    // touching it anywhere inside Load would take the whole plugin down instead
    // of just the HUD. Losing the panel and keeping centre text is the point of
    // having both.
    // Isolated so the JIT resolves CCSCustomHudLayout only here.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private HudKit? ResolveHud()
    {
        try
        {
            return _serviceProvider.GetRequiredService<HudKit>();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                "custom hud unavailable on this SwiftlyS2 build ({Reason}); panels stay on centre text",
                exception.Message
            );

            return null;
        }
    }

    // Only ever called when _hud resolved, which is the same thing as the custom
    // hud types existing. The guard has to sit at the CALL: naming
    // OnCustomHudClicked anywhere in here means the JIT resolves it as it
    // compiles this method, so a try/catch inside would never get to run.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WireHudClicks()
    {
        _hudClickHandler = _hud!.OnClicked;
        Core.Event.OnCustomHudClicked += _hudClickHandler;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void UnwireHudClicks()
    {
        if (_hudClickHandler == null)
        {
            return;
        }

        Core.Event.OnCustomHudClicked -= _hudClickHandler;
        _hudClickHandler = null;
    }

    // Swiftly's client events carry a slot, not a steam id.
    private void ForPlayer(int playerId, Action<ulong> action)
    {
        IPlayer? player = Core.PlayerManager.GetPlayer(playerId);

        if (player == null || !player.IsValid || player.IsFakeClient)
        {
            return;
        }

        action(player.SteamID);
    }

    private void OnMapLoad(string mapName)
    {
        // First: settling the old map's saves below must see the new one.
        _api.Map = mapName;

        // A take does not survive the level it was staged on: its camera and
        // its thrower's pawn went with the map.
        _director.Reset(null);
        _hud?.Reset();
        _afk.Reset();
        _menus.Clear();
        _shown.Clear();
        _standingIn.Clear();
        _pipSlots.Clear();
        _pipSpots.Clear();
        UnzoomEveryone();
        EndFollowEveryone();
        ForgetLive();
        ForgetStacks();
        ForgetEveryVerdict();
        _mapChoices.Clear();
        _earlier.Clear();
        _flashes.Clear();
        // A save held for a smoke on the old map stops now: the panel has moved
        // on, and would file it under this one.
        _voxels.Reset();
        _recorder.Reset();
        _playbook.Reset();
        _drill.Reset();
        _score.Reset();
        _system.Reset();
        // A calibration is a statement about one map's collision mesh, so it
        // does not survive the mesh being replaced. Nor does a discovery.
        _solver.Reset();
        _discovery.Abort("the server changed map");

        // Anything that did survive the map change is despawned outright, and
        // the handles are dropped either way -- a stale handle can be recycled
        // into a NEW entity, which makes despawning it later actively harmful.
        _replay.SweepMarkers();

        if (!LineupBots.SpotsSurviveLoad(_library.Map, mapName))
        {
            _bots.Clear();
        }

        _library.SetMap(mapName);
        _session.WorkshopId = Core.Engine.WorkshopId;
        _session.Map = mapName;
        _callouts.MapLoaded();

        ApplyPracticeCfg();


        RefreshEverything();
    }

    // The panel is the only source of both the roster and the library, so a
    // refresh is one round trip followed by one per connected player.
    //
    // Pushed is the panel or the player asking outright, which says the rows in
    // hand are behind; the drain's own asks are not, and give way to whatever
    // the player is in the middle of.
    private void RefreshAndShow(ulong steamId, bool pushed)
    {
        // The map this fetch is answering for. Compared again when it lands,
        // because a changelevel in between makes the answer worthless.
        string map = _library.Map;

        if (string.IsNullOrEmpty(map))
        {
            return;
        }

        LibraryLoad load = LibraryLoadFor(steamId);
        DateTime now = DateTime.UtcNow;

        // At most one in flight per player. A pushed refresh cannot ride the
        // one already out -- that request predates whatever the panel is
        // telling us about -- so it is re-asked the moment this one lands.
        if (
            load.FetchingSince != null
            && !PracticeLibraryLoadUtility.IsFetchExpired(load.FetchingSince.Value, now)
        )
        {
            load.Requeue |= pushed;
            return;
        }

        load.FetchingSince = now;

        _library.Refresh(steamId, count => LibraryLanded(steamId, map, count, pushed));
    }

    private void LibraryLanded(ulong steamId, string map, int count, bool pushed)
    {
        LibraryLoad load = LibraryLoadFor(steamId);

        load.FetchingSince = null;

        bool requeue = load.Requeue;
        load.Requeue = false;

        // Left while the panel was answering. Marking them done would outlive
        // them: the entry is keyed by steam id, and a rejoin would be skipped
        // by the drain.
        if (_system.Find(steamId) == null)
        {
            _libraryLoads.Remove(steamId);
            return;
        }

        // Below zero is "could not reach the panel", or the map moved under the
        // request. Deliberately not marked, so the drain asks again -- but on a
        // widening delay: a panel that is down stays down, and one request per
        // player per second for the life of the server is a storm, not a retry.
        // An empty library IS an answer.
        if (count < 0)
        {
            load.Failures++;
            load.RetryAt = DateTime.UtcNow + PracticeLibraryLoadUtility.RetryDelay(load.Failures);
            return;
        }

        load.Failures = 0;
        load.RetryAt = null;
        load.LoadedFor = map;

        _shown.Remove(steamId);

        if (pushed)
        {
            DropRemoved(steamId, _library.For(steamId));
        }

        if (count > 0)
        {
            IReadOnlyList<LineupRecord> library = _library.For(steamId);

            ShowWorldFor(steamId);

            // .next and .prev walk state.Results, and a refresh never filled it
            // -- so every lineup on the map was drawn and none of them could be
            // stepped through until the player ran a search. If they can SEE
            // them, they can walk them.
            //
            // Only when there is nothing to lose: a refresh comes at a moment
            // nobody chose, a panel push for somebody else's delete included, and
            // replacing the results of a .load or a target picked off the minimap
            // turns somebody's walk into the whole map halfway through it.
            PracticeState state = _system.StateFor(steamId);

            if (state.Results.Count == 0)
            {
                state.Results.Clear();
                state.Results.AddRange(library);
                state.Index = -1;

                if (!pushed)
                {
                    string walk = UseHud(steamId) ? "TAB ▸ Lineups" : ".next";

                    Tell(
                        steamId,
                        $" {ChatColors.Green}{count} lineup(s) {ChatColors.Grey}on "
                            + $"{ChatColors.Default}{map} {ChatColors.Grey}-- "
                            + $"{ChatColors.Default}{walk}{ChatColors.Grey} to walk them"
                    );
                }
            }
        }

        if (requeue)
        {
            RefreshAndShow(steamId, pushed: true);
        }
    }

    // The panel pushes a refresh when a lineup is archived, deleted or hidden,
    // and the fresh library no longer has it -- but the player can still be
    // holding it, aiming at its ring or walking it in their results.
    private void DropRemoved(ulong steamId, IReadOnlyList<LineupRecord> library)
    {
        HashSet<string> kept = library
            .Select(row => row.id)
            .Where(PracticeLineupUtility.IsPanelId)
            .Select(id => id!)
            .ToHashSet();

        bool Gone(LineupRecord row) => PracticeLineupUtility.IsPanelId(row.id) && !kept.Contains(row.id!);

        PracticeState state = _system.StateFor(steamId);

        state.Index = PracticeSaveUtility.PruneResults(state.Results, state.Index, Gone);
        PracticeSaveUtility.RefreshResults(state.Results, library);

        if (state.Loaded != null && Gone(state.Loaded))
        {
            LineupRecord gone = state.Loaded;

            state.Loaded = null;
            state.Index = -1;
            _replay.ClearGhosts(steamId);

            IPlayer? player = _system.Find(steamId);

            if (player != null && player.IsValid)
            {
                Toast(player, $"{PracticeLineupUtility.TitleCase(DrillUtility.Name(gone))} was removed on the panel");
            }
        }

        // Last: moving a drill on loads its next step.
        _drill.LineupsRemoved(steamId, Gone);
    }

    // A player's markers are their own, drawn from their library after their
    // own filters, so nothing here has to care who else is connected. Free
    // when nothing changed, which is what lets the second tick call it.
    private void ShowWorldFor(ulong steamId)
    {
        if (_config.RenderMode)
        {
            return;
        }

        IPlayer? player = _system.Find(steamId);

        if (player == null || !player.IsValid)
        {
            return;
        }

        _replay.ShowWorld(player, Shown(steamId));
    }

    // Filters, a library edit, an execute starting or ending: all of them
    // change what a player should be looking at, and none of them say so.
    private void KeepWorldsCurrent()
    {
        KeepPracticeCfg();

        if (_config.RenderMode)
        {
            return;
        }

        _replay.SyncViewers();
        KeepSpawnsShown();

        foreach (ulong steamId in _system.ConnectedSteamIds())
        {
            ShowWorldFor(steamId);
        }
    }

    private LibraryLoad LibraryLoadFor(ulong steamId)
    {
        if (!_libraryLoads.TryGetValue(steamId, out LibraryLoad? load))
        {
            load = new LibraryLoad();
            _libraryLoads[steamId] = load;
        }

        return load;
    }

    /**
     * Everybody in the server ends up holding the library for the map they are
     * standing in, without anybody having typed .load.
     *
     * Driven off the second tick for the same reason the pending map load is:
     * a changelevel puts every client through its own reconnect, and a client
     * event that fires on the wrong side of it either finds no players yet or
     * fetches the map the server is leaving. Both used to end with a player
     * arriving on a new map to an empty library and no markers. Reconciling
     * costs one lookup per player per second and does not care which hook fired.
     *
     * What it costs the PANEL is decided by PracticeLibraryLoadUtility: a hit
     * once per map per player, and after a failure a widening wait rather than
     * another request every second.
     */
    private void DrainLibraryLoads()
    {
        string map = _library.Map;

        if (string.IsNullOrEmpty(map))
        {
            return;
        }

        List<ulong> connected = _system.ConnectedSteamIds();

        // Entries outlive the disconnect hook in both directions -- the leaving
        // player is still on the roster when it fires, and one the engine has
        // already invalidated never resolves there at all -- so the roster this
        // loop is holding anyway is the only thing that cannot go stale.
        foreach (ulong gone in _libraryLoads.Keys.Where(id => !connected.Contains(id)).ToList())
        {
            _libraryLoads.Remove(gone);
        }

        DateTime now = DateTime.UtcNow;

        foreach (ulong steamId in connected)
        {
            _libraryLoads.TryGetValue(steamId, out LibraryLoad? load);

            if (
                !PracticeLibraryLoadUtility.ShouldFetch(
                    map,
                    load?.LoadedFor,
                    load?.FetchingSince,
                    load?.RetryAt,
                    now
                )
            )
            {
                continue;
            }

            RefreshAndShow(steamId, pushed: false);
        }
    }

    private void RefreshEverything()
    {
        _ = Task.Run(async () =>
        {
            await _session.Refresh();
            await _api.Drain();
        });

        foreach (IPlayer player in Core.PlayerManager.GetAllPlayers())
        {
            if (player != null && player.IsValid && !player.IsFakeClient)
            {
                RefreshAndShow(player.SteamID, pushed: true);
            }
        }
    }

    private void OnSessionRefreshed(PracticeSessionData session)
    {
        if (string.IsNullOrEmpty(session.password))
        {
            _logger.LogWarning(
                "practice session {session} carries no password; the connect hook has nothing to present",
                session.id
            );
            return;
        }

        SetPasswordBuffer(session.password);

        // The buffer only substitutes this password into the connect call --
        // the server still has to be the one asking for it. Without this the
        // hook hands over a password sv_password never heard of, and every
        // assigned player is turned away with "bad password".
        if (!TrySetConVar("sv_password", session.password))
        {
            _logger.LogError(
                "could not set sv_password; assigned players will be rejected"
            );
            return;
        }

        _logger.LogInformation(
            "practice session {session} password applied to sv_password",
            session.id
        );
    }

    // The state a practice server has to be in, applied by the plugin rather
    // than a game mode cfg: a practice server may be a third-party dedicated
    // box that no mode was ever selected for, and without this it sits in
    // warmup with no money and no utility.
    private const int OccupancySeconds = 60;
    private const int WarmupRetrySeconds = 3;

    private const float CfgReapplySeconds = 3f;

    private static readonly string[] PracticeCfg = new[]
    {
        "sv_cheats 1",
        // A render (and a lineup drill) respawns the player on a loop and
        // teleports them onto spots -- both of which cs2 counts as suicides in
        // competitive rules and then kicks "for suiciding too many times".
        // mp_autokick governs the idle/teamkill/suicide auto-kick; off is what
        // the duel cfg uses for the same continuous-respawn reason.
        "mp_autokick 0",
        "mp_disconnect_kills_players 0",
        // Nothing ends the round: a kill or an expired timer would reset
        // everyone mid-lineup.
        "mp_ignore_round_win_conditions 1",
        "mp_warmuptime 1",
        "mp_warmup_pausetimer 0",
        "mp_halftime 0",
        "mp_match_can_clinch 0",
        "mp_team_intro_time 0",
        "mp_round_restart_delay 0",
        "mp_warmup_end",
        "mp_freezetime 0",
        "mp_roundtime 60",
        "mp_roundtime_defuse 60",
        "mp_respawn_immunitytime 0",
        "mp_buy_anywhere 0",
        "mp_buytime 0",
        "mp_maxmoney 65535",
        "mp_startmoney 65535",
        "mp_afterroundmoney 65535",
        "mp_death_drop_gun 0",
        "mp_death_drop_grenade 0",
        "mp_solid_teammates 0",
        "mp_teammates_are_enemies 0",
        "sv_grenade_trajectory_prac_pipreview 1",
        // This is what keeps the practice camera up after the grenade lands,
        // which is the only way to watch a smoke actually bloom -- the pip
        // above turns the camera on, this decides how long it and the trail
        // survive it. Setting it to 0 to suppress the engine's team-coloured
        // trail took the bloom view with it. Longer than the ten it was
        // before: a smoke detonates and then takes a couple of seconds to
        // fill, and the point is to see the end of that, not the start.
        "sv_grenade_trajectory_prac_trailtime " + EngineTrailSeconds,
        // Valve's own map-guide editor. Every annotation_* command is client
        // side, so a plugin can never draw one for a player -- but this cvar
        // decides whether they may draw their own, and it ships at view-only.
        // On a practice server there is no reason to withhold the editor.
        "sv_allow_annotations_access_level 2",
        "sv_infinite_ammo 1",
        "ammo_grenade_limit_total 5",
        "sv_full_alltalk 1",
        "tv_enable 0",
    };

    // After PracticeCfg on a render server: the engine's practice camera and
    // trail would be filmed over the shot.
    private static readonly string[] RenderCfg = new[]
    {
        "sv_grenade_trajectory_prac_pipreview 0",
        "sv_grenade_trajectory_prac_trailtime 0",
        // What writes "Slow server frame" in red across a corner of the film.
        "engine_frametime_warnings_enable 0",
    };

    // Said with every render server's log, so a film that still shows the
    // warning says whether the setting took.
    private void SayFrameWarnings()
    {
        foreach (string name in new[] { "engine_frametime_warnings_enable", "sv_long_frame_ms" })
        {
            string value = "not found";

            try
            {
                value = Core.ConVar.FindAsString(name)?.ValueAsString ?? value;
            }
            catch (Exception error)
            {
                _logger.LogWarning(error, "unable to read {name}", name);
            }

            _logger.LogInformation("render server: {name} is {value}", name, value);
        }
    }

    private void ApplyPracticeCfg()
    {
        // Twice, and the second one is the one that usually takes. On a map
        // change the tick after load is before warmup has begun, so
        // mp_warmup_end there ends nothing and the server sits in a countdown.
        Core.Scheduler.NextTick(() => RunPracticeCfg());
        Core.Scheduler.DelayBySeconds(CfgReapplySeconds, () => RunPracticeCfg());
    }

    // Freeze time is the one cvar a restart can beat us to. The cfg above lands
    // a tick after the map loads and again three seconds later, and a restart
    // inside that window begins its countdown with whatever the map's own cfg
    // left behind -- so it is asserted again as each round begins, where nothing
    // can exec over it afterwards.
    private void KeepRoundsMoving()
    {
        Core.Engine.ExecuteCommand("mp_freezetime 0;mp_warmup_pausetimer 0;mp_warmup_end");

        // A new round puts the map's entities back, buy zones included, and a
        // beat later than the event that announces it.
        Core.Scheduler.NextTick(RemoveBuyZones);
    }

    // Nobody is here but the thrower unless somebody has asked for a bot to
    // throw at. Kept out of PracticeCfg because that list is re-run on every
    // map change and twice on load, and a bot placed to practise against must
    // not be swept away by housekeeping a second later.
    private const int EngineTrailSeconds = 20;

    private static readonly string[] NoBotsCfg = new[] { "bot_quota 0", "bot_kick" };

    // What a bot is for here: something to flash and to blow up, that stays
    // where it was put. bot_zombie stops them walking off the spot, and
    // bot_join_after_player stops the quota filling itself the moment somebody
    // connects.
    private static readonly string[] BotsCfg = new[]
    {
        "bot_quota_mode normal",
        "bot_join_after_player 0",
        "bot_zombie 1",
        "bot_stop 1",
        "bot_freeze 1",
        "bot_chatter off",
        "mp_limitteams 0",
        "mp_autoteambalance 0",
    };

    // Every one of these is cheat protected, so cheats are asserted in the
    // same breath: said while they are off, the server answers "change
    // ignored" and the bots it then adds are the ordinary kind, which walk off
    // and shoot back.
    private void HoldBotsStill()
    {
        Core.Engine.ExecuteCommand("sv_cheats 1;" + string.Join(";", BotsCfg));
        Core.Engine.ExecuteCommand($"bot_quota {_bots.Count}");
    }

    // An empty server that hibernates wakes up with its game cvars back at
    // their defaults -- cheats off, the round rules live, bots filling the
    // teams -- and nothing about a player joining says so. Cheats being off is
    // the one of those that is never true here otherwise, so it is the tell.
    private void KeepPracticeCfg()
    {
        try
        {
            if (Core.ConVar.Find<bool>("sv_cheats")?.Value != false)
            {
                return;
            }
        }
        catch
        {
            return;
        }

        _logger.LogInformation("the practice cvars were reset under us; applying them again");
        RunPracticeCfg();
    }

    private void RunPracticeCfg()
    {
        Core.Engine.ExecuteCommand(string.Join(";", PracticeCfg));

        if (_config.RenderMode)
        {
            Core.Engine.ExecuteCommand(string.Join(";", RenderCfg));
            Core.Scheduler.DelayBySeconds(1f, SayFrameWarnings);
        }

        // The cfg runs twice on a load; the second can land after a discovery
        // has brought in the bot that owns its grenades.
        if (_bots.Count == 0 && !_discovery.IsBusy)
        {
            Core.Engine.ExecuteCommand(string.Join(";", NoBotsCfg));
        }
        else
        {
            HoldBotsStill();
        }

        RemoveBuyZones();

        // The map change did not take the session with it, and sv_password is
        // the one thing here that is per-session rather than per-map.
        PracticeSessionData? session = _session.Current;

        if (session != null && !string.IsNullOrEmpty(session.password))
        {
            TrySetConVar("sv_password", session.password);
        }
    }

    private bool TrySetConVar(string name, string value)
    {
        try
        {
            var conVar = Core.ConVar.Find<string>(name);

            if (conVar == null)
            {
                return false;
            }

            conVar.Value = value;
            return true;
        }
        catch (Exception error)
        {
            _logger.LogWarning(error, "failed setting convar {Name}", name);
            return false;
        }
    }
}
