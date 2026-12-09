using FiveStack.Utilities;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared.Commands;
using SwiftlyS2.Shared.Convars;

namespace FiveStack;

public partial class FiveStackPlugin
{
    // The api prefixes match commands by runtime, so both names reach it.
    [Command(ReplayRelay.Command, registerRaw: true, permission: "")]
    [CommandAlias("sw_replay_relay", registerRaw: true)]
    public void OnReplayRelay(ICommandContext context)
    {
        if (context.IsSentByPlayer)
        {
            return;
        }

        string arg = context.Args.Length > 0 ? context.Args[0] : "";
        bool? enabled = ReplayRelay.Toggle(arg);

        if (enabled == null)
        {
            _logger.LogWarning($"{ReplayRelay.Command} takes 0 or 1, not '{arg}'");
            return;
        }

        bool on = enabled.Value;

        // Output written while rcon runs a command goes back to the rcon caller, not the server log.
        HibernationUtility.NextTick(() =>
        {
            MatchManager? match = _matchService.GetCurrentMatch();

            if (match != null)
            {
                match.SetReplayRelay(on);
                return;
            }

            _logger.LogWarning(
                $"Replay relay off: {ReplayRelay.Command} {arg.Trim()} came with no match on this server"
            );
            LockReplayRelay();
        });
    }

    private void LockReplayRelay()
    {
        ReplayRelayPlan plan = ReplayRelay.Plan(
            false,
            null,
            name => _core.ConVar.FindAsString(name) != null
        );

        IConVar? password = plan.Lock ? _core.ConVar.FindAsString(ReplayRelay.Password) : null;

        if (password != null)
        {
            password.ValueAsString = ReplayRelay.NewPassword(
                _matchService.GetCurrentMatch()?.GetMatchData()?.password
            );
        }

        if (plan.Stop)
        {
            _gameServer.SendCommands([ReplayRelay.StopCommand]);
        }
    }
}
