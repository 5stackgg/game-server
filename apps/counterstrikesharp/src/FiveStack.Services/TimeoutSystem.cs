using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Utils;
using FiveStack.Entities;
using FiveStack.Enums;
using FiveStack.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Timer = CounterStrikeSharp.API.Modules.Timers.Timer;

namespace FiveStack;

public class TimeoutSystem
{
    private readonly HashSet<CsTeam> _teamsPendingResume = new();
    private bool _requiresTeamResumeForCurrentPause;
    private readonly ReconnectTimeouts _reconnectTimeouts = new();
    private Timer? _reconnectTimer;
    private DateTime? _reconnectTimeoutEnds;
    private bool _reconnectTimeoutOwed;
    private bool _waitsOnEmptyLineup;
    private bool _breakPause;
    private bool _breakHeld;
    private readonly HashSet<(Guid MapId, int Round)> _breaksTaken = new();
    private (Guid MapId, int Round)? _breakAfterPause;
    private readonly TacticalTimeoutTracker _tacticalTimeout = new();
    private Timer? _tacticalTimeoutWatch;
    private (Guid MapId, int Round, int Lineup)? _tacticalTimeoutCall;
    private readonly MatchEvents _matchEvents;
    private readonly GameServer _gameServer;
    private readonly MatchService _matchService;
    private readonly GameBackUpRounds _backUpManagement;
    private readonly ILogger<TimeoutSystem> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly CoachSystem _coachSystem;
    private readonly CaptainSystem _captainSystem;
    private readonly CameraSystem _cameraSystem;
    public VoteSystem? pauseVote;
    public VoteSystem? resumeVote;

    public TimeoutSystem(
        ILogger<TimeoutSystem> logger,
        MatchEvents matchEvents,
        GameServer gameServer,
        MatchService matchService,
        GameBackUpRounds backUpManagement,
        IServiceProvider serviceProvider,
        CoachSystem coachSystem,
        CaptainSystem captainSystem,
        CameraSystem cameraSystem
    )
    {
        _logger = logger;
        _matchEvents = matchEvents;
        _gameServer = gameServer;
        _matchService = matchService;
        _serviceProvider = serviceProvider;
        _backUpManagement = backUpManagement;
        _coachSystem = coachSystem;
        _captainSystem = captainSystem;
        _cameraSystem = cameraSystem;
    }

    public void RemovePlayerVoteOnDisconnect(ulong steamId)
    {
        pauseVote?.RemovePlayerVote(steamId);
        resumeVote?.RemovePlayerVote(steamId);
    }

    public void Reset()
    {
        pauseVote?.Abandon();
        pauseVote = null;
        resumeVote?.Abandon();
        resumeVote = null;
        ClearPendingTeamResumes();
        StopReconnectTimeout();
    }

    public void RequestPause(CCSPlayerController? player)
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        if (match == null || !match.IsInPlay() || _backUpManagement.IsResettingRound())
        {
            _gameServer.Message(
                HudDestination.Chat,
                _gameServer.Localize(player, "timeout.cannot_pause_not_live", ChatColors.Red),
                player
            );
            return;
        }

        if (IsTimeoutActive())
        {
            SendTimeoutAlreadyActiveMessage(player);
            return;
        }

        if (IsBreak() && (player == null || IsBreakStaff(player, match.GetMatchData())))
        {
            HoldBreak(match);
            match.RepublishPause();
            _gameServer.MessageEach(
                HudDestination.Alert,
                viewer => _gameServer.Localize(viewer, "timeout.admin_paused")
            );
            return;
        }

        if (ShouldRequireTeamResume())
        {
            SendAlreadyPausedMessage(player);
            return;
        }

        Func<CCSPlayerController?, string> pauseMessage = viewer =>
            _gameServer.Localize(viewer, "timeout.admin_paused");

        if (player != null)
        {
            if (!CanPause(player))
            {
                if (pauseVote != null && pauseVote.IsVoteActive())
                {
                    pauseVote.CastVote(player, true);
                    return;
                }

                pauseVote = _serviceProvider.GetRequiredService(typeof(VoteSystem)) as VoteSystem;

                if (pauseVote != null)
                {
                    pauseVote.StartVote(
                        "timeout.vote.technical",
                        [],
                        new CsTeam[] { CsTeam.CounterTerrorist, CsTeam.Terrorist },
                        (
                            () =>
                            {
                                _logger.LogInformation("technical pause vote passed");
                                PauseTechMatch(viewer =>
                                    _gameServer.Localize(viewer, "timeout.vote.technical_passed")
                                );
                                pauseVote = null;
                            }
                        ),
                        () =>
                        {
                            _logger.LogInformation("technical pause vote failed");
                            pauseVote = null;
                        },
                        true,
                        30
                    );

                    if (player != null && pauseVote != null)
                    {
                        pauseVote.CastVote(player, true);
                    }
                }

                return;
            }

            string pausedBy = player.PlayerName;
            pauseMessage = viewer =>
                _gameServer.Localize(viewer, "timeout.player_paused", pausedBy, ChatColors.Red);
        }

