using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using FiveStack.Enums;
using FiveStack.Utilities;
using Microsoft.Extensions.Logging;

namespace FiveStack;

public partial class FiveStackPlugin
{
    public void ListenForMapChange()
    {
        RegisterListener<Listeners.OnMapStart>(
            async (mapName) =>
            {
                LockReplayRelay();
                _matchService.MapLoaded();
                _gameBackupRounds.EndStaffRestore();

                _logger.LogInformation("map changed: precaching models");

                Server.PrecacheModel(ModelPathCtmSas);
                Server.PrecacheModel(ModelPathTmPhoenix);

                _matchService.GetCurrentMatch()?.EndPhase();
                _cameraSystem.NewMap();

                // code smell: we have to wait till server exec's default cfgs
                await Task.Delay(1000 * 5);
                HibernationUtility.NextFrame(() =>
                {
                    MatchManager? match = _matchService.GetCurrentMatch();
                    match?.SyncActiveMapAfterMapStart();
                    match?.Reset();
                    _matchEvents.ClearPendingRoundResult();
                    _matchService.GetMatchFromApi();
                });
            }
        );
    }
}
