using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Utils;
using FiveStack.Entities;
using FiveStack.Enums;
using FiveStack.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FiveStack;

public class GameBackUpRounds
{
    private readonly RoundRestoreState _restore;
    private readonly StaffRestoreGrant _staffRestore = new();

    private readonly MatchEvents _matchEvents;
    private readonly GameServer _gameServer;
    private readonly MatchService _matchService;
    private readonly IServiceProvider _serviceProvider;
    private readonly EnvironmentService _environmentService;
    private readonly ILogger<GameBackUpRounds> _logger;

    public VoteSystem? restoreRoundVote;

    private string _rootDir = "/opt";

    public GameBackUpRounds(
        ILogger<GameBackUpRounds> logger,
        MatchEvents matchEvents,
        GameServer gameServer,
        MatchService matchService,
        IServiceProvider serviceProvider,
        EnvironmentService environmentService,
        RoundRestoreState restore
    )
    {
        _restore = restore;
        _restore.LoadStarted += matchEvents.ClearPendingRoundResult;
        _logger = logger;
        _matchEvents = matchEvents;
        _gameServer = gameServer;
        _matchService = matchService;
        _serviceProvider = serviceProvider;
        _environmentService = environmentService;

        if (
            !Directory.Exists(_rootDir)
            || new DirectoryInfo(_rootDir).Attributes.HasFlag(FileAttributes.ReadOnly)
        )
        {
            _rootDir = Server.GameDirectory;
        }
    }

    public void RemovePlayerVoteOnDisconnect(ulong steamId)
    {
        restoreRoundVote?.RemovePlayerVote(steamId);
    }

    public void Setup()
    {
        MatchData? match = _matchService.GetCurrentMatch()?.GetMatchData();

        if (match == null)
        {
            return;
        }

        ConVar.Find("mp_backup_round_file")?.SetValue(MatchUtility.GetSafeMatchPrefix(match));
    }

    public bool IsResettingRound()
    {
        return _restore.Resetting;
    }

    public bool HoldsRoundResults()
    {
        return RoundRestoreGateUtility.HoldsRoundResults(
            IsResettingRound(),
            restoreRoundVote?.IsVoteActive() == true,
            _restore.HoldingRounds
        );
    }

    public bool IsHoldingForRestore()
    {
        return _restore.HoldingRounds;
    }

    public void SetBackupWriting(bool enabled)
    {
        ConVar.Find("mp_backup_round_auto")?.SetValue(enabled ? 1 : 0);
    }

    // Offers the vote on the round a restarted server is behind by once every
    // player is back. Called when the match loads and as players connect.
    public void OfferPendingRestore()
    {
        if (!_restore.CanOfferVote || restoreRoundVote != null)
        {
            return;
        }

        int round = _restore.HeldRound!.Value;
        bool decided = _restore.HeldDecided;
        (int connectedPlayers, int expectedPlayers) = RosterCount();

        if (connectedPlayers < expectedPlayers)
        {
            if (decided)
            {
                _gameServer.MessageEach(
                    HudDestination.Alert,
                    viewer =>
                        _gameServer.Localize(
                            viewer,
                            "backup.refused.reconnect",
                            connectedPlayers,
                            expectedPlayers
                        )
                );
                return;
            }

            _gameServer.MessageEach(
                HudDestination.Alert,
                viewer =>
                    _gameServer.Localize(
                        viewer,
                        "backup.waiting_for_vote",
                        connectedPlayers,
                        expectedPlayers,
                        RoundRestoreGateUtility.StartOfRound(round)
                    )
            );
            return;
        }

        _restore.ReleaseHold();

        if (decided)
        {
            FinishRestore(round);
        }
        else
        {
            RequestRestoreBackupRound(round, null, true, recovering: true);
        }

        // Refused for another reason: keep holding for the next player.
        if (!_restore.InProgress && HoldStaysOn(round))
        {
            _restore.Hold(round, ActiveMapId(), decided);
        }
    }

