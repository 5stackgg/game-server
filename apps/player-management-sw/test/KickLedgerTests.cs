using FiveStack.Enums;
using FiveStack.Utilities;
using Xunit;

public class KickLedgerTests
{
    private const ulong Player = 76561198000000001;

    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(4);

    [Fact]
    public void ABanIsKickedBeforeTheAccessList()
    {
        Assert.Equal(
            eEnforceStep.KickBanned,
            KickLedger.Step(false, eSanctionChange.Banned, true, false)
        );
        Assert.Equal(
            eEnforceStep.KickBanned,
            KickLedger.Step(false, eSanctionChange.Banned | eSanctionChange.Muted, false, false)
        );
    }

    [Fact]
    public void ABannedRejoinTheDoorLetThroughIsKickedWithoutWaitingForThePanel()
    {
        Assert.Equal(
            eEnforceStep.KickBanned,
            KickLedger.Step(true, eSanctionChange.None, false, true)
        );
        Assert.Equal(
            eEnforceStep.KickBanned,
            KickLedger.Step(true, eSanctionChange.None, true, true)
        );
    }

    [Fact]
    public void ARefusedPlayerIsDealtWithEvenWhileTheSanctionsAnswerIsOut()
    {
        Assert.Equal(eEnforceStep.Refuse, KickLedger.Step(true, eSanctionChange.None, true, false));
        Assert.Equal(eEnforceStep.Refuse, KickLedger.Step(false, eSanctionChange.Muted, true, false));
        Assert.Equal(eEnforceStep.Await, KickLedger.Step(true, eSanctionChange.None, false, false));
        Assert.Equal(eEnforceStep.Apply, KickLedger.Step(false, eSanctionChange.Muted, false, false));
    }

    [Fact]
    public void ARefusedPlayerIsWarnedHeldAndThenKickedOnce()
    {
        KickLedger kicks = new();

        Assert.Equal(eAccessRefusal.Warn, kicks.Refused(Player, Now, Wait));
        Assert.Equal(eAccessRefusal.Hold, kicks.Refused(Player, Now.AddSeconds(3), Wait));
        Assert.Equal(eAccessRefusal.Kick, kicks.Refused(Player, Now.AddSeconds(4), Wait));
        Assert.Equal(eAccessRefusal.Done, kicks.Refused(Player, Now.AddSeconds(5), Wait));
        Assert.False(kicks.Kick(Player));
    }

    [Fact]
    public void ADenialThatClearsDuringTheWaitLeavesALaterBanToKick()
    {
        KickLedger kicks = new();

        Assert.Equal(eAccessRefusal.Warn, kicks.Refused(Player, Now, Wait));
        kicks.NotRefused(Player);

        Assert.True(kicks.Kick(Player));
    }

    [Fact]
    public void ADenialThatClearsDuringTheWaitLeavesANewerOneToKick()
    {
        KickLedger kicks = new();

        kicks.Refused(Player, Now, Wait);
        kicks.NotRefused(Player);

        Assert.Equal(eAccessRefusal.Warn, kicks.Refused(Player, Now.AddMinutes(1), Wait));
        Assert.Equal(
            eAccessRefusal.Kick,
            kicks.Refused(Player, Now.AddMinutes(1).AddSeconds(4), Wait)
        );
    }

    [Fact]
    public void ABanDuringTheWaitIsKickedAtOnce()
    {
        KickLedger kicks = new();

        kicks.Refused(Player, Now, Wait);

        Assert.True(kicks.Kick(Player));
        Assert.Equal(eAccessRefusal.Done, kicks.Refused(Player, Now.AddSeconds(4), Wait));
    }

    [Fact]
    public void APlayerWhoLeftCanBeKickedOnTheirNextVisit()
    {
        KickLedger kicks = new();

        Assert.True(kicks.Kick(Player));
        kicks.KeepOnly([]);
        Assert.True(kicks.Kick(Player));

        kicks.Left(Player, false);
        Assert.Equal(eAccessRefusal.Warn, kicks.Refused(Player, Now, Wait));
        kicks.KeepOnly([]);
        Assert.Equal(eAccessRefusal.Warn, kicks.Refused(Player, Now, Wait));
    }

    [Fact]
    public void ASessionLeavingWhileAnotherWithItsIdIsInKeepsItsKick()
    {
        KickLedger kicks = new();

        kicks.Refused(Player, Now, Wait);
        kicks.Left(Player, true);
        Assert.Equal(eAccessRefusal.Hold, kicks.Refused(Player, Now.AddSeconds(1), Wait));

        Assert.True(kicks.Kick(Player));
        kicks.Left(Player, true);
        Assert.False(kicks.Kick(Player));
    }
}
