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

    private static readonly Vec3 High = new Vec3(0f, 0f, 500f);

    private static List<LineupBot> Tried(IReadOnlyList<LineupBot> sent, int most)
    {
        return FlashSpots.Tried(sent, most, High, (_, _, _) => null);
    }

    [Fact]
    public void ASpotOnTopOfAnotherIsNotTried()
    {
        Assert.Equal(new[] { 0f, 80f }, Tried(new[] { Spot(0f), Spot(40f), Spot(80f) }, 10).Select(spot => spot.x));
    }

    [Fact]
    public void NoMoreAreTriedThanTheServerHasRoomFor()
    {
        LineupBot[] many = Enumerable.Range(0, 30).Select(i => Spot(i * 100f)).ToArray();

        Assert.Equal(3, Tried(many, 3).Count);
        Assert.Equal(FlashSpots.MostTried, Tried(many, 63).Count);
        Assert.Empty(Tried(many, 0));
        Assert.Empty(Tried(many, -1));
    }

    [Fact]
    public void ASpotTheBurstCannotBeSeenFromIsNotTried()
    {
        List<LineupBot> tried = FlashSpots.Tried(
            new[] { Spot(-300f), Spot(300f) },
            10,
            High,
            (_, to, _) => to.x < 0f ? to : null
        );

        Assert.Equal(new[] { 300f }, tried.Select(spot => spot.x));
    }

    // Twelve were tried in the film before this one, and eleven looked away.
    [Fact]
    public void SpotsThatLookAtTheBurstAreTriedFirst()
    {
        LineupBot away = Spot(-600f);
        LineupBot at = Spot(-900f);
        away.yaw = 180f;

        Assert.Equal(new[] { -900f }, Tried(new[] { away, at }, 1).Select(spot => spot.x));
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
        Assert.InRange(view.Bots.Count, 1, FlashSpots.MostShown);
        Assert.All(view.Bots, bot =>
        {
            Assert.True(InShort(view, bot.Feet + new Vec3(0f, 0f, 10f)));
            Assert.True(InShort(view, bot.Feet + new Vec3(0f, 0f, FlashSpots.HeadHeight)));

            (float x, float y) = FlashSpots.OnScreen(view, bot.Feet + new Vec3(0f, 0f, FlashSpots.BodyHeight));

            // Half a time wide, and a time tall.
            Assert.InRange(x, 0.342f + 0.029f, 0.658f - 0.029f);
            Assert.InRange(y, 0.07f, 1f);
        });
    }

    [Fact]
    public void BotsUnderTheBurstAreInOnePictureWithIt()
    {
        var burst = new Vec3(0f, 0f, 260f);
        FlashSpots.View view = Vantage(
            burst,
            Blinded(0, -120f, 0f, 4f),
            Blinded(1, 0f, 60f, 3.5f),
            Blinded(2, 120f, 0f, 3f),
            Blinded(3, 0f, -80f, 1f)
        )!.Value;

        Assert.InRange(view.Bots.Count, 3, 4);
        Assert.True(view.ShowsBurst);
        ShownWhole(view);
    }

    // Everywhere it reaches is what somebody wants to know.
    [Fact]
    public void EveryoneAcrossASiteIsShownUpToEight()
    {
        FlashSpots.Blinded[] site = Enumerable
            .Range(0, 12)
            .Select(i => Blinded(i, -300f + ((i % 4) * 200f), -300f + ((i / 4) * 300f), 3f))
            .ToArray();
        FlashSpots.View view = Vantage(new Vec3(0f, 0f, 2500f), site)!.Value;

        Assert.InRange(view.Bots.Count, 6, FlashSpots.MostShown);
        Assert.True(view.Bots.Max(one => view.Bots.Max(other => (one.Feet - other.Feet).Length())) > 500f);
        ShownWhole(view);
    }

    [Fact]
    public void WhereTheTimeIsWrittenIsWhereTheHeadIs()
    {
        var view = new FlashSpots.View(
            new Vec3(0f, 0f, 0f),
            new Vec3(100f, 0f, 0f),
            Array.Empty<FlashSpots.Blinded>(),
            false
        );

        Assert.Equal(0.5f, FlashSpots.OnScreen(view, new Vec3(300f, 0f, 0f)).x, 3);

        // Left of the camera is left in the picture, and up is up: 90 degrees
        // of a 4:3 picture is 4/3 to the side at 16:9, and 3/4 up.
        (float x, float y) = FlashSpots.OnScreen(view, new Vec3(300f, 200f, 112.5f));

        Assert.Equal(0.25f, x, 3);
        Assert.Equal(0.25f, y, 3);
        Assert.Equal("0.2500", FlashSpots.Share(x));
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

    // Far enough back to see where they are, near enough to see who they are.
    [Fact]
    public void ABotIsNeitherFarAwayNorAllThereIsToSee()
    {
        FlashSpots.View view = Vantage(
            new Vec3(0f, 0f, 300f),
            Blinded(0, -600f, 100f, 4f),
            Blinded(1, 600f, 200f, 3f),
            Blinded(2, 200f, -550f, 2f)
        )!.Value;

        Assert.All(view.Bots, bot => Assert.InRange((bot.Feet - view.Eye).Length(), 260f, 1100f));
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
        Assert.True(across <= 40.1f && up <= 36.8f);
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

    // Somebody behind crates taller than they are.
    [Fact]
    public void SomebodyHalfHiddenIsNotShown()
    {
        Vec3? crates(Vec3 from, Vec3 to, float half)
        {
            for (int step = 0; step <= 60; step++)
            {
                Vec3 at = RenderDirectorUtility.Lerp(from, to, step / 60f);
                float away = (at - new Vec3(0f, 0f, at.z)).Length();

                if (away is > 40f and < 60f && at.z < 160f)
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
        Assert.InRange(view.Eye.z, 150f, 440f);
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

    private static readonly Vec3[] FarAway = { new(-9000f, 0f, 0f) };

    private static float[] Waiting(Vec3[] places, int most, Func<Vec3, Vec3, bool> sees)
    {
        return FlashSpots.WaitingPlaces(places, most, FarAway, FarAway, sees).Select(place => place.x).ToArray();
    }

    [Fact]
    public void BotsWaitWhereTheThrowCannotSeeThemAndNotInEachOther()
    {
        Vec3[] places = { new(0f, 0f, 0f), new(500f, 0f, 0f), new(530f, 0f, 0f), new(900f, 0f, 0f), new(1200f, 0f, 0f) };

        Assert.Equal(new[] { 500f, 900f }, Waiting(places, 2, (_, place) => place.x < 100f));
    }

    [Fact]
    public void OneBotWithNowhereToWaitDoesNotCostTheOthersTheirPlace()
    {
        Vec3[] places = { new(0f, 0f, 0f), new(500f, 0f, 0f), new(900f, 0f, 0f) };

        Assert.Equal(new[] { 500f }, Waiting(places, 3, (_, place) => place.x != 500f));
        Assert.Empty(Waiting(places, 3, (_, _) => true));
    }

    // Eleven samples from x = -500 to the throw at x = 0.
    private static readonly ApproachSample[] RunUp = Enumerable
        .Range(0, 11)
        .Select(i => new ApproachSample { t = (i - 10) * 100, pos = new Vec3((i - 10) * 50f, 0f, 0f) })
        .ToArray();

    [Fact]
    public void ARunUpIsWatchedFromItsStartAlongItAndFromTheOpeningCamera()
    {
        List<Vec3> walked = FlashSpots.Walked(new Vec3(0f, 0f, 0f), RunUp);
        List<Vec3> watching = FlashSpots.Watching(walked, 0f, (_, eye) => eye);
        Vec3 camera = RenderDirectorUtility.SpotShot(new Vec3(-500f, 0f, 0f), 0f, (_, eye) => eye).eye;

        Assert.Equal(new[] { -500f, -400f, -250f, -150f, 0f }, walked.Select(feet => feet.x));
        Assert.All(walked, feet => Assert.Equal(new[] { 64f, 150f }, watching.Take(10).Where(eye => eye.x == feet.x).Select(eye => eye.z)));
        Assert.Equal(11, watching.Count);
        Assert.Equal(camera, watching[^1]);
        Assert.True(camera.x < -600f, "behind the start of the run-up, not behind the throw");
    }

    [Fact]
    public void AThrowWithoutARunUpIsWatchedFromTheOneSpot()
    {
        List<Vec3> walked = FlashSpots.Walked(new Vec3(10f, 0f, 0f), null);

        Assert.Equal(new[] { 10f }, walked.Select(feet => feet.x));
        Assert.Equal(3, FlashSpots.Watching(walked, 0f, (_, eye) => eye).Count);
    }

    [Theory]
    [InlineData(-500f)]
    [InlineData(-250f)]
    [InlineData(-675f)]
    public void ABotSeenOnlyFromOnePartOfTheRunUpDoesNotWaitThere(float seenFrom)
    {
        List<Vec3> walked = FlashSpots.Walked(new Vec3(0f, 0f, 0f), RunUp);
        List<Vec3> watching = FlashSpots.Watching(walked, 0f, (_, eye) => eye);
        Vec3[] places = { new(0f, 3000f, 0f), new(0f, 4000f, 0f) };

        List<Vec3> waiting = FlashSpots.WaitingPlaces(
            places,
            2,
            walked,
            watching,
            (eye, place) => MathF.Abs(eye.x - seenFrom) < 1f && place.y == 3000f
        );

        Assert.Equal(new[] { 4000f }, waiting.Select(place => place.y));
    }

    [Fact]
    public void NoBotWaitsOnOrBesideTheThrower()
    {
        List<Vec3> walked = FlashSpots.Walked(new Vec3(0f, 0f, 0f), RunUp);
        Vec3[] places = { new(-500f, 0f, 0f), new(-500f, 40f, 0f), new(0f, 0f, 0f), new(-500f, 100f, 0f) };

        List<Vec3> waiting = FlashSpots.WaitingPlaces(places, 4, walked, walked, (_, _) => false);

        Assert.Equal(new[] { 100f }, waiting.Select(place => place.y));
    }

    // One flat sheet across the whole map, 300 up, that is any number of layers.
    // The game leaves out a shape whose own layers match those a trace excludes.
    private static Func<Vec3, Vec3, float, Vec3?> Under(ulong layers, ulong excluded)
    {
        return (from, to, _) =>
        {
            if ((layers & excluded) != 0 || (from.z > 300f) == (to.z > 300f))
            {
                return null;
            }

            return RenderDirectorUtility.Lerp(from, to, (300f - from.z) / (to.z - from.z));
        };
    }

    private const ulong Solid = 1ul << 0;
    private const ulong PlayerClip = 1ul << 4;
    private const ulong NpcClip = 1ul << 5;
    private const ulong PassBullets = 1ul << 13;

    [Theory]
    [InlineData(PlayerClip | NpcClip)]
    [InlineData(PlayerClip)]
    [InlineData(NpcClip)]
    [InlineData(Solid | PlayerClip | NpcClip)]
    public void ASpotUnderAClipStillSeesABurstOverIt(ulong clip)
    {
        LineupBot[] spots = { Spot(-300f), Spot(300f) };

        Assert.Empty(FlashSpots.Tried(spots, 10, High, Under(clip, 0)));
        Assert.Equal(2, FlashSpots.Tried(spots, 10, High, Under(clip, FlashSpots.SeenThrough)).Count);
    }

    [Theory]
    [InlineData(Solid)]
    [InlineData(Solid | PassBullets)]
    public void ASpotUnderARoofDoesNot(ulong roof)
    {
        Assert.Empty(FlashSpots.Tried(new[] { Spot(-300f), Spot(300f) }, 10, High, Under(roof, FlashSpots.SeenThrough)));
    }

    [Fact]
    public void AClipHidesNoWaitingBotAndARoofDoes()
    {
        Vec3[] places = { new(0f, 0f, 0f) };
        Vec3[] eyes = { new(500f, 0f, 400f) };

        int Hidden(ulong layers, ulong excluded)
        {
            Func<Vec3, Vec3, float, Vec3?> hit = Under(layers, excluded);

            return FlashSpots.WaitingPlaces(places, 1, FarAway, eyes, (eye, place) => hit(eye, place, 0f) == null).Count;
        }

        Assert.Equal(1, Hidden(PlayerClip | NpcClip, 0));
        Assert.Equal(0, Hidden(PlayerClip | NpcClip, FlashSpots.SeenThrough));
        Assert.Equal(1, Hidden(Solid, FlashSpots.SeenThrough));
    }

    [Fact]
    public void AFlashThatWorksWithoutLookingThroughClipsKeepsItsSpotsAndItsCamera()
    {
        LineupBot[] spots = { Spot(-300f), Spot(100f), Spot(300f) };
        FlashSpots.Blinded[] blinded = { Blinded(0, 100f, 0f, 3f), Blinded(1, 300f, 0f, 3f) };
        Vec3 through = FlashSpots.Vantage(blinded, High, Hit, Floor)!.Value.Eye;

        // Clips over one spot, and round the best view there is through them.
        Vec3? Clipped(Vec3 from, Vec3 to, float half)
        {
            return Hit(from, to, half) ?? (to.x == -300f || (to - through).Length() < 50f ? to : null);
        }

        List<LineupBot> before = FlashSpots.Tried(spots, 10, High, Clipped);
        FlashSpots.View? view = FlashSpots.Vantage(blinded, High, Clipped, Floor);

        Assert.Equal(2, before.Count);
        Assert.Equal(3, FlashSpots.Tried(spots, 10, High, Hit).Count);
        Assert.NotNull(view);
        Assert.NotEqual(through, view.Value.Eye);

        (List<LineupBot> after, Func<Vec3, Vec3, float, Vec3?> hit) = FlashSpots.Tried(spots, 10, High, Clipped, Hit);
        FlashSpots.View? same = FlashSpots.Vantage(blinded, High, hit, Hit, Floor);

        Assert.Equal(before, after);
        Assert.Equal(view.Value.Eye, same!.Value.Eye);
        Assert.Equal(view.Value.Look, same.Value.Look);
        Assert.Equal(view.Value.Bots, same.Value.Bots);
        Assert.Equal(view.Value.ShowsBurst, same.Value.ShowsBurst);
    }

    [Fact]
    public void OnlyAFlashWithNoSpotOrNoViewIsLookedAtThroughClips()
    {
        Func<Vec3, Vec3, float, Vec3?> blocked = (_, to, _) => to;
        LineupBot[] spots = { Spot(-100f), Spot(100f) };
        FlashSpots.Blinded[] blinded = { Blinded(0, -100f, 0f, 3f), Blinded(1, 100f, 0f, 3f) };

        (List<LineupBot> tried, Func<Vec3, Vec3, float, Vec3?> hit) = FlashSpots.Tried(spots, 10, High, blocked, Hit);

        Assert.Equal(2, tried.Count);
        Assert.Null(hit(High, new Vec3(0f, 0f, 60f), 0f));
        Assert.Null(FlashSpots.Vantage(blinded, High, blocked, Floor));
        Assert.NotNull(FlashSpots.Vantage(blinded, High, blocked, Hit, Floor));
        Assert.NotNull(FlashSpots.Ground(spots, High, blocked, Hit, Floor));
    }

    [Fact]
    public void WithoutBotsTheCameraLooksDownAtTheGroundTheFlashReaches()
    {
        FlashSpots.View? ground = FlashSpots.Ground(new[] { Spot(-100f), Spot(100f) }, High, Hit, Hit, Floor);

        Assert.NotNull(ground);
        Assert.Empty(ground.Value.Bots);
        Assert.True(ground.Value.Look.z < ground.Value.Eye.z);
        Assert.Null(FlashSpots.Ground(Array.Empty<LineupBot>(), High, Hit, Hit, Floor));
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

    [Theory]
    [InlineData(24, 1, 22)]
    [InlineData(24, 3, 20)]
    [InlineData(2, 3, 0)]
    public void LeavesASlotFreeForAPlayerToJoin(int slots, int others, int expected)
    {
        Assert.Equal(expected, FlashSpots.Room(slots, others));
    }
}