    // A team that liked the old result would turn a vote down, and that plays the
    // map again from 0-0. A load that then fails is put to a vote.
    private void FinishRestore(int round)
    {
        PlayerLine? refusal = RestoreRefusal(round);
        if (refusal != null)
        {
            _logger.LogWarning($"Restore round {round} refused: {refusal.English}");
            TellBlocked(refusal);
            return;
        }

        _matchEvents.ClearPendingRoundResult();
        OweLoad(round);
        SendRestoreRoundToBackend(round);
    }

    public bool CheckForBackupRestore(eMapStatus status)
    {
        MatchData? match = _matchService.GetCurrentMatch()?.GetMatchData();
        MatchMap? matchMap = _matchService.GetCurrentMatch()?.GetCurrentMap();

        if (matchMap == null)
        {
            return false;
        }

        bool offline = _environmentService.IsOfflineMode() && match != null;
        int highestOnDisk = offline ? HighestBackupRoundOnDisk(match!, matchMap) : 0;

        int highestNumber = RoundRestoreGateUtility.HighestRestorableRound(
            matchMap.rounds,
            highestOnDisk
        );
        int totalRoundsPlayed = _gameServer.GetTotalRoundsPlayed();

        _logger.LogInformation(
            $"Highest Backup Round: {highestNumber}, and total rounds played is {totalRoundsPlayed}"
        );

        // Nothing to restore ahead of the current round.
        if (highestNumber <= totalRoundsPlayed)
        {
            if (
                RoundRestoreGateUtility.HighestRecordedRound(matchMap.rounds, highestOnDisk)
                > totalRoundsPlayed
            )
            {
                return ReplayMapAfterRestart(status);
            }

            return false;
        }

        if (offline && RoundRestoreGateUtility.LatestBackup(matchMap.rounds, highestNumber) == null)
        {
            BackupRound? onDisk = BackupOnDisk(match!, highestNumber);

            if (onDisk == null)
            {
                return false;
            }

            matchMap.rounds = matchMap.rounds.Append(onDisk).ToArray();
        }

        if (_matchService.GetCurrentMatch()?.GetMatchData()?.options.CanRestoreRounds() == false)
        {
            return ReplayMapAfterRestart(status);
        }

        if (!RoundRestoreGateUtility.IsInPlay(status))
        {
            return false;
        }

        _logger.LogInformation(
            $"Backup round {highestNumber} is ahead of current round {totalRoundsPlayed}, holding the match for a restore vote"
        );
        HoldForRestore(
            highestNumber,
            !_environmentService.IsOfflineMode()
                && RoundRestoreGateUtility.AlreadyDecided(matchMap.rounds, highestNumber)
        );

        return false;
    }

    private void HoldForRestore(int round, bool decided = false)
    {
        _restore.Hold(round, ActiveMapId(), decided);
        SetBackupWriting(false);
        _gameServer.SendCommands(["mp_pause_match"]);
        OfferPendingRestore();
    }

    // A load that is owed and not coming goes back to the hold, and never to a
    // replay: only players deciding that gives up rounds the backend recorded.
    private void ReturnToHold(int round, bool decided = false)
    {
        if (!HoldStaysOn(round))
        {
            return;
        }

        _logger.LogWarning($"Round {round} was not restored, holding the match for it again");
        HoldForRestore(round, decided);
    }

    // False once the hold has moved to another round or ended.
    private bool HoldStaysOn(int round)
    {
        MatchManager? matchManager = _matchService.GetCurrentMatch();
        eMapStatus status = matchManager?.GetCurrentMapStatus() ?? eMapStatus.Unknown;
        int? next = RoundRestoreGateUtility.RoundToHold(
            status,
            matchManager?.GetCurrentMap()?.rounds ?? Array.Empty<BackupRound>(),
            round,
            _gameServer.GetTotalRoundsPlayed()
        );

        if (next == round)
        {
            return true;
        }

        if (RoundRestoreGateUtility.IsInPlay(status))
        {
            TellEveryone(RoundRestoreGateUtility.WhyTheHoldMovedLine(round, next));
        }

        if (next is int moved)
        {
            HoldForRestore(moved);
            return false;
        }

        SetBackupWriting(!IsHoldingForRestore());

        return false;
    }

