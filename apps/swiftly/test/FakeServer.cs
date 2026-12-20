using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using FiveStack;
using FiveStack.Entities;
using FiveStack.Enums;
using FiveStack.Utilities;
using Microsoft.Extensions.Logging.Abstractions;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Commands;
using SwiftlyS2.Shared.Convars;
using SwiftlyS2.Shared.EntitySystem;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.Scheduler;
using SwiftlyS2.Shared.SchemaDefinitions;
using SwiftlyS2.Shared.Schemas;
using SwiftlyS2.Shared.Services;
using SwiftlyS2.Shared.Translation;
using Xunit;

// The plugin reaches the engine through statics, so nothing else may run with it.
[CollectionDefinition(Name, DisableParallelization = true)]
public class FakeServerCollection
{
    public const string Name = "a server with a fake engine";
}

// The plugin's own systems on a 2v2 in play, with a fake engine under them that
// pauses, ticks, times and talks to players.
public sealed class FakeServer : IDisposable
{
    public const string Player1 = "76561198000000001";
    public const string Player2 = "76561198000000002";
    public const string Player3 = "76561198000000003";
    public const string Player4 = "76561198000000004";
    public const string Coach = "76561198000000005";

    private sealed record Delay(float Seconds, Action Run, CancellationTokenSource Cancel);

    private readonly ConcurrentQueue<Action> _ticks = new();
    private readonly List<Delay> _delays = new();
    private readonly List<Delay> _repeats = new();
    private readonly List<IPlayer> _players = new();
    private readonly Dictionary<ulong, List<string>> _told = new();
    private readonly Channel<(
        Guid MatchId,
        Guid MapId,
        MatchEvents.EventData<Dictionary<string, object>> Payload
    )> _published = Channel.CreateUnbounded<(
        Guid,
        Guid,
        MatchEvents.EventData<Dictionary<string, object>>
    )>();

    public readonly List<string> Commands = new();
    public readonly RoundRestoreState Restore = new();
    public readonly MatchData Data;
    public readonly MatchMap Map;
    public readonly MatchManager Match;
    public readonly TimeoutSystem Timeouts;
    public readonly GameBackUpRounds Backups;
    public readonly EnvironmentService Environment;
    public readonly SurrenderSystem Surrender;
    public readonly CameraSystem Cameras;
    public readonly MatchEvents Events;
    public readonly GameDemos Demos;
    public readonly VoiceCapture Voice;
    public readonly FakeVoice Microphones = new();
    public readonly WarningLog<VoiceCapture> VoiceLog = new();

    private readonly MatchService _matchService = Bare<MatchService>();
    private readonly CCSGameRules _rules = Fake.Of<CCSGameRules>();
    private readonly IEngineService _engine;
    private EventDelegates.OnClientKeyStateChanged? _keys;
    private ulong _sessions;
    private OneEntity _entities = null!;
    private readonly string _gameDirectory = Directory
        .CreateTempSubdirectory("fivestack-fake-server")
        .FullName;

