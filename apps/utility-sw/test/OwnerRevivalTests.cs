using FiveStack.Utilities;
using Xunit;

public class OwnerRevivalTests
{
    private static List<eOwnerRevival> Run(OwnerRevival revival, int from, int ticks)
    {
        return Enumerable.Range(from, ticks).Select(revival.Next).ToList();
    }

    [Fact]
    public void Gives_up_on_a_bot_that_never_stands_up()
    {
        List<eOwnerRevival> answers = Run(
            new OwnerRevival(),
            1000,
            OwnerRevival.EveryTicks * OwnerRevival.Tries + 1
        );

        Assert.Equal(OwnerRevival.Tries, answers.Count(answer => answer == eOwnerRevival.Respawn));
        Assert.Equal(eOwnerRevival.GiveUp, answers[^1]);
        Assert.DoesNotContain(eOwnerRevival.GiveUp, answers.SkipLast(1));
    }

    [Fact]
    public void Starts_over_once_the_bot_is_alive()
    {
        OwnerRevival revival = new OwnerRevival();
        Run(revival, 0, OwnerRevival.EveryTicks * OwnerRevival.Tries);

        revival.Alive();

        Assert.Equal(
            eOwnerRevival.Respawn,
            revival.Next(OwnerRevival.EveryTicks * OwnerRevival.Tries)
        );
    }
}
