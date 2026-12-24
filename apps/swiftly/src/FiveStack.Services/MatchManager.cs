using System.Text.RegularExpressions;
using System.Threading;
using FiveStack.Entities;
using FiveStack.Enums;
using FiveStack.Utilities;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.ProtobufDefinitions;
using SwiftlyS2.Shared.SchemaDefinitions;
using SwiftlyS2.Shared.Translation;

namespace FiveStack;

public class MatchManager
{
    private MatchData? _matchData;
    private eMapStatus _currentMapStatus = eMapStatus.Unknown;
    private Guid? _activeMapId;

    // Distinct from _activeMapId, which is stamped at map start for event
    // attribution: this only moves once the server-side setup (cfg exec +
    // game mode) has actually run for that map. Gating setup on _activeMapId
    // instead means every map the plugin itself loads is already "active"
    // before setup runs, so maps 2+ silently skip their cfg.
    private Guid? _configuredMapId;

    // The map this server went live on.
    private Guid? _liveMapId;
    private CancellationTokenSource? _resumeMessageTimer;
    private CancellationTokenSource? _playcastWindowTimer;
    private int _phaseGeneration;
    private readonly List<CancellationTokenSource> _phaseTimers =
        new List<CancellationTokenSource>();
    private ePauseReason? _pauseReason;
    public bool gameEnded = false;

    private readonly ISwiftlyCore _core;
    private readonly MatchEvents _matchEvents;
    private readonly GameServer _gameServer;
    private readonly GameDemos _gameDemos;
    private readonly ILogger<MatchManager> _logger;
    private readonly GameBackUpRounds _backUpManagement;
    private readonly SurrenderSystem _surrenderSystem;
    private readonly ILocalizer _localizer;

    private readonly EnvironmentService _environmentService;
    private readonly TimeoutSystem _timeoutSystem;
    public TimeoutSystem timeoutSystem => _timeoutSystem;
    public ReadySystem readySystem;

    public KnifeSystem knifeSystem;
    public CaptainSystem captainSystem;
    public MatchService _matchService;
    private readonly RankSystem _rankSystem;
    private readonly AvatarSystem _avatarSystem;

    private int _remainingMapChangeDelay = 0;
    public CancellationTokenSource? _mapChangeCountdownTimer;

    public MatchManager(
        ILogger<MatchManager> logger,
        ISwiftlyCore core,
        MatchEvents matchEvents,
        GameServer gameServer,
        GameBackUpRounds backUpManagement,
        GameDemos gameDemos,
        KnifeSystem KnifeSystem,
        ReadySystem ReadySystem,
        CaptainSystem CaptainSystem,
        EnvironmentService environmentService,
        TimeoutSystem timeoutSystem,
        SurrenderSystem surrenderSystem,
        MatchService matchService,
        RankSystem rankSystem,
        AvatarSystem avatarSystem,
        ILocalizer localizer
    )
    {
        _logger = logger;
        _core = core;
        _gameDemos = gameDemos;
        _matchEvents = matchEvents;
        _gameServer = gameServer;
        knifeSystem = KnifeSystem;
        readySystem = ReadySystem;
        captainSystem = CaptainSystem;
        _backUpManagement = backUpManagement;
        _environmentService = environmentService;
        _timeoutSystem = timeoutSystem;
        _surrenderSystem = surrenderSystem;
        _matchService = matchService;
        _rankSystem = rankSystem;
        _avatarSystem = avatarSystem;
        _localizer = localizer;
    }

    public void Init(MatchData match)
    {
        _matchData = match;
    }

    public MatchData? GetMatchData()
    {
        return _matchData;
    }

    public MatchMap? GetCurrentMap()
    {
        var matchData = _matchData;
        if (matchData == null || matchData.current_match_map_id == null)
        {
            return null;
        }

        return matchData.match_maps.FirstOrDefault(match_map =>
        {
            return match_map.id == matchData.current_match_map_id;
        });
    }

    public Guid? GetActiveMapId()
    {
        return _activeMapId;
    }

    public eMapStatus GetCurrentMapStatus()
    {
        return _currentMapStatus;
    }

    public void SyncActiveMapAfterMapStart()
    {
        _activeMapId = GetCurrentMap()?.id;
        gameEnded = false;
    }

    public bool IsMapFinished()
    {
        return _currentMapStatus == eMapStatus.Finished
            || _currentMapStatus == eMapStatus.UploadingDemo
            || _currentMapStatus == eMapStatus.Surrendered;
    }

    public bool IsWarmup()
    {
        if (_currentMapStatus == eMapStatus.Warmup || _currentMapStatus == eMapStatus.Scheduled)
        {
            return true;
        }

        return MatchUtility.Rules()?.WarmupPeriod ?? false;
    }

    public bool IsInPlay()
    {
        if (IsWarmup() == true || IsKnife() == true)
        {
            return false;
        }

        if (gameEnded)
        {
            return false;
        }

        return _currentMapStatus == eMapStatus.Live
            || _currentMapStatus == eMapStatus.Overtime
            || _currentMapStatus == eMapStatus.Paused;
    }

    public bool IsPaused()
    {
        if (_currentMapStatus == eMapStatus.Paused)
        {
            return true;
        }

        KillPhaseTimer(_resumeMessageTimer);

        return false;
    }

    // CS2 can hold the round for a resume without the map ever reading Paused.
    public bool IsHeldForResume()
    {
        return IsPaused() || MatchUtility.Rules()?.MatchWaitingForResume == true;
    }

    public ePauseReason? GetPauseReason()
    {
        return IsPaused() ? _pauseReason : null;
    }

    public bool IsLan()
    {
        return _matchData?.is_lan == true || _environmentService.IsOfflineMode();
    }

    public bool IsFreezePeriod()
    {
        return MatchUtility.Rules()?.FreezePeriod ?? false;
    }

    public bool isOverTime()
    {
        return GetOverTimeNumber() > 0;
    }

    public bool isSurrendered()
    {
        return _currentMapStatus == eMapStatus.Surrendered;
    }

    public int GetOverTimeNumber()
    {
        return MatchUtility.Rules()?.OvertimePlaying ?? 0;
    }

    public bool IsKnife()
    {
        return _currentMapStatus == eMapStatus.Knife;
    }

    public CancellationTokenSource PhaseTimer(float seconds, Action callback, bool repeat = false)
    {
        int generation = _phaseGeneration;
        CancellationTokenSource? timer = null;

        Action guarded = () =>
        {
            if (!repeat)
            {
                _phaseTimers.Remove(timer!);
            }

            if (generation != _phaseGeneration)
            {
                return;
            }

            callback();
        };

        timer = repeat
            ? TimerUtility.Repeat(seconds, guarded)
            : TimerUtility.AddTimer(seconds, guarded);

        _phaseTimers.Add(timer);

        return timer;
    }

    public void KillPhaseTimer(CancellationTokenSource? timer)
    {
        if (timer == null)
        {
            return;
        }

        _phaseTimers.Remove(timer);
        TimerUtility.Kill(timer);
    }

    public void EndPhase()
    {
        _phaseGeneration++;

        foreach (CancellationTokenSource timer in _phaseTimers)
        {
            TimerUtility.Kill(timer);
        }

        _phaseTimers.Clear();

        _timeoutSystem.Reset();
        _timeoutSystem.EndTacticalTimeout();

        if (readySystem.IsWaitingForReady())
        {
            readySystem.Reset();
        }
    }

    // Long enough to outlast a full tactical timeout (mp_team_timeout_time is
    // 31s, and the freeze time either side of it counts too) -- a shorter
    // budget silently drops the pause for a player who crashed during one.
    private const int PauseRetryAttempts = 45;

