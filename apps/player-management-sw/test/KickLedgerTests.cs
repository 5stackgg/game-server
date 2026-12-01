using FiveStack.Enums;
using FiveStack.Utilities;
using Xunit;

public class KickLedgerTests
{
    private const ulong Player = 76561198000000001;

    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(4);

    // A banned player who is also off the list was told about the list, and
    // the ban's kick never armed the refusal of their rejoin.
    [Fact]
    public void ABanIsKickedBeforeTheAccessList()
    {
        Assert.Equal(
            eEnforceStep.KickBanned,
            KickLedger.Step(false, eSanctionChange.Banned, true)
        );
        Assert.Equal(
            eEnforceStep.KickBanned,
            KickLedger.Step(false, eSanctionChange.Banned | eSanctionChange.Muted, false)
        );
    }

    [Fact]
    public void ARefusedPlayerIsDealtWithEvenWhileTheSanctionsAnswerIsOut()
    {
        Assert.Equal(eEnforceStep.Refuse, KickLedger.Step(true, eSanctionChange.None, true));
        Assert.Equal(eEnforceStep.Refuse, KickLedger.Step(false, eSanctionChange.Muted, true));
        Assert.Equal(eEnforceStep.Await, KickLedger.Step(true, eSanctionChange.None, false));
        Assert.Equal(eEnforceStep.Apply, KickLedger.Step(false, eSanctionChange.Muted, false));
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

    // Marking a refused player kicked before the kick left them unkickable for
    // the rest of the visit once their denial cleared during the wait.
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

        kicks.Left(Player);
        Assert.Equal(eAccessRefusal.Warn, kicks.Refused(Player, Now, Wait));
        kicks.KeepOnly([]);
        Assert.Equal(eAccessRefusal.Warn, kicks.Refused(Player, Now, Wait));
    }
}
