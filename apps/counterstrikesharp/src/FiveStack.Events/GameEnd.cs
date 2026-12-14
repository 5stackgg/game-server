using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Utils;
using FiveStack.Entities;
using FiveStack.Enums;
using FiveStack.Utilities;
using Microsoft.Extensions.Logging;

namespace FiveStack;

public partial class FiveStackPlugin
{
    [GameEventHandler]
    public HookResult OnGameEnd(EventCsWinPanelMatch @event, GameEventInfo info)
    {
        _logger.LogInformation("Game ended");

        ConcludeMap();

        return HookResult.Continue;
    }

    // Offline, a surrender ends the map from here when CS2 played on after it,
    // and its win panel can still follow.
    private void ConcludeMap()
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        if (match == null)
        {
            return;
        }

        if (_environmentService.IsOfflineMode() && match.gameEnded)
        {
            _logger.LogInformation("Map already concluded, ignoring the game end");
            return;
        }

        {
            MatchData? snapMatchData = match.GetMatchData();
            MatchMap? snapCurrentMap = match.GetCurrentMap();
            _logger.LogInformation(
                $"OnGameEnd entry: match={snapMatchData?.id} current_match_map_id={snapMatchData?.current_match_map_id} active_map_id={match.GetActiveMapId()} currentMap.id={snapCurrentMap?.id} currentMap.lineup_1_side={snapCurrentMap?.lineup_1_side} currentMap.lineup_2_side={snapCurrentMap?.lineup_2_side} lineup_1_id={snapMatchData?.lineup_1_id} lineup_2_id={snapMatchData?.lineup_2_id} mr={snapMatchData?.options?.mr} isSurrendered={match.isSurrendered()} gameEnded={match.gameEnded}"
            );
        }

        match.gameEnded = true;

        {
            // Belt-and-suspenders: OnRoundOfficiallyEnded normally fires for the final round
            // and captures the snapshot. If for any reason it didn't (engine quirk, surrender
            // racing the win panel), capture now from live engine state so the final row gets
            // published below.
            MatchData? capData = match.GetMatchData();
            MatchMap? capMap = match.GetCurrentMap();
            if (
                _matchEvents.PendingRoundResult == null
                && capData != null
                && capMap != null
                && !match.IsKnife()
            )
            {
                _logger.LogInformation(
                    "OnGameEnd: no pending round captured yet, capturing now from live engine state"
                );
                CaptureRoundResult(match, capData, capMap);
            }
        }
        PublishPendingRound(SendBackupRound: false);

        MatchData? matchData = match.GetMatchData();
        MatchMap? currentMap = match.GetCurrentMap();
        if (matchData == null || currentMap == null)
        {
            _logger.LogWarning(
                $"OnGameEnd: matchData or currentMap became null after PublishPendingRound (matchData={matchData == null}, currentMap={currentMap == null})"
            );
            return;
        }

        Guid? winningLineupId = _environmentService.IsOfflineMode()
            ? OfflineMapWinner(match, matchData)
            : _matchEvents.GetWinningLineupId();

        bool endedByApi = _endedByApi?.MatchId == matchData.id;
        if (endedByApi)
        {
            winningLineupId = _endedByApi!.Value.WinningLineupId;
        }
        _endedByApi = null;

        _logger.LogInformation(
            "OnGameEnd: dispatching end-of-map (use_playcast={UsePlaycast} tv_delay={TvDelay} onGameNode={OnGameNode} winningLineupId={WinningLineupId})",
            matchData.options.use_playcast,
            matchData.options.tv_delay,
            _environmentService.isOnGameServerNode(),
            winningLineupId
        );

        // WaitingForTV replaces Surrendered, so the surrender is read and sent
        // first, for the api to end the match on it rather than the round score.
        bool surrendered = match.isSurrendered();
        if (surrendered)
        {
            PublishSurrender();
        }

        _concludingMapId = match.GetCurrentMap()?.id;

        // Move the map off Live immediately so it reflects WaitingForTV during the
        // tv_delay window (HandleEndOfMap may be deferred by use_playcast). This is
        // deduped in UpdateMapStatus, so HandleEndOfMap re-setting it is a no-op.
        match.UpdateMapStatus(eMapStatus.WaitingForTV, winningLineupId);

        if (matchData.options.use_playcast)
        {
            _logger.LogInformation(
                "OnGameEnd: use_playcast enabled, deferring HandleEndOfMap by {TvDelay}s",
                matchData.options.tv_delay
            );

            match.StartPlaycastWindowHeartbeat(matchData.options.tv_delay);

            TimerUtility.AddTimer(
                matchData.options.tv_delay,
                () =>
                {
                    _logger.LogInformation(
                        "OnGameEnd: playcast tv_delay elapsed, running HandleEndOfMap"
                    );
                    match.StopPlaycastWindowHeartbeat();
                    HandleEndOfMap(winningLineupId, surrendered, endedByApi: endedByApi);
                }
            );

            return;
        }