    // stillRequired is consulted before each retry, not on the initial call:
    // a pause queued behind a tactical timeout can stop being wanted before
    // the timeout ends (the disconnected player reconnects), and without the
    // check the retry lands on a full roster once the timeout clears, with
    // nothing left to resume it. Skipping the initial call matters because
    // the caller's own precondition may not be observable yet -- a
    // disconnecting player is still in Players() during player_disconnect.
    public void PauseMatch(
        ePauseReason reason,
        Func<ILocalizer, string>? message = null,
        bool skipUpdate = false,
        Func<bool>? stillRequired = null,
        int retriesLeft = PauseRetryAttempts
    )
    {
        // A restore takes the map back into play, and the restored round waits for the players.
        if (
            reason != ePauseReason.Restore
            && MatchPhaseUtility.MatchOver(MatchUtility.Rules()?.GamePhase)
        )
        {
            _logger.LogInformation($"The match is over, not pausing it ({reason})");

            if (!IsPaused())
            {
                _timeoutSystem.ClearPendingTeamResumes();
            }

            return;
        }

        // CS2 will not hold mp_pause_match while its own tactical timeout is
        // running -- the command is accepted and silently does nothing, so the
        // match resumes as soon as the timeout ends. Wait it out instead.
        // ResumeMatch already refuses in the same situation.
        if (_timeoutSystem.IsTimeoutActive())
        {
            if (retriesLeft <= 0)
            {
                _logger.LogWarning(
                    "Timeout still active, giving up on pausing the match"
                );

                if (!IsPaused())
                {
                    _timeoutSystem.ClearPendingTeamResumes();
                }

                return;
            }

            _logger.LogInformation(
                $"Timeout is active, retrying pause in 1s ({retriesLeft} attempts left)"
            );

            PhaseTimer(
                1,
                () =>
                {
                    if (stillRequired != null && !stillRequired())
                    {
                        _logger.LogInformation("Pause no longer required, dropping retry");
                        return;
                    }

                    PauseMatch(reason, message, skipUpdate, stillRequired, retriesLeft - 1);
                }
            );
            return;
        }

        _gameServer.SendCommands(["mp_pause_match"]);

        if (IsPaused())
        {
            HoldPauseFor(reason);

            if (_pauseReason == ePauseReason.Roster)
            {
                _timeoutSystem.RosterPauseLanded();
            }

            return;
        }

        _pauseReason = reason;

        if (reason == ePauseReason.Roster)
        {
            _timeoutSystem.RosterPauseLanded();
        }

        _logger.LogInformation(
            $"Pausing Match{(message != null ? $": {message(_localizer)}" : "")}"
        );

        if (message != null)
        {
            _gameServer.MessageEach(MessageType.Alert, message);
        }

        KillPhaseTimer(_resumeMessageTimer);
        _resumeMessageTimer = PhaseTimer(
            3,
            () =>
            {
                if (
                    !IsFreezePeriod()
                    || !IsPaused()
                    || _backUpManagement.IsResettingRound()
                    || _backUpManagement.IsLoadExpected()
                )
                {
                    return;
                }

                Func<ILocalizer, string>? breakHint = _timeoutSystem.BreakHint();

                if (breakHint != null)
                {
                    _gameServer.MessageEach(MessageType.Center, breakHint);
                    return;
                }

                int? reconnectSeconds = _timeoutSystem.ReconnectTimeoutSecondsLeft();

                _gameServer.MessageEach(
                    MessageType.Alert,
                    localizer =>
                        reconnectSeconds != null
                            ? localizer["match.reconnect_timeout", reconnectSeconds.Value]
                            : localizer["match.resume_hint", CommandUtility.PublicChatTrigger]
                );
            },
            true
        );

        if (skipUpdate)
        {
            return;
        }

        UpdateMapStatus(eMapStatus.Paused);
    }

    public void HandPauseTo(ePauseReason reason)
    {
        if (IsPaused())
        {
            _pauseReason = reason;
        }
    }

    // The api learns why a map paused only from its status, so a new reason is sent again.
    public void RepublishPause(bool takenOver = false)
    {
        if (!IsPaused())
        {
            return;
        }

        _matchEvents.PublishMapStatus(eMapStatus.Paused, null, false, _pauseReason, takenOver);

        MatchMap? currentMap = GetCurrentMap();

        if (_environmentService.IsOfflineMode() && currentMap != null)
        {
            OfflineMatchState.Record(currentMap, eMapStatus.Paused, null, _pauseReason);
            _matchService.SaveOfflineProgress();
        }
    }

    // A reload comes back to the reason kept last. An api that keeps none would
    // only alert again.
    public void PauseTakenOver()
    {
        if (_environmentService.IsOfflineMode() || GetCurrentMap()?.KeepsPauseReason() == true)
        {
            RepublishPause(takenOver: true);
        }
    }

    private void HoldPauseFor(ePauseReason reason)
    {
        if (_pauseReason == null || reason > _pauseReason)
        {
            _pauseReason = reason;
            PauseTakenOver();
        }
    }

    public void MarkOvertime()
    {
        if (IsPaused())
        {
            return;
        }

        UpdateMapStatus(eMapStatus.Overtime);
    }

    // A vote that came to nothing takes back its own pause and no other: one that
    // was there before it, or landed since, stays as it is.
    public void EndVotePause(bool pausedAlready)
    {
        if (
            !BreakUtility.WaitsFor(GetPauseReason())
            && _timeoutSystem.StartBreakAfterPause()
        )
        {
            return;
        }

        if (pausedAlready)
        {
            return;
        }

        // A player back before the vote ended was refused their resume.
        if (IsPaused())
        {
            _surrenderSystem.ResumeIfRosterWhole();
            return;
        }

        // CS2 drops its pause when a tactical timeout ends.
        if (IsInPlay() && !_timeoutSystem.IsTimeoutActive())
        {
            _gameServer.SendCommands(["mp_unpause_match"]);
        }
    }

    public void ResumeMatch(Func<ILocalizer, string>? message = null, bool skipUpdate = false)
    {
        if (_timeoutSystem.IsTimeoutActive())
        {
            _logger.LogInformation("Timeout is active, cannot resume match");
            return;
        }

        if (_backUpManagement.IsResettingRound())
        {
            _logger.LogInformation("Resetting round, cannot resume match");
            _backUpManagement.TellWhyResumeWaits();
            return;
        }

        if (!skipUpdate && IsPaused() && _timeoutSystem.StartBreakAfterPause())
        {
            return;
        }

        _logger.LogInformation(
            $"Resuming Match{(message != null ? $": {message(_localizer)}" : "")}"
        );
        _gameServer.SendCommands(["mp_unpause_match"]);

        KillPhaseTimer(_resumeMessageTimer);
        _timeoutSystem.Reset();

        if (!IsPaused())
        {
            return;
        }

        if (message != null)
        {
            _gameServer.MessageEach(MessageType.Center, message);
        }

        if (skipUpdate)
        {
            return;
        }

        UpdateMapStatus(isOverTime() ? eMapStatus.Overtime : eMapStatus.Live);
    }