    public FakeServer(eMapStatus status = eMapStatus.Live)
    {
        Directory.CreateDirectory(Path.Join(_gameDirectory, "csgo"));

        _engine = Fake.Of<IEngineService>(fake =>
            fake.On = (name, args) =>
            {
                if (name == "ExecuteCommand")
                {
                    Execute((string)args[0]!);
                }

                return null;
            }
        );

        ISwiftlyCore core = Core();

        MatchUtility.Initialize(core);
        MatchUtility.InvalidateCache();
        TimerUtility.Initialize(core);
        SetStatic(typeof(HibernationUtility), "_core", core);
        FiveStackPlugin.ConnectRoles = new ConnectRoleBook();

        Environment = Bare<EnvironmentService>();

        MatchService matchService = _matchService;
        Set(matchService, "_core", core);
        Set(matchService, "_environmentService", Environment);

        GameServer gameServer = new GameServer(
            core,
            NullLogger<GameServer>.Instance,
            null!,
            Environment,
            matchService
        );

        MatchEvents events = Bare<MatchEvents>();
        Events = events;
        Set(events, "_logger", NullLogger<MatchEvents>.Instance);
        Set(events, "_environmentService", Environment);
        Set(events, "_matchService", matchService);
        Set(events, "_mapStatusClock", new MapStatusClock());
        Set(events, "_restore", Restore);
        Set(events, "_publishQueue", _published);
        Set(events, "_sent", new ConcurrentDictionary<string, int>());
        Set(
            events,
            "_pendingMessages",
            new ConcurrentDictionary<
                Guid,
                (MatchEvents.EventData<Dictionary<string, object>> Event, DateTime Timestamp)
            >()
        );

        CoachSystem coaches = new CoachSystem(NullLogger<CoachSystem>.Instance, matchService);
        CaptainSystem captains = new CaptainSystem(
            NullLogger<CaptainSystem>.Instance,
            events,
            gameServer,
            matchService
        );
        IServiceProvider services = new Votes(() =>
            new VoteSystem(NullLogger<VoteSystem>.Instance, matchService, gameServer, captains)
        );
        Cameras = new CameraSystem(
            NullLogger<CameraSystem>.Instance,
            gameServer,
            matchService,
            core.Localizer
        );

        Backups = new GameBackUpRounds(
            core,
            NullLogger<GameBackUpRounds>.Instance,
            events,
            gameServer,
            matchService,
            services,
            Environment,
            Restore
        );
        Timeouts = new TimeoutSystem(
            core,
            NullLogger<TimeoutSystem>.Instance,
            events,
            gameServer,
            matchService,
            Backups,
            services,
            coaches,
            captains,
            Cameras
        );
        ReadySystem ready = new ReadySystem(
            NullLogger<ReadySystem>.Instance,
            gameServer,
            matchService,
            coaches,
            captains,
            Cameras
        );
        Surrender = new SurrenderSystem(
            NullLogger<ReadySystem>.Instance,
            events,
            matchService,
            gameServer,
            services,
            Environment
        );
        Demos = new GameDemos(
            core,
            NullLogger<GameDemos>.Instance,
            gameServer,
            matchService,
            Environment
        );
        Set(Demos, "_rootDir", _gameDirectory);
        Voice = new VoiceCapture(core, VoiceLog, matchService, gameServer, Demos);

        Match = new MatchManager(
            NullLogger<MatchManager>.Instance,
            core,
            events,
            gameServer,
            Backups,
            Demos,
            Voice,
            new KnifeSystem(
                NullLogger<KnifeSystem>.Instance,
                gameServer,
                events,
                matchService,
                Environment
            ),
            ready,
            captains,
            Environment,
            Timeouts,
            Surrender,
            matchService,
            new RankSystem(core, NullLogger<RankSystem>.Instance, matchService),
            new AvatarSystem(NullLogger<AvatarSystem>.Instance, core, Environment),
            core.Localizer
        );

        Map = new MatchMap
        {
            id = Guid.NewGuid(),
            status = status.ToString(),
            lineup_1_side = "CT",
            lineup_2_side = "TERRORIST",
            rounds = Enumerable
                .Range(0, 30)
                .Select(round => new BackupRound { round = round, backup_file = $"round {round}" })
                .ToArray(),
        };
        Data = new MatchData
        {
            id = Guid.NewGuid(),
            lineup_1_id = Guid.NewGuid(),
            lineup_2_id = Guid.NewGuid(),
            current_match_map_id = Map.id,
            match_maps = [Map],
            options = new MatchOptions
            {
                type = "Competitive",
                mr = 12,
                halftime_pausematch = true,
            },
        };
        Data.lineup_1 = Lineup(Data.lineup_1_id, Player1, Player2);
        Data.lineup_2 = Lineup(Data.lineup_2_id, Player3, Player4);
        Data.lineup_1.coach_steam_id = Coach;

        Match.Init(Data);
        Set(Match, "_activeMapId", (Guid?)Map.id);
        Set(Match, "_currentMapStatus", status);
        Set(matchService, "_currentMatch", Match);

        // Already recording, as going live would name the demo after the engine's map.
        File.Create(DemoLock).Dispose();

        Join(Player1, Team.CT);
        Join(Player2, Team.CT);
        Join(Player3, Team.T);
        Join(Player4, Team.T);

        RoundsPlayed = 5;
        Frozen = true;
    }

