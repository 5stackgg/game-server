using FiveStack.Entities;
using FiveStack.Enums;
using FiveStack.Utilities;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.GameEvents;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Players;

namespace FiveStack;

public partial class FiveStackPlugin
{
    Team roundWinner;
    eWinReason? reason;

    [GameEventHandler(HookMode.Post)]
    public HookResult OnRoundOfficiallyEnded(EventRoundOfficiallyEnded @event)
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        MatchData? matchData = match?.GetMatchData();
        MatchMap? currentMap = match?.GetCurrentMap();

        if (match == null || currentMap == null || matchData?.current_match_map_id == null)
        {
            return HookResult.Continue;
        }

        if (match.IsMapFinished())
        {
            return HookResult.Continue;
        }

        // A pause called mid-round holds into the next round, and resuming it
        // goes back to overtime.
        if (match.isOverTime())
        {
            match.MarkOvertime();
        }

        if (_gameBackupRounds.HoldsRoundResults())
        {
            _logger.LogInformation("OnRoundOfficiallyEnded skipping capture: restoring round");
            return HookResult.Continue;
        }

        if (match.IsKnife())
        {
            _logger.LogInformation("OnRoundOfficiallyEnded skipping capture: knife round");
            return HookResult.Continue;
        }

        CaptureRoundResult(match, matchData, currentMap);

