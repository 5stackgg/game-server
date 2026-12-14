using FiveStack.Entities;
using FiveStack.Enums;
using FiveStack.Utilities;
using Microsoft.Extensions.Logging;

namespace FiveStack;

public partial class FiveStackPlugin
{
    // CS2 shows its end screen about 3 seconds after the round it ends on.
    private const float EndScreenGraceSeconds = 12f;

    private (Guid MatchId, Guid WinningLineupId)? _endedByApi;

    // A match given a winner on the website while its map is being played.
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

        if (
            !Guid.TryParse(winner, out Guid winningLineupId)
            || (winningLineupId != matchData.lineup_1_id && winningLineupId != matchData.lineup_2_id)
        )
        {
            return "refused: that team is not in this match";
        }

        _endedByApi = (id, winningLineupId);

        _logger.LogInformation(
            $"The api ended match {id}, ending the game: winner={winningLineupId}"
        );

        _gameBackupRounds.AbandonRestore();
        _surrenderSystem.EndVote();
        _surrenderSystem.EndGameForSurrender(match, winningLineupId);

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
}
