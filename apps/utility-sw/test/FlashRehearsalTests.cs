using FiveStack.Utilities;
using Xunit;

public class FlashRehearsalTests
{
    // Bots join at once, stand up a few ticks into a round, and the flash
    // bursts a second and a half after it is thrown unless a round takes it.
    private static (List<eRehearsalAct> acts, int ticks, FlashRehearsal rehearsal) Run(params int[] roundsAt)
    {
        var rehearsal = new FlashRehearsal(12);
        var acts = new List<eRehearsalAct>();
        int thrown = -1;
        int tick = 0;

        for (; tick < 64 * 20 && !rehearsal.Over; tick++)
        {
            if (roundsAt.Contains(tick))
            {
                rehearsal.RoundStarted();
                thrown = -1;
            }

            if (thrown >= 0 && tick - thrown == 96)
            {
                rehearsal.Burst();
            }

            eRehearsalAct act = rehearsal.Next(tick < 8 ? 0 : 12);

            if (act == eRehearsalAct.Throw)
            {
                thrown = tick;
            }

            if (act != eRehearsalAct.Wait)
            {
                acts.Add(act);
            }
        }

        return (acts, tick, rehearsal);
    }

    [Fact]
    public void TheBotsArePlacedThrownAtAndRead()
    {
        (List<eRehearsalAct> acts, int ticks, _) = Run();

        Assert.Equal(new[] { eRehearsalAct.Place, eRehearsalAct.Throw, eRehearsalAct.Read }, acts);
        Assert.InRange(ticks, 0, 64 * 3);
    }

    // The first film: bots in at 64.03, everybody back to spawn at 64.33.
    [Theory]
    [InlineData(4)]
    [InlineData(19)]
    [InlineData(60)]
    [InlineData(135)]
    public void ARoundStartingUnderThemOnlyMeansDoingItAgain(int roundAt)
    {
        (List<eRehearsalAct> acts, int ticks, FlashRehearsal rehearsal) = Run(roundAt);

        Assert.Equal(eRehearsalStep.Ready, rehearsal.Step);
        Assert.Equal(
            new[] { eRehearsalAct.Place, eRehearsalAct.Throw, eRehearsalAct.Read },
            acts.TakeLast(3)
        );
        Assert.InRange(ticks, 0, RenderDirectorUtility.Ticks(FlashRehearsal.MostSeconds));
    }

    [Fact]
    public void NobodyIsPlacedWhileARoundIsStillPuttingThemDown()
    {
        var rehearsal = new FlashRehearsal(12);
        rehearsal.RoundStarted();

        for (int tick = 0; tick < FlashRehearsal.RoundTicks; tick++)
        {
            Assert.Equal(eRehearsalAct.Wait, rehearsal.Next(12));
        }

        Assert.Equal(eRehearsalAct.Place, rehearsal.Next(12));
    }

    [Fact]
    public void RoundsThatNeverStopEndInAFilmWithoutBots()
    {
        (List<eRehearsalAct> acts, int ticks, FlashRehearsal rehearsal) = Run(
            Enumerable.Range(0, 60).Select(i => i * 40).ToArray()
        );

        Assert.Equal(eRehearsalAct.GiveUp, acts[^1]);
        Assert.Equal(eRehearsalStep.GaveUp, rehearsal.Step);
        Assert.InRange(ticks, 0, RenderDirectorUtility.Ticks(FlashRehearsal.MostSeconds));
    }

    [Fact]
    public void TheQuotaFollowsTheBotsOnceTheExtrasAreKicked()
    {
        var rehearsal = new FlashRehearsal(12);

        while (rehearsal.Step != eRehearsalStep.Flying)
        {
            Assert.Equal(12, rehearsal.Quota(3));
            rehearsal.Next(12);
        }

        rehearsal.Burst();

        while (!rehearsal.Over)
        {
            Assert.Equal(12, rehearsal.Quota(12));
            rehearsal.Next(12);
        }

        Assert.Equal(15, rehearsal.Quota(15));
        Assert.Equal(7, rehearsal.Quota(7));
    }

    [Theory]
    [InlineData("weapon_smokegrenade", "Flash", false)]
    [InlineData("weapon_flashbang", "Flash", true)]
    [InlineData("weapon_incgrenade", "Molotov", true)]
    [InlineData("weapon_molotov", "Molotov", true)]
    [InlineData("weapon_knife", "Flash", false)]
    [InlineData(null, "Flash", false)]
    public void OnlyTheLineupsOwnGrenadeIsInHand(string? weapon, string utility, bool holds)
    {
        Assert.Equal(holds, RenderDirectorUtility.Holds(weapon, utility));
    }
}