    // Refused before anything loaded, like a player leaving meanwhile, so a round
    // already decided still is.
    private void ReturnOwedToHold()
    {
        if (_restore.FailedLoad() is int round)
        {
            ReturnToHold(round, _restore.HeldDecided);
        }
    }

    // A hold turns backups off itself and offers its vote straight away, so
    // nothing here may read the hold after that.
    private void FailLoad()
    {
        if (_restore.FailedLoad() is int round)
        {
            ReturnToHold(round);
            return;
        }

        SetBackupWriting(!IsHoldingForRestore());
    }

    public bool IsLoadExpected()
    {
        return _restore.LoadExpected(DateTime.UtcNow);
    }

    public bool HoldsTheMatch()
    {
        return IsHoldingForRestore()
            || IsPlayersVoteOpen()
            || _matchService.GetCurrentMatch()?.GetPauseReason() == ePauseReason.Restore;
    }

    private Guid? ActiveMapId()
    {
        MatchManager? matchManager = _matchService.GetCurrentMatch();

        return matchManager?.GetActiveMapId()
            ?? matchManager?.GetMatchData()?.current_match_map_id;
    }

    private void OweLoad(int round)
    {
        int owing = _restore.StartOwing(round, ActiveMapId());

        TimerUtility.AddTimer(RoundRestoreState.OwedSeconds, () => OwedLoadTimedOut(owing));
    }

    private void OwedLoadTimedOut(int owing)
    {
        OwedLoadTimeout timeout = _restore.TimedOut(owing, ActiveMapId());

        if (!timeout.Expired)
        {
            return;
        }

        _matchEvents.WithdrawRestoreRequests();

        if (timeout.HoldRound is int round)
        {
            ReturnToHold(round);
            return;
        }

        SetBackupWriting(!IsHoldingForRestore());
    }

    // A dedicated server keeps this state from one match to the next.
    public void ForgetOtherMaps(Guid? map)
    {
        if (_restore.LeaveMap(map))
        {
            restoreRoundVote?.Abandon();
            restoreRoundVote = null;
            SetBackupWriting(!IsHoldingForRestore());
        }
    }

    public void TellWhyResumeWaits(CCSPlayerController? player = null)
    {
        (int connectedPlayers, int expectedPlayers) = RosterCount();
        PlayerLine? refusal = RoundRestoreGateUtility.ResumeRefusalLine(
            _restore,
            connectedPlayers,
            expectedPlayers
        );

        if (refusal == null)
        {
            return;
        }

        _logger.LogInformation($"Resume refused:{refusal.English}");

        if (player == null)
        {
            TellEveryone(refusal);
            return;
        }

        _gameServer.Message(HudDestination.Chat, _gameServer.Localize(player, refusal), player);
    }

    public bool IsPlayersVoteOpen()
    {
        return _restore.PlayersVoting;
    }

    public bool AbandonPlayersVote()
    {
        if (!_restore.PlayersVoting)
        {
            return false;
        }

        _logger.LogInformation("restore round vote abandoned for a resume");
        restoreRoundVote?.Abandon();
        restoreRoundVote = null;
        _restore.End();

        return true;
    }

    // Restart Map starts the map over, so whatever a restore was protecting is
    // gone and the restore with it.
    public void AbandonRestore()
    {
        restoreRoundVote?.Abandon();
        restoreRoundVote = null;
        _restore.Abandon();
        SetBackupWriting(true);
    }

    // A match whose rounds can't be restored replays the map from warmup, but
    // only while the map is still being played: a restart after it ended must
    // keep the rounds it recorded.
    private bool ReplayMapAfterRestart(eMapStatus status)
    {
        if (
            status != eMapStatus.Live
            && status != eMapStatus.Overtime
            && status != eMapStatus.Paused
        )
        {
            return false;
        }

        _logger.LogInformation(
            "Server restarted with no round it can restore, replaying the map from warmup"
        );
        ReplayMap(fromWarmup: true);

        return true;
    }

