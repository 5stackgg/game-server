using FiveStack.Entities;
using FiveStack.Enums;
using FiveStack.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SchemaDefinitions;
using SwiftlyS2.Shared.Translation;
using static SwiftlyS2.Shared.Helper;

namespace FiveStack;

public class GameBackUpRounds
{
    private readonly RoundRestoreState _restore;
    private readonly StaffRestoreGrant _staffRestore = new();

    private readonly ISwiftlyCore _core;
    private readonly MatchEvents _matchEvents;
    private readonly GameServer _gameServer;
    private readonly MatchService _matchService;
    private readonly IServiceProvider _serviceProvider;
    private readonly EnvironmentService _environmentService;
    private readonly ILogger<GameBackUpRounds> _logger;

    public VoteSystem? restoreRoundVote;

    private string _rootDir = "/opt";

    public GameBackUpRounds(
        ISwiftlyCore core,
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
        _core = core;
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
            _rootDir = _core.GameDirectory;
        }
    }

    // SwiftlyS2 sets DEFAULT_WRITE_PATH to csgo/ (src/engine/fixes/entrypoint.cpp),
    // so mp_backup_round_file / mp_backup_restore_load_file resolve relative to
    // csgo/ — the same as vanilla CS2. Pass the bare prefix/filename.
    private string BackupDirectory => Path.Join(_core.GameDirectory, "csgo");

    public void RemovePlayerVoteOnDisconnect(ulong steamId)
    {
        restoreRoundVote?.RemovePlayerVote(steamId);
    }

    // Sets a convar via the typed SwiftlyS2 accessor. Returns false (instead of
    // throwing) when the convar doesn't exist or isn't of type T.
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

    public void Setup()
    {
        MatchData? match = _matchService.GetCurrentMatch()?.GetMatchData();

        if (match == null)
        {
            return;
        }

        string prefix = MatchUtility.GetSafeMatchPrefix(match);

        // mp_backup_round_file is a string convar; mp_backup_round_auto is a bool
        // (int on some engine builds). SwiftlyS2's Find<T> throws on a type mismatch,
        // so set each via the accessor matching its real type.
        var fileConVar = _core.ConVar.FindAsString("mp_backup_round_file");
        if (fileConVar != null)
        {
            fileConVar.ValueAsString = prefix;
        }

        SetBackupWriting(!IsHoldingForRestore());

        // Read the values straight back from the engine to confirm the sets applied.
        string autoReadback =
            _core.ConVar.FindAsString("mp_backup_round_auto")?.ValueAsString ?? "<null>";
        string fileReadback =
            _core.ConVar.FindAsString("mp_backup_round_file")?.ValueAsString ?? "<null>";

        _logger.LogInformation(
            "Backup Setup: set mp_backup_round_file={Prefix}, mp_backup_round_auto={Writing} | readback auto={Auto} file={File} (files: {Dir}/{Prefix}_round<NN>.txt)",
            prefix,
            IsHoldingForRestore() ? 0 : 1,
            autoReadback,
            fileReadback,
            BackupDirectory,
            prefix
        );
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

    private void SetBackupWriting(bool enabled)
    {
        if (!TrySetConVar("mp_backup_round_auto", enabled) && !TrySetConVar("mp_backup_round_auto", enabled ? 1 : 0))
        {
            _logger.LogWarning($"Backup Setup: could not set mp_backup_round_auto to {enabled}");
        }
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
                    MessageType.Alert,
                    localizer =>
                        localizer["backup.refused.reconnect", connectedPlayers, expectedPlayers]
                );
                return;
            }

            _gameServer.MessageEach(
                MessageType.Alert,
                localizer =>
                    localizer[
                        "backup.waiting_for_vote",
                        connectedPlayers,
                        expectedPlayers,
                        RoundRestoreGateUtility.StartOfRound(round)
                    ]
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
        MatchManager? matchManager = _matchService.GetCurrentMatch();
        MatchData? match = matchManager?.GetMatchData();
        MatchMap? matchMap = matchManager?.GetCurrentMap();

        if (match == null || matchMap == null)
        {
            return false;
        }

        // The backup files on disk (written by mp_backup_round_auto) can fill in a
        // round the backend recorded without one, and are all offline match data
        // has. A server that came back on another node or a fresh pod has none,
        // only the backups the backend kept.
        string csgoDir = BackupDirectory;
        string prefix = MatchUtility.GetSafeMatchPrefix(match);

        int highestOnDisk = GetHighestBackupRoundOnDisk(
            csgoDir,
            prefix,
            round =>
                !RoundRestoreGateUtility.IsUsableOnDisk(
                    matchMap.rounds,
                    round,
                    _environmentService.IsOfflineMode()
                )
        );
        int highestNumber = RoundRestoreGateUtility.HighestRestorableRound(
            matchMap.rounds,
            highestOnDisk
        );
        int totalRoundsPlayed = _gameServer.GetTotalRoundsPlayed();

        _logger.LogInformation(
            $"Highest Backup Round: {highestNumber} (disk {highestOnDisk}), and total rounds played is {totalRoundsPlayed}"
        );

        // Nothing to restore ahead of the current round.
        if (highestNumber <= totalRoundsPlayed)
        {
            if (
                RoundRestoreGateUtility.HighestRecordedRound(matchMap.rounds, highestOnDisk)
                > totalRoundsPlayed
            )
            {
                return ReplayMapAfterRestart(status, csgoDir, prefix);
            }

            return false;
        }

        // A backup ahead of the current round (the server or match restarted). One
        // only on disk is loaded so the restore flow has it; then prompt to restore.
        string backupFilePath = Path.Join(
            csgoDir,
            $"{prefix}_round{highestNumber.ToString().PadLeft(2, '0')}.txt"
        );

        try
        {
            if (RoundRestoreGateUtility.LatestBackup(matchMap.rounds, highestNumber) == null)
            {
                string content = File.ReadAllText(backupFilePath);
                matchMap.rounds = matchMap
                    .rounds.Append(new BackupRound { round = highestNumber, backup_file = content })
                    .ToArray();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Failed to read backup round file {backupFilePath}");
            return false;
        }

        if (!match.options.CanRestoreRounds())
        {
            return ReplayMapAfterRestart(status, csgoDir, prefix);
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

    public void TellWhyResumeWaits(IPlayer? player = null)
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

        _gameServer.Message(MessageType.Chat, GameServer.Render(_gameServer.LocalizerFor(player), refusal), player);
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
    // keep the rounds it recorded. The old backup files go too, or the next
    // plugin load would read them as a crash ahead of the replayed rounds.
    private bool ReplayMapAfterRestart(eMapStatus status, string csgoDir, string prefix)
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

        ReplayMap(csgoDir, prefix, fromWarmup: true);

        return true;
    }

    private void ReplayMap(string csgoDir, string prefix, bool fromWarmup)
    {
        try
        {
            foreach (string file in Directory.GetFiles(csgoDir, $"{prefix}_round*.txt"))
            {
                File.Delete(file);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed removing stale backup round files");
        }

        SetBackupWriting(true);
        SendRestoreRoundToBackend(0, fromWarmup);
    }

    // Scans the game dir for CS2 round backup files ({prefix}_round<NN>.txt) and
    // returns the highest round number present (0 if none).
    private int GetHighestBackupRoundOnDisk(string csgoDir, string prefix, Func<int, bool> skip)
    {
        int highest = 0;

        if (!Directory.Exists(csgoDir))
        {
            return highest;
        }

        try
        {
            foreach (string file in Directory.GetFiles(csgoDir, $"{prefix}_round*.txt"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                int idx = name.LastIndexOf("_round", StringComparison.Ordinal);
                if (idx < 0)
                {
                    continue;
                }

                string numberPart = name.Substring(idx + "_round".Length);
                if (int.TryParse(numberPart, out int round) && round > highest && !skip(round))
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

    // Diagnostic: lists every backup file for this match's prefix with size and
    // seconds-since-write, so the logs reveal at a glance whether a missing round
    // is a race (file present but written <1s ago / a newer file exists) vs a
    // number mismatch (wrong round present) vs a prefix/path problem.
    private string DescribeBackupFiles(string csgoDir, string prefix)
    {
        try
        {
            if (!Directory.Exists(csgoDir))
            {
                return $"<dir missing: {csgoDir}>";
            }

            var forPrefix = Directory.GetFiles(csgoDir, $"{prefix}_round*.txt");
            if (forPrefix.Length == 0)
            {
                var anyRound = Directory
                    .GetFiles(csgoDir, "*_round*.txt")
                    .Select(Path.GetFileName)
                    .ToArray();
                return anyRound.Length > 0
                    ? $"<none for prefix; other prefixes present: {string.Join(", ", anyRound)}>"
                    : "<none>";
            }

            DateTime now = DateTime.UtcNow;
            return string.Join(
                ", ",
                forPrefix
                    .OrderBy(f => f)
                    .Select(f =>
                    {
                        var info = new FileInfo(f);
                        return $"{info.Name}({info.Length}b,{(now - info.LastWriteTimeUtc).TotalSeconds:F1}s)";
                    })
            );
        }
        catch (Exception ex)
        {
            return $"<error: {ex.Message}>";
        }
    }

    public void RequestRestoreBackupRound(
        int round,
        IPlayer? player = null,
        bool vote = false,
        bool recovering = false
    )
    {
        _logger.LogInformation($"Restoring Backup Round {round}");
        MatchManager? match = _matchService.GetCurrentMatch();

        if (player != null && !CanOpenVote(match?.GetMatchData(), player))
        {
            _gameServer.Message(
                MessageType.Chat,
                _gameServer.LocalizerFor(player)["backup.vote.not_allowed", ChatColors.Red],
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
                new Team[] { Team.CT, Team.T },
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
                    MatchData? declined = _matchService.GetCurrentMatch()?.GetMatchData();
                    if (recovering && declined != null)
                    {
                        ReplayMap(
                            BackupDirectory,
                            MatchUtility.GetSafeMatchPrefix(declined),
                            fromWarmup: false
                        );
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

    private static bool CanOpenVote(MatchData? match, IPlayer player)
    {
        return RoundRestoreGateUtility.CanOpenVote(
            match,
            player.SteamID.ToString(),
            player.Controller.Team == Team.T || player.Controller.Team == Team.CT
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

            string prefix = MatchUtility.GetSafeMatchPrefix(match);
            string backupRoundFilePath = Path.Join(
                BackupDirectory,
                $"{prefix}_round{round.ToString().PadLeft(2, '0')}.txt"
            );

            bool exists = File.Exists(backupRoundFilePath);

            _logger.LogInformation(
                "GetBackupRoundFile: round={Round} totalRoundsPlayed={Total} exists={Exists} path={Path} dir={Dir} files=[{Files}]",
                round,
                _gameServer.GetTotalRoundsPlayed(),
                exists,
                backupRoundFilePath,
                BackupDirectory,
                DescribeBackupFiles(BackupDirectory, prefix)
            );

            if (!exists)
            {
                _logger.LogCritical(
                    "Unable to publish backup round {Round}: file not on disk at read time ({Path}). "
                        + "If a higher-numbered file exists this is a round-number mismatch; if none/newer exists it is a write/read race.",
                    round,
                    backupRoundFilePath
                );
                return null;
            }

            string backupRoundFile = File.ReadAllText(backupRoundFilePath);
            _logger.LogInformation(
                "Read backup round {Round} from {Path} ({Bytes} bytes)",
                round,
                backupRoundFilePath,
                backupRoundFile.Length
            );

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
            _logger.LogWarning(
                "Restore round {Round} dropped: no current match or match map (match={HasMatch} current_match_map_id={MapId})",
                round,
                match != null,
                match?.current_match_map_id?.ToString() ?? "<null>"
            );
            return false;
        }

        Guid mapId = matchManager.GetActiveMapId() ?? match.current_match_map_id.Value;

        _logger.LogInformation(
            "Publishing restoreRound event to backend (round={Round} match_map_id={MapId} active_map_id={ActiveMapId})",
            round,
            mapId,
            matchManager.GetActiveMapId()?.ToString() ?? "<null>"
        );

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
            _logger.LogWarning(
                "RestoreRound({Round}) dropped: no current match/map (match={HasMatch} map={HasMap})",
                round,
                match != null,
                matchMap != null
            );
            ReturnOwedToHold();
            return;
        }

        BackupRound? backupRound = BackupOf(match, matchMap, round);

        if (backupRound == null)
        {
            _logger.LogWarning(
                "missing backup round: {Round} (known rounds: [{Rounds}])",
                round,
                string.Join(", ", matchMap.rounds.Select(r => r.round))
            );
            ReturnOwedToHold();
            return;
        }

        int? held = _restore.ReleaseHold();

        string backupRoundFileName =
            $"restore-{MatchUtility.GetSafeMatchPrefix(match)}round{round.ToString().PadLeft(2, '0')}.txt";
        string backupRoundFilePath = Path.Join(
            BackupDirectory,
            backupRoundFileName
        );

        _restore.StartLoad(held);

        _logger.LogInformation($"Loading backup round file {backupRoundFileName}");

        string backupFileContents = backupRound.backup_file;

        _ = Task.Run(() =>
        {
            try
            {
                File.WriteAllText(backupRoundFilePath, backupFileContents);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Failed writing restore backup round file {File}",
                    backupRoundFileName
                );
                _core.Scheduler.NextTick(FailLoad);
                return;
            }

            _core.Scheduler.NextTick(() =>
            {
                TimerUtility.AddTimer(
                    5,
                    () =>
                    {
                        _restore.End();
                        SetBackupWriting(true);

                        _logger.LogInformation($"Sending Message for Round {round}");

                        Func<ILocalizer, string> restored = localizer =>
                            localizer[
                                "backup.round_restored",
                                ChatColors.Red,
                                RoundRestoreGateUtility.StartOfRound(round),
                                CommandUtility.PublicChatTrigger
                            ];

                        _gameServer.MessageEach(
                            MessageType.Alert,
                            _matchService.GetCurrentMatch()?.timeoutSystem.RestoredHint(restored) ?? restored
                        );
                    }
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
            MatchUtility.Players().Select(player => (player.SteamID.ToString(), player.Name)),
            expectedPlayers
        );
    }

    private BackupRound? BackupOf(MatchData match, MatchMap matchMap, int round)
    {
        BackupRound? kept = RoundRestoreGateUtility.LatestBackup(matchMap.rounds, round);
        eMapStatus status = _matchService.GetCurrentMatch()?.GetCurrentMapStatus() ?? eMapStatus.Unknown;

        if (kept != null || !RoundRestoreGateUtility.ReadsBackupFromDisk(round, status))
        {
            return kept;
        }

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
            MessageType.Alert,
            localizer => localizer["backup.disabled", GameServer.RenderArg(localizer, type)]
        );

        return true;
    }

    private void TellEveryone(PlayerLine line)
    {
        _gameServer.MessageEach(MessageType.Alert, localizer => GameServer.Render(localizer, line));
    }

    private void TellBlocked(PlayerLine refusal)
    {
        _gameServer.MessageEach(
            MessageType.Alert,
            localizer => localizer["backup.blocked", GameServer.Render(localizer, refusal)]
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
