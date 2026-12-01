using FiveStack.Entities.PlayerManagement;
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
    public void ASessionLeavingWhileAnotherWithItsIdIsInKeepsTheRefusalButNotTheKick()
    {
        KickLedger kicks = new();

        kicks.Refused(Player, Now, Wait);
        kicks.Left(Player, true);
        Assert.Equal(eAccessRefusal.Hold, kicks.Refused(Player, Now.AddSeconds(1), Wait));

        Assert.True(kicks.Kick(Player));
        kicks.Left(Player, true);
        Assert.True(kicks.Kick(Player));
    }

    // A crashed session still counts as connected when its player is back, so
    // a ban lands on two sessions with one id, and kicks the first it reaches.
    [Fact]
    public void ABanKicksTheSessionStillInOnceTheKickedOneLeaves()
    {
        KickLedger kicks = new();
        BannedRejoinGate rejoin = new();
        SanctionState banned = new(
            new PlayerSanction { steam_id = Player.ToString(), type = "ban" },
            null,
            null
        );

        Assert.Equal(
            eEnforceStep.KickBanned,
            KickLedger.Step(false, eSanctionChange.Banned, false, rejoin.Holds(Player, banned))
        );
        Assert.True(kicks.Kick(Player));
        rejoin.Kicked(Player);

        Assert.Equal(
            eEnforceStep.KickBanned,
            KickLedger.Step(false, eSanctionChange.None, false, rejoin.Holds(Player, banned))
        );
        Assert.False(kicks.Kick(Player));

        kicks.Left(Player, true);
        kicks.KeepOnly([Player]);

        Assert.Equal(
            eEnforceStep.KickBanned,
            KickLedger.Step(false, eSanctionChange.None, false, rejoin.Holds(Player, banned))
        );
        Assert.True(kicks.Kick(Player));
    }

    [Fact]
    public void ADenialKicksTheSessionStillInOnceTheKickedOneLeaves()
    {
        KickLedger kicks = new();

        kicks.Refused(Player, Now, Wait);
        Assert.Equal(eAccessRefusal.Kick, kicks.Refused(Player, Now.AddSeconds(4), Wait));
        Assert.Equal(eAccessRefusal.Done, kicks.Refused(Player, Now.AddSeconds(4), Wait));

        kicks.Left(Player, true);
        kicks.KeepOnly([Player]);

        Assert.Equal(eAccessRefusal.Warn, kicks.Refused(Player, Now.AddSeconds(5), Wait));
        Assert.Equal(eAccessRefusal.Kick, kicks.Refused(Player, Now.AddSeconds(9), Wait));
    }
}