    private void ReplayMap(bool fromWarmup)
    {
        SetBackupWriting(true);
        SendRestoreRoundToBackend(0, fromWarmup);
    }


    public void RequestRestoreBackupRound(
        int round,
        CCSPlayerController? player = null,
        bool vote = false,
        bool recovering = false
    )
    {
        _logger.LogInformation($"Restoring Backup Round {round}");
        MatchManager? match = _matchService.GetCurrentMatch();

        if (player != null && !CanOpenVote(match?.GetMatchData(), player))
        {
            _gameServer.Message(
                HudDestination.Chat,
                _gameServer.Localize(player, "backup.vote.not_allowed", ChatColors.Red),
                player
            );
            return;
        }

        if (IsResettingRound())
        {
            return;
        }

        if (!CanRestoreRound(round))
        {
            return;
        }

        if (match?.GetCurrentMap() == null)
        {
            return;
        }

        PlayerLine? refusal = RestoreRefusal(round);
        if (refusal != null)
        {
            _logger.LogWarning($"Restore round {round} refused: {refusal.English}");
            TellBlocked(refusal);
            return;
        }

        bool pausedAlready = match.IsHeldForResume();

        _gameServer.SendCommands(["mp_pause_match"]);

        if (player != null || vote == true)
        {
            _restore.StartVote(recovering, ActiveMapId());

            restoreRoundVote =
                _serviceProvider.GetRequiredService(typeof(VoteSystem)) as VoteSystem;

            if (restoreRoundVote == null)
            {
                return;
            }

            restoreRoundVote.StartVote(
                "backup.vote.restore_to",
                [RoundRestoreGateUtility.StartOfRound(round)],
                new CsTeam[] { CsTeam.CounterTerrorist, CsTeam.Terrorist },
                () =>
                {
                    _logger.LogInformation("restore round vote passed");
                    _restore.End();
                    restoreRoundVote = null;

                    PlayerLine? refusal = RestoreRefusal(round);
                    if (refusal != null)
                    {
                        _logger.LogWarning(
                            $"Restore round {round} refused after the vote: {refusal.English}"
                        );
                        TellBlocked(refusal);
                        if (!recovering)
                        {
                            _matchService.GetCurrentMatch()?.EndVotePause(pausedAlready);
                        }
                        else if (HoldStaysOn(round))
                        {
                            _restore.Hold(round, ActiveMapId());
                        }
                        return;
                    }

                    // A round that ended during the vote is the one being undone,
                    // and the next round start can come before the load does.
                    _matchEvents.ClearPendingRoundResult();

                    if (
                        RoundRestoreGateUtility.OwesLoad(
                            recovering,
                            _environmentService.IsOfflineMode()
                        )
                    )
                    {
                        OweLoad(round);
                    }
                    else if (recovering)
                    {
                        SetBackupWriting(true);
                    }

                    bool sent = SendRestoreRoundToBackend(round);

                    if (recovering)
                    {
                        return;
                    }

                    if (!sent)
                    {
                        _matchService.GetCurrentMatch()?.EndVotePause(pausedAlready);
                        return;
                    }

                    // Offline it is loading or refused by now.
                    if (!_environmentService.IsOfflineMode())
                    {
                        _restore.ExpectLoad(DateTime.UtcNow);
                    }

                    // Loaded or not, the rounds are undone now and playing on deletes
                    // them for good, so nothing but a person resumes this.
                    _matchService.GetCurrentMatch()?.PauseMatch(ePauseReason.Restore);
                },
                () =>
                {
                    _logger.LogInformation("restore round vote failed");

                    restoreRoundVote = null;
                    _restore.End();

                    // Declined after a restart: the map starts again from 0-0 and
                    // the rounds the backend recorded are set aside.
                    if (recovering)
                    {
                        ReplayMap(fromWarmup: false);
                        return;
                    }

                    _matchService.GetCurrentMatch()?.EndVotePause(pausedAlready);
                },
                true,
                RoundRestoreGateUtility.VoteTimeout(recovering)
            );

            if (player != null && restoreRoundVote != null)
            {
                restoreRoundVote.CastVote(player, true);
            }

            return;
        }
        SendRestoreRoundToBackend(round);
    }