    // Whether CS2 is holding, or about to hold, the round for a resume.
    public bool EnginePaused
    {
        get => Rules.Ref<bool>("MatchWaitingForResume");
        set => Rules.SetRef("MatchWaitingForResume", value);
    }

    // Right after a load the game rules can't always be found yet.
    public bool RulesReadable
    {
        set
        {
            _entities.Readable = value;
            MatchUtility.InvalidateCache();
        }
    }

    public bool Frozen
    {
        set => Rules.SetRef("FreezePeriod", value);
    }

    public int RoundsPlayed
    {
        set => Rules.SetRef("TotalRoundsPlayed", value);
    }

    public int Overtime
    {
        set => Rules.SetRef("OvertimePlaying", value);
    }

    public bool TacticalTimeout
    {
        set => Rules.SetRef("CTTimeOutActive", value);
    }

    public int ServerTick
    {
        set => Fake.From(_engine).SetRef("GlobalVars", new CGlobalVars { TickCount = value });
    }

    private Fake Rules => Fake.From(_rules);

    private string DemoLock =>
        (string)
            typeof(GameDemos)
                .GetMethod("GetLockFilePath", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(Demos, [Data.id])!;

    // Going live with a demo of our own.
    public void GoLive()
    {
        File.Delete(DemoLock);
        Match.UpdateMapStatus(eMapStatus.Live);
        Tick();
    }

    // The api's answer, up to where the plugin needs the engine's map.
    public void Refetch()
    {
        Data.match_maps = [];
        Match.SetupMatch(Data);
        Data.match_maps = [Map];
    }

    public bool WatchesKeys => _keys != null;

    public void Key(string steamId, bool pressed = true)
    {
        _keys?.Invoke(
            Fake.Of<IOnClientKeyStateChangedEvent>(key =>
            {
                key.Values["PlayerId"] = Slot(steamId);
                key.Values["Pressed"] = pressed;
            })
        );
    }

    public int Slot(string steamId)
    {
        return _players.FindIndex(player => player.SteamID.ToString() == steamId);
    }

    public IPlayer Join(string steamId, Team team)
    {
        List<string> told = new();
        IPlayer player = Fake.Of<IPlayer>(fake =>
        {
            fake.Values["SteamID"] = ulong.Parse(steamId);
            fake.Values["SessionId"] = ++_sessions;
            fake.Values["Name"] = steamId;
            fake.Values["IsValid"] = true;
            fake.Values["PlayerLanguage"] = Language.English;
            fake.Values["Controller"] = Fake.Of<CCSPlayerController>(controller =>
            {
                controller.Values["Team"] = team;
                controller.Values["PlayerName"] = steamId;
            });
            fake.On = (name, args) =>
            {
                if (name.StartsWith("Send"))
                {
                    told.Add((string)args[0]!);
                }

                return null;
            };
        });

        _players.Add(player);
        _told[player.SteamID] = told;

        return player;
    }

    public IPlayer Staff(string steamId, Team team)
    {
        IPlayer staff = Join(steamId, team);
        FiveStackPlugin.ConnectRoles.Offer(ulong.Parse(steamId), Data.id, "admin");
        FiveStackPlugin.ConnectRoles.Claim(ulong.Parse(steamId), Data.id);

        return staff;
    }

    public IPlayer Player(string steamId)
    {
        return _players.First(player => player.SteamID.ToString() == steamId);
    }

    public void Leave(string steamId)
    {
        _players.RemoveAll(player => player.SteamID.ToString() == steamId);
    }

    public List<(string SteamId, string Name)> Connected =>
        _players.Select(player => (player.SteamID.ToString(), player.Name)).ToList();

    public int TimeoutsUsed(Guid lineup)
    {
        return ((ReconnectTimeouts)Get(Timeouts, "_reconnectTimeouts")!).Used(lineup);
    }

    public void Acknowledge()
    {
        ((System.Collections.IDictionary)Get(Events, "_pendingMessages")!).Clear();
    }

    // An event the api has not acknowledged, which is sent again until it has.
    public void Unacknowledged(string name)
    {
        var pending =
            (ConcurrentDictionary<
                Guid,
                (MatchEvents.EventData<Dictionary<string, object>> Event, DateTime Timestamp)
            >)
                Get(Events, "_pendingMessages")!;

        pending[Guid.NewGuid()] = (
            new MatchEvents.EventData<Dictionary<string, object>>
            {
                data = new Dictionary<string, object> { { "event", name } },
            },
            DateTime.UtcNow
        );
    }

    public string GameDirectory => _gameDirectory;

    // What a player was sent since they were last asked about.
    public List<string> Told(IPlayer player)
    {
        List<string> told = _told[player.SteamID].ToList();
        _told[player.SteamID].Clear();

        return told;
    }

    public void Tick()
    {
        while (_ticks.TryDequeue(out Action? action))
        {
            action();
        }
    }

    public bool Waits(float seconds)
    {
        return _delays.Any(delay => delay.Seconds == seconds && !delay.Cancel.IsCancellationRequested);
    }

    public void Elapse(float seconds)
    {
        foreach (
            Delay delay in _delays
                .Where(delay => delay.Seconds == seconds && !delay.Cancel.IsCancellationRequested)
                .ToList()
        )
        {
            _delays.Remove(delay);
            delay.Run();
        }

        Tick();
    }

    // Every timer that is running, whenever it is due.
    public void ElapseAll()
    {
        foreach (Delay delay in _delays.Where(delay => !delay.Cancel.IsCancellationRequested).ToList())
        {
            _delays.Remove(delay);
            delay.Run();
        }

        Tick();
    }

    // A pass of every repeating timer. SwiftlyS2 runs the first at once.
    public void Repeat()
    {
        foreach (Delay repeat in _repeats.Where(repeat => !repeat.Cancel.IsCancellationRequested).ToList())
        {
            repeat.Run();
        }

        Tick();
    }

    public List<Dictionary<string, object>> Published(string name)
    {
        List<Dictionary<string, object>> published = new();

        while (_published.Reader.TryRead(out var message))
        {
            if ((string)message.Payload.data!["event"] == name)
            {
                published.Add((Dictionary<string, object>)message.Payload.data["data"]);
            }
        }

        return published;
    }

    public void Offline()
    {
        System.Environment.SetEnvironmentVariable("OFFLINE_MODE", "true");
    }

    // What the api sends for Restart Map. Warmup tags each player, which takes the
    // engine, so nobody is on the server for it.
    public void RestartMap()
    {
        FiveStackPlugin plugin = Bare<FiveStackPlugin>();
        Set(plugin, "_matchService", _matchService);
        Set(plugin, "_gameBackupRounds", Backups);
        _players.Clear();

        plugin.SetMatchState(
            Fake.Of<ICommandContext>(context => context.Values["Args"] = new[] { "Warmup" })
        );
        Tick();
    }

    // A pause as the plugin makes one, on the engine and on the map.
    public void PausedFor(ePauseReason reason)
    {
        EnginePaused = true;
        Set(Match, "_currentMapStatus", eMapStatus.Paused);
        Set(Match, "_pauseReason", (ePauseReason?)reason);
    }

    public void TeamsOweAResume()
    {
        Set(Timeouts, "_requiresTeamResumeForCurrentPause", true);
        Pending.Add(Team.CT);
        Pending.Add(Team.T);
    }

    public void OnABreak()
    {
        PausedFor(ePauseReason.Break);
        TeamsOweAResume();
        Set(Timeouts, "_breakPause", true);
    }

    public void OnAHold()
    {
        OnABreak();
        Set(Timeouts, "_breakPause", false);
        Set(Timeouts, "_breakHeld", true);
        Set(Match, "_pauseReason", (ePauseReason?)ePauseReason.Hold);
    }

    public HashSet<Team> Pending =>
        (HashSet<Team>)Get(Timeouts, "_teamsPendingResume")!;

    public HashSet<(Guid MapId, int Round)> BreaksTaken =>
        (HashSet<(Guid MapId, int Round)>)Get(Timeouts, "_breaksTaken")!;

    public void Dispose()
    {
        TimerUtility.Timers.Clear();
        MatchUtility.Initialize(null!);
        MatchUtility.InvalidateCache();
        TimerUtility.Initialize(null!);
        SetStatic(typeof(HibernationUtility), "_core", null);
        FiveStackPlugin.ConnectRoles = new ConnectRoleBook();
        System.Environment.SetEnvironmentVariable("OFFLINE_MODE", null);
        Directory.Delete(_gameDirectory, true);
    }

    public static void Set(object target, string field, object? value)
    {
        target
            .GetType()
            .GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(target, value);
    }

    public static object? Get(object target, string field)
    {
        return target
            .GetType()
            .GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(target);
    }

    private static void SetStatic(Type type, string field, object? value)
    {
        type.GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, value);
    }

