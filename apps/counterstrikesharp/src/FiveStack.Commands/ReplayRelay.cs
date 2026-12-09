using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using FiveStack.Utilities;
using Microsoft.Extensions.Logging;

namespace FiveStack;

public partial class FiveStackPlugin
{
    [ConsoleCommand(ReplayRelay.Command, "Starts or stops the undelayed broadcast for the replay camera")]
    [CommandHelper(whoCanExecute: CommandUsage.SERVER_ONLY)]
    public void OnReplayRelay(CCSPlayerController? player, CommandInfo command)
    {
        string arg = command.ArgByIndex(1) ?? "";
        bool? enabled = ReplayRelay.Toggle(arg);

        if (enabled == null)
        {
            _logger.LogWarning($"{ReplayRelay.Command} takes 0 or 1, not '{arg}'");
            return;
        }

        bool on = enabled.Value;

        // Output written while rcon runs a command goes back to the rcon caller, not the server log.
        HibernationUtility.NextFrame(() =>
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
        ReplayRelayPlan plan = ReplayRelay.Plan(false, null, name => ConVar.Find(name) != null);

        if (plan.Lock)
        {
            ConVar
                .Find(ReplayRelay.Password)
                ?.SetValue(
                    ReplayRelay.NewPassword(_matchService.GetCurrentMatch()?.GetMatchData()?.password)
                );
        }

        if (plan.Stop)
        {
            _gameServer.SendCommands([ReplayRelay.StopCommand]);
        }
    }
}
