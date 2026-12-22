using FiveStack.Entities.Practice;
using FiveStack.Utilities;
using Xunit;

public class FlashSpotsTests
{
    private static LineupBot Spot(float x, float y = 0f, float z = 0f)
    {
        return new LineupBot { x = x, y = y, z = z };
    }

    private static FlashSpots.Blinded Blinded(int bot, float x, float y, float seconds, float yaw = 0f)
    {
        return new FlashSpots.Blinded(bot, new Vec3(x, y, 0f), yaw, seconds);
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
        return FlashSpots.Vantage(bots, burst, Hit, Floor);
    }

    // Inside the middle third across, which is all a short keeps.
    private static bool InShort(FlashSpots.View view, Vec3 point)
    {
        return Off(view, point) is var (across, up)
            && across <= 23f
            && up <= 36f
            && Hit(point, view.Eye, 0f) == null;
    }

    private static (float across, float up) Off(FlashSpots.View view, Vec3 point)
    {
        (float pitch, float yaw) = RenderDirectorUtility.LookAt(view.Eye, view.Look);
        (float toPitch, float toYaw) = RenderDirectorUtility.LookAt(view.Eye, point);

        return (MathF.Abs(RenderDirectorUtility.AngleDelta(toYaw, yaw)), MathF.Abs(toPitch - pitch));
    }

    private static void ShownWhole(FlashSpots.View view)
    {
        Assert.All(view.Bots, bot =>
        {
            float top =
                FlashSpots.HeadHeight + FlashSpots.LabelRise + FlashSpots.LabelHeight(view.Eye, bot.Feet);

            Assert.True(InShort(view, bot.Feet + new Vec3(0f, 0f, 1f)));
            Assert.True(InShort(view, bot.Feet + new Vec3(0f, 0f, top)));
        });
    }

    [Fact]
    public void BotsCloseTogetherAreAllInTheMiddleThirdWithTheirTimes()
    {
        FlashSpots.View view = Vantage(
            new Vec3(0f, 0f, 2500f),
            Blinded(0, -60f, 60f, 4f),
            Blinded(1, 60f, 60f, 3f)
        )!.Value;

        Assert.Equal(2, view.Bots.Count);
        ShownWhole(view);
    }

    // The film before this one: bots a hundred pixels tall, down the street.
    [Fact]
    public void ABotIsNeverFarAway()
    {
        FlashSpots.View view = Vantage(
            new Vec3(0f, 0f, 300f),
            Blinded(0, -600f, 100f, 4f),
            Blinded(1, 600f, 200f, 3f),
            Blinded(2, 200f, -550f, 2f)
        )!.Value;

        Assert.All(view.Bots, bot => Assert.InRange((bot.Feet - view.Eye).Length(), 100f, 400f));
        ShownWhole(view);
    }

    [Fact]
    public void ABotIsFilmedFromTheFront()
    {
        FlashSpots.View view = Vantage(new Vec3(0f, 0f, 2500f), Blinded(0, 0f, 0f, 4f, 90f))!.Value;

        Assert.True(view.Eye.y > 100f);
    }

    [Fact]
    public void TheBurstIsInThePictureWhenItCanBe()
    {
        var burst = new Vec3(150f, 0f, 120f);
        FlashSpots.View view = Vantage(burst, Blinded(0, 0f, 0f, 4f))!.Value;
        (float across, float up) = Off(view, burst);

        Assert.True(view.ShowsBurst);
        Assert.True(across <= 40.1f && up <= 36f);
        ShownWhole(view);
    }

    [Fact]
    public void ABurstTooHighForThePictureLeavesTheBotsInIt()
    {
        FlashSpots.View view = Vantage(new Vec3(0f, 0f, 2500f), Blinded(0, 0f, 0f, 4f))!.Value;

        Assert.False(view.ShowsBurst);
        ShownWhole(view);
    }

    [Fact]
    public void SomebodyBlindedForLessThanASecondIsNotShown()
    {
        FlashSpots.View view = Vantage(
            new Vec3(0f, 0f, 300f),
            Blinded(0, 0f, 0f, 2.9f),
            Blinded(1, 100f, 0f, 0.5f)
        )!.Value;

        Assert.Equal(new[] { 0 }, view.Bots.Select(bot => bot.Bot));
        Assert.Null(Vantage(new Vec3(0f, 0f, 300f), Blinded(0, 0f, 0f, 0.9f)));
    }

    // The 2.8s of the film before this one, behind the crates.
    [Fact]
    public void SomebodyHalfHiddenIsNotShown()
    {
        Vec3? crates(Vec3 from, Vec3 to, float half)
        {
            for (int step = 0; step <= 60; step++)
            {
                Vec3 at = RenderDirectorUtility.Lerp(from, to, step / 60f);
                float away = (at - new Vec3(0f, 0f, at.z)).Length();

                if (away is > 40f and < 60f && at.z < 45f)
                {
                    return at;
                }
            }

            return Hit(from, to, half);
        }

        FlashSpots.View view = FlashSpots.Vantage(
            new[] { Blinded(0, 0f, 0f, 4f), Blinded(1, 400f, 0f, 2f) },
            new Vec3(0f, 0f, 300f),
            crates,
            Floor
        )!.Value;

        Assert.Equal(new[] { 1 }, view.Bots.Select(bot => bot.Bot));
    }

    [Fact]
    public void TheCameraStandsOnTheFloorTheBotsAreOn()
    {
        FlashSpots.View view = Vantage(new Vec3(0f, 0f, 900f), Blinded(0, 500f, 500f, 4f))!.Value;

        Assert.InRange(view.Eye.x, -700f, 700f);
        Assert.InRange(view.Eye.y, -700f, 700f);
        Assert.InRange(view.Eye.z, 30f, 120f);
    }

    [Fact]
    public void WithNobodyToShowThereIsNoView()
    {
        Assert.Null(Vantage(new Vec3(0f, 0f, 300f)));
        Assert.Null(
            FlashSpots.Vantage(new[] { Blinded(0, 0f, 0f, 4f) }, new Vec3(0f, 0f, 300f), Hit, _ => 600f)
        );
    }

    [Fact]
    public void FindingAViewDoesNotTakeThousandsOfTraces()
    {
        int traces = 0;
        FlashSpots.Blinded[] bots = Enumerable
            .Range(0, FlashSpots.MostTried)
            .Select(i => Blinded(i, -600f + (i * 100f), (i % 3) * 150f, 4f))
            .ToArray();

        FlashSpots.Vantage(
            bots,
            new Vec3(0f, 0f, 300f),
            (from, to, half) =>
            {
                traces++;
                return Hit(from, to, half);
            },
            from =>
            {
                traces++;
                return Floor(from);
            }
        );

        Assert.InRange(traces, 1, 1000);
    }

    [Fact]
    public void TheGlowIsGoneWhenTheySeeAgain()
    {
        Assert.Equal(1f, FlashSpots.Glow(3f, 0f));
        Assert.Equal(0.5f, FlashSpots.Glow(3f, 1.5f));
        Assert.Equal(0f, FlashSpots.Glow(3f, 3f));
        Assert.Equal(0f, FlashSpots.Glow(3f, 9f));
        Assert.Equal(0f, FlashSpots.Glow(0f, 0f));
    }
}
