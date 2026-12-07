using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Commands;
using FiveStack.Utilities;

namespace FiveStack;

public partial class FiveStackPlugin
{
    [ConsoleCommand(ReplayRelay.Command, "Starts or stops the undelayed broadcast for the replay camera")]
    [CommandHelper(whoCanExecute: CommandUsage.SERVER_ONLY)]
    public void OnReplayRelay(CCSPlayerController? player, CommandInfo command)
    {
        bool? enabled = ReplayRelay.Toggle(command.ArgByIndex(1));

        if (enabled == null)
        {
            command.ReplyToCommand($"Usage: {ReplayRelay.Command} <0|1>");
            return;
        }

        _matchService.GetCurrentMatch()?.SetReplayRelay(enabled.Value);
    }
}