    public void UpdateMapStatus(eMapStatus status, Guid? winningLineupId = null)
    {
        if (_matchData == null)
        {
            return;
        }

        if (_currentMapStatus == status)
        {
            return;
        }

        if (MatchPhaseUtility.Reopens(_currentMapStatus, status))
        {
            _logger.LogInformation(
                $"Ignoring map status transition {_currentMapStatus} -> {status} because current map is already terminal"
            );
            return;
        }

        _logger.LogInformation($"Update Map Status {_currentMapStatus} -> {status}");

        bool replay =
            _currentMapStatus == eMapStatus.Unknown
            && _backUpManagement.CheckForBackupRestore(status);

        if (replay)
        {
            status = eMapStatus.Warmup;
        }

        if (MatchPhaseUtility.PhaseOf(_currentMapStatus) != MatchPhaseUtility.PhaseOf(status))
        {
            EndPhase();
        }

        if (status != eMapStatus.Paused)
        {
            _pauseReason = null;
        }

        var currentMap = GetCurrentMap();

        // Only a plugin that knows nothing of the pause, or it would undo a newer one.
        ePauseReason? kept =
            _currentMapStatus == eMapStatus.Unknown
                ? PauseReasonUtility.Kept(currentMap?.pause_reason)
                : null;

        switch (status)
        {
            case eMapStatus.Scheduled:
                UpdateMapStatus(eMapStatus.Warmup);
                return;
            case eMapStatus.Warmup:
                _surrenderSystem.EndVote();
                _timeoutSystem.ForgetBreaks();
                SetupTeams();
                status = eMapStatus.Warmup;
                StartWarmup();
                break;
            case eMapStatus.Knife:
                if (!_matchData.options.KnifeRoundEnabled())
                {
                    UpdateMapStatus(eMapStatus.Live);
                    return;
                }

                if (currentMap == null)
                {
                    break;
                }

                if (currentMap.order == _matchData.options.best_of)
                {
                    StartKnife();
                }
                else
                {
                    UpdateMapStatus(eMapStatus.Live);
                    return;
                }

                break;
            case eMapStatus.Paused:
                if (_backUpManagement.IsResettingRound())
                {
                    break;
                }

                if (IsWarmup())
                {
                    _gameServer.SendCommands(["mp_warmup_end"]);
                }

                if (_pauseReason == null && _timeoutSystem.ComeBackTo(kept))
                {
                    break;
                }

                PauseMatch(
                    _pauseReason
                        ?? (kept is null or ePauseReason.Break ? ePauseReason.Admin : kept.Value),
                    null,
                    true
                );
                break;
            case eMapStatus.Live:
                if (
                    CaptainSystem.PicksCaptainsGoingLive(
                        _currentMapStatus,
                        _gameServer.GetTotalRoundsPlayed()
                    )
                )
                {
                    captainSystem.AutoSelectCaptains();
                }

                StartLive();
                break;
            case eMapStatus.Overtime:
                // A server that takes a map over in overtime never saw it go live.
                if (_currentMapStatus != eMapStatus.Live && _liveMapId != currentMap?.id)
                {
                    StartLive();
                }
                break;
            case eMapStatus.WaitingForTV:
                _surrenderSystem.EndVote();
                break;
            case eMapStatus.Finished:
            case eMapStatus.Surrendered:
                _surrenderSystem.EndVote();
                _matchEvents.ClearPendingRoundResult();
                break;
            case eMapStatus.UploadingDemo:
                _surrenderSystem.EndVote();
                if (_currentMapStatus == eMapStatus.Unknown || IsMapFinished())
                {
                    return;
                }
                break;
        }

        if (
            (status == eMapStatus.Knife || status == eMapStatus.Live)
            && MatchUtility.HasPlaceholderMembers(_matchData)
        )
        {
            PublishConnectedPlayers(status);
        }

        // A break that could not be brought back is an admin pause here, and that
        // guess must not be what the next reload comes back to.
        ePauseReason? sent = _pauseReason == null ? null : kept ?? _pauseReason;

        _matchEvents.PublishMapStatus(status, winningLineupId, replay, sent);
        eMapStatus previousStatus = _currentMapStatus;
        _currentMapStatus = status;

        if (_environmentService.IsOfflineMode() && currentMap != null)
        {
            OfflineMatchState.Record(currentMap, status, winningLineupId, sent);
            _matchService.SaveOfflineProgress();
        }

        _surrenderSystem.MapStatusChanged(previousStatus, status, currentMap?.order ?? 0);

        if (previousStatus == eMapStatus.Unknown && IsPaused())
        {
            _timeoutSystem.CameBackTo(_pauseReason);
        }
    }

    public void AnnounceOfflineMatchOver()
    {
        _gameServer.MessageEach(MessageType.Center, localizer => localizer["match.offline_over"]);
        _gameServer.MessageEach(MessageType.Chat, localizer => localizer["match.offline_over"]);
    }

    private void PublishConnectedPlayers(eMapStatus status)
    {
        if (_matchData == null)
        {
            return;
        }

        var players = new List<Dictionary<string, object>>();

        foreach (var player in MatchUtility.Players())
        {
            Guid? lineupId = MatchUtility.GetPlayerLineup(_matchData, player);

            players.Add(
                new Dictionary<string, object>
                {
                    { "steam_id", player.SteamID.ToString() },
                    { "player_name", player.Name },
                    { "team", TeamUtility.TeamToString(player.Controller.Team) },
                    { "lineup_id", lineupId?.ToString() ?? "" },
                }
            );
        }

        _matchEvents.PublishGameEvent(
            "players-connected",
            new Dictionary<string, object>
            {
                { "status", status.ToString() },
                { "players", players },
            }
        );
    }

    // The api answers with the captains it had when asked: a captain event still
    // unanswered then, or sent since, is not in its answer.
    public int? CaptainsAsOf()
    {
        return _matchEvents.IsPending("captain") ? null : _matchEvents.Sent("captain");
    }

    // Whoever the refetched lineups put on another lineup, such as a player whose
    // seat linking Discord has just bound, is moved to their side before the
    // match setup runs again.
    public void TakeLineups(MatchData matchData, int? captainsAsOf)
    {
        if (_matchData == null)
        {
            return;
        }

        Dictionary<ulong, Guid?> lineups = new();

        foreach (IPlayer player in MatchUtility.Players())
        {
            lineups[player.SteamID] = MatchUtility.GetPlayerLineup(_matchData, player);
        }

        if (captainsAsOf == null || captainsAsOf != _matchEvents.Sent("captain"))
        {
            KeepCaptains(matchData);
        }

        _matchData.lineup_1 = matchData.lineup_1;
        _matchData.lineup_2 = matchData.lineup_2;

        foreach (IPlayer player in MatchUtility.Players())
        {
            if (
                lineups.GetValueOrDefault(player.SteamID)
                != MatchUtility.GetPlayerLineup(_matchData, player)
            )
            {
                EnforceMemberTeam(player);
            }
        }

        readySystem.UpdatePlayerStatus();
    }

    private void KeepCaptains(MatchData matchData)
    {
        List<MatchMember> current = _matchData!
            .lineup_1.lineup_players.Concat(_matchData.lineup_2.lineup_players)
            .ToList();

        foreach (
            MatchMember member in matchData.lineup_1.lineup_players.Concat(
                matchData.lineup_2.lineup_players
            )
        )
        {
            MatchMember? kept = current.Find(old =>
                old.steam_id != null && old.steam_id == member.steam_id
            );

            if (kept != null)
            {
                member.captain = kept.captain;
            }
        }
    }

    public int? MapStatusAsOf()
    {
        return _matchEvents.IsPending("mapStatus") ? null : _matchEvents.Sent("mapStatus");
    }

    // As with the captains: a status of ours still unanswered when the api was asked,
    // or sent since, is not in its answer.
    public bool MissesOurStatus(int? asOf)
    {
        return asOf == null || asOf != _matchEvents.Sent("mapStatus");
    }