    private static T Bare<T>()
    {
        return (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    }

    private static MatchLineUp Lineup(Guid id, params string[] players)
    {
        return new MatchLineUp
        {
            id = id,
            lineup_players = players
                .Select(player => new MatchMember
                {
                    steam_id = player,
                    name = player,
                    role = "user",
                    match_lineup_id = id,
                })
                .ToList(),
        };
    }

    private ISwiftlyCore Core()
    {
        ILocalizer localizer = Fake.Of<ILocalizer>(fake => fake.On = (_, args) => args[0]);
        _entities = new OneEntity(
            Fake.Of<CCSGameRulesProxy>(fake => fake.Values["GameRules"] = _rules)
        );

        return Fake.Of<ISwiftlyCore>(core =>
        {
            core.Values["Localizer"] = localizer;
            core.Values["PluginPath"] = AppContext.BaseDirectory;
            core.Values["GameDirectory"] = _gameDirectory;
            core.Values["ConVar"] = new NoConVars();
            core.Values["EntitySystem"] = _entities;
            core.Values["Translation"] = Fake.Of<ITranslationService>(fake =>
                fake.On = (_, _) => localizer
            );
            core.Values["PlayerManager"] = Fake.Of<IPlayerManagerService>(fake =>
                fake.On = (name, args) =>
                    name switch
                    {
                        "GetAllPlayers" => _players.ToList(),
                        "GetPlayer" => _players.ElementAtOrDefault((int)args[0]!),
                        _ => null,
                    }
            );
            core.Values["Engine"] = _engine;
            core.Values["NetMessage"] = Microphones;
            core.Values["Event"] = Fake.Of<IEventSubscriber>(fake =>
                fake.On = (name, args) =>
                {
                    if (name == "add_OnClientKeyStateChanged")
                    {
                        _keys += (EventDelegates.OnClientKeyStateChanged)args[0]!;
                    }
                    else if (name == "remove_OnClientKeyStateChanged")
                    {
                        _keys -= (EventDelegates.OnClientKeyStateChanged)args[0]!;
                    }

                    return null;
                }
            );
            core.Values["Scheduler"] = Fake.Of<ISchedulerService>(fake => fake.On = Schedule);
        });
    }

    private void Execute(string commands)
    {
        foreach (string command in commands.Split(';'))
        {
            Commands.Add(command);

            if (command == "mp_pause_match")
            {
                EnginePaused = true;
            }
            else if (command == "mp_unpause_match")
            {
                EnginePaused = false;
            }
        }
    }

    private object? Schedule(string name, object?[] args)
    {
        switch (name)
        {
            case "NextTick":
            case "NextWorldUpdate":
                _ticks.Enqueue((Action)args[0]!);
                return null;
            case "DelayBySeconds":
            case "RepeatBySeconds":
                CancellationTokenSource cancel = new();

                (name == "DelayBySeconds" ? _delays : _repeats).Add(
                    new Delay((float)args[0]!, (Action)args[1]!, cancel)
                );

                return cancel;
            default:
                return null;
        }
    }

    private sealed class Votes(Func<VoteSystem> make) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            return serviceType == typeof(VoteSystem) ? make() : null;
        }
    }

    private sealed class NoConVars : IConVarService
    {
        public IConVar<T>? Find<T>(string name) => null;

        public IConVar? FindAsString(string name) => null;

        public IConVar<T> Create<T>(
            string name,
            string helpMessage,
            T defaultValue,
            ConvarFlags flags = ConvarFlags.NONE
        ) => throw new NotSupportedException();

        public IConVar<T> Create<T>(
            string name,
            string helpMessage,
            T defaultValue,
            T? minValue,
            T? maxValue,
            ConvarFlags flags = ConvarFlags.NONE
        )
            where T : unmanaged => throw new NotSupportedException();

        public IConVar<T> CreateOrFind<T>(
            string name,
            string helpMessage,
            T defaultValue,
            ConvarFlags flags = ConvarFlags.NONE
        ) => throw new NotSupportedException();

        public IConVar<T> CreateOrFind<T>(
            string name,
            string helpMessage,
            T defaultValue,
            T? minValue,
            T? maxValue,
            ConvarFlags flags = ConvarFlags.NONE
        )
            where T : unmanaged => throw new NotSupportedException();

        public void ReplicateToClient(int clientId, string name, string value) { }

        public void ReplicateToAll(string name, string value) { }

        public void QueryClient(int clientId, string name, Action<string> callback) { }
    }

    private sealed class OneEntity(CEntityInstance entity) : IEntitySystemService
    {
        public bool Readable = true;

        public IEnumerable<T> GetAllEntitiesByDesignerName<T>(string designerName)
            where T : class, ISchemaClass<T> => Readable && entity is T found ? [found] : [];

        public IEnumerable<T> GetAllEntitiesByClass<T>()
            where T : class, ISchemaClass<T> => entity is T found ? [found] : [];

        public IEnumerable<CEntityInstance> GetAllEntities() => [entity];

        public CCSGameRules? GetGameRules() => null;

        public T CreateEntity<T>()
            where T : class, ISchemaClass<T> => throw new NotSupportedException();

        public T CreateEntity<T>(int forcedIndex)
            where T : class, ISchemaClass<T> => throw new NotSupportedException();

        public T CreateEntityByDesignerName<T>(string designerName)
            where T : class, ISchemaClass<T> => throw new NotSupportedException();

        public T CreateEntityByDesignerName<T>(string designerName, int forcedIndex)
            where T : class, ISchemaClass<T> => throw new NotSupportedException();

        public CHandle<T> GetRefEHandle<T>(T entity)
            where T : class, ISchemaClass<T> => throw new NotSupportedException();

        public T? GetEntityByIndex<T>(uint index)
            where T : class, ISchemaClass<T> => null;

        public CEntityInstance? GetEntityByIndex(uint index) => null;

        public T? GetEntityByAddress<T>(nint address)
            where T : class, ISchemaClass<T> => null;

        public CEntityInstance? GetEntityByAddress(nint address) => null;

        public Guid HookEntityOutput<T>(
            string outputName,
            IEntitySystemService.EntityOutputEventHandler callback
        )
            where T : class, ISchemaClass<T> => Guid.Empty;

        public Guid HookEntityOutput(
            string designerName,
            string outputName,
            IEntitySystemService.EntityOutputEventHandler callback
        ) => Guid.Empty;

        public bool UnhookEntityOutput(Guid guid) => false;

        public Guid HookEntityInput<T>(
            string inputName,
            IEntitySystemService.EntityInputEventHandler callback
        )
            where T : class, ISchemaClass<T> => Guid.Empty;

        public Guid HookEntityInput(
            string designerName,
            string inputName,
            IEntitySystemService.EntityInputEventHandler callback
        ) => Guid.Empty;

        public bool UnhookEntityInput(Guid guid) => false;
    }
}