        HandleEndOfMap(winningLineupId, surrendered, endedByApi: endedByApi);
    }

    private Guid? OfflineMapWinner(MatchManager match, MatchData matchData)
    {
        if (match.isSurrendered())
        {
            return _surrenderSystem.GetWinningLineupId();
        }

        (int lineup1Score, int lineup2Score, _, _, _) = _matchEvents.GetRoundInformation();

        return OfflineMatchState.MapWinner(matchData, lineup1Score, lineup2Score);
    }

    // A map load forgets the status while this process is still timing the wait,
    // which then reads the same as a server that only just started.
    private Guid? _concludingMapId;

    private void FinishMapLeftWaitingForTV()
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        MatchMap? currentMap = match?.GetCurrentMap();
        if (
            match == null
            || currentMap == null
            || match.GetCurrentMapStatus() != eMapStatus.WaitingForTV
            || _concludingMapId == currentMap.id
        )
        {
            return;
        }

        _logger.LogInformation(
            "Map {MapId} was left waiting for TV by a server that is gone, finishing it",
            currentMap.id
        );

        _concludingMapId = currentMap.id;
        match.gameEnded = true;

        HandleEndOfMap(null, false, 0);
    }

    private void HandleEndOfMap(
        Guid? winningLineupId,
        bool surrenderSent,
        int? recordingDelayOverride = null,
        bool endedByApi = false
    )
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        if (match == null)
        {
            return;
        }

        MatchData? matchData = match.GetMatchData();
        MatchMap? currentMap = match.GetCurrentMap();
        if (matchData == null || currentMap == null)
        {
            return;
        }

        bool usePlaycast = matchData.options.use_playcast;
        int tvDelay = matchData.options.tv_delay;
        int recordingDelay = recordingDelayOverride ?? (usePlaycast ? 5 : tvDelay);
        Guid expectedMatchId = matchData.id;
        bool wasSurrendered = surrenderSent || match.isSurrendered();
        bool onGameNode = _environmentService.isOnGameServerNode();

        AnnounceMapConclusion(matchData, currentMap, winningLineupId, endedByApi);

        _logger.LogInformation(
            "End of map: match={MatchId} map={MapId} onGameNode={OnGameNode} usePlaycast={UsePlaycast} tvDelay={TvDelay} recordingDelay={RecordingDelay} surrendered={Surrendered}",
            matchData.id,
            currentMap.id,
            onGameNode,
            usePlaycast,
            tvDelay,
            recordingDelay,
            wasSurrendered
        );

        match.UpdateMapStatus(eMapStatus.WaitingForTV, winningLineupId);

        _logger.LogInformation(
            "WaitingForTV for {RecordingDelay}s then {NextAction}",
            recordingDelay,
            onGameNode ? "Finished (game node, no upload)" : "stop + 15s flush + upload"
        );

        TimerUtility.AddTimer(
            recordingDelay,
            () =>
            {
                if (_matchService.GetCurrentMatch()?.GetMatchData()?.id != expectedMatchId)
                {
                    _logger.LogWarning(
                        "Skipping demo stop: current match is no longer {MatchId} after recording window",
                        expectedMatchId
                    );
                    return;
                }

                _logger.LogInformation("recording window elapsed, stopping demo recording");
                _gameDemos.Stop();

                MatchManager current = _matchService.GetCurrentMatch()!;
                bool isSurrendered = wasSurrendered || current.isSurrendered();

                if (onGameNode)
                {
                    _logger.LogInformation(
                        "Game node: skipping upload, marking Finished (match {MatchId})",
                        expectedMatchId
                    );

                    if (isSurrendered)
                    {
                        SendSurrender(surrenderSent);
                    }
                    else
                    {
                        current.UpdateMapStatus(eMapStatus.Finished, winningLineupId);
                    }

                    if (_environmentService.IsOfflineMode())
                    {
                        HandleOfflineMapProgression(current, matchData, currentMap);
                    }
                    else
                    {
                        current.delayChangeMap(5);
                    }
                    return;
                }

                current.UpdateMapStatus(eMapStatus.UploadingDemo, winningLineupId);

                _logger.LogInformation(
                    "Scheduling demo upload in 15s (match={MatchId} map={MapId})",
                    expectedMatchId,
                    currentMap.id
                );

                TimerUtility.AddTimer(
                    15.0f,
                    async () =>
                    {
                        if (_matchService.GetCurrentMatch()?.GetMatchData()?.id != expectedMatchId)
                        {
                            _logger.LogWarning(
                                "Skipping demo upload: current match is no longer {MatchId} after pre-upload delay",
                                expectedMatchId
                            );
                            return;
                        }

                        _logger.LogInformation(
                            "Starting demo upload (match={MatchId} map={MapId})",
                            expectedMatchId,
                            currentMap.id
                        );

                        try
                        {
                            await _gameDemos.UploadDemos();
                            _logger.LogInformation(
                                "Demo upload finished (match={MatchId})",
                                expectedMatchId
                            );
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(
                                ex,
                                "UploadDemos failed after map end for match {MatchId}",
                                expectedMatchId
                            );
                        }

                        Server.NextFrame(() =>
                        {
                            if (
                                _matchService.GetCurrentMatch()?.GetMatchData()?.id
                                != expectedMatchId
                            )
                            {
                                _logger.LogWarning(
                                    "Skipping end-of-map transition: current match is not {MatchId} after demo upload",
                                    expectedMatchId
                                );
                                return;
                            }

                            MatchManager next = _matchService.GetCurrentMatch()!;
                            bool isSurrenderedNow = wasSurrendered || next.isSurrendered();

                            _logger.LogInformation(
                                "Demo upload done — finishing map and switching (match={MatchId})",
                                expectedMatchId
                            );

                            if (isSurrenderedNow)
                            {
                                SendSurrender(surrenderSent);
                            }
                            else
                            {
                                next.UpdateMapStatus(eMapStatus.Finished, winningLineupId);
                            }

                            next.delayChangeMap(5);
                        });
                    }
                );
            }
        );
    }

    // Tells the server what happens next once a map wraps. Without it the round
    // just ends and players are left guessing whether to stay connected.
    //
    // Keyed on whether another map is queued -- the same check the map
    // progression itself uses -- rather than on who won, which the game-server
    // does not track per map.
    //
    // Deliberately no time estimate: how long the demo takes depends on
    // tv_delay and transfer speed, so a number here would be a guess that reads
    // as a promise.
    private void AnnounceMapConclusion(
        MatchData matchData,
        MatchMap currentMap,
        Guid? winningLineupId,
        bool endedByApi
    )
    {
        try
        {
            if (_environmentService.IsOfflineMode())
            {
                bool nextMap = OfflineMatchState.NextMap(matchData, currentMap) != null;

                _gameServer.MessageEach(
                    HudDestination.Chat,
                    viewer =>
                        nextMap
                            ? _gameServer.Localize(viewer, "match.map_over_next_map")
                            : _gameServer.Localize(viewer, "match.offline_over")
                );
                return;
            }

            bool hasNextMap = matchData
                .match_maps.Where(m => m.order == currentMap.order + 1)
                .Any();

            // match_maps holds every vetoed map, including ones a decided
            // series will never play -- a 2-0 best of three still has a third
            // slot sitting there. Count the wins instead, including this map's,
            // which is not on matchData yet at this point.
            int mapsToWin = (matchData.options.best_of / 2) + 1;

            int lineup1Wins = matchData.match_maps.Count(m =>
                m.winning_lineup_id == matchData.lineup_1_id
            );
            int lineup2Wins = matchData.match_maps.Count(m =>
                m.winning_lineup_id == matchData.lineup_2_id
            );

            if (winningLineupId == matchData.lineup_1_id)
            {
                lineup1Wins++;
            }
            else if (winningLineupId == matchData.lineup_2_id)
            {
                lineup2Wins++;
            }

            bool seriesDecided =
                endedByApi || lineup1Wins >= mapsToWin || lineup2Wins >= mapsToWin;

            _gameServer.MessageEach(
                HudDestination.Chat,
                viewer =>
                    hasNextMap && !seriesDecided
                        ? _gameServer.Localize(viewer, "match.map_over_next_map")
                        : _gameServer.Localize(viewer, "match.map_over_series_done")
            );
        }
        catch (Exception error)
        {
            // Never let a chat message interfere with ending the map.
            _logger.LogWarning(error, "failed to announce map conclusion");
        }
    }

    private void HandleOfflineMapProgression(
        MatchManager match,
        MatchData matchData,
        MatchMap currentMap
    )
    {
        _logger.LogInformation(
            $"Handling offline map progression for map {currentMap.map.name} (order: {currentMap.order})"
        );

        match.UpdateMapStatus(eMapStatus.Finished);

        MatchMap? nextMap = OfflineMatchState.Advance(matchData, currentMap);

        _matchService.SaveOfflineProgress();

        if (nextMap == null)
        {
            OfflineMatchResult? result = OfflineMatchState.Result(matchData);

            _logger.LogInformation(
                $"Offline match {matchData.id} is over: {result?.Status} winner={result?.WinningLineupId?.ToString() ?? "none"}"
            );

            match.AnnounceOfflineMatchOver();
            return;
        }

        _logger.LogInformation(
            $"Advancing to next map: {nextMap.map.name} (order: {nextMap.order})"
        );

        match.ChangeMap(nextMap.map);
    }

    private void SendSurrender(bool published)
    {
        MatchManager? match = _matchService.GetCurrentMatch();
        if (match == null)
        {
            return;
        }

        if (!published)
        {
            PublishSurrender();
        }

        match.UpdateMapStatus(eMapStatus.Finished, _surrenderSystem.GetWinningLineupId());
    }

    private void PublishSurrender()
    {
        Guid? winningLineupId = _surrenderSystem.GetWinningLineupId();
        if (winningLineupId == null)
        {
            return;
        }

        _matchEvents.PublishGameEvent(
            "surrender",
            new Dictionary<string, object>
            {
                { "time", DateTime.Now },
                { "winning_lineup_id", winningLineupId },
            }
        );
    }
}