    private static bool CanOpenVote(MatchData? match, CCSPlayerController player)
    {
        return RoundRestoreGateUtility.CanOpenVote(
            match,
            player.SteamID.ToString(),
            player.Team == CsTeam.Terrorist || player.Team == CsTeam.CounterTerrorist
        );
    }

    public string? GetBackupRoundFile(int round)
    {
        try
        {
            MatchData? match = _matchService.GetCurrentMatch()?.GetMatchData();
            if (match == null)
            {
                return null;
            }

            string? serverId = _environmentService.GetServerId();
            string? apiPassword = _environmentService.GetServerApiPassword();

            if (serverId == null || apiPassword == null)
            {
                _logger.LogCritical(
                    $"Unable to upload backup round because we're missing server id / api password"
                );
                return null;
            }

            string backupRoundFilePath = Path.Join(
                Server.GameDirectory + "/csgo/",
                $"{MatchUtility.GetSafeMatchPrefix(match)}_round{round.ToString().PadLeft(2, '0')}.txt"
            );

            if (!File.Exists(backupRoundFilePath))
            {
                _logger.LogCritical(
                    $"Unable to upload backup round because it's missing {backupRoundFilePath}"
                );
                return null;
            }

            string backupRoundFile = File.ReadAllText(backupRoundFilePath);

            MatchMap? currentMap = _matchService.GetCurrentMatch()?.GetCurrentMap();

            if (currentMap != null)
            {
                currentMap.rounds = currentMap
                    .rounds.Append(new BackupRound { round = round, backup_file = backupRoundFile })
                    .ToArray();
            }

            return backupRoundFile;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred during backup round upload");
        }
        return null;
    }

    // False when nothing went out and no round was undone.
    public bool SendRestoreRoundToBackend(int round, bool replay = false)
    {
        _logger.LogInformation($"Restoring Round {round}");

        if (_environmentService.IsOfflineMode())
        {
            return RestoreRoundOffline(round);
        }

        MatchManager? matchManager = _matchService.GetCurrentMatch();
        MatchData? match = matchManager?.GetMatchData();
        if (matchManager == null || match?.current_match_map_id == null)
        {
            return false;
        }

        Guid mapId = matchManager.GetActiveMapId() ?? match.current_match_map_id.Value;

        _matchEvents.PublishGameEvent(
            "restoreRound",
            MatchEventPayloads.RestoreRound(round, mapId, replay)
        );

        return true;
    }

    // Offline there is no api to reset the map and answer with api_restore_round,
    // so this does both.
    private bool RestoreRoundOffline(int round)
    {
        MatchData? match = _matchService.GetCurrentMatch()?.GetMatchData();
        MatchMap? matchMap = _matchService.GetCurrentMatch()?.GetCurrentMap();

        if (match == null || matchMap == null)
        {
            _logger.LogWarning($"Restore round {round} dropped: no current match or match map");
            return false;
        }

        PlayerLine? refusal = OfflineMatchState.ResetToRoundLine(
            matchMap,
            match.options.IsRush(),
            round,
            DateTime.UtcNow.ToString("o")
        );

        if (refusal != null)
        {
            _logger.LogWarning($"Restore round {round} ignored offline: {refusal.English}");
            TellBlocked(refusal);
            return false;
        }

        RestoreRound(round);
        _matchService.SaveOfflineProgress();

        return true;
    }

    private static string BackupDirectory => Path.Join(Server.GameDirectory, "csgo");

    // Offline the backup files are all a restarted server has, as sw reads them.
    private BackupRound? BackupOnDisk(MatchData match, int round)
    {
        string path = Path.Join(
            BackupDirectory,
            $"{MatchUtility.GetSafeMatchPrefix(match)}_round{round.ToString().PadLeft(2, '0')}.txt"
        );

        try
        {
            string content = File.Exists(path) ? File.ReadAllText(path) : "";

            return string.IsNullOrEmpty(content)
                ? null
                : new BackupRound { round = round, backup_file = content };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Failed to read backup round file {path}");
            return null;
        }
    }