    // Only we pause play and go on with it, so there the api is the one behind. A map
    // that is over, starts again or is another one is the api's to say.
    public void TakeStatus(eMapStatus reported, bool missesOurs)
    {
        if (
            missesOurs
            && MatchPhaseUtility.PhaseOf(_currentMapStatus) == eMatchPhase.InPlay
            && MatchPhaseUtility.PhaseOf(reported) == eMatchPhase.InPlay
        )
        {
            _logger.LogInformation(
                $"Keeping map status {_currentMapStatus} over the {reported} the api still has"
            );
            return;
        }

        if (reported != _currentMapStatus)
        {
            UpdateMapStatus(reported);
        }
    }

    public void SetupMatch(MatchData match, bool missesOurStatus = false)
    {
        MatchData? before = _matchData;
        _matchData = match;

        if (_matchData == null)
        {
            return;
        }

        _logger.LogInformation($"Setup Match {_matchData.id}");

        StartPlayerNameCheck();

        _rankSystem.OnMatchSetup(_matchData);

        _avatarSystem.Apply(_matchData);

        _surrenderSystem.OnMatchSetup(_matchData);

        MatchMap? _currentMap = GetCurrentMap();

        if (_currentMap == null)
        {
            _logger.LogWarning("match does not have a current map");
            return;
        }

        if (
            _environmentService.IsOfflineMode()
            && (_currentMapStatus == eMapStatus.Unknown || IsMapFinished())
            && OfflineMatchState.IsMatchOver(_matchData)
        )
        {
            // CS2 is back in its own warmup once the match is over, and readying
            // up there would otherwise take the last map live again.
            if (_currentMapStatus == eMapStatus.Unknown)
            {
                _currentMapStatus =
                    OfflineMatchState.StatusOf(_currentMap) == eMapStatus.Surrendered
                        ? eMapStatus.Surrendered
                        : eMapStatus.Finished;
                // Nothing is left to conclude, or a surrender would be concluded again.
                gameEnded = true;
            }

            _logger.LogInformation($"Offline match {_matchData.id} is over, leaving the server idle");
            AnnounceOfflineMatchOver();
            return;
        }

        _logger.LogInformation(
            $"Game State {_currentMap.status} expected {_currentMap.map.name}, on {_core.Engine.GlobalVars.MapName}"
        );

        string currentWorkshopID = _matchService.GetWorkshopID();
        if (
            !MapLoadUtility.IsLoaded(
                _currentMap.map,
                _core.Engine.GlobalVars.MapName.ToString(),
                currentWorkshopID,
                _core.Engine.IsMapValid
            )
        )
        {
            _logger.LogInformation(
                $"Map switch required: on {_core.Engine.GlobalVars.MapName.ToString()} / {currentWorkshopID}, need {_currentMap.map.name} / {_currentMap.map.workshop_map_id} (match {_matchData.id})"
            );
            ChangeMap(_currentMap.map);
            return;
        }

        // Taken back into play on the server it ended on. CS2 has no game left there
        // to restore a round into.
        if (
            _currentMapStatus == eMapStatus.Unknown
            && RoundRestoreGateUtility.IsInPlay(
                MatchUtility.MapStatusStringToEnum(_currentMap.status)
            )
            && MatchPhaseUtility.MatchOver(MatchUtility.Rules()?.GamePhase)
        )
        {
            _logger.LogInformation(
                $"The game on {_currentMap.map.name} is over, loading the map again (match {_matchData.id})"
            );
            ChangeMap(_currentMap.map);
            return;
        }

        bool wasAlreadySetup = _configuredMapId == _currentMap.id;
        _activeMapId = _currentMap.id;
        _backUpManagement.ForgetOtherMaps(_activeMapId);

        if (_currentMapStatus == eMapStatus.WaitingForTV)
        {
            return;
        }

        if (_matchData == null || IsMapFinished())
        {
            _gameDemos.Stop();
            _surrenderSystem.EndVote();
            return;
        }

        gameEnded = false;

        if (_matchData.options.cfg_overrides != null && _matchData.options.cfg_overrides.Count > 0)
        {
            string configDirectory = Path.Join(_core.GameDirectory, "csgo", "cfg");

            foreach (var overrideEntry in _matchData.options.cfg_overrides)
            {
                if (string.IsNullOrEmpty(overrideEntry.Value))
                {
                    continue;
                }

                if (!IsSafeConfigKey(overrideEntry.Key))
                {
                    _logger.LogWarning($"Refusing config override key: {overrideEntry.Key}");
                    continue;
                }

                string configFileName = $"5stack.{overrideEntry.Key.ToLower()}.cfg";
                string configFilePath = Path.Join(configDirectory, configFileName);

                _logger.LogInformation($"Overriding config file: {configFileName}");
                File.WriteAllText(configFilePath, overrideEntry.Value);
            }
        }

        if (!wasAlreadySetup)
        {
            _configuredMapId = _currentMap.id;

            _gameServer.SendCommands(MatchConfigExecCommands());

            ApplyWorkshopBlockedCvars();
        }
        // The knife round runs its own timers, and going live sets the match's.
        else if (before != null && before.id == _matchData.id && !IsKnife())
        {
            _gameServer.SendCommands(
                RoundTimers.Changes(before.options, _matchData.options, ConfigLayerTexts)
            );
        }

        HibernationUtility.NextTick(() =>
        {
            if (!wasAlreadySetup)
            {
                SetupGameMode();
            }

            FiveStackPlugin.SetPasswordBuffer(_matchData.password);
            SetConVar("sv_password", _matchData.password);

            SetConVar(
                "mp_match_restart_delay",
                MatchPhaseUtility.MatchRestartDelay(
                    _matchData.options.tv_delay,
                    _environmentService.isOnGameServerNode()
                )
            );

            SetConVar("hostname", BrandUtility.Hostname(BrandUtility.FromEnvironment()));

            // Ensure round backups are configured on every setup (not only when
            // going live) — a plugin reload of a live/paused match never hits
            // StartLive, so the backup convars would otherwise never be set.
            _backUpManagement.Setup();

            eMapStatus reported = MatchUtility.MapStatusStringToEnum(_currentMap.status);
            bool startsIntoTvWait = MatchPhaseUtility.StartsIntoTvWait(
                _currentMapStatus,
                reported
            );

            TakeStatus(reported, missesOurStatus && wasAlreadySetup);

            if (startsIntoTvWait && _currentMapStatus == eMapStatus.WaitingForTV)
            {
                _matchService.ReportMapLeftWaitingForTV();
            }

            if (IsWarmup())
            {
                _gameServer.MessageEach(
                    MessageType.Alert,
                    localizer => localizer["match.received_data"]
                );
            }

            KickBots();
            SetupBroadcast();
        });
    }

    public void SetupTeams()
    {
        MatchMap? _currentMap = GetCurrentMap();
        if (_matchData == null || _currentMap == null)
        {
            return;
        }

        Team lineup1StartingSide = TeamUtility.TeamStringToTeam(_currentMap.lineup_1_side);

        string mp_teamname_1 = _core.ConVar.FindAsString("mp_teamname_1")?.ValueAsString ?? "";
        string mp_teamname_2 = _core.ConVar.FindAsString("mp_teamname_2")?.ValueAsString ?? "";

        string expectedTeamname1 =
            lineup1StartingSide == Team.CT
                ? _matchData.lineup_1.name
                : _matchData.lineup_2.name;

        string expectedTeamname2 =
            lineup1StartingSide == Team.CT
                ? _matchData.lineup_2.name
                : _matchData.lineup_1.name;

        SetConVar("mp_teamname_1", expectedTeamname1);
        SetConVar("mp_teamname_2", expectedTeamname2);

        TimerUtility.AddTimer(
            1.0f,
            () =>
            {
                foreach (var player in MatchUtility.Players())
                {
                    EnforceMemberTeam(player);
                }
            }
        );
    }

