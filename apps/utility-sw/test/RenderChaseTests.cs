using FiveStack.Entities.Practice;
using FiveStack.Utilities;
using Xunit;
using Xunit.Abstractions;

// A grenade thrown round a small world of boxes by the engine's own numbers
// (grenade gravity, what a bounce keeps), and the camera that follows it.
public class RenderChaseTests
{
    private const float Dt = 1f / RenderDirectorUtility.TickRate;
    private const float GrenadeGravity = 320f;
    private const float Elasticity = 0.45f;
    private const float GrenadeRadius = 2f;

    private readonly ITestOutputHelper _output;

    public RenderChaseTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private readonly record struct Box(Vec3 Low, Vec3 High);

    private sealed record World(Box[] Boxes, Vec3 Feet, Vec3 Velocity)
    {
        public Vec3 Eyes => Feet + new Vec3(0f, 0f, 64f);

        public (Vec3 at, Vec3 normal)? Trace(Vec3 from, Vec3 to, float half)
        {
            float best = 2f;
            Vec3 normal = default;
            Vec3 way = to - from;

            foreach (Box box in Boxes)
            {
                float enter = float.NegativeInfinity;
                float leave = float.PositiveInfinity;
                int side = -1;
                float[] start = { from.x, from.y, from.z };
                float[] move = { way.x, way.y, way.z };
                float[] low = { box.Low.x - half, box.Low.y - half, box.Low.z - half };
                float[] high = { box.High.x + half, box.High.y + half, box.High.z + half };
                bool missed = false;

                for (int axis = 0; axis < 3; axis++)
                {
                    if (MathF.Abs(move[axis]) < 1e-6f)
                    {
                        missed |= start[axis] <= low[axis] || start[axis] >= high[axis];
                        continue;
                    }

                    float a = (low[axis] - start[axis]) / move[axis];
                    float b = (high[axis] - start[axis]) / move[axis];

                    if (MathF.Min(a, b) > enter)
                    {
                        enter = MathF.Min(a, b);
                        side = axis;
                    }

                    leave = MathF.Min(leave, MathF.Max(a, b));
                }

                if (missed || enter >= leave || leave <= 0f || enter > 1f || enter >= best)
                {
                    continue;
                }

                best = MathF.Max(enter, 0f);
                float sign = side >= 0 && move[side] > 0f ? -1f : 1f;
                normal = new Vec3(side == 0 ? sign : 0f, side == 1 ? sign : 0f, side == 2 ? sign : 0f);
            }

            return best > 1f ? null : (from + (way * best), normal);
        }

        public bool Inside(Vec3 at, float half)
        {
            return Boxes.Any(box =>
                at.x > box.Low.x - half && at.x < box.High.x + half
                && at.y > box.Low.y - half && at.y < box.High.y + half
                && at.z > box.Low.z - half && at.z < box.High.z + half
            );
        }

        public Vec3? Hit(Vec3 from, Vec3 to, float half)
        {
            return Trace(from, to, half > 0f && Inside(from, half) ? 0f : half)?.at;
        }
    }

    private static Box Solid(float x, float y, float z, float x2, float y2, float z2)
    {
        return new Box(new Vec3(x, y, z), new Vec3(x2, y2, z2));
    }

    private static readonly Box Floor = Solid(-3000f, -3000f, -64f, 4000f, 3000f, 0f);