    private int HighestBackupRoundOnDisk(MatchData match, MatchMap matchMap)
    {
        int highest = 0;
        string prefix = $"{MatchUtility.GetSafeMatchPrefix(match)}_round";

        if (!Directory.Exists(BackupDirectory))
        {
            return highest;
        }

        try
        {
            foreach (string file in Directory.GetFiles(BackupDirectory, $"{prefix}*.txt"))
            {
                string number = Path.GetFileNameWithoutExtension(file)[prefix.Length..];

                if (
                    int.TryParse(number, out int round)
                    && round > highest
                    && RoundRestoreGateUtility.IsUsableOnDisk(matchMap.rounds, round, true)
                )
                {
                    highest = round;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed scanning for backup round files");
        }

        return highest;
    }

    public void RestoreRound(int round)
    {
        if (_restore.VotingOrLoading)
        {
            _logger.LogWarning($"Restore already in progress, ignoring RestoreRound({round})");
            return;
        }

        bool staff = _staffRestore.Take(round, ActiveMapId());

        if (!CanRestoreRound(round, staff))
        {
            ReturnOwedToHold();
            return;
        }

        MatchData? match = _matchService.GetCurrentMatch()?.GetMatchData();
        MatchMap? matchMap = _matchService.GetCurrentMatch()?.GetCurrentMap();

        if (match == null || matchMap == null)
        {
            ReturnOwedToHold();
            return;
        }

        BackupRound? backupRound = BackupOf(match, matchMap, round);

        if (backupRound == null)
        {
            _logger.LogWarning($"missing backup round: {round}");
            ReturnOwedToHold();
            return;
        }

        string backupRoundFileName =
            $"restore-{MatchUtility.GetSafeMatchPrefix(match)}round{round.ToString().PadLeft(2, '0')}.txt";
        string backupRoundFilePath = Path.Join(
            Server.GameDirectory + "/csgo/",
            backupRoundFileName
        );

        int? held = _restore.ReleaseHold();

        _restore.StartLoad(held);

        try
        {
            File.WriteAllText(backupRoundFilePath, backupRound.backup_file);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed writing restore backup round file {File}",
                backupRoundFileName
            );
            FailLoad();
            return;
        }

        _logger.LogInformation($"Loading backup round file {backupRoundFileName}");

        Server.NextFrame(() =>
        {
            _ = Task.Delay(5 * 1000)
                .ContinueWith(_ =>
                    Server.NextFrame(() =>
                    {
                        _restore.End();
                        SetBackupWriting(true);

                        _logger.LogInformation($"Sending Message for Round {round}");

                        Func<CCSPlayerController?, string> restored = viewer =>
                            _gameServer.Localize(
                                viewer,
                                "backup.round_restored",
                                ChatColors.Red,
                                RoundRestoreGateUtility.StartOfRound(round),
                                CommandUtility.PublicChatTrigger
                            );

                        _gameServer.MessageEach(
                            HudDestination.Alert,
                            _matchService.GetCurrentMatch()?.timeoutSystem.RestoredHint(restored) ?? restored
                        );
                    })
                );

            _matchService.GetCurrentMatch()?.SetRoundLimitsForLoad();
            // CS2 acts on mp_restartgame up to a second late, so one sent while the
            // match was set up would land on the loaded round and play from 0-0.
            _gameServer.SendCommands(
                ["mp_restartgame 0", $"mp_backup_restore_load_file {backupRoundFileName}"]
            );
            _matchService.GetCurrentMatch()?.timeoutSystem.GiveBackBreaks(round);
            _matchService.GetCurrentMatch()?.timeoutSystem.EndBreakFor(ePauseReason.Restore);
            _matchService.GetCurrentMatch()?.PauseMatch(ePauseReason.Restore);
        });
    }

    // restore_round hands the round to the api, which marks the later rounds'
    // stats deleted before it sends api_restore_round back, so a restore that
    // would be refused there has to be refused before it leaves.
    public PlayerLine? RestoreRefusal(int round, bool staff = false)
    {
        MatchData? match = _matchService.GetCurrentMatch()?.GetMatchData();
        MatchMap? matchMap = _matchService.GetCurrentMatch()?.GetCurrentMap();
        (int connectedPlayers, int expectedPlayers) = RosterCount();

        return RoundRestoreGateUtility.RefusalLine(
            match != null && !match.options.CanRestoreRounds(),
            _restore.VotingOrLoading,
            _matchService.GetCurrentMatch()?.GetCurrentMapStatus() ?? eMapStatus.Unknown,
            round,
            match != null && matchMap != null && BackupOf(match, matchMap, round) != null,
            connectedPlayers,
            expectedPlayers,
            match?.options.type ?? "",
            staff
        );
    }

    public void EndStaffRestore()
    {
        _staffRestore.End();
    }

    // Only restore_round's staff argument grants one, once its own checks pass.
    public void GrantStaffRestore(int round)
    {
        _staffRestore.Grant(round, ActiveMapId());

        (int connectedPlayers, int expectedPlayers) = RosterCount();
        _logger.LogWarning(
            $"Restore round {round}: staff restore with {connectedPlayers}/{expectedPlayers} players connected"
        );
    }

    // The lineups' own players against what each lineup needs: a 5v4 is whole
    // with nine, and a coach or caster never fills a missing player's seat.
    private (int Present, int Required) RosterCount()
    {
        MatchManager? matchManager = _matchService.GetCurrentMatch();
        int expectedPlayers = matchManager?.GetExpectedPlayerCount() ?? 10;
        MatchData? matchData = matchManager?.GetMatchData();

        if (matchData == null)
        {
            return (0, expectedPlayers);
        }

        return ReconnectPauseUtility.RosterCount(
            matchData,
            MatchUtility.Players().Select(player => (player.SteamID.ToString(), player.PlayerName)),
            expectedPlayers
        );
    }

    private BackupRound? BackupOf(MatchData match, MatchMap matchMap, int round)
    {
        BackupRound? kept = RoundRestoreGateUtility.LatestBackup(matchMap.rounds, round);
        eMapStatus status =
            _matchService.GetCurrentMatch()?.GetCurrentMapStatus() ?? eMapStatus.Unknown;

        if (kept != null || !RoundRestoreGateUtility.ReadsBackupFromDisk(round, status))
        {
            return kept;
        }

        return BackupOnDisk(match, round);
    }

    public bool RoundRestoresDisabled()
    {
        MatchData? match = _matchService.GetCurrentMatch()?.GetMatchData();

        if (match == null || match.options.CanRestoreRounds())
        {
            return false;
        }

        _logger.LogWarning($"Restore round blocked: {match.options.type} matches can't restore rounds");
        object type = PlayerLine.MatchType(match.options.type);

        _gameServer.MessageEach(
            HudDestination.Alert,
            viewer =>
                _gameServer.Localize(
                    viewer,
                    "backup.disabled",
                    _gameServer.LocalizeArg(viewer, type)
                )
        );

        return true;
    }

    private void TellEveryone(PlayerLine line)
    {
        _gameServer.MessageEach(HudDestination.Alert, viewer => _gameServer.Localize(viewer, line));
    }

    private void TellBlocked(PlayerLine refusal)
    {
        _gameServer.MessageEach(
            HudDestination.Alert,
            viewer =>
                _gameServer.Localize(viewer, "backup.blocked", _gameServer.Localize(viewer, refusal))
        );
    }

    private bool CanRestoreRound(int round, bool staff = false)
    {
        if (RoundRestoresDisabled())
        {
            return false;
        }

        (int connectedPlayers, int expectedPlayers) = RosterCount();
        PlayerLine? refusal = RoundRestoreGateUtility.RosterRefusalLine(connectedPlayers, expectedPlayers, staff);

        if (refusal == null)
        {
            return true;
        }

        _logger.LogWarning($"Restore round {round} blocked: {refusal.English}");
        TellBlocked(refusal);

        return false;
    }
}
