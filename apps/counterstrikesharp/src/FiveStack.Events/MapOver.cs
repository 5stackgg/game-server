using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Timers;
using FiveStack.Entities;
using FiveStack.Enums;
using FiveStack.Utilities;
using Microsoft.Extensions.Logging;
using Timer = CounterStrikeSharp.API.Modules.Timers.Timer;

namespace FiveStack;

public partial class FiveStackPlugin
{
    private const float EndedByApiRestartDelay = 5f;

    // CS2 shows its end screen about 3 seconds after the round it ends on.
    private const float EndScreenGraceSeconds = 12f;

    private const int PlaycastRecordingDelay = 5;

    private (Guid MatchId, Guid? WinningLineupId)? _endedByApi;
    private Timer? _mapOverTimer;

    // A match given a winner, forfeited or tied on the website while its map is
    // being played. Null ends it as a tie.
    private string EndMatchFromApi(string matchId, string winner)
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        MatchData? matchData = match?.GetMatchData();
        MatchMap? currentMap = match?.GetCurrentMap();

        if (
            match == null
            || matchData == null
            || currentMap == null
            || !Guid.TryParse(matchId, out Guid id)
            || matchData.id != id
        )
        {
            return "refused: this server is not playing that match";
        }

        if (
            match.gameEnded
            || _endedByApi?.MatchId == id
            || !MatchPhaseUtility.CanBeCutShort(match.GetCurrentMapStatus())
        )
        {
            return "refused: the map is not being played";
        }

        Guid? winningLineupId = Guid.TryParse(winner, out Guid lineup) ? lineup : null;
        _endedByApi = (id, winningLineupId);

        _logger.LogInformation(
            $"The api ended match {id}, ending the game: winner={winningLineupId?.ToString() ?? "none"}"
        );

        _gameBackupRounds.AbandonRestore();
        _surrenderSystem.EndVote();

        if (winningLineupId != null)
        {
            _surrenderSystem.EndGameForSurrender(match, winningLineupId.Value);
        }
        else
        {
            EndGameLevel();
        }

        TimerUtility.AddTimer(
            EndScreenGraceSeconds,
            () =>
            {
                MatchManager? current = _matchService.GetCurrentMatch();
                if (
                    current == null
                    || current.gameEnded
                    || current.GetMatchData()?.id != id
                    || current.GetCurrentMap()?.id != currentMap.id
                )
                {
                    return;
                }

                _logger.LogWarning("CS2 played on after the api ended the match, ending the map from here");
                _gameServer.SendCommands(["mp_pause_match"]);
                ConcludeMap();
            }
        );

        return "ending the game";
    }

    // No side gives up in a tie, so the round it ends on is made the last one.
    private void EndGameLevel()
    {
        _gameServer.SendCommands(
            [
                "mp_unpause_match",
                "mp_overtime_enable 0",
                $"mp_maxrounds {_gameServer.GetTotalRoundsPlayed() + 1}",
            ]
        );

        TimerUtility.AddTimer(
            0.5f,
            () =>
            {
                CCSGameRules? rules = MatchUtility.Rules();
                if (rules == null)
                {
                    return;
                }

                // A stale gamedata signature throws here, and the map is then
                // ended without CS2.
                try
                {
                    rules.TerminateRound(EndedByApiRestartDelay, RoundEndReason.RoundDraw);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to end the game level");
                }
            }
        );
    }

    private void ShowMapOver(
        MatchData matchData,
        MatchMap currentMap,
        Guid? winningLineupId,
        bool surrendered,
        bool endedByApi
    )
    {
        HideMapOver();

        if (_environmentService.IsOfflineMode())
        {
            return;
        }

        (int lineup1Score, int lineup2Score, _, _, _) = _matchEvents.GetRoundInformation();

        Guid? winner =
            endedByApi ? winningLineupId
            : surrendered ? _surrenderSystem.GetWinningLineupId()
            : OfflineMatchState.MapWinner(matchData, lineup1Score, lineup2Score);

        int delay =
            matchData.options.tv_delay
            + (matchData.options.use_playcast ? PlaycastRecordingDelay : 0);
        DateTime tvEndsAt = DateTime.UtcNow.AddSeconds(delay);

        _mapOverTimer = TimerUtility.AddTimer(
            1,
            () =>
            {
                MatchManager? match = _matchService.GetCurrentMatch();
                if (
                    match == null
                    || !match.gameEnded
                    || match.GetCurrentMap()?.id != currentMap.id
                    || match.GetCurrentMapStatus() == eMapStatus.Finished
                )
                {
                    HideMapOver();
                    return;
                }

                MapOverFacts facts = new MapOverFacts(
                    matchData,
                    currentMap,
                    winner,
                    lineup1Score,
                    lineup2Score,
                    (int)Math.Ceiling((tvEndsAt - DateTime.UtcNow).TotalSeconds),
                    _environmentService.isOnGameServerNode(),
                    surrendered || endedByApi,
                    endedByApi
                );

                foreach (CCSPlayerController player in MatchUtility.Players())
                {
                    _gameServer.ShowCenter(
                        player,
                        MapOverScreen.Lines(
                            facts,
                            MatchUtility.GetPlayerLineup(matchData, player)
                        )
                    );
                }
            },
            TimerFlags.REPEAT
        );
    }

    private void HideMapOver()
    {
        _mapOverTimer?.Kill();
        _mapOverTimer = null;
    }
}
