using FiveStack.Entities;
using FiveStack.Enums;

namespace FiveStack.Utilities
{
    public static class RoundRestoreGateUtility
    {
        // The api reads this off the RCON reply to tell a refused restore_round
        // from one that was sent on.
        public const string RefusedPrefix = "restore_round refused:";

        // Same for match_state, which the api sends to restart a map from warmup.
        public const string MatchStateRefusedPrefix = "match_state refused:";

        // Backup N is the state after round N, so it puts the teams at the start of
        // round N + 1, which is how the web names it. Players are told and type that
        // number; the files, server commands, events and the api keep N.
        public static int StartOfRound(int backup)
        {
            return backup + 1;
        }

        public static int? ResetBackup(string round)
        {
            if (!int.TryParse(round, out int start) || start < 1)
            {
                return null;
            }

            return start - 1;
        }

        // A restore vote leaves the round running, because mp_pause_match waits for
        // the next freezetime, so a round ending during one is real and is lost if
        // the vote fails. A recovery vote is not that: the server is behind the
        // backend, and anything it reported would land over rounds already kept.
        public static bool HoldsRoundResults(bool resetting, bool voteOpen, bool recovering)
        {
            return resetting && (!voteOpen || recovering);
        }

        public const float PlayersVoteSeconds = 30;

        // A recovery vote that fails replays the map from 0-0, so it has no end.
        public static float? VoteTimeout(bool recovering)
        {
            return recovering ? null : PlayersVoteSeconds;
        }

        // Whoever the vote counts, and the coaches, who watch from spectators.
        public static bool CanOpenVote(MatchData? match, string steamId, bool onASide)
        {
            if (onASide)
            {
                return true;
            }

            return match?.options.coaches == true
                && !string.IsNullOrEmpty(steamId)
                && (
                    steamId == match.lineup_1.coach_steam_id
                    || steamId == match.lineup_2.coach_steam_id
                );
        }

        // Only a server behind the backend has anything to protect, and offline
        // nothing would ever answer.
        public static bool OwesLoad(bool recovering, bool offline)
        {
            return recovering && !offline;
        }

        // The api refuses a round it has no row for and tells nobody, so a backup
        // file of one can never load. Offline there is no api to refuse it.
        public static bool IsUsableOnDisk(IEnumerable<BackupRound> rounds, int round, bool offline)
        {
            return !IsUndone(rounds, round)
                && (offline || rounds.Any(backup => backup.round == round));
        }

        // No round has ended to carry round 0's backup to the api, so only the
        // server playing the map has it, on disk. Out of play that file can be
        // warmup's, or gone with a map being played again.
        public static bool ReadsBackupFromDisk(int round, eMapStatus status)
        {
            return round == 0 && IsInPlay(status);
        }

        // .stop goes back to the start of the round being played. Once a round is
        // over that is the round that just ended, as the next one's backup is not
        // written until it starts.
        public static int StopRound(int totalRoundsPlayed, bool roundOver)
        {
            return Math.Max(0, roundOver ? totalRoundsPlayed - 1 : totalRoundsPlayed);
        }

        public const string RestartMapNeeded =
            " No round can be restored, an admin needs to use Restart Map.";

        private static readonly PlayerLine RestartMapNeededLine = new PlayerLine(
            "backup.restart_map_needed",
            [],
            RestartMapNeeded
        );

        // Where a hold goes when it comes back, as a hold on a round that can't
        // load would come back for ever. The newest round the backend can load, or
        // NothingToLoad if it has none. Null when no recorded round is ahead of the
        // server: there is nothing left to play over.
        public static int? RoundToHold(
            eMapStatus status,
            IEnumerable<BackupRound> rounds,
            int round,
            int totalRoundsPlayed
        )
        {
            if (!IsInPlay(status))
            {
                return null;
            }

            if (LatestBackup(rounds, round) != null)
            {
                return round;
            }

            if (HighestRecordedRound(rounds, 0) <= totalRoundsPlayed)
            {
                return null;
            }

            return HighestRestorableRound(rounds, 0);
        }

        public static string WhyTheHoldMoved(int round, int? next)
        {
            return WhyTheHoldMovedLine(round, next).English;
        }

