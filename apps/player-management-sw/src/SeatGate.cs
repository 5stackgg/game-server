using FiveStack.Utilities;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.ProtobufDefinitions;
using SwiftlyS2.Shared.SchemaDefinitions;

namespace PlayerManagement;

// Reserved seats. The launch sets -maxplayers to the public seats plus
// the reserved ones and sv_visiblemaxplayers to the public seats; the connect
// gate decides who may take a hidden seat and the tick frees one for them.
public partial class PlayerManagementPlugin
{
    private readonly ReservedSeats _seats = new();

    // Every human holding a seat, connecting ones included: the engine
    // counts them against -maxplayers too.
    private List<SeatClient> SeatClients()
    {
        List<SeatClient> clients = new();

        foreach (IPlayer player in Core.PlayerManager.GetAllPlayers())
        {
            if (player.IsFakeClient)
            {
                continue;
            }

            CCSPlayerController controller = player.Controller;
            bool valid = controller.IsValid;

            if (valid && controller.IsHLTV)
            {
                continue;
            }

            PlayerConnectedState state = valid
                ? controller.Connected
                : PlayerConnectedState.Connecting;

            if (
                state
                is not (
                    PlayerConnectedState.Connected
                    or PlayerConnectedState.Connecting
                    or PlayerConnectedState.Reconnecting
                )
            )
            {
                continue;
            }

            ulong claimed =
                player.UnauthorizedSteamID != 0 ? player.UnauthorizedSteamID : player.SteamID;

            clients.Add(
                new SeatClient(
                    player.PlayerID,
                    claimed.ToString(),
                    player.IsAuthorized ? player.SteamID.ToString() : null,
                    valid && state == PlayerConnectedState.Connected,
                    valid ? controller.TeamNum : 0
                )
            );
        }

        return clients;
    }

    private void SettleSeats()
    {
        ReservedSeatsConfig? seats = _access.Seats();

        ApplyVisibleMaxPlayers(seats);

        List<SeatAction> actions = _seats.Settle(seats, SeatClients(), DateTime.UtcNow);

        foreach (SeatAction action in actions)
        {
            IPlayer? player = Core.PlayerManager.GetPlayer(action.PlayerId);

            if (player == null)
            {
                continue;
            }

            string name = player.Name;

            _logger.LogInformation(
                "reserved seats: {action} {name} ({steamId})",
                action.Action,
                name,
                SteamIdOf(player)
            );

            if (action.Action == eSeatAction.KickVictim)
            {
                player.Kick(
                    LocalizerFor(player)["reserved.seat_freed"],
                    ENetworkDisconnectionReason.NETWORK_DISCONNECT_KICKED
                );

                foreach (IPlayer human in Humans().Where(human => human.PlayerID != action.PlayerId))
                {
                    human.SendChat(LocalizerFor(human)["reserved.seat_freed_chat", name]);
                }

                continue;
            }

            player.Kick(
                LocalizerFor(player)["reserved.full"],
                ENetworkDisconnectionReason.NETWORK_DISCONNECT_KICKED
            );
        }
    }

    // The launch sets it; this keeps a config that runs later from undoing it.
    private void ApplyVisibleMaxPlayers(ReservedSeatsConfig? seats)
    {
        if (seats?.VisibleMaxPlayers is not int visible)
        {
            return;
        }

        try
        {
            var convar = Core.ConVar.Find<int>("sv_visiblemaxplayers");

            if (convar != null && convar.Value != visible)
            {
                convar.Value = visible;
                _logger.LogInformation("sv_visiblemaxplayers set to {visible}", visible);
            }
        }
        catch (Exception error)
        {
            _logger.LogError(error, "unable to set sv_visiblemaxplayers");
        }
    }
}
