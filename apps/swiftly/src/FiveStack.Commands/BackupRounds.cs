using FiveStack.Utilities;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared.Commands;

namespace FiveStack;

public partial class FiveStackPlugin
{
    [Command("restore_round", registerRaw: true, permission: "")]
    public void OnResetRound(ICommandContext context)
    {
        if (context.IsSentByPlayer)
        {
            return;
        }

        string _round = context.Args.Length > 0 ? context.Args[0] : "";

        if (string.IsNullOrWhiteSpace(_round))
        {
            _logger.LogWarning("Invalid round number provided");
            return;
        }

        if (!int.TryParse(_round, out int round))
        {
            _logger.LogWarning($"Failed to parse round number: {_round}");
            return;
        }

        bool staff = StaffRestoreGrant.IsStaff(context.Args.Length > 1 ? context.Args[1] : null);

        string? refusal = _gameBackupRounds.RestoreRefusal(round, staff)?.English;
        if (refusal != null)
        {
            _logger.LogWarning($"Restore round {round} refused: {refusal}");
            context.Reply($"{RoundRestoreGateUtility.RefusedPrefix} {refusal}");
            return;
        }

        if (staff)
        {
            _gameBackupRounds.GrantStaffRestore(round);
        }

        _gameBackupRounds.SendRestoreRoundToBackend(round);
    }

    [Command("api_restore_round", registerRaw: true, permission: "")]
    public void OnApiResetRound(ICommandContext context)
    {
        if (context.IsSentByPlayer)
        {
            return;
        }

        string _round = context.Args.Length > 0 ? context.Args[0] : "";
        _logger.LogInformation($"API Restoring Round {_round}");

        if (string.IsNullOrWhiteSpace(_round))
        {
            _logger.LogWarning("Invalid round number provided");
            return;
        }

        if (!int.TryParse(_round, out int round))
        {
            _logger.LogWarning($"Failed to parse round number: {_round}");
            return;
        }

        _gameBackupRounds.RestoreRound(round);
    }

    [Command("reset", registerRaw: false, permission: "")]
    public void OnRestoreRound(ICommandContext context)
    {
        if (_gameBackupRounds.IsResettingRound())
        {
            _logger.LogWarning("Already restoring round, skipping");
            return;
        }

        string _round = context.Args.Length > 0 ? context.Args[0] : "";
        int? backup = RoundRestoreGateUtility.ResetBackup(_round);

        if (backup == null)
        {
            _logger.LogWarning($"Invalid round number provided: {_round}");
            context.Reply(
                _gameServer.LocalizerFor(context.Sender)[
                    "help.restore_round",
                    CommandUtility.PublicChatTrigger
                ]
            );
            return;
        }

        _gameBackupRounds.RequestRestoreBackupRound(backup.Value, context.Sender);
    }

    [Command("stop", registerRaw: false, permission: "")]
    public void OnStopRound(ICommandContext context)
    {
        _gameBackupRounds.RequestRestoreBackupRound(
            RoundRestoreGateUtility.StopRound(
                _gameServer.GetTotalRoundsPlayed(),
                _gameServer.IsRoundOver()
            ),
            context.Sender
        );
    }
}
