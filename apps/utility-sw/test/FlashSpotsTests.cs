using FiveStack.Entities.Practice;
using FiveStack.Utilities;
using Xunit;

public class FlashSpotsTests
{
    private static LineupBot Spot(float x, float y = 0f, float z = 0f)
    {
        return new LineupBot { x = x, y = y, z = z };
    }

    private static FlashSpots.Blinded Blinded(int bot, float x, float y, float seconds)
    {
        return new FlashSpots.Blinded(bot, new Vec3(x, y, 0f), seconds);
    }

    [Fact]
    public void ASpotOnTopOfAnotherIsNotTried()
    {
        List<LineupBot> tried = FlashSpots.Tried(new[] { Spot(0f), Spot(40f), Spot(80f) }, 10);

        Assert.Equal(new[] { 0f, 80f }, tried.Select(spot => spot.x));
    }

    [Fact]
    public void NoMoreAreTriedThanTheServerHasRoomFor()
    {
        LineupBot[] many = Enumerable.Range(0, 30).Select(i => Spot(i * 100f)).ToArray();

        Assert.Equal(3, FlashSpots.Tried(many, 3).Count);
        Assert.Equal(FlashSpots.MostTried, FlashSpots.Tried(many, 63).Count);
        Assert.Empty(FlashSpots.Tried(many, 0));
        Assert.Empty(FlashSpots.Tried(many, -1));
    }

    [Fact]
    public void TheLongestBlindedAreKept()
    {
        float[] seconds = { 0f, 2f, 0.2f, 4.5f, 3f, 1.6f, 2.5f, 1.7f };
        List<FlashSpots.Blinded> kept = FlashSpots.Kept(
            seconds.Select((blind, bot) => Blinded(bot, bot * 100f, 0f, blind))
        );

        Assert.Equal(new[] { 3, 4, 6, 1, 7 }, kept.Select(bot => bot.Bot));
    }

    [Fact]
    public void ABarelyBlindedBotOnlyFillsTheFirstPlaces()
    {
        float[] seconds = { 3f, 0.8f, 0.7f, 0.6f };

        Assert.Equal(3, FlashSpots.Kept(seconds.Select((blind, bot) => Blinded(bot, 0f, 0f, blind))).Count);
        Assert.Empty(FlashSpots.Kept(new[] { Blinded(0, 0f, 0f, 0.3f), Blinded(1, 0f, 0f, 0f) }));
    }

    [Fact]
    public void ALabelReadsTheSameEverywhere()
    {
        Assert.Equal("3.4s", FlashSpots.Label(3.42f));
    }

    // A square 1400 across at height 0, closed in by houses 600 high.
    private static bool InHouse(Vec3 at)
    {
        return (MathF.Abs(at.x) > 700f || MathF.Abs(at.y) > 700f) && at.z < 600f;
    }

    private static Vec3? Hit(Vec3 from, Vec3 to, float half)
    {
        for (int step = 0; step <= 120; step++)
        {
            Vec3 at = RenderDirectorUtility.Lerp(from, to, step / 120f);

            if (InHouse(at) || at.z < 0f)
            {
                return at;
            }
        }

        return null;
    }

    private static float? Floor(Vec3 from)
    {
        if (InHouse(from))
        {
            return null;
        }

        return MathF.Abs(from.x) > 700f || MathF.Abs(from.y) > 700f ? 600f : 0f;
    }

    private static FlashSpots.View? Vantage(Vec3 burst, params FlashSpots.Blinded[] bots)
    {
        return FlashSpots.Vantage(bots, burst, new Vec3(0f, 0f, 0f), Hit, Floor);
    }

    private static bool InPicture(FlashSpots.View view, Vec3 point)
    {
        (float pitch, float yaw) = RenderDirectorUtility.LookAt(view.Eye, view.Look);
        (float toPitch, float toYaw) = RenderDirectorUtility.LookAt(view.Eye, point);

        return MathF.Abs(RenderDirectorUtility.AngleDelta(toYaw, yaw)) <= FlashSpots.HalfAcross + 0.1f
            && MathF.Abs(toPitch - pitch) <= FlashSpots.HalfUp + 0.1f
            && Hit(point, view.Eye, 0f) == null;
    }

    [Fact]
    public void TheCameraShowsEveryBotTheGroundTheyStandOnAndTheBurst()
    {
        FlashSpots.Blinded[] bots =
        {
            Blinded(0, -200f, 100f, 4f),
            Blinded(1, 100f, 200f, 3f),
            Blinded(2, 200f, -150f, 2f),
        };
        var burst = new Vec3(50f, 0f, 350f);

        FlashSpots.View view = Vantage(burst, bots)!.Value;

        Assert.Equal(3, view.Shown);
        Assert.True(view.ShowsBurst);
        Assert.True(InPicture(view, burst));
        Assert.All(bots, bot => Assert.True(InPicture(view, bot.Feet + new Vec3(0f, 0f, 1f))));
        Assert.All(bots, bot => Assert.True(InPicture(view, bot.Feet + new Vec3(0f, 0f, 90f))));
    }

    [Fact]
    public void TheCameraStaysOverAFloorSomebodyPlaysOn()
    {
        FlashSpots.View view = Vantage(new Vec3(0f, 0f, 900f), Blinded(0, 500f, 500f, 4f))!.Value;

        Assert.InRange(view.Eye.x, -700f, 700f);
        Assert.InRange(view.Eye.y, -700f, 700f);
        Assert.InRange(view.Eye.z, 100f, 300f);
    }

    [Fact]
    public void ABurstTooHighForThePictureLeavesTheBotsInIt()
    {
        FlashSpots.Blinded bot = Blinded(0, 0f, 0f, 4f);
        FlashSpots.View view = Vantage(new Vec3(0f, 0f, 2500f), bot)!.Value;

        Assert.False(view.ShowsBurst);
        Assert.True(InPicture(view, bot.Feet + new Vec3(0f, 0f, 1f)));
    }

    [Fact]
    public void WithNobodyToShowThereIsNoView()
    {
        Assert.Null(Vantage(new Vec3(0f, 0f, 300f)));
        Assert.Null(
            FlashSpots.Vantage(
                new[] { Blinded(0, 0f, 0f, 4f) },
                new Vec3(0f, 0f, 300f),
                new Vec3(0f, 0f, 0f),
                Hit,
                _ => 600f
            )
        );
    }

    // Take 2 of the A long flash: the camera went to the street and looked up.
    [Fact]
    public void TheOldVantageShowsNoneOfTheBotsUnderTheBurst()
    {
        var burst = new Vec3(0f, 0f, 450f);
        FlashSpots.Blinded[] bots = { Blinded(0, -100f, 100f, 4f), Blinded(1, 150f, 50f, 3f) };

        (Vec3 eye, Vec3 look) = RenderDirectorUtility.BloomVantage(
            "Flash",
            burst,
            new Vec3(-600f, 0f, 0f),
            new Vec3(1f, 0f, 0f),
            (subject, from) => Hit(subject, from, 0f) ?? from,
            Floor
        );

        Assert.DoesNotContain(bots, bot => InPicture(new FlashSpots.View(eye, look, 0, true), bot.Feet));
        Assert.Equal(2, Vantage(burst, bots)!.Value.Shown);
    }
}