        PauseTechMatch(pauseMessage);
    }

    private bool CanPause(CCSPlayerController? player)
    {
        if (player == null)
        {
            return true;
        }

        MatchData? matchData = _matchService.GetCurrentMatch()?.GetMatchData();

        return TimeoutUtility.CanPause(
            GetTechnicalPauseSetting(),
            ConnectedRole(player, matchData),
            LineupRole(player, matchData),
            _coachSystem.IsCoach(player, player.Team),
            _captainSystem.IsCaptain(player, player.Team)
        );
    }

    // Coaches watch from spectators, so a coach's side is their lineup's.
    private CsTeam TimeoutSide(CCSPlayerController player)
    {
        if (player.Team == CsTeam.Terrorist || player.Team == CsTeam.CounterTerrorist)
        {
            return player.Team;
        }

        MatchManager? match = _matchService.GetCurrentMatch();
        MatchData? matchData = match?.GetMatchData();
        MatchMap? currentMap = match?.GetCurrentMap();

        if (matchData == null || currentMap == null || !_coachSystem.IsCoach(player, player.Team))
        {
            return CsTeam.None;
        }

        return TeamUtility.GetLineupSide(
            matchData,
            currentMap,
            player.SteamID.ToString() == matchData.lineup_1.coach_steam_id
                ? matchData.lineup_1_id
                : matchData.lineup_2_id,
            _gameServer.GetTotalRoundsPlayed()
        );
    }

    private void CannotPauseMessage(CCSPlayerController? player, string refusalKey)
    {
        if (player == null)
        {
            return;
        }

        _gameServer.Message(
            HudDestination.Chat,
            _gameServer.Localize(player, refusalKey, ChatColors.Red),
            player
        );
    }

    public void RequestResume(CCSPlayerController? player, bool readyCommand = false)
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        MatchData? matchData = match?.GetMatchData();

        if (match == null || matchData == null)
        {
            return;
        }

        bool overrides =
            player != null
            && BreakUtility.OverridesResume(
                _breakPause,
                _breakHeld,
                ConnectedRole(player, matchData),
                LineupRole(player, matchData),
                InMatch(player, matchData),
                readyCommand
            );

        // Asked before any pause is: a vote's own never reaches the map's status.
        bool endedVote = (player == null || overrides) && _backUpManagement.AbandonPlayersVote();

        if (endedVote && !match.IsPaused())
        {
            ResumeOverVote(match, player);
            return;
        }

        if (
            player != null
            && !_backUpManagement.IsResettingRound()
            && !TimeoutUtility.HasPauseToResume(
                match.GetCurrentMapStatus(),
                MatchUtility.Rules()?.MatchWaitingForResume == true
            )
        )
        {
            if (!IsTimeoutActive())
            {
                _gameServer.Message(
                    HudDestination.Chat,
                    _gameServer.Localize(player, "timeout.not_paused", ChatColors.Red),
                    player
                );
            }

            return;
        }

        Func<CCSPlayerController?, string> resumeMessage = viewer =>
            _gameServer.Localize(viewer, "timeout.admin_resumed");

        // Refuse while a required camera is still down, on the same terms as the
        // empty-team gate below: the pause exists because someone is unwatched,
        // so resuming before that is fixed defeats the whole point. Admins keep
        // their override for a camera that is never coming back.
        if (
            player != null
            && !overrides
            && _cameraSystem.IsBlocking()
        )
        {
            _gameServer.Message(
                HudDestination.Chat,
                _gameServer.Localize(player, "camera.cannot_resume", _cameraSystem.OfflineNames()),
                player
            );
            return;
        }

        // Refuse while a side has nobody in the server. The match pauses itself
        // when it goes short-handed, and resuming into an empty team just plays
        // rounds out against nobody -- free rounds for whoever is still here.
        // Console/RCON is unaffected; this only gates the chat command, and
        // admins keep their override -- they are the ones who have to unstick a
        // match nobody is coming back to.
        if (player != null && !overrides && IsATeamEmpty())
        {
            _gameServer.Message(
                HudDestination.Chat,
                _gameServer.Localize(player, "timeout.cannot_resume_empty_team"),
                player
            );
            return;
        }

        if (player != null)
        {
            if (ShouldRequireTeamResume())
            {
                if (overrides)
                {
                    Resume(match, resumeMessage, player);
                    return;
                }

                if (_breakPause)
                {
                    ReadyForBreak(match, matchData, player);
                    return;
                }

                if (_breakHeld)
                {
                    TellHeld(player);
                    return;
                }

                if (!CanPause(player))
                {
                    CannotPauseMessage(
                        player,
                        TimeoutUtility.ResumeRefusal(GetTechnicalPauseSetting())
                    );
                    return;
                }

                CsTeam side = TimeoutSide(player);

                if (!_teamsPendingResume.Contains(side))
                {
                    _gameServer.Message(
                        HudDestination.Chat,
                        _gameServer.Localize(player, "timeout.team_already_resumed", ChatColors.Red),
                        player
                    );
                    return;
                }

                if (RestoreWaits(player))
                {
                    return;
                }

                _teamsPendingResume.Remove(side);
                if (ShouldRequireTeamResume())
                {
                    string teamResumedBy = player.PlayerName;
                    CsTeam resumedFor = side;

                    _gameServer.MessageEach(
                        HudDestination.Alert,
                        viewer =>
                            _gameServer.Localize(
                                viewer,
                                "timeout.team_resumed",
                                teamResumedBy,
                                ChatColors.Red,
                                _gameServer.Localize(viewer, TeamUtility.TeamNameKey(resumedFor))
                            )
                    );
                    return;
                }
            }

            if (RestoreWaits(player))
            {
                return;
            }

            if (!CanPause(player))
            {
                if (resumeVote != null && resumeVote.IsVoteActive())
                {
                    resumeVote.CastVote(player, true);
                    return;
                }

                resumeVote = _serviceProvider.GetRequiredService(typeof(VoteSystem)) as VoteSystem;

                if (resumeVote != null)
                {
                    resumeVote.StartVote(
                        "timeout.vote.resume",
                        [],
                        new CsTeam[] { CsTeam.CounterTerrorist, CsTeam.Terrorist },
                        (
                            () =>
                            {
                                _logger.LogInformation("resume vote passed");
                                resumeVote = null;

                                if (_cameraSystem.IsBlocking())
                                {
                                    _gameServer.MessageEach(
                                        HudDestination.Chat,
                                        viewer =>
                                            _gameServer.Localize(
                                                viewer,
                                                "camera.cannot_resume",
                                                _cameraSystem.OfflineNames()
                                            )
                                    );
                                    return;
                                }

                                _matchService
                                    .GetCurrentMatch()
                                    ?.ResumeMatch(viewer =>
                                        _gameServer.Localize(viewer, "timeout.vote.resume_passed")
                                    );
                            }
                        ),
                        () =>
                        {
                            _logger.LogInformation("resume vote failed");
                            resumeVote = null;
                        },
                        true,
                        30
                    );

                    if (player != null && resumeVote != null)
                    {
                        resumeVote.CastVote(player, true);
                    }
                }

                return;
            }

            string resumedBy = player.PlayerName;
            resumeMessage = viewer =>
                _gameServer.Localize(viewer, "timeout.player_resumed", resumedBy, ChatColors.Red);
        }

        Resume(match, resumeMessage, player);
    }

    // Only staff and the console get past the camera gate, so play going on with
    // a camera still down is them overriding it.
    private void Resume(
        MatchManager match,
        Func<CCSPlayerController?, string> message,
        CCSPlayerController? player
    )
    {
        if (RestoreWaits(player) || ResumeWaits(player))
        {
            return;
        }

        ClearPendingTeamResumes();
        match.ResumeMatch(message);

        if (!match.IsPaused() && _cameraSystem.IsBlocking())
        {
            _cameraSystem.Override();
        }
    }

    // The vote was all that paused play, so the map has no pause of its own to end.
    private void ResumeOverVote(MatchManager match, CCSPlayerController? player)
    {
        if (StartBreakAfterPause() || ResumeWaits(player))
        {
            return;
        }

        Func<CCSPlayerController?, string> resumed = viewer =>
            _gameServer.Localize(viewer, "timeout.admin_resumed");

        _gameServer.MessageEach(HudDestination.Center, resumed);
        Resume(match, resumed, player);
    }

    public void ClearPendingTeamResumes()
    {
        _teamsPendingResume.Clear();
        _requiresTeamResumeForCurrentPause = false;
        _breakPause = false;
        _breakHeld = false;
    }

    public bool IsBreak()
    {
        return _breakPause && _matchService.GetCurrentMatch()?.IsPaused() == true;
    }

    public bool IsHeld()
    {
        return _breakHeld && _matchService.GetCurrentMatch()?.IsPaused() == true;
    }

    // False when .r is not about a break.
    public bool AnswerReady(CCSPlayerController player)
    {
        switch (
            BreakUtility.ReadyCommand(
                _breakPause,
                _breakHeld,
                _matchService.GetCurrentMatch()?.IsPaused() == true
            )
        )
        {
            case eReadyCommand.Break:
                RequestResume(player, readyCommand: true);
                return true;
            case eReadyCommand.Held:
                TellHeld(player);
                return true;
            case eReadyCommand.Queued:
                _gameServer.Message(
                    HudDestination.Chat,
                    _gameServer.Localize(player, "break.queued", CommandUtility.PublicChatTrigger),
                    player
                );
                return true;
            default:
                return false;
        }
    }

    private void TellHeld(CCSPlayerController player)
    {
        _gameServer.Message(HudDestination.Chat, _gameServer.Localize(player, "break.held"), player);
    }

    public void ForgetBreaks()
    {
        _breaksTaken.Clear();
        _breakAfterPause = null;
    }

    public void StartBreak()
    {
        _breakAfterPause = null;
        ArmBreak(false);
    }

    // A reload mid-break comes back paused with no reason: in a break round's freeze time that is the break.
    public bool RearmBreak()
    {
        return _matchService.GetCurrentMatch()?.IsFreezePeriod() == true && ArmBreak(true);
    }

    // Only why a map was paused is kept, so what that waits on is set up again. A
    // break that could still be owed here follows the pause. False leaves the pause
    // itself to the caller.
    public bool ComeBackTo(ePauseReason? kept)
    {
        if (kept == null || kept == ePauseReason.Break)
        {
            return RearmBreak();
        }

        if (kept == ePauseReason.Tech || kept == ePauseReason.Hold)
        {
            WaitForBothTeams();
        }

        _breakHeld = kept == ePauseReason.Hold;

        return _matchService.GetCurrentMatch()?.IsFreezePeriod() == true
            && ArmBreak(true, kept: kept);
    }

    // The timers a pause ran on went with the plugin that started them.
    public void CameBackTo(ePauseReason? reason)
    {
        if (reason == ePauseReason.Roster)
        {
            WaitForRosterAgain();
        }
        else if (reason == ePauseReason.Camera)
        {
            _cameraSystem.PauseIfOwed();
        }
    }

    private void WaitForBothTeams()
    {
        _teamsPendingResume.Clear();
        _teamsPendingResume.Add(CsTeam.CounterTerrorist);
        _teamsPendingResume.Add(CsTeam.Terrorist);
        _requiresTeamResumeForCurrentPause = true;
    }

    private void WaitForRosterAgain()
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        MatchData? matchData = match?.GetMatchData();

        if (match == null || matchData == null || !RosterOwnsPause())
        {
            return;
        }

        List<(string SteamId, string Name)> connected = MatchUtility
            .Players()
            .Select(player => (player.SteamID.ToString(), player.PlayerName))
            .ToList();

        if (!ReconnectPauseUtility.ShouldPause(matchData, connected, match.GetExpectedPlayerCount()))
        {
            match.ResumeMatch();
            return;
        }

        SettleRosterPause(match, matchData, connected);
    }

    // Instead of resuming, the pause or vote that held the break off becomes the break.
    public bool StartBreakAfterPause()
    {
        (Guid MapId, int Round)? owed = _breakAfterPause;
        _breakAfterPause = null;

        return owed != null
            && _matchService.GetCurrentMatch()?.IsFreezePeriod() == true
            && ArmBreak(false, owed);
    }

    private bool ArmBreak(
        bool reloaded,
        (Guid MapId, int Round)? owedAfterPause = null,
        ePauseReason? kept = null
    )
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        MatchData? matchData = match?.GetMatchData();
        MatchMap? currentMap = match?.GetCurrentMap();

        if (match == null || matchData == null || currentMap == null)
        {
            return false;
        }

        int roundsPlayed = _gameServer.GetTotalRoundsPlayed();
        (Guid MapId, int Round) key = (match.GetActiveMapId() ?? currentMap.id, roundsPlayed);
        int? breakNumber = BreakUtility.BreakBefore(
            roundsPlayed,
            matchData.options.mr,
            TechnicalTimeoutSetting("mp_overtime_maxrounds", 6),
            matchData.options.SwapsSides(),
            matchData.options.OvertimeEnabled()
        );

        bool votedOn = _backUpManagement.IsPlayersVoteOpen();

        if (
            !BreakUtility.Owed(
                matchData.options.halftime_pausematch,
                (reloaded || match.IsInPlay()) && !match.isSurrendered(),
                !votedOn
                    && (
                        _backUpManagement.HoldsRoundResults()
                        || _backUpManagement.IsResettingRound()
                    ),
                _breaksTaken.Contains(key),
                ScoresTied(),
                breakNumber
            )
        )
        {
            return false;
        }

        if (owedAfterPause != null && !owedAfterPause.Value.Equals(key))
        {
            return false;
        }

        if (
            (kept != null && kept != ePauseReason.Hold)
            || (
                owedAfterPause == null
                && !reloaded
                && (votedOn || BreakUtility.WaitsFor(match.GetPauseReason()))
            )
        )
        {
            _breakAfterPause = key;
            return false;
        }

        _breaksTaken.Add(key);

        if (kept == ePauseReason.Hold)
        {
            return false;
        }

        pauseVote?.Abandon();
        pauseVote = null;
        resumeVote?.Abandon();
        resumeVote = null;

        _teamsPendingResume.Clear();
        _teamsPendingResume.Add(CsTeam.CounterTerrorist);
        _teamsPendingResume.Add(CsTeam.Terrorist);
        _requiresTeamResumeForCurrentPause = true;
        _breakPause = true;

        int overtime = breakNumber!.Value;
        string trigger = CommandUtility.PublicChatTrigger;

        _logger.LogInformation($"Break before round {roundsPlayed + 1} (overtime {overtime})");

        _gameServer.MessageEach(
            HudDestination.Chat,
            viewer =>
                overtime == BreakUtility.Halftime
                    ? _gameServer.Localize(viewer, "break.halftime", trigger)
                    : _gameServer.Localize(viewer, "break.overtime", overtime, trigger)
        );

        if (owedAfterPause != null && match.IsPaused())
        {
            match.HandPauseTo(ePauseReason.Break);
            match.PauseTakenOver();
            return true;
        }

        match.PauseMatch(
            ePauseReason.Break,
            skipUpdate: reloaded,
            stillRequired: () => _breakPause && ShouldRequireTeamResume()
        );

        return true;
    }

    // Staff hold the match past the teams' ready, as for a broadcast.
    private void HoldBreak(MatchManager match)
    {
        _breakPause = false;
        _breakHeld = true;
        match.HandPauseTo(ePauseReason.Hold);
    }

    // Every round from the restored one on is played again, and so is its break.
    public void GiveBackBreaks(int round)
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        Guid? map = match?.GetActiveMapId() ?? match?.GetCurrentMap()?.id;

        _breaksTaken.RemoveWhere(taken => taken.MapId == map && taken.Round >= round);
    }

    // Players vote a restore through and only staff end a hold, so it leaves that alone.
    public void EndBreakFor(ePauseReason reason)
    {
        if (!_breakPause)
        {
            return;
        }

        MatchManager? match = _matchService.GetCurrentMatch();

        ClearPendingTeamResumes();
        match?.HandPauseTo(reason);

        if (reason == ePauseReason.Restore)
        {
            match?.RepublishPause();
        }
    }

    public Func<CCSPlayerController?, string> RestoredHint(Func<CCSPlayerController?, string> restored)
    {
        return BreakHint() ?? restored;
    }

    private bool RestoreWaits(CCSPlayerController? player)
    {
        if (!_backUpManagement.IsResettingRound())
        {
            return false;
        }

        _logger.LogInformation("Resetting round, cannot resume match");
        _backUpManagement.TellWhyResumeWaits(player);
        return true;
    }

    // ResumeMatch refuses during a tactical timeout, and what holds the pause must outlast that.
    private bool ResumeWaits(CCSPlayerController? player)
    {
        if (IsTimeoutActive())
        {
            _logger.LogInformation("Timeout is active, cannot resume match");
            SendTimeoutAlreadyActiveMessage(player);
            return true;
        }

        return false;
    }

    private bool HandBreakToRoster(MatchManager match, MatchData matchData)
    {
        List<(string SteamId, string Name)> players = MatchUtility
            .Players()
            .Select(player => (player.SteamID.ToString(), player.PlayerName))
            .ToList();

        if (!ReconnectPauseUtility.ShouldPause(matchData, players, match.GetExpectedPlayerCount()))
        {
            return false;
        }

        EndBreakFor(ePauseReason.Roster);

        if (!HoldForRoster(players))
        {
            return false;
        }

        RosterPauseLanded();
        match.RepublishPause();
        _gameServer.MessageEach(HudDestination.Alert, viewer => _gameServer.Localize(viewer, "match.waiting_reconnect"));

        return true;
    }

    public Func<CCSPlayerController?, string>? BreakHint()
    {
        if (_breakHeld)
        {
            return viewer => _gameServer.Localize(viewer, "break.held");
        }

        if (!_breakPause || !ShouldRequireTeamResume())
        {
            return null;
        }

        string trigger = CommandUtility.PublicChatTrigger;

        if (_teamsPendingResume.Count > 1)
        {
            return viewer => _gameServer.Localize(viewer, "break.center_both", trigger);
        }

        CsTeam waiting = _teamsPendingResume.First();

        return viewer =>
            _gameServer.Localize(
                viewer,
                "break.center_one",
                _gameServer.Localize(viewer, TeamUtility.TeamNameKey(waiting)),
                trigger
            );
    }

    // By lineup, so a coach readies their team wherever they stand.
    private void ReadyForBreak(
        MatchManager match,
        MatchData matchData,
        CCSPlayerController player
    )
    {
        Guid? lineupId = BreakUtility.LineupOf(matchData, player.SteamID.ToString());
        MatchMap? currentMap = match.GetCurrentMap();
        CsTeam side =
            lineupId == null || currentMap == null
                ? CsTeam.None
                : TeamUtility.GetLineupSide(
                    matchData,
                    currentMap,
                    lineupId.Value,
                    _gameServer.GetTotalRoundsPlayed()
                );

        if (lineupId != null && side != CsTeam.CounterTerrorist && side != CsTeam.Terrorist)
        {
            side = player.Team;
        }

        if (side != CsTeam.CounterTerrorist && side != CsTeam.Terrorist)
        {
            _gameServer.Message(
                HudDestination.Chat,
                _gameServer.Localize(player, "break.not_in_lineup", ChatColors.Red),
                player
            );
            return;
        }

        CsTeam other = side == CsTeam.CounterTerrorist ? CsTeam.Terrorist : CsTeam.CounterTerrorist;

        if (!_teamsPendingResume.Contains(side))
        {
            _gameServer.Message(
                HudDestination.Chat,
                _gameServer.Localize(
                    player,
                    "break.team_already_ready",
                    ChatColors.Red,
                    _gameServer.Localize(player, TeamUtility.TeamNameKey(other))
                ),
                player
            );
            return;
        }

        if (RestoreWaits(player) || (_teamsPendingResume.Count == 1 && ResumeWaits(player)))
        {
            return;
        }

        _teamsPendingResume.Remove(side);

        if (ShouldRequireTeamResume())
        {
            _gameServer.MessageEach(
                HudDestination.Chat,
                viewer =>
                    _gameServer.Localize(
                        viewer,
                        "break.team_ready",
                        _gameServer.Localize(viewer, TeamUtility.TeamNameKey(side)),
                        _gameServer.Localize(viewer, TeamUtility.TeamNameKey(other))
                    )
            );
            return;
        }

        if (HandBreakToRoster(match, matchData))
        {
            return;
        }

        Resume(match, viewer => _gameServer.Localize(viewer, "break.both_ready"), player);
    }

    private bool InMatch(CCSPlayerController player, MatchData matchData)
    {
        return BreakUtility.LineupOf(matchData, player.SteamID.ToString()) != null;
    }

    // A lineup player's own staff role does not end the other team's break.
    private static bool IsBreakStaff(CCSPlayerController player, MatchData? matchData)
    {
        return TimeoutUtility.IsStaff(ConnectedRole(player, matchData), null);
    }

    private static bool ScoresTied()
    {
        int? t = null;
        int? ct = null;

        foreach (var team in MatchUtility.Teams())
        {
            if (team.TeamNum == (int)CsTeam.Terrorist)
            {
                t = team.Score;
            }
            else if (team.TeamNum == (int)CsTeam.CounterTerrorist)
            {
                ct = team.Score;
            }
        }

        return t == ct;
    }

    public bool ShouldRequireTeamResume()
    {
        return _requiresTeamResumeForCurrentPause && _teamsPendingResume.Count > 0;
    }

    // On a LAN someone at the table says the player is back, so the roster
    // never ends its own pause there.
    public bool RosterOwnsPause()
    {
        MatchManager? match = _matchService.GetCurrentMatch();

        return match != null
            && match.GetPauseReason() == ePauseReason.Roster
            && !match.IsLan()
            && !ShouldRequireTeamResume()
            && !_cameraSystem.IsBlocking();
    }

    // A player at the table asked, so unlike the roster's own resume this ends
    // a LAN pause too. Anyone else in the server is only told who is out, and
    // nobody else reads it.
    public void CheckRoster(CCSPlayerController player)
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        MatchData? matchData = match?.GetMatchData();

        if (match == null || matchData == null)
        {
            return;
        }

        List<(string SteamId, string Name)> connected = MatchUtility
            .Players()
            .Select(present => (present.SteamID.ToString(), present.PlayerName))
            .ToList();

        bool inLineup =
            MatchUtility.GetMemberFromLineup(
                matchData,
                player.SteamID.ToString(),
                player.PlayerName
            ) != null;

        eRosterCheck check = ReconnectPauseUtility.Check(
            match.GetPauseReason(),
            TimeoutUtility.HasPauseToResume(
                match.GetCurrentMapStatus(),
                MatchUtility.Rules()?.MatchWaitingForResume == true
            ),
            ReconnectPauseUtility.ShouldPause(matchData, connected, match.GetExpectedPlayerCount()),
            ShouldRequireTeamResume() || _cameraSystem.IsBlocking() || IsTimeoutActive(),
            inLineup
        );

        if (check == eRosterCheck.NotPaused)
        {
            _gameServer.Message(
                HudDestination.Chat,
                _gameServer.Localize(player, "timeout.not_paused", ChatColors.Red),
                player
            );
            return;
        }

        if (check == eRosterCheck.Missing)
        {
            string missing = string.Join(
                ", ",
                ReadyUtility.EmptySeats(matchData, connected, match.GetExpectedPlayerCount())
            );

            TellRosterCheck(
                player,
                inLineup,
                viewer => _gameServer.Localize(viewer, "timeout.check_missing", missing)
            );
            return;
        }

        if (check == eRosterCheck.Whole)
        {
            TellRosterCheck(
                player,
                inLineup,
                viewer => _gameServer.Localize(viewer, "timeout.check_whole")
            );
            return;
        }

        string checkedBy = player.PlayerName;

        match.ResumeMatch(viewer =>
            _gameServer.Localize(viewer, "timeout.check_resumed", checkedBy, ChatColors.Red)
        );
    }

    // A lineup's own player asks for the table, so everyone reads the answer.
    // Anyone else is answered alone.
    private void TellRosterCheck(
        CCSPlayerController player,
        bool inLineup,
        Func<CCSPlayerController?, string> report
    )
    {
        if (inLineup)
        {
            _gameServer.MessageEach(HudDestination.Chat, report);
            return;
        }

        _gameServer.Message(HudDestination.Chat, report(player), player);
    }

    // A LAN match waits for someone to resume it. Any other waits one technical
    // timeout at a time, each paid by a lineup that is short, and plays on once
    // they are spent.
    public bool HoldForRoster(IEnumerable<(string SteamId, string Name)> connected)
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        MatchData? matchData = match?.GetMatchData();

        if (match == null || matchData == null)
        {
            return false;
        }

        if (match.IsLan() || _reconnectTimeoutOwed || _reconnectTimer != null)
        {
            return true;
        }

        // A break a players' vote holds off waits for a missing player at no cost too.
        if (_breakAfterPause != null)
        {
            return true;
        }

        ePauseReason? held = match.GetPauseReason();

        if (held != null && held != ePauseReason.Roster)
        {
            return true;
        }

        List<(string SteamId, string Name)> players = connected.ToList();

        // A lineup with nobody left is waited on, at no cost: playing on would
        // give the other side rounds against no one.
        _waitsOnEmptyLineup = ReconnectPauseUtility.IsALineupEmpty(
            matchData,
            players,
            match.GetExpectedPlayerCount()
        );

        if (_waitsOnEmptyLineup)
        {
            return true;
        }

        if (!ChargeReconnectTimeout(match, matchData, players))
        {
            return false;
        }

        // The clock only starts once the pause lands: behind a tactical timeout
        // it is retried, and the player may be back before it ever does.
        if (held == ePauseReason.Roster)
        {
            StartReconnectTimer(match);
        }
        else
        {
            _reconnectTimeoutOwed = true;
        }

        return true;
    }

    public bool HoldsForRoster()
    {
        return _reconnectTimeoutOwed
            || _waitsOnEmptyLineup
            || _reconnectTimer != null
            || _matchService.GetCurrentMatch()?.IsLan() == true;
    }

    public void RosterPauseLanded()
    {
        MatchManager? match = _matchService.GetCurrentMatch();

        if (!_reconnectTimeoutOwed || match == null)
        {
            return;
        }

        _reconnectTimeoutOwed = false;
        StartReconnectTimer(match);
    }

    public void RosterChanged(IEnumerable<(string SteamId, string Name)> connected)
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        MatchData? matchData = match?.GetMatchData();

        if (match == null || matchData == null)
        {
            return;
        }

        List<(string SteamId, string Name)> players = connected.ToList();
        bool shortHanded = ReconnectPauseUtility.ShouldPause(
            matchData,
            players,
            match.GetExpectedPlayerCount()
        );

        if (!shortHanded)
        {
            if (_reconnectTimeoutOwed)
            {
                _reconnectTimeouts.Refund();
            }

            _reconnectTimeoutOwed = false;
            _waitsOnEmptyLineup = false;
            return;
        }

        // Charged at the drop, before the pause landed: whoever is short now pays,
        // and a lineup with nobody left is still waited on at no cost.
        if (_reconnectTimeoutOwed)
        {
            _reconnectTimeouts.Refund();
            _waitsOnEmptyLineup = ReconnectPauseUtility.IsALineupEmpty(
                matchData,
                players,
                match.GetExpectedPlayerCount()
            );
            _reconnectTimeoutOwed =
                !_waitsOnEmptyLineup && ChargeReconnectTimeout(match, matchData, players);
            return;
        }

        if (
            !_waitsOnEmptyLineup
            || ReconnectPauseUtility.IsALineupEmpty(
                matchData,
                players,
                match.GetExpectedPlayerCount()
            )
        )
        {
            return;
        }

        if (RosterOwnsPause())
        {
            SettleRosterPause(match, matchData, players);
            return;
        }

        _waitsOnEmptyLineup = false;
        _reconnectTimeoutOwed =
            match.GetPauseReason() == null && ChargeReconnectTimeout(match, matchData, players);
    }

    public int? ReconnectTimeoutSecondsLeft()
    {
        if (_reconnectTimeoutEnds is not DateTime ends || !RosterOwnsPause())
        {
            return null;
        }

        return Math.Max(0, (int)Math.Ceiling((ends - DateTime.UtcNow).TotalSeconds));
    }

    private bool ChargeReconnectTimeout(
        MatchManager match,
        MatchData matchData,
        List<(string SteamId, string Name)> connected
    )
    {
        return TechnicalTimeoutSetting("mp_technical_timeout_duration_s", 120) > 0
            && _reconnectTimeouts.Charge(
                match.GetActiveMapId() ?? matchData.current_match_map_id,
                ReconnectPauseUtility.ShortLineups(
                    matchData,
                    connected,
                    match.GetExpectedPlayerCount()
                ),
                TechnicalTimeoutSetting("mp_technical_timeout_per_team", 2)
            );
    }

    private void StartReconnectTimer(MatchManager match)
    {
        int seconds = Math.Max(1, TechnicalTimeoutSetting("mp_technical_timeout_duration_s", 120));

        _reconnectTimeoutEnds = DateTime.UtcNow.AddSeconds(seconds);
        _reconnectTimer = match.PhaseTimer(seconds, EndReconnectTimeout);
    }

    private void EndReconnectTimeout()
    {
        StopReconnectTimer();

        MatchManager? match = _matchService.GetCurrentMatch();
        MatchData? matchData = match?.GetMatchData();

        if (match == null || matchData == null || !RosterOwnsPause())
        {
            return;
        }

        SettleRosterPause(
            match,
            matchData,
            MatchUtility.Players().Select(player => (player.SteamID.ToString(), player.PlayerName)).ToList()
        );
    }

    private void SettleRosterPause(
        MatchManager match,
        MatchData matchData,
        List<(string SteamId, string Name)> connected
    )
    {
        StopReconnectTimer();

        // ResumeMatch refuses during a tactical timeout or a round restore, and
        // nothing else would come back to a pause whose timeouts are spent.
        if (IsTimeoutActive() || _backUpManagement.IsResettingRound())
        {
            _reconnectTimer = match.PhaseTimer(1, EndReconnectTimeout);
            return;
        }

        _waitsOnEmptyLineup = ReconnectPauseUtility.IsALineupEmpty(
            matchData,
            connected,
            match.GetExpectedPlayerCount()
        );

        if (_waitsOnEmptyLineup)
        {
            return;
        }

        if (ChargeReconnectTimeout(match, matchData, connected))
        {
            StartReconnectTimer(match);
            return;
        }

        match.ResumeMatch(viewer => _gameServer.Localize(viewer, "match.reconnect_timeout_over"));
    }

    private void StopReconnectTimeout()
    {
        StopReconnectTimer();

        if (_reconnectTimeoutOwed)
        {
            _reconnectTimeouts.Refund();
        }

        _reconnectTimeoutOwed = false;
        _waitsOnEmptyLineup = false;
    }

    private void StopReconnectTimer()
    {
        if (_reconnectTimer != null)
        {
            _matchService.GetCurrentMatch()?.KillPhaseTimer(_reconnectTimer);
        }

        _reconnectTimer = null;
        _reconnectTimeoutEnds = null;
    }

    // Read by its own type: a float read as an int is a number in the billions.
    private int TechnicalTimeoutSetting(string name, int fallback)
    {
        try
        {
            ConVar? conVar = ConVar.Find(name);

            if (conVar == null)
            {
                return fallback;
            }

            switch (conVar.Type)
            {
                case ConVarType.Int32:
                    return conVar.GetPrimitiveValue<int>();
                case ConVarType.Float32:
                    return (int)conVar.GetPrimitiveValue<float>();
                default:
                    return fallback;
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, $"Could not read {name}, using {fallback}");

            return fallback;
        }
    }

    // Only meaningful once the match is actually being played -- during warmup
    // a team being empty is normal and resuming is how the match gets going.
    private bool IsATeamEmpty()
    {
        MatchManager? match = _matchService.GetCurrentMatch();

        if (match == null || (!match.IsInPlay() && !match.IsKnife()))
        {
            return false;
        }

        int ts = 0;
        int cts = 0;

        foreach (CCSPlayerController player in MatchUtility.Players())
        {
            if (player.Team == CsTeam.Terrorist)
            {
                ts++;
            }
            else if (player.Team == CsTeam.CounterTerrorist)
            {
                cts++;
            }
        }

        return ts == 0 || cts == 0;
    }

    private void PauseTechMatch(Func<CCSPlayerController?, string> pauseMessage)
    {
        MatchManager? match = _matchService.GetCurrentMatch();

        if (match == null || ShouldRequireTeamResume() || !match.IsInPlay())
        {
            return;
        }

        resumeVote?.Abandon();
        resumeVote = null;

        WaitForBothTeams();
        match.PauseMatch(ePauseReason.Tech, pauseMessage);
    }

    public void CallTacTimeout(CCSPlayerController? player)
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        if (match == null || !match.IsInPlay() || _backUpManagement.IsResettingRound())
        {
            _gameServer.Message(
                HudDestination.Chat,
                _gameServer.Localize(player, "timeout.cannot_tac_not_live", ChatColors.Red),
                player
            );
            return;
        }

        string? blocked = TimeoutUtility.TacticalTimeoutBlocked(
            IsTimeoutActive(),
            _breakPause || _breakHeld
        );

        if (blocked != null)
        {
            CannotPauseMessage(player, blocked);
            return;
        }

        if (player != null)
        {
            CsTeam side = TimeoutSide(player);
            string? refusal = TimeoutUtility.TacticalTimeoutRefusal(
                GetTacticalTimeoutSetting(),
                side == CsTeam.Terrorist || side == CsTeam.CounterTerrorist,
                _coachSystem.IsCoach(player, player.Team),
                _captainSystem.IsCaptain(player, player.Team)
            );

            if (refusal != null)
            {
                CannotPauseMessage(player, refusal);
                return;
            }

            // Read timeout count from CS2's native game rules
            var rules = MatchUtility.Rules();
            int timeoutsAvailable =
                side == CsTeam.Terrorist
                    ? rules?.TerroristTimeOuts ?? 0
                    : rules?.CTTimeOuts ?? 0;

            if (timeoutsAvailable == 0)
            {
                _gameServer.Message(
                    HudDestination.Chat,
                    _gameServer.Localize(player, "timeout.no_timeouts_left"),
                    player
                );
                return;
            }

            // Let CS2 handle the timeout natively
            _gameServer.SendCommands([
                $"timeout_{(side == CsTeam.Terrorist ? "terrorist" : "ct")}_start",
            ]);

            // After CS2 processes the timeout, sync state to DB
            Server.NextFrame(() =>
            {
                int remaining = timeoutsAvailable - 1;

                _gameServer.MessageEach(
                    HudDestination.Alert,
                    viewer => _gameServer.Localize(
                        viewer,
                        "timeout.called_tactical",
                        player.PlayerName,
                        ChatColors.Red,
                        remaining
                    )
                );

                PublishTimeoutState();
            });
        }
        else
        {
            _gameServer.MessageEach(
                HudDestination.Alert,
                viewer => _gameServer.Localize(viewer, "timeout.called_admin")
            );
        }
    }

    private eTimeoutSettings GetTechnicalPauseSetting()
    {
        MatchManager? match = _matchService.GetCurrentMatch();

        if (match == null || !match.IsInPlay() && _backUpManagement.IsResettingRound() == false)
        {
            return eTimeoutSettings.Admin;
        }

        MatchData? matchData = match.GetMatchData();

        if (matchData == null)
        {
            return eTimeoutSettings.Admin;
        }

        eTimeoutSettings timeoutSetting = TimeoutUtility.TimeoutSettingStringToEnum(
            matchData.options.tech_timeout_setting
        );

        return timeoutSetting;
    }

    private eTimeoutSettings GetTacticalTimeoutSetting()
    {
        MatchManager? match = _matchService.GetCurrentMatch();

        if (match == null || !match.IsInPlay() && _backUpManagement.IsResettingRound() == false)
        {
            return eTimeoutSettings.Admin;
        }

        MatchData? matchData = match.GetMatchData();

        if (matchData == null)
        {
            return eTimeoutSettings.Admin;
        }

        eTimeoutSettings timeoutSetting = TimeoutUtility.TimeoutSettingStringToEnum(
            matchData.options.timeout_setting
        );

        return timeoutSetting;
    }

    private static ePlayerRoles? ConnectedRole(CCSPlayerController player, MatchData? matchData)
    {
        return FiveStackPlugin.ConnectRoles.RoleIn(player.SteamID, matchData?.id);
    }

    private static ePlayerRoles? LineupRole(CCSPlayerController player, MatchData? matchData)
    {
        if (matchData == null)
        {
            return null;
        }

        MatchMember? member = MatchUtility.GetMemberFromLineup(
            matchData,
            player.SteamID.ToString(),
            player.PlayerName
        );

        if (member == null)
        {
            return null;
        }

        return PlayerRoleUtility.PlayerRoleStringToEnum(member.role);
    }

    private void SendAlreadyPausedMessage(CCSPlayerController? player)
    {
        if (player == null)
        {
            return;
        }

        _gameServer.Message(
            HudDestination.Chat,
            _gameServer.Localize(player, "timeout.already_paused", ChatColors.Red),
            player
        );
    }

    private void SendTimeoutAlreadyActiveMessage(CCSPlayerController? player)
    {
        if (player == null)
        {
            return;
        }

        _gameServer.Message(
            HudDestination.Chat,
            _gameServer.Localize(player, "timeout.already_active", ChatColors.Red),
            player
        );
    }

    public bool IsTimeoutActive()
    {
        return MatchUtility.Rules()?.TerroristTimeOutActive == true
            || MatchUtility.Rules()?.CTTimeOutActive == true;
    }

    public (int lineup1Timeouts, int lineup2Timeouts) GetLineupTimeouts()
    {
        var rules = MatchUtility.Rules();
        int tTimeouts = rules?.TerroristTimeOuts ?? 0;
        int ctTimeouts = rules?.CTTimeOuts ?? 0;

        MatchManager? match = _matchService.GetCurrentMatch();
        MatchData? matchData = match?.GetMatchData();
        MatchMap? currentMap = match?.GetCurrentMap();

        if (matchData == null || currentMap == null)
        {
            return (0, 0);
        }

        int totalRoundsPlayed = _gameServer.GetTotalRoundsPlayed();

        CsTeam lineup1Side = TeamUtility.GetLineupSide(
            matchData,
            currentMap,
            matchData.lineup_1_id,
            totalRoundsPlayed
        );

        if (lineup1Side == CsTeam.Terrorist)
        {
            return (tTimeouts, ctTimeouts);
        }

        return (ctTimeouts, tTimeouts);
    }

    public void WatchTacticalTimeout()
    {
        MatchManager? match = _matchService.GetCurrentMatch();

        if (match == null)
        {
            return;
        }

        match.KillPhaseTimer(_tacticalTimeoutWatch);
        _tacticalTimeoutWatch = match.PhaseTimer(
            TacticalTimeoutTracker.WatchSeconds,
            CheckTacticalTimeout,
            true
        );

        CheckTacticalTimeout();
    }

    public void EndTacticalTimeout()
    {
        if (_tacticalTimeout.End() is TacticalTimeoutChange change)
        {
            PublishTacticalTimeout(change);
        }
    }

    public void StopWatchingTacticalTimeout()
    {
        _matchService.GetCurrentMatch()?.KillPhaseTimer(_tacticalTimeoutWatch);
        _tacticalTimeoutWatch = null;
        _tacticalTimeout.Forget();
        _tacticalTimeoutCall = null;
    }

    private void CheckTacticalTimeout()
    {
        CCSGameRules? rules = MatchUtility.Rules();
        bool freezePeriod = rules?.FreezePeriod == true;

        if (
            _tacticalTimeout.Observe(
                rules?.TerroristTimeOutActive == true,
                rules?.CTTimeOutActive == true,
                freezePeriod
            )
            is TacticalTimeoutChange change
        )
        {
            PublishTacticalTimeout(change);
        }

        if (!_tacticalTimeout.KeepWatching(freezePeriod))
        {
            _matchService.GetCurrentMatch()?.KillPhaseTimer(_tacticalTimeoutWatch);
            _tacticalTimeoutWatch = null;
        }
    }

    private void PublishTacticalTimeout(TacticalTimeoutChange change)
    {
        if (change.Started)
        {
            _tacticalTimeoutCall = TacticalTimeoutCall(change.Terrorist);
        }

        if (_tacticalTimeoutCall == null)
        {
            return;
        }

        (Guid mapId, int round, int lineup) = _tacticalTimeoutCall.Value;

        if (!change.Started)
        {
            _tacticalTimeoutCall = null;
        }

        _matchEvents.PublishGameEvent(
            "timeout",
            change.Started
                ? MatchEventPayloads.TimeoutStarted(
                    DateTime.Now,
                    mapId,
                    round,
                    lineup,
                    TechnicalTimeoutSetting("mp_team_timeout_time", 30)
                )
                : MatchEventPayloads.TimeoutEnded(DateTime.Now, mapId, round, lineup)
        );
    }

    private (Guid MapId, int Round, int Lineup)? TacticalTimeoutCall(bool terrorist)
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        MatchData? matchData = match?.GetMatchData();
        MatchMap? currentMap = match?.GetCurrentMap();
        Guid? mapId = match?.GetActiveMapId() ?? matchData?.current_match_map_id;

        if (matchData == null || currentMap == null || mapId == null)
        {
            return null;
        }

        CsTeam lineup1Side = TeamUtility.GetLineupSide(
            matchData,
            currentMap,
            matchData.lineup_1_id,
            _gameServer.GetTotalRoundsPlayed()
        );

        return (
            mapId.Value,
            _gameServer.GetCurrentRound(),
            TacticalTimeoutTracker.Lineup(lineup1Side == CsTeam.Terrorist, terrorist)
        );
    }

    public void PublishTimeoutState()
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        MatchMap? currentMap = match?.GetCurrentMap();

        if (currentMap == null)
        {
            return;
        }

        Guid mapId = match!.GetActiveMapId() ?? currentMap.id;

        (int lineup1Timeouts, int lineup2Timeouts) = GetLineupTimeouts();

        _matchEvents.PublishGameEvent(
            "techTimeout",
            new Dictionary<string, object>
            {
                { "map_id", mapId },
                { "lineup_1_timeouts_available", lineup1Timeouts },
                { "lineup_2_timeouts_available", lineup2Timeouts },
            }
        );
    }
}