        public static PlayerLine WhyTheHoldMovedLine(int round, int? next)
        {
            return next == RoundRestoreState.NothingToLoad
                ? RestartMapNeededLine
                : new PlayerLine(
                    "backup.backup_gone",
                    [StartOfRound(round)],
                    $" The start of round {StartOfRound(round)} can't be restored, its backup is gone."
                );
        }

        public static string? ResumeRefusal(int? owedRound, bool needsRestartMap = false)
        {
            return ResumeRefusalLine(owedRound, needsRestartMap)?.English;
        }

        public static PlayerLine? ResumeRefusalLine(int? owedRound, bool needsRestartMap = false)
        {
            if (needsRestartMap)
            {
                return RestartMapNeededLine;
            }

            return owedRound == null
                ? null
                : new PlayerLine(
                    "backup.still_restoring",
                    [StartOfRound(owedRound.Value)],
                    $" Still restoring the start of round {StartOfRound(owedRound.Value)}, the match can't resume yet."
                );
        }

        public static PlayerLine? ResumeRefusalLine(
            RoundRestoreState restore,
            int connectedPlayers,
            int expectedPlayers
        )
        {
            if (restore.Voting)
            {
                return new PlayerLine(
                    "backup.vote.open",
                    [],
                    " A restore vote is open, the match can't resume until it ends."
                );
            }

            if (restore.LoadingBackup)
            {
                return new PlayerLine(
                    "backup.loading",
                    [],
                    " A round is being restored, the match can't resume yet."
                );
            }

            PlayerLine? refusal = ResumeRefusalLine(restore.OwedRound, restore.NeedsRestartMap);

            if (refusal != null || restore.HeldRound is not int held)
            {
                return refusal;
            }

            if (restore.HeldDecided)
            {
                return WaitingToReconnect(connectedPlayers, expectedPlayers);
            }

            return new PlayerLine(
                "backup.waiting_for_vote",
                [connectedPlayers, expectedPlayers, StartOfRound(held)],
                $" Waiting for all players ({connectedPlayers}/{expectedPlayers}) to vote on restoring the start of round {StartOfRound(held)}."
            );
        }

        public static PlayerLine WaitingToReconnect(int connectedPlayers, int expectedPlayers)
        {
            return new PlayerLine(
                "backup.refused.reconnect",
                [connectedPlayers, expectedPlayers],
                $"waiting for all players to reconnect ({connectedPlayers}/{expectedPlayers})"
            );
        }

        // Staff can restore with a player gone for good, but never with nobody on.
        public static PlayerLine? RosterRefusalLine(
            int connectedPlayers,
            int expectedPlayers,
            bool staff
        )
        {
            if (staff)
            {
                return connectedPlayers < 1
                    ? new PlayerLine("backup.refused.nobody", [], "no players are connected")
                    : null;
            }

            return connectedPlayers < expectedPlayers
                ? WaitingToReconnect(connectedPlayers, expectedPlayers)
                : null;
        }

        public static string? Refusal(
            bool restoresDisabled,
            bool alreadyRestoring,
            eMapStatus mapStatus,
            int round,
            bool hasBackup,
            int connectedPlayers,
            int expectedPlayers,
            string matchType,
            bool staff = false
        )
        {
            return RefusalLine(
                restoresDisabled,
                alreadyRestoring,
                mapStatus,
                round,
                hasBackup,
                connectedPlayers,
                expectedPlayers,
                matchType,
                staff
            )?.English;
        }

        public static PlayerLine? RefusalLine(
            bool restoresDisabled,
            bool alreadyRestoring,
            eMapStatus mapStatus,
            int round,
            bool hasBackup,
            int connectedPlayers,
            int expectedPlayers,
            string matchType,
            bool staff = false
        )
        {
            if (restoresDisabled)
            {
                return new PlayerLine(
                    "backup.refused.disabled",
                    [PlayerLine.MatchType(matchType)],
                    $"round restores are disabled in {matchType}"
                );
            }

            if (alreadyRestoring)
            {
                return new PlayerLine(
                    "backup.refused.in_progress",
                    [],
                    "a round restore is already in progress"
                );
            }

            // CS2 restarts the game when warmup or knife ends, which would wipe a
            // round loaded before that, so the api ignores a restore until then.
            if (mapStatus == eMapStatus.Warmup || mapStatus == eMapStatus.Knife)
            {
                return new PlayerLine("backup.refused.not_live", [], "the map isn't live yet");
            }

            if (IsOver(mapStatus))
            {
                return new PlayerLine("backup.refused.over", [], "the map is already over");
            }

            if (!hasBackup)
            {
                return new PlayerLine(
                    "backup.refused.no_backup",
                    [StartOfRound(round)],
                    $"the server has no backup for the start of round {StartOfRound(round)}"
                );
            }

            return RosterRefusalLine(connectedPlayers, expectedPlayers, staff);
        }

