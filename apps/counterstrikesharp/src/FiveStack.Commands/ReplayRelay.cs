using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Commands;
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

        _matchService.GetCurrentMatch()?.SetReplayRelay(enabled.Value);
    }
}
