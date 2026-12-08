using System.Runtime.CompilerServices;
using FiveStack.Utilities;
using Xunit;

// CS2 carries the fraction of a hit's damage to the next one, so a hit can take
// one more health than player_hurt's dmg_health says. Seen in our test demo:
// 77 -> 53 reported as 23, and DEAFCS's 71 -> 54 reported as 16.
public class DamageTakenTests
{
    [Theory]
    [InlineData(23, 77, 53, 24)]
    [InlineData(16, 71, 54, 17)]
    [InlineData(23, 24, 0, 24)]
    public void AHitIsCreditedWithTheCarriedPoint(int reported, int before, int after, int taken)
    {
        Assert.Equal(taken, DamageUtility.HealthTaken(reported, before, after));
    }

    [Theory]
    [InlineData(27, 100, 73, 27)]
    [InlineData(120, 30, 0, 30)]
    [InlineData(30, 30, 0, 30)]
    public void AHitTakesWhatItReportsUpToWhatWasLeft(int reported, int before, int after, int taken)
    {
        Assert.Equal(taken, DamageUtility.HealthTaken(reported, before, after));
    }

    // The health tracked since the victim's last hit can be wrong. It only ever
    // decides the carried point: a hit is never zeroed, nor given more.
    [Theory]
    [InlineData(27, 20, 73, 20)]
    [InlineData(20, 100, 60, 20)]
    [InlineData(20, 100, 50, 20)]
    public void AWrongTrackedHealthNeverZeroesAHitOrAddsMoreThanThePoint(
        int reported,
        int before,
        int after,
        int taken
    )
    {
        Assert.Equal(taken, DamageUtility.HealthTaken(reported, before, after));
    }

    private static string AppsDir([CallerFilePath] string testFile = "")
    {
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFile)!, "..", ".."));
    }

    [Theory]
    [InlineData("swiftly")]
    [InlineData("counterstrikesharp")]
    public void TheDamageEventSendsTheHealthTaken(string app)
    {
        string source = File.ReadAllText(
            Path.Combine(AppsDir(), app, "src", "FiveStack.Events", "PlayerDamage.cs")
        );

        Assert.Contains(
            "damageDealt = DamageUtility.HealthTaken(@event.DmgHealth, priorHealth, @event.Health);",
            source
        );
        Assert.Contains("{ \"damage\", damageDealt },", source);
    }
}