        return HookResult.Continue;
    }

    [GameEventHandler(HookMode.Post)]
    public HookResult OnRoundEnd(EventRoundEnd @event)
    {
        (Guid MapId, int Round)? live = _liveRound;
        _liveRound = null;

        if (_gameBackupRounds.HoldsRoundResults())
        {
            _logger.LogInformation(
                $"OnRoundEnd ignored (restoring round): message={@event.Message}"
            );
            return HookResult.Continue;
        }

        if (@event.Message == "#SFUI_Notice_Game_Commencing")
        {
            _logger.LogInformation("OnRoundEnd ignored (Game_Commencing): not a real round end");
            return HookResult.Continue;
        }

        if (live != null)
        {
            _matchEvents.PublishGameEvent(
                "roundEnd",
                MatchEventPayloads.RoundEnd(
                    DateTime.Now,
                    live.Value.MapId,
                    live.Value.Round,
                    _core.Engine.GlobalVars.TickCount,
                    ConVarSeconds("mp_round_restart_delay"),
                    ConVarSeconds("mp_freezetime")
                )
            );
        }

        switch (@event.Message)
        {
            case "#SFUI_Notice_Terrorists_Win":
                reason = eWinReason.TerroristsWin;
                break;
            case "#SFUI_Notice_CTs_Win":
                reason = eWinReason.CTsWin;
                break;
            case "#SFUI_Notice_Target_Bombed":
                reason = eWinReason.BombExploded;
                break;
            case "#SFUI_Notice_Target_Saved":
                reason = eWinReason.TimeRanOut;
                break;
            case "#SFUI_Notice_Bomb_Defused":
                reason = eWinReason.BombDefused;
                break;
            default:
                _logger.LogWarning($"Unknown round end reason: {@event.Message}");
                reason = eWinReason.Unknown;
                break;
        }

        MatchManager? match = _matchService.GetCurrentMatch();
        MatchMap? currentMap = match?.GetCurrentMap();
        MatchData? matchData = match?.GetMatchData();

        roundWinner = TeamUtility.TeamNumToTeam(@event.Winner);

        if (match == null || matchData == null || currentMap == null)
        {
            return HookResult.Continue;
        }

        if (match.IsKnife() && !match.knifeSystem.IsRoundLive())
        {
            _logger.LogInformation(
                $"OnRoundEnd ignored for knife: no knife round has been played yet (message={@event.Message})"
            );
        }
        // A match ended on the website has no side left to pick.
        else if (match.IsKnife() && _endedByApi?.MatchId != matchData.id)
        {
            Team knifeWinner = TeamUtility.TeamNumToTeam(@event.Winner);

            // Nobody was eliminated, the clock just ran out -- CS2 always calls
            // that for CT ("target saved"), which is not a knife-round result.
            if (reason == eWinReason.TimeRanOut)
            {
                knifeWinner = match.knifeSystem.ResolveTimedOutKnifeWinner(knifeWinner);
            }

            match.knifeSystem.SetWinningTeam(knifeWinner);
        }

        int liveTScoreAtEnd = 0;
        int liveCtScoreAtEnd = 0;
        foreach (var team in MatchUtility.Teams())
        {
            if (team.TeamNum == (int)Team.T)
            {
                liveTScoreAtEnd = team.Score;
            }
            else if (team.TeamNum == (int)Team.CT)
            {
                liveCtScoreAtEnd = team.Score;
            }
        }
        _logger.LogInformation(
            $"OnRoundEnd totalRoundsPlayed={_gameServer.GetTotalRoundsPlayed()} winner={roundWinner} reason={reason} live_t={liveTScoreAtEnd} live_ct={liveCtScoreAtEnd} isKnife={match.IsKnife()} {match.TeamSwitchState()}"
        );

        return HookResult.Continue;
    }

    private void CaptureRoundResult(MatchManager match, MatchData matchData, MatchMap currentMap)
    {
        int totalRoundsPlayed = _gameServer.GetTotalRoundsPlayed();

        int liveT = 0;
        int liveCt = 0;
        foreach (var team in MatchUtility.Teams())
        {
            if (team.TeamNum == (int)Team.T)
            {
                liveT = team.Score;
            }
            else if (team.TeamNum == (int)Team.CT)
            {
                liveCt = team.Score;
            }
        }

        (int l1Timeouts, int l2Timeouts) = match.timeoutSystem.GetLineupTimeouts();

        int currentSideIndex = Math.Max(0, totalRoundsPlayed - 1);
        string l1Money = TeamUtility
            .GetTeamMoney(matchData, currentMap, matchData.lineup_1_id, currentSideIndex)
            .ToString();
        string l2Money = TeamUtility
            .GetTeamMoney(matchData, currentMap, matchData.lineup_2_id, currentSideIndex)
            .ToString();

        List<Dictionary<string, object>> players =
            totalRoundsPlayed >= 1 && !match.IsWarmup() && !match.IsKnife()
                ? RoundMoney.Payload(_cashEarnedAtRoundStart, TeamUtility.PlayingMoney())
                : new();

        _matchEvents.PendingRoundResult = new MatchEvents.RoundResultSnapshot
        {
            Round = totalRoundsPlayed,
            MatchMapId = match.GetActiveMapId() ?? currentMap.id,
            CapturedAt = DateTime.Now,
            LiveTScore = liveT,
            LiveCtScore = liveCt,
            Lineup1Money = l1Money,
            Lineup2Money = l2Money,
            Players = players,
            Lineup1Timeouts = l1Timeouts,
            Lineup2Timeouts = l2Timeouts,
            Winner = roundWinner,
            WinReason = reason ?? eWinReason.Unknown,
        };

        _logger.LogInformation(
            $"CaptureRoundResult round={totalRoundsPlayed} match_map={_matchEvents.PendingRoundResult.MatchMapId} live_t={liveT} live_ct={liveCt} winner={roundWinner} reason={reason}"
        );
    }

    public void PublishPendingRound(bool SendBackupRound)
    {
        MatchEvents.RoundResultSnapshot? snap = _matchEvents.PendingRoundResult;
        if (snap == null)
        {
            _logger.LogInformation(
                $"PublishPendingRound skipped: no pending round (sendBackup={SendBackupRound})"
            );
            return;
        }

        MatchManager? match = _matchService.GetCurrentMatch();
        MatchData? matchData = match?.GetMatchData();
        MatchMap? currentMap = match?.GetCurrentMap();

        if (match == null || matchData == null || currentMap == null)
        {
            _logger.LogWarning(
                $"PublishPendingRound skipped: null state (match={match == null} matchData={matchData == null} currentMap={currentMap == null})"
            );
            return;
        }

        int displaySideIndex = Math.Max(0, snap.Round - 1);

        Team l1Side = TeamUtility.GetLineupSide(
            matchData,
            currentMap,
            matchData.lineup_1_id,
            displaySideIndex
        );
        Team l2Side = TeamUtility.GetLineupSide(
            matchData,
            currentMap,
            matchData.lineup_2_id,
            displaySideIndex
        );

        int l1Score = ScoreForSide(snap, l1Side);
        int l2Score = ScoreForSide(snap, l2Side);

        int backupRoundNumber = _gameServer.GetTotalRoundsPlayed();
        string backupFile = SendBackupRound
            ? (_gameBackupRounds.GetBackupRoundFile(backupRoundNumber) ?? "")
            : "";

        _logger.LogInformation(
            $"PublishPendingRound published_round={snap.Round} backup_lookup_round={backupRoundNumber} sendBackup={SendBackupRound} captured_t={snap.LiveTScore} captured_ct={snap.LiveCtScore} l1_side={l1Side} l1_score={l1Score} l2_side={l2Side} l2_score={l2Score} winning_side={snap.Winner} reason={snap.WinReason} backup_file_present={!string.IsNullOrEmpty(backupFile)}"
        );

        _matchEvents.PublishGameEvent(
            "score",
            new Dictionary<string, object>
            {
                { "time", snap.CapturedAt },
                { "match_map_id", snap.MatchMapId },
                { "round", snap.Round },
                { "lineup_1_score", l1Score },
                { "lineup_1_money", snap.Lineup1Money },
                { "lineup_1_timeouts_available", $"{snap.Lineup1Timeouts}" },
                { "lineup_2_score", l2Score },
                { "lineup_2_money", snap.Lineup2Money },
                { "lineup_2_timeouts_available", $"{snap.Lineup2Timeouts}" },
                { "lineup_1_side", $"{TeamUtility.TeamToString(l1Side)}" },
                { "lineup_2_side", $"{TeamUtility.TeamToString(l2Side)}" },
                { "winning_side", $"{TeamUtility.TeamToString(snap.Winner)}" },
                { "winning_reason", $"{snap.WinReason}" },
                { "backup_file", backupFile },
                { "players", snap.Players },
            }
        );

        _matchEvents.PendingRoundResult = null;
    }

    // Read as text: asking for a number of the wrong type throws.
    private double? ConVarSeconds(string name)
    {
        try
        {
            return MatchEventPayloads.Seconds(_core.ConVar.FindAsString(name)?.ValueAsString);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, $"Could not read {name}");
            return null;
        }
    }

    private static int ScoreForSide(MatchEvents.RoundResultSnapshot snap, Team side)
    {
        if (side == Team.T)
        {
            return snap.LiveTScore;
        }
        if (side == Team.CT)
        {
            return snap.LiveCtScore;
        }
        return 0;
    }
}
