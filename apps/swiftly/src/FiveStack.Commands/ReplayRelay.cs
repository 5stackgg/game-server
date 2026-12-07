using FiveStack.Utilities;
using SwiftlyS2.Shared.Commands;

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

        bool? enabled = ReplayRelay.Toggle(context.Args.Length > 0 ? context.Args[0] : null);

        if (enabled == null)
        {
            context.Reply($"Usage: {ReplayRelay.Command} <0|1>");
            return;
        }

        _matchService.GetCurrentMatch()?.SetReplayRelay(enabled.Value);
    }
}