    private const int PlaycastHeartbeatIntervalSeconds = 15;

    // The playcast window is the only stretch of a match where the plugin goes
    // silent for minutes with the map's result still unwritten. Without a
    // heartbeat, a timer that never fired and a process that was killed leave
    // the exact same trace: nothing.
    public void StartPlaycastWindowHeartbeat(int tvDelay)
    {
        StopPlaycastWindowHeartbeat();

        // Anchored to a clock, not a tick count: CSS timers first fire after the
        // interval and Swiftly's fire immediately, so counting down would report
        // a different number on each runtime.
        DateTime startedAt = DateTime.UtcNow;

        _playcastWindowTimer = TimerUtility.Repeat(
            PlaycastHeartbeatIntervalSeconds,
            () =>
            {
                int remaining = tvDelay - (int)(DateTime.UtcNow - startedAt).TotalSeconds;

                if (remaining <= 0)
                {
                    StopPlaycastWindowHeartbeat();
                    return;
                }

                _logger.LogInformation(
                    "playcast window: {Remaining}s until HandleEndOfMap (match={MatchId} map={MapId} status={Status} gameEnded={GameEnded} players={Players})",
                    remaining,
                    _matchData?.id,
                    _activeMapId,
                    _currentMapStatus,
                    gameEnded,
                    MatchUtility.Players().Count
                );
            }
        );
    }

    public void StopPlaycastWindowHeartbeat()
    {
        TimerUtility.Kill(_playcastWindowTimer);
        _playcastWindowTimer = null;
    }

    public void delayChangeMap(int delay)
    {
        _remainingMapChangeDelay = delay;
        _logger.LogInformation(
            $"Map change in {delay}s then fetching next match (match {_matchData?.id.ToString() ?? "none"})"
        );

        TimerUtility.Kill(_mapChangeCountdownTimer);

        TimerUtility.AddTimer(
            delay,
            () =>
            {
                _gameDemos.StopTV();
                _logger.LogInformation("map change delay complete");
                TimerUtility.Kill(_mapChangeCountdownTimer);
                _mapChangeCountdownTimer = null;
                _matchService.GetMatchFromApi();
            }
        );

        _mapChangeCountdownTimer = TimerUtility.Repeat(
            1,
            () =>
            {
                if (_remainingMapChangeDelay > 0)
                {
                    _gameServer.MessageEach(
                        MessageType.Alert,
                        localizer => localizer["match.tv_delay", _remainingMapChangeDelay]
                    );
                    _remainingMapChangeDelay--;
                }
            }
        );
    }

    public void ChangeMap(Map map)
    {
        if (_mapChangeCountdownTimer != null)
        {
            return;
        }

        // The mode decides which layout the map loads with (Wingman gets the
        // 2v2 version), so it ships in the same batch as the level change and
        // ahead of it — Valve's documented form is "game_type 0; game_mode 2;
        // map <name>". Setting it after the load leaves the map on whatever
        // the previous map's mode was.
        string[] gameModeCommands = GetGameModeCommands();
        string changeCommand = MapLoadUtility.ChangeCommand(map, _core.Engine.IsMapValid);

        if (!_matchService.TryBeginMapChange(MapLoadUtility.ChangeKey(map, gameModeCommands)))
        {
            _logger.LogInformation(
                $"Not sending {changeCommand} again, {map.name} is still loading (match {_matchData?.id.ToString() ?? "none"})"
            );
            return;
        }

        _gameServer.SendCommands(["tv_broadcast 0"]);
        Reset();

        _logger.LogInformation(
            $"Changing Map {map.name} with {changeCommand} (match {_matchData?.id.ToString() ?? "none"})"
        );
        _gameServer.SendCommands([.. gameModeCommands, changeCommand]);
    }

    // game_type/game_mode are integers, not mode names: game_type 0 (Classic)
    // with game_mode 1 = Competitive, 2 = Wingman/2v2, 6 = Rush. Sent as console
    // commands rather than typed convar writes — a convar lookup that misses or
    // comes back differently typed would silently leave the server in the wrong
    // mode.
    private string[] GetGameModeCommands()
    {
        if (_matchData == null)
        {
            return [];
        }

        return ["game_type 0", $"game_mode {_matchData.options.GameMode()}"];
    }

    private void SetupGameMode()
    {
        if (_matchData == null)
        {
            return;
        }

        string[] gameModeCommands = GetGameModeCommands();

        // game_type/game_mode only take effect after a restart, but restarting an
        // in-progress match (e.g. on a plugin reload) would wrongly reset it. Only
        // restart during warmup, when a fresh game start is expected.
        if (!IsWarmup())
        {
            _gameServer.SendCommands(gameModeCommands);
            _logger.LogInformation("SetupGameMode: not in warmup, skipping mp_restartgame");
            return;
        }

        _gameServer.SendCommands([.. gameModeCommands, "mp_restartgame 1"]);
    }

    public int GetExpectedPlayerCount()
    {
        if (_matchData == null)
        {
            return 10;
        }

        return _matchData.ExpectedPlayerCount();
    }

    private void StartWarmup()
    {
        SetConVar("sv_disable_teamselect_menu", false);
        _gameServer.SendCommands(["exec 5stack.warmup.cfg"]);

        knifeSystem.Reset();

        if (_matchData == null)
        {
            return;
        }

        int generation = _phaseGeneration;

        HibernationUtility.NextTick(() =>
        {
            if (generation != _phaseGeneration)
            {
                return;
            }

            bool isInWarmup = MatchUtility.Rules()?.WarmupPeriod ?? false;

            if (isInWarmup == false)
            {
                _gameServer.SendCommands(["mp_warmup_start"]);
            }

            readySystem.Setup();
        });
    }

    private void StartKnife()
    {
        SetConVar("sv_disable_teamselect_menu", true);

        if (_matchData == null || IsKnife())
        {
            return;
        }

        captainSystem.AutoSelectCaptains();

        knifeSystem.Start();
    }

    // CS2 treats a cfg exec'd on a workshop map as an untrusted "workshop
    // config" and silently drops a set of convars from it, logging
    // "DISALLOWED WORKSHOP CONVAR: <name>". The block only applies to values
    // coming from a cfg file -- setting the same convar directly is fine --
    // so anything on that list has to be re-asserted here or it never takes
    // effect on a workshop map, leaving CS2's built-in defaults in place.
    //
    // Values mirror shared/cfg/5stack.{competitive,duel,wingman}.cfg, which
    // all agree on these. Keep them in step; an admin cfg override is read
    // back out of the override text below so it still wins.
    private static readonly Dictionary<string, string> WorkshopBlockedCvars =
        new()
        {
            { "mp_team_timeout_time", "31" },
            { "mp_team_timeout_max", "3" },
            { "mp_overtime_limit", "0" },
            { "mp_halftime_pausematch", "0" },
            { "mp_competitive_endofmatch_extra_time", "155" },
            { "sv_pausable", "1" },
        };

    // The key becomes a filename, and one of them now carries a plugin slug
    // chosen by whoever published the plugin.
    private static bool IsSafeConfigKey(string? key)
    {
        return !string.IsNullOrEmpty(key)
            && key.Length <= 64
            && Regex.IsMatch(key, @"\A[A-Za-z0-9._-]+\z");
    }

    // cfg_overrides is deserialized with the default ordinal comparer, and the
    // panel sends capitalised override keys ("Global", "Mode") against
    // lowercased exec keys ("global", "mode"). Looking a layer up by its exec
    // key therefore has to ignore case or it never matches anything.
    private string? OverrideCfgFor(string key) => OverrideCfgFor(_matchData, key);