    private static World Named(string name)
    {
        return name switch
        {
            // Over cover at the thrower's own feet, off the wall behind it,
            // then on through a doorway: CT Spawn from Middle.
            "doors" => new World(
                new[]
                {
                    Floor,
                    Solid(40f, -200f, 0f, 90f, 60f, 100f),
                    Solid(-400f, 200f, 0f, 1000f, 240f, 500f),
                    Solid(1000f, -600f, 0f, 1030f, 60f, 500f),
                    Solid(1000f, 170f, 0f, 1030f, 800f, 500f),
                    Solid(1000f, 60f, 150f, 1030f, 170f, 500f),
                },
                new Vec3(0f, 0f, 0f),
                new Vec3(620f, 190f, 260f)
            ),
            // Banked off the end of a street and away round the corner.
            "corner" => new World(
                new[]
                {
                    Floor,
                    Solid(900f, -200f, 0f, 940f, 1600f, 500f),
                    Solid(-400f, 160f, 0f, 640f, 1600f, 500f),
                },
                new Vec3(0f, 0f, 0f),
                new Vec3(650f, 330f, 240f)
            ),
            // Straight at a wall and back to the thrower.
            "back" => new World(
                new[] { Floor, Solid(700f, -800f, 0f, 740f, 800f, 500f) },
                new Vec3(0f, 0f, 0f),
                new Vec3(750f, 20f, 220f)
            ),
            // Along a wall it grazes, over nothing but floor.
            "graze" => new World(
                new[] { Floor, Solid(-400f, 60f, 0f, 3000f, 100f, 500f) },
                new Vec3(0f, 0f, 0f),
                new Vec3(700f, 60f, 200f)
            ),
            // Over a wall and down the other side.
            "over" => new World(
                new[] { Floor, Solid(500f, -800f, 0f, 540f, 800f, 170f) },
                new Vec3(0f, 0f, 0f),
                new Vec3(560f, 0f, 420f)
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };
    }

    public static IEnumerable<object[]> Throws()
    {
        return new[] { "doors", "corner", "back", "graze", "over" }.Select(name => new object[] { name });
    }

    // A tick of flight each, and whether it had bounced by then. A smoke goes
    // off once it has come to rest.
    private static List<(Vec3 at, bool bounced)> Fly(World world)
    {
        var flown = new List<(Vec3 at, bool bounced)>();
        Vec3 at = world.Eyes;
        Vec3 velocity = world.Velocity;
        bool bounced = false;
        int still = 0;

        for (int tick = 0; tick < 64 * 12 && still < 32; tick++)
        {
            velocity += new Vec3(0f, 0f, -GrenadeGravity * Dt);
            float left = Dt;

            for (int part = 0; part < 4 && left > 1e-5f; part++)
            {
                Vec3 next = at + (velocity * left);
                (Vec3 at, Vec3 normal)? hit = world.Trace(at, next, GrenadeRadius);

                if (hit == null)
                {
                    at = next;
                    break;
                }

                bounced = true;
                left *= 1f - ((hit.Value.at - at).Length() / MathF.Max((next - at).Length(), 1e-4f));
                at = hit.Value.at + (hit.Value.normal * 0.03f);
                velocity -= hit.Value.normal * (2f * velocity.Dot(hit.Value.normal));
                velocity *= Elasticity;

                if (hit.Value.normal.z > 0.5f && velocity.Length() < 30f)
                {
                    velocity = default;
                }
            }

            still = velocity.Length() < 20f ? still + 1 : 0;
            flown.Add((at, bounced));
        }

        return flown;
    }

    private sealed record Frame(Vec3 Eye, Vec3 Look, Vec3 Grenade, bool Bounced);

    private static (List<Frame> chase, List<Frame> glide, Vec3 vantage) Film(World world)
    {
        var camera = new RenderChase(world.Eyes, world.Hit);
        var chase = new List<Frame>();
        var glide = new List<Frame>();
        List<(Vec3 at, bool bounced)> flown = Fly(world);
        int detach = RenderDirectorUtility.Ticks(RenderDirectorUtility.DetachSeconds);

        for (int tick = 1; tick <= flown.Count; tick++)
        {
            (Vec3 at, bool bounced) = flown[tick - 1];
            camera.Flew(at);

            if (tick < detach)
            {
                continue;
            }

            if (tick == detach)
            {
                camera.Detach(world.Eyes, world.Eyes + (world.Velocity.Normalized() * 200f));
            }

            camera.Step((tick - detach) * Dt, bounced, Dt);
            chase.Add(new Frame(camera.Eye, camera.Look, at, bounced));
        }

        Vec3 landing = flown[^1].at;
        (Vec3 vantage, Vec3 look) = RenderDirectorUtility.BloomVantage(
            "Smoke",
            landing,
            world.Feet,
            new Vec3(1f, 0f, 0f),
            (subject, eye) =>
                RenderDirectorUtility.Unobstructed(subject, eye, world.Hit(subject, eye, 0f), 12f),
            _ => 0f
        );

        Assert.True(camera.GlideTo(vantage, look), "there is a way round to every one of these");

        for (int tick = 0; tick < 64 * 5; tick++)
        {
            camera.Glide(look, Dt);
            glide.Add(new Frame(camera.Eye, camera.Look, landing, true));
        }

        return (chase, glide, vantage);
    }

    private static bool InView(World world, Frame frame)
    {
        Vec3 way = frame.Grenade - frame.Eye;
        Vec3? hit = world.Hit(frame.Eye, frame.Grenade, 0f);

        if (hit != null && (hit.Value - frame.Grenade).Length() > 4f)
        {
            return false;
        }

        float cosine = way.Normalized().Dot((frame.Look - frame.Eye).Normalized());

        // Half of the picture's height at the default field of view.
        return cosine >= MathF.Cos(29f * MathF.PI / 180f);
    }

    private static float LongestOutOfView(World world, List<Frame> frames)
    {
        int longest = 0;
        int run = 0;

        foreach (Frame frame in frames)
        {
            run = InView(world, frame) ? 0 : run + 1;
            longest = Math.Max(longest, run);
        }

        return longest * Dt;
    }

    [Theory]
    [MemberData(nameof(Throws))]
    public void TheGrenadeStaysInViewThroughItsBounces(string name)
    {
        World world = Named(name);
        (List<Frame> chase, _, _) = Film(world);
        List<Frame> after = chase.Where(frame => frame.Bounced).ToList();
        float hidden = LongestOutOfView(world, after);

        _output.WriteLine($"{name}: bounced for {after.Count * Dt:0.00}s, longest out of view {hidden:0.00}s");

        Assert.True(after.Count > 32, "it has to bounce for this to say anything");
        Assert.True(hidden <= 0.5f, $"out of view for {hidden:0.00}s");
        Assert.True(InView(world, chase[^1]), "in view where it comes to rest");
        Assert.InRange((chase[^1].Grenade - chase[^1].Eye).Length(), 20f, 200f);
    }

    [Theory]
    [MemberData(nameof(Throws))]
    public void TheCameraNeverGoesThroughAWall(string name)
    {
        World world = Named(name);
        (List<Frame> chase, List<Frame> glide, _) = Film(world);
        List<Frame> all = chase.Concat(glide).ToList();

        for (int i = 1; i < all.Count; i++)
        {
            Assert.Null(world.Hit(all[i - 1].Eye, all[i].Eye, 0f));
            Assert.False(world.Inside(all[i].Eye, 0.5f), $"inside a wall at {i}");
        }
    }

    [Theory]
    [MemberData(nameof(Throws))]
    public void TheCameraKeepsOffTheFloorAndTheWallsOnceItHasBounced(string name)
    {
        World world = Named(name);
        (List<Frame> chase, List<Frame> glide, _) = Film(world);
        List<Frame> after = chase.Where(frame => frame.Bounced).Skip(16).Concat(glide).ToList();
        int scraping = after.Count(frame => world.Inside(frame.Eye, 4f));

        Assert.True(scraping == 0, $"{scraping} of {after.Count} ticks against a surface");
    }

    [Theory]
    [MemberData(nameof(Throws))]
    public void NothingJumpsInATick(string name)
    {
        World world = Named(name);
        (List<Frame> chase, List<Frame> glide, _) = Film(world);
        List<Frame> all = chase.Concat(glide).ToList();
        float furthest = 0f;
        float widest = 0f;

        for (int i = 1; i < all.Count; i++)
        {
            furthest = MathF.Max(furthest, (all[i].Eye - all[i - 1].Eye).Length());

            if (all[i].Bounced)
            {
                Vec3 before = (all[i - 1].Look - all[i - 1].Eye).Normalized();
                Vec3 now = (all[i].Look - all[i].Eye).Normalized();
                widest = MathF.Max(widest, MathF.Acos(Math.Clamp(before.Dot(now), -1f, 1f)) * 180f / MathF.PI);
            }
        }

        _output.WriteLine($"{name}: at most {furthest:0.0}u and {widest:0.0} degrees in a tick");

        Assert.True(furthest <= 45f, $"{furthest}u in one tick");
        Assert.True(widest <= 9f, $"{widest} degrees in one tick");
    }

    [Theory]
    [MemberData(nameof(Throws))]
    public void TheMoveIntoTheBloomArrivesBeforeItsStillIsTaken(string name)
    {
        (_, List<Frame> glide, Vec3 vantage) = Film(Named(name));
        int still = RenderDirectorUtility.Ticks(RenderDirectorUtility.LandingStillSeconds("Smoke"));

        Assert.InRange((glide[still].Eye - vantage).Length(), 0f, 40f);
    }

    // Laid all at once, the way there was a long frame at the first bounce.
    [Theory]
    [MemberData(nameof(Throws))]
    public void NoTickTracesMoreThanItsShare(string name)
    {
        World world = Named(name);
        int traces = 0;
        var ticks = new List<int>();
        var camera = new RenderChase(
            world.Eyes,
            (from, to, half) =>
            {
                traces++;
                return world.Hit(from, to, half);
            }
        );
        List<(Vec3 at, bool bounced)> flown = Fly(world);
        int detach = RenderDirectorUtility.Ticks(RenderDirectorUtility.DetachSeconds);

        for (int tick = 1; tick <= flown.Count; tick++)
        {
            traces = 0;
            camera.Flew(flown[tick - 1].at);

            if (tick == detach)
            {
                camera.Detach(world.Eyes, world.Eyes + (world.Velocity.Normalized() * 200f));
            }

            if (tick >= detach)
            {
                camera.Step((tick - detach) * Dt, flown[tick - 1].bounced, Dt);
            }

            ticks.Add(traces);
        }

        _output.WriteLine($"{name}: at most {ticks.Max()} traces in a tick, {ticks.Average():0.0} on average");

        Assert.InRange(ticks.Max(), 1, RenderChase.MostTracesPerTick);
    }

    [Fact]
    public void WarmingUpLeavesNothingBehindAndCopesWithWalls()
    {
        World world = Named("doors");

        RenderChase.WarmUp(world.Eyes, world.Hit);
        RenderChase.WarmUp(world.Eyes, (from, _, _) => from);
    }

    [Fact]
    public void AVantageThatCannotBeReachedIsSaidSo()
    {
        var sealedOff = new World(
            new[] { Floor, Solid(500f, -3000f, 0f, 540f, 3000f, 3000f) },
            new Vec3(0f, 0f, 0f),
            new Vec3(0f, 0f, 0f)
        );
        var camera = new RenderChase(sealedOff.Eyes, sealedOff.Hit);

        camera.Detach(sealedOff.Eyes, sealedOff.Eyes + new Vec3(200f, 0f, 0f));

        Assert.False(camera.GlideTo(new Vec3(900f, 0f, 200f), new Vec3(700f, 0f, 48f)));
    }

    // The first film from beside the bots: half a second before the burst the
    // camera was there, and then left them for the grenade.
    [Fact]
    public void ACameraThatCutAwayStaysWhileTheGrenadeIsStillFlying()
    {
        var chase = new RenderChase(new Vec3(0f, 0f, 100f), (_, _, _) => null);
        var beside = new Vec3(900f, 200f, 72f);
        var bot = new Vec3(1100f, 200f, 60f);

        chase.Detach(new Vec3(0f, 0f, 64f), new Vec3(100f, 0f, 64f));
        chase.CutTo(beside, bot);

        for (int tick = 1; tick <= 128; tick++)
        {
            if (tick <= 32)
            {
                chase.Flew(new Vec3(tick * 10f, 0f, 100f + (tick * 10f)));
            }

            chase.Glide(bot, Dt);
        }

        Assert.True((chase.Eye - beside).Length() < 1f, $"it went to {chase.Eye.x},{chase.Eye.y},{chase.Eye.z}");
    }
}