        // Every stat row the api keeps for a round comes from one of these. A
        // backup load outlasts what the api clears when it restores a round, so
        // whatever the engine reports while it runs would stay in the stats.
        private static readonly HashSet<string> RoundStatEvents = new()
        {
            "kill",
            "assist",
            "damage",
            "utility",
            "flash",
            "objective",
        };

        public static bool DroppedDuringLoad(string gameEvent, bool loadingBackup)
        {
            return loadingBackup && RoundStatEvents.Contains(gameEvent);
        }

        // A map's backups are appended as rounds are played, so a round played
        // again after a restore is listed twice and the newer backup is the one
        // that matches what was replayed. A round the api marked deleted was
        // undone by a restore, and stays loadable until a round is played again.
        public static BackupRound? LatestBackup(IEnumerable<BackupRound> rounds, int round)
        {
            return rounds.LastOrDefault(backup =>
                backup.round == round && !string.IsNullOrEmpty(backup.backup_file)
            );
        }

        // A server that reloads mid-map offers to restore its newest backup, which
        // must be a round that was kept, not one a restore or a map restart undid.
        public static bool IsUndone(IEnumerable<BackupRound> rounds, int round)
        {
            return !string.IsNullOrEmpty(
                rounds.LastOrDefault(backup => backup.round == round)?.deleted_at
            );
        }

        // The api keeps the rounds a restore undid until the next round is played, so
        // any past this one mean going back to it was decided and never happened.
        public static bool AlreadyDecided(IEnumerable<BackupRound> rounds, int round)
        {
            return rounds.Any(backup => backup.round > round && IsUndone(rounds, backup.round));
        }

        // The newest round a server that reloaded mid-map can offer: the higher of
        // its own backup files and the backups the api kept. A server that came
        // back on another node or a fresh pod has only the api's.
        public static int HighestRestorableRound(IEnumerable<BackupRound> rounds, int highestOnDisk)
        {
            int kept = rounds
                .Where(backup =>
                    !string.IsNullOrEmpty(backup.backup_file) && !IsUndone(rounds, backup.round)
                )
                .Select(backup => backup.round)
                .DefaultIfEmpty(0)
                .Max();

            return Math.Max(highestOnDisk, kept);
        }

        // Any round recorded past the server, restorable or not: a server behind
        // with nothing to restore plays the map again from 0-0 rather than over
        // the rounds the backend has.
        public static int HighestRecordedRound(IEnumerable<BackupRound> rounds, int highestOnDisk)
        {
            int kept = rounds
                .Where(backup => !IsUndone(rounds, backup.round))
                .Select(backup => backup.round)
                .DefaultIfEmpty(0)
                .Max();

            return Math.Max(highestOnDisk, kept);
        }

        // Only a map being played is held for a restore: one that is over refuses
        // it, and would hold forever.
        public static bool IsInPlay(eMapStatus status)
        {
            return status == eMapStatus.Live
                || status == eMapStatus.Overtime
                || status == eMapStatus.Paused;
        }

        public static string? WarmupRefusal(bool matchLoaded, eMapStatus current)
        {
            if (!matchLoaded)
            {
                return "no match is loaded";
            }

            if (IsOver(current))
            {
                return "the map is already over";
            }

            return null;
        }

        private static bool IsOver(eMapStatus status)
        {
            return status == eMapStatus.WaitingForTV
                || status == eMapStatus.UploadingDemo
                || status == eMapStatus.Finished
                || status == eMapStatus.Surrendered;
        }
    }
}