    private static string? OverrideCfgFor(MatchData? matchData, string key)
    {
        return matchData
            ?.options.cfg_overrides?.FirstOrDefault(entry =>
                string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase)
            )
            .Value;
    }

    // The config stack in the order it applies: the match type, then LAN
    // tuning, then every extra layer the panel named -- global, per-plugin, the
    // game mode -- so the more specific one lands last and wins. They must be
    // exec'd together everywhere the type cfg is: returning from a knife round
    // and going live both re-exec it, and would otherwise revert the layers.
    private List<string> ConfigLayerKeys()
    {
        return ConfigLayerKeys(
            _matchData,
            (key) => _logger.LogWarning($"Refusing config layer: {key}")
        );
    }

    public static List<string> ConfigLayerKeys(
        MatchData? _matchData,
        Action<string>? onRefused = null
    )
    {
        if (_matchData == null)
        {
            return [];
        }

        List<string> keys = IsSafeConfigKey(_matchData.options.type)
            ? [_matchData.options.type]
            : [];

        if (_matchData.is_lan)
        {
            keys.Add("lan");
        }

        foreach (string layer in _matchData.options.cfg_execs ?? [])
        {
            if (!IsSafeConfigKey(layer))
            {
                onRefused?.Invoke(layer);
                continue;
            }

            // An empty layer was never written, so exec'ing it would only log a
            // missing file.
            if (string.IsNullOrEmpty(OverrideCfgFor(_matchData, layer)))
            {
                continue;
            }

            keys.Add(layer);
        }

        // A panel older than cfg_execs still sends a mode's cvars as the "Mode"
        // override and expects them exec'd. Without this the game mode silently
        // stops applying the moment this build rolls ahead of the API.
        if (
            (_matchData.options.cfg_execs == null || _matchData.options.cfg_execs.Count == 0)
            && !string.IsNullOrEmpty(OverrideCfgFor(_matchData, "Mode"))
        )
        {
            keys.Add("mode");
        }

        return keys;
    }

    private IEnumerable<string> ConfigLayerTexts()
    {
        string configDirectory = Path.Join(_core.GameDirectory, "csgo", "cfg");

        return ConfigLayerKeys()
            .Select(key => Path.Join(configDirectory, $"5stack.{key.ToLower()}.cfg"))
            .Where(File.Exists)
            .Select(File.ReadAllText);
    }

    public string[] MatchConfigExecCommands()
    {
        return MatchConfigExecCommands(
            _matchData,
            (key) => _logger.LogWarning($"Refusing config layer: {key}")
        );
    }

    public static string[] MatchConfigExecCommands(
        MatchData? _matchData,
        Action<string>? onRefused = null
    )
    {
        string[] execs = ConfigLayerKeys(_matchData, onRefused)
            .Select(key => $"exec 5stack.{key.ToLower()}.cfg")
            .ToArray();

        if (_matchData == null)
        {
            return execs;
        }

        // Warmup's spawn protection: an admin's type cfg replaces the shipped
        // one and may never set it back.
        string[] resets = ["mp_respawn_immunitytime -1"];

        // The type cfgs set this too, so the match's choice has to follow them.
        string[] options = RoundTimers.Commands(_matchData.options);

        if (_matchData.options.IsRush())
        {
            return [.. resets, .. execs, .. options];
        }

        // Rush's map script and cfg set these, and a dedicated server reused
        // for another match type keeps them: no other cfg sets them back.
        return [
            .. resets,
            "mp_ignore_round_win_conditions 0",
            "cash_team_per_dead_enemy 0",
            .. execs,
            .. options,
        ];
    }

    private void ApplyWorkshopBlockedCvars()
    {
        if (_matchData == null)
        {
            return;
        }

        // An override replaces the whole cfg file, so its values are the ones
        // that should win -- but it is exec'd the same way and therefore just
        // as blocked. Read the convar back out of the override text.
        // Matched case-insensitively: the write path above lowercases the key
        // when naming the cfg file, which it would not need to do if incoming
        // keys were already lowercase -- and this dictionary compares by
        // ordinal, so a "Competitive" key would never match a "competitive"
        // lookup and the admin's override would be silently ignored.
        // Highest precedence first: the reverse of the exec order, because the
        // layer exec'd last is the value the server would have ended up with
        // had CS2 not dropped it on a workshop map.
        string?[] overridesByPrecedence = ConfigLayerKeys()
            .AsEnumerable()
            .Reverse()
            .Select(OverrideCfgFor)
            .ToArray();

        foreach (var cvar in WorkshopBlockedCvars)
        {
            string value = cvar.Value;

            // The plugin runs the halftime break itself, so CS2's stays off whatever a cfg says.
            if (cvar.Key == "mp_halftime_pausematch" && _matchData.options.halftime_pausematch)
            {
                _gameServer.SendCommands([$"{cvar.Key} 0"]);
                continue;
            }

            foreach (var overrideCfg in overridesByPrecedence)
            {
                if (string.IsNullOrEmpty(overrideCfg))
                {
                    continue;
                }

                var match = Regex.Match(
                    overrideCfg,
                    $@"^\s*{Regex.Escape(cvar.Key)}\s+(\S+)",
                    RegexOptions.Multiline
                );

                if (match.Success)
                {
                    value = match.Groups[1].Value;
                    break;
                }
            }

            _gameServer.SendCommands([$"{cvar.Key} {value}"]);
        }
    }

    // A server that takes a map over loads its round before it goes live.
    public void SetRoundLimitsForLoad()
    {
        if (_liveMapId != GetCurrentMap()?.id)
        {
            SetRoundLimits();
        }
    }

    private void SetRoundLimits()
    {
        if (_matchData == null)
        {
            return;
        }

        SetConVar("mp_maxrounds", _matchData.options.MaxRounds());
        SetConVar("mp_overtime_enable", _matchData.options.OvertimeEnabled());
    }

    private void StartLive()
    {
        knifeSystem.Reset();

        if (_matchData == null)
        {
            return;
        }

        _logger.LogInformation("Starting Live Match");
        _liveMapId = GetCurrentMap()?.id;

        SetConVar("sv_disable_teamselect_menu", true);

        // mp_backup_round_auto is enabled in _backUpManagement.Setup().

        SetRoundLimits();
        SetConVar("mp_halftime_pausematch", false);

        _gameServer.SendCommands(MatchConfigExecCommands());

        ApplyWorkshopBlockedCvars();

        _core.Scheduler.NextTick(() =>
        {
            _gameDemos.Start();
            _backUpManagement.Setup();

            _core.Scheduler.NextTick(() =>
            {
                ResumeMatch(null, true);

                if (IsWarmup() || IsKnife())
                {
                    _gameServer.SendCommands(["mp_restartgame 1;mp_warmup_end;"]);
                }

                _core.Scheduler.NextTick(() =>
                {
                    _timeoutSystem.PublishTimeoutState();
                });
            });
        });
    }

    // Off until verified on a live server through a regulation and an overtime
    // halftime: CS2 also keeps a per-controller m_bSwitchTeamsOnNextRoundReset,
    // so the pending swap may skip a player who joined after it was armed.
    private static readonly bool PlaceOnPreSwapSideWhileSwitching = false;

    public void EnforceMemberTeam(IPlayer player, Team? currentTeam = null)
    {
        Team expectedTeam = GetExpectedTeam(player);

        if (expectedTeam == Team.None)
        {
            return;
        }

        if (currentTeam == null)
        {
            currentTeam = player.Controller.Team;
        }

        Team placementTeam = GetPlacementSide(expectedTeam);

        if (currentTeam != placementTeam)
        {
            _logger.LogInformation(
                $"[team] Changing Team {player.Name} ({player.SteamID}) {currentTeam} -> {placementTeam} (expected: {expectedTeam})"
            );

            TimerUtility.AddTimer(
                0.1f,
                () =>
                {
                    if (!player.IsValid)
                    {
                        return;
                    }

                    Team applyExpectedTeam = GetExpectedSide(player);

                    if (applyExpectedTeam == Team.None)
                    {
                        return;
                    }

                    Team applyPlacementTeam = GetPlacementSide(applyExpectedTeam);

                    player.ChangeTeam(applyPlacementTeam);

                    TimerUtility.AddTimer(
                        WarmupRespawnCheckSeconds,
                        () => RespawnIfStuckInWarmup(player)
                    );

                    _logger.LogInformation(
                        $"[team] ChangeTeam applied {player.Name} ({player.SteamID}) -> {applyPlacementTeam} (expected: {applyExpectedTeam}, playerSwitchTeamsOnNextRoundReset: {player.Controller.SwitchTeamsOnNextRoundReset}, {TeamSwitchState()})"
                    );
                }
            );

            ILocalizer localizer = _gameServer.LocalizerFor(player);

            _gameServer.Message(
                MessageType.Chat,
                localizer[
                    "match.assigned_team",
                    expectedTeam == Team.T ? "[gold]" : "[blue]",
                    localizer[TeamUtility.TeamNameKey(expectedTeam)]
                ],
                player
            );
        }

        captainSystem.IsCaptain(player, expectedTeam);
    }

    // ChangeTeam kills the player and warmup does not always spawn them again.
    // Checked after a pending mp_restartgame 1 has run (#241) and only if still dead.
    private const float WarmupRespawnCheckSeconds = 2.0f;

    private void RespawnIfStuckInWarmup(IPlayer player)
    {
        if (
            !player.IsValid
            || player.Controller.PawnIsAlive
            || (player.Controller.Team != Team.T && player.Controller.Team != Team.CT)
            || !IsWarmup()
            || IsKnife()
            || MatchUtility.Rules()?.WarmupPeriod != true
        )
        {
            return;
        }

        _logger.LogInformation(
            $"[team] Respawning {player.Name} ({player.SteamID}), still dead on {player.Controller.Team} in warmup"
        );
        player.Respawn();
    }

    public void ReconcileMemberTeams()
    {
        List<IPlayer> mismatched = new List<IPlayer>();
        int placed = 0;

        foreach (var player in MatchUtility.Players())
        {
            Team expectedSide = GetExpectedSide(player);

            if (expectedSide != Team.T && expectedSide != Team.CT)
            {
                continue;
            }

            placed++;

            if (player.Controller.Team != expectedSide)
            {
                mismatched.Add(player);
            }
        }

        if (mismatched.Count == 0)
        {
            return;
        }

        if (!TeamRotation.ShouldReconcile(mismatched.Count, placed))
        {
            _logger.LogWarning(
                $"[team] Skipping round start reconcile: {mismatched.Count} of {placed} players are off their expected side ({TeamSwitchState()})"
            );
            return;
        }

        _logger.LogInformation(
            $"[team] Round start reconcile: moving {mismatched.Count} of {placed} players to their expected side"
        );

        foreach (var player in mismatched)
        {
            EnforceMemberTeam(player);
        }
    }

    public Team GetPlacementSide(Team expectedSide)
    {
        bool switchingAtReset =
            PlaceOnPreSwapSideWhileSwitching
            && MatchUtility.Rules()?.SwitchingTeamsAtRoundReset == true;

        return TeamUtility.TeamNumToTeam(
            TeamRotation.PlacementSide((int)expectedSide, switchingAtReset)
        );
    }

    public string TeamSwitchState()
    {
        CCSGameRules? rules = MatchUtility.Rules();

        return $"switchingTeamsAtRoundReset={rules?.SwitchingTeamsAtRoundReset} gamePhase={rules?.GamePhase} freezePeriod={rules?.FreezePeriod}";
    }

    public Team GetExpectedTeam(IPlayer player)
    {
        MatchData? matchData = GetMatchData();
        MatchMap? currentMap = GetCurrentMap();

        if (matchData == null || currentMap == null)
        {
            return Team.None;
        }

        MatchMember? member = MatchUtility.GetMemberFromLineup(
            matchData,
            player.SteamID.ToString(),
            player.Name
        );

        if (member == null)
        {
            return Team.Spectator;
        }

        UpdatePlayerName(player, member.name);

        if (member.is_banned)
        {
            player.Kick(
                "banned",
                ENetworkDisconnectionReason.NETWORK_DISCONNECT_BANADDED
            );
            return Team.None;
        }

        if (member.is_muted)
        {
            player.VoiceFlags = VoiceFlagValue.Muted;
        }
        else
        {
            player.VoiceFlags = VoiceFlagValue.Normal;
        }

        return GetExpectedSide(player);
    }

    public Team GetExpectedSide(IPlayer player)
    {
        MatchData? matchData = GetMatchData();
        MatchMap? currentMap = GetCurrentMap();

        if (matchData == null || currentMap == null)
        {
            return Team.None;
        }

        MatchMember? member = MatchUtility.GetMemberFromLineup(
            matchData,
            player.SteamID.ToString(),
            player.Name
        );

        if (member == null)
        {
            return Team.Spectator;
        }

        return TeamUtility.GetLineupSide(
            matchData,
            currentMap,
            member.match_lineup_id,
            _gameServer.GetTotalRoundsPlayed()
        );
    }

    private void KickBots()
    {
        if (_matchData == null)
        {
            return;
        }

        if (_environmentService.AllowBots())
        {
            _logger.LogInformation("Environment allows bots");
            int expectedPlayers = GetExpectedPlayerCount();

            _gameServer.SendCommands(["bot_quota_mode normal", $"bot_quota {expectedPlayers / 2}"]);

            return;
        }

        _gameServer.SendCommands(["bot_kick"]);
    }

    public void UpdatePlayerName(IPlayer player, string name, string? tag = null)
    {
        if (player == null)
        {
            return;
        }

        if (player.IsFakeClient)
        {
            return;
        }

        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        name = PlayerNameUtility.Fit(name);

        // player.Name is the engine's client name, which never reflects our rename
        if (player.Controller.PlayerName != name)
        {
            player.Controller.PlayerName = name;
            player.Controller.PlayerNameUpdated();
            RedrawScoreboards();
        }

        if (tag != null)
        {
            tag = tag.Trim();
        }
        else
        {
            MatchData? matchData = GetMatchData();
            if (matchData != null)
            {
                tag = MatchUtility.GetPlayerLineupTag(matchData, player);
            }
        }

        ClanTagUtility.Set(player.Controller, tag ?? "");
    }

    public void RestorePlayerName(IPlayer player)
    {
        MatchData? matchData = GetMatchData();
        if (matchData == null || !player.IsValid || player.IsFakeClient)
        {
            return;
        }

        MatchMember? member = MatchUtility.GetMemberFromLineup(
            matchData,
            player.SteamID.ToString(),
            player.Name
        );

        if (member == null || string.IsNullOrEmpty(member.name))
        {
            return;
        }

        string name = PlayerNameUtility.Fit(member.name);

        if (player.Controller.PlayerName == name)
        {
            return;
        }

        _logger.LogInformation(
            $"Restoring lineup name for {player.SteamID}: {player.Controller.PlayerName} -> {name}"
        );

        // keep the current tag so ready, camera and role tags survive
        UpdatePlayerName(player, name, player.Controller.Clan);
    }

    public void RestorePlayerNames()
    {
        foreach (var player in MatchUtility.Players())
        {
            RestorePlayerName(player);
        }
    }

    private const float PlayerNameWatchSeconds = 5.0f;

    private float _playerNameWatchUntil;
    private bool _watchingPlayerNames;

    // A few ticks after a match begins (knife / live) CS2 resets every player back to
    // their Steam name without firing any event, so watch briefly and undo it.
    public void WatchPlayerNames()
    {
        _playerNameWatchUntil = _core.Engine.GlobalVars.CurrentTime + PlayerNameWatchSeconds;

        if (_watchingPlayerNames)
        {
            return;
        }

        _watchingPlayerNames = true;
        WatchPlayerNamesTick();
    }

    private void WatchPlayerNamesTick()
    {
        if (_core.Engine.GlobalVars.CurrentTime > _playerNameWatchUntil)
        {
            _watchingPlayerNames = false;
            return;
        }

        _core.Scheduler.NextTick(WatchPlayerNamesTick);

        RestorePlayerNames();
    }

    private const float PlayerNameCheckSeconds = 1.0f;

    private CancellationTokenSource? _playerNameCheckTimer;

    // CS2 also puts one player's Steam name back mid-match, with no event to catch it
    private void StartPlayerNameCheck()
    {
        if (_playerNameCheckTimer != null)
        {
            return;
        }

        _playerNameCheckTimer = TimerUtility.Repeat(PlayerNameCheckSeconds, RestorePlayerNames);
    }

    private void StopPlayerNameCheck()
    {
        TimerUtility.Kill(_playerNameCheckTimer);
        _playerNameCheckTimer = null;
    }

    private bool _scoreboardRedrawQueued;

    // a client only redraws another player's name on nextlevel_changed, and each one
    // rebuilds every open scoreboard, so send it to everyone at most once a tick
    private void RedrawScoreboards()
    {
        if (_scoreboardRedrawQueued)
        {
            return;
        }

        _scoreboardRedrawQueued = true;
        _core.Scheduler.NextTick(() =>
        {
            _scoreboardRedrawQueued = false;
            _core.GameEvent.Fire<EventNextlevelChanged>();
        });
    }

    public void SetupBroadcast()
    {
        if (_matchData == null || IsMapFinished())
        {
            return;
        }

        ApplyReplayRelay();

        SetConVar("tv_delay", _matchData.options.tv_delay);
        SetConVar("tv_record_immediate", 1);

        if (_matchData.options.use_playcast)
        {
            _logger.LogInformation(
                $"TV Broadcast URL: {_environmentService.GetRelayUrl()}/{_matchData.id}"
            );

            SetConVar("tv_broadcast_url", $"{_environmentService.GetRelayUrl()}/{_matchData.id}");
            SetConVar("tv_broadcast_origin_auth", $"{_matchData.id}:{_matchData.password}");

            HibernationUtility.NextTick(() =>
            {
                _gameServer.SendCommands(["tv_broadcast 1"]);
                _logger.LogInformation("Sending TV Broadcast command");
            });
        }
        else
        {
            SetConVar("sv_deltaticks_enforce", 0);
        }
    }

    public void SetReplayRelay(bool enabled)
    {
        if (_matchData != null)
        {
            _matchData.options.replay_relay = enabled;
        }

        ApplyReplayRelay();
    }

    private void ApplyReplayRelay()
    {
        string relayUrl = _environmentService.GetRelayUrl();
        ReplayRelayPlan plan = ReplayRelay.Plan(
            ReplayRelay.Wanted(_matchData),
            relayUrl,
            name => _core.ConVar.FindAsString(name) != null
        );

        if (plan.Warning != null)
        {
            _logger.LogWarning(plan.Warning);
        }
        else if (!plan.Start)
        {
            _logger.LogInformation(ReplayRelay.NotWanted);
        }

        bool lockFailed =
            plan.Lock
            && !TrySetConVar(ReplayRelay.Password, ReplayRelay.NewPassword(_matchData?.password));

        if (lockFailed)
        {
            _logger.LogWarning(
                $"Could not set {ReplayRelay.Password}, so the replay relay stays off"
            );
        }
        else if (plan.Lock)
        {
            SetConVar(ReplayRelay.Delay, 0);
        }

        if (plan.Stop || (plan.Start && lockFailed))
        {
            _gameServer.SendCommands([ReplayRelay.StopCommand]);
        }

        if (!plan.Start || lockFailed || _matchData == null)
        {
            return;
        }

        string? instanceOff = ReplayRelay.InstanceOff(
            ReplayRelay.On(_core.ConVar.FindAsString(ReplayRelay.Enable)?.ValueAsString)
        );

        if (instanceOff != null)
        {
            _logger.LogWarning(instanceOff);
        }

        string url = ReplayRelay.Url(relayUrl, _matchData.id);
        _logger.LogInformation($"Replay relay URL: {url}");

        SetConVar(ReplayRelay.BroadcastUrl, url);
        SetConVar(ReplayRelay.BroadcastOriginAuth, ReplayRelay.OriginAuth(_matchData));

        HibernationUtility.NextTick(() =>
        {
            if (ReplayRelay.Wanted(_matchData))
            {
                _gameServer.SendCommands([ReplayRelay.StartCommand]);
                _logger.LogInformation($"Replay relay: sent {ReplayRelay.StartCommand} for {url}");
                return;
            }

            _logger.LogWarning("Replay relay off: it was turned off before it could start");
        });
    }

    public void Reset()
    {
        _logger.LogInformation("resetting match state");
        EndPhase();
        SetReplayRelay(false);
        TimerUtility.Kill(_mapChangeCountdownTimer);
        StopPlaycastWindowHeartbeat();
        StopPlayerNameCheck();

        _currentMapStatus = eMapStatus.Unknown;
        _pauseReason = null;
        _configuredMapId = null;
        _liveMapId = null;

        gameEnded = false;

        captainSystem.Reset();
        knifeSystem.Reset();
        _surrenderSystem.EndVote();
        _avatarSystem.Clear();
    }

    private void SetConVar(string name, string value)
    {
        // String convar: the string accessor is the correct one.
        if (!TrySetConVar<string>(name, value))
        {
            _logger.LogWarning("SetConVar: could not set {Name}={Value}", name, value);
        }
    }

    private void SetConVar(string name, int value)
    {
        // The caller passes an int, but the convar may actually be int/float/bool.
        // SwiftlyS2's Find<T> throws on a type mismatch, so try each numeric type
        // and use the matching typed accessor (which does a reliable native write).
        if (
            TrySetConVar(name, value)
            || TrySetConVar(name, (float)value)
            || TrySetConVar(name, value != 0)
        )
        {
            return;
        }

        _logger.LogWarning("SetConVar: could not set {Name}={Value}", name, value);
    }

    private void SetConVar(string name, bool value)
    {
        if (TrySetConVar(name, value) || TrySetConVar(name, value ? 1 : 0))
        {
            return;
        }

        _logger.LogWarning("SetConVar: could not set {Name}={Value}", name, value);
    }

    // Sets a convar via the typed SwiftlyS2 accessor. Returns false (instead of
    // throwing) when the convar doesn't exist or isn't of type T, so callers can
    // fall through to the correct type.
    private bool TrySetConVar<T>(string name, T value)
    {
        try
        {
            var conVar = _core.ConVar.Find<T>(name);
            if (conVar == null)
            {
                return false;
            }

            conVar.Value = value;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
