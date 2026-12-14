using FiveStack.Utilities;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.StringTable;

namespace FiveStack;

public partial class FiveStackPlugin
{
    public async void OnMapLoad(IOnMapLoadEvent @event)
    {
        LockReplayRelay();
        _ = _gameDemos.MapLoaded();
        _voiceCapture.Refresh();
        _matchService.MapLoaded();
        _gameBackupRounds.EndStaffRestore();

        FiveStack.Utilities.MatchUtility.InvalidateCache();

        _logger.LogInformation("map changed: precaching models");

        _matchService.GetCurrentMatch()?.EndPhase();
        _cameraSystem.NewMap();

        await Task.Delay(1000 * 5);
        FiveStack.Utilities.HibernationUtility.NextTick(() =>
        {
            MatchManager? match = _matchService.GetCurrentMatch();
            match?.SyncActiveMapAfterMapStart();
            match?.Reset();
            _matchEvents.ClearPendingRoundResult();
            _matchService.GetMatchFromApi();
            PublishServerWebsite();
        });
    }

    private void PublishServerWebsite()
    {
        IStringTable? infoPanel = Core.StringTable.FindTable("InfoPanel");
        if (infoPanel == null)
        {
            _logger.LogWarning(
                "InfoPanel string table not found, the scoreboard has no website button"
            );
            return;
        }

        infoPanel.SetOrAddStringUserData(
            "motd",
            StringTableUserData.FromString(
                BrandUtility.Website(_environmentService.GetWebUrl(), _environmentService.GetApiUrl())
            )
        );
    }
}
