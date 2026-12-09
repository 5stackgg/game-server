using System.Runtime.InteropServices;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes;
using FiveStack.Utilities;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;

namespace FiveStack;

[MinimumApiVersion(80)]
public partial class FiveStackPlugin : BasePlugin
{
    private readonly GameDemos _gameDemos;
    private readonly GameServer _gameServer;
    private readonly MatchEvents _matchEvents;
    private readonly MatchService _matchService;
    private readonly CaptainSystem _captainSystem;
    private readonly RankSystem _rankSystem;
    private readonly IdleMapReload _idleMapReload;
    private readonly CameraSystem _cameraSystem;
    private readonly RadarFeed _radarFeed;
    private readonly SurrenderSystem _surrenderSystem;
    private readonly IStringLocalizer _localizer;
    private readonly ILogger<FiveStackPlugin> _logger;
    private readonly GameBackUpRounds _gameBackupRounds;
    private readonly EnvironmentService _environmentService;
    private readonly SteamAPI _steamAPI;

    public override string ModuleName => "FiveStack";
    public override string ModuleVersion => "__RELEASE_VERSION__";
    public override string ModuleAuthor => "5Stack.gg";
    public override string ModuleDescription => "5Stack creates and managements custom matches";

    public FiveStackPlugin(
        SteamAPI steamAPI,
        GameDemos gameDemos,
        GameServer gameServer,
        MatchEvents matchEvents,
        MatchService matchService,
        CaptainSystem captainSystem,
        RankSystem rankSystem,
        IdleMapReload idleMapReload,
        CameraSystem cameraSystem,
        RadarFeed radarFeed,
        ILogger<FiveStackPlugin> logger,
        SurrenderSystem surrenderSystem,
        GameBackUpRounds backUpManagement,
        EnvironmentService environmentService,
        IStringLocalizer localizer
    )
    {
        _logger = logger;
        _steamAPI = steamAPI;
        _localizer = localizer;
        _gameDemos = gameDemos;
        _gameServer = gameServer;
        _matchEvents = matchEvents;
        _matchService = matchService;
        _captainSystem = captainSystem;
        _rankSystem = rankSystem;
        _idleMapReload = idleMapReload;
        _cameraSystem = cameraSystem;
        _radarFeed = radarFeed;
        _surrenderSystem = surrenderSystem;
        _gameBackupRounds = backUpManagement;
        _environmentService = environmentService;

        _pingTimer = new Timer(Ping, null, TimeSpan.Zero, TimeSpan.FromSeconds(15));
    }

    private Timer _pingTimer;

    public override void Load(bool hotReload)
    {
        LockReplayRelay();

        RegisterListener<Listeners.OnGameServerSteamAPIActivated>(_steamAPI.OnSteamAPIActivated);
        RegisterListener<Listeners.OnGameServerSteamAPIDeactivated>(
            _steamAPI.OnSteamAPIDeactivated
        );

        RegisterListener<Listeners.OnTick>(_rankSystem.OnTick);
        RegisterListener<Listeners.OnServerHibernationUpdate>(HibernationUtility.SetHibernating);

        TimerUtility.AddTimer(
            RankSystem.RosterRefreshInterval,
            _rankSystem.RefreshRoster,
            CounterStrikeSharp.API.Modules.Timers.TimerFlags.REPEAT
        );

        if (hotReload)
        {
            _steamAPI.OnSteamAPIActivated();
        }

        _environmentService.Load();

        _logger.LogInformation($"Server ID: {_environmentService.GetServerId()}");

        ConnectClientFunc.Hook(ConnectClientHook, HookMode.Pre);

        try
        {
            ClanTagUtility.Hook();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to hook SetClan, clan tags will flicker");
        }

        ListenForMapChange();
        _matchService.MapLeftWaitingForTV += FinishMapLeftWaitingForTV;

        _idleMapReload.Start();
        _radarFeed.Start();

        _gameServer.Ping(ModuleVersion);

        AddCommandListener("say", OnPlayerChat, HookMode.Pre);
        AddCommandListener("say_team", OnPlayerTeamChat, HookMode.Pre);

        AddCommandListener("say", GagPlayer, HookMode.Pre);
        AddCommandListener("say_team", GagPlayer, HookMode.Pre);
        AddCommandListener("jointeam", HandleJoinTeam, HookMode.Pre);

        _ = _matchService.GetMatchConfigs();

        if (_environmentService.IsOfflineMode())
        {
            _matchService.GetMatchFromOffline();
        }
    }

    public override void Unload(bool hotReload)
    {
        _pingTimer?.Dispose();
        _idleMapReload.Stop();
        _matchService.MapLeftWaitingForTV -= FinishMapLeftWaitingForTV;
        ConnectClientFunc.Unhook(ConnectClientHook, HookMode.Pre);
        ClanTagUtility.Unhook();

        Marshal.FreeCoTaskMem(PasswordBuffer);

        TimerUtility.Timers.ForEach(
            (timer) =>
            {
                timer.Kill();
            }
        );

        _matchService.GetCurrentMatch()?.timeoutSystem.StopWatchingTacticalTimeout();
        _matchService.GetCurrentMatch()?.Reset();
        _matchService.StayAwake(false);

        _ = _matchEvents.Disconnect();
    }

    private void Ping(object? state)
    {
        _gameServer.Ping(ModuleVersion);
    }
}
