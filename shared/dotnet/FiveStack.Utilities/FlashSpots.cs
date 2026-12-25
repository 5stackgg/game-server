using System.Globalization;
using FiveStack.Entities.Practice;

namespace FiveStack.Utilities;

// The bots a flash preview shows being blinded: which of the places tried are
// kept, and where the camera goes to show them.
public static class FlashSpots
{
    public const int MostTried = 24;
    public const int MostShown = 8;

    // Less than this is a flicker, not somebody who can be pushed.
    public const float ShortestBlind = 1f;

    // Two bodies closer than this stand in each other.
    public const float Apart = 64f;

    // The camera is on the bots this long before the burst, so the place is
    // seen before the grenade goes off in it.
    public const float LeadSeconds = 0.8f;
    public const float HoldSeconds = 4f;
    public const float StillSeconds = 0.8f;

    // The game's layers for player clips (4) and NPC clips (5): the invisible
    // walls that keep bodies off the roofs and stop nothing else.
    public const ulong SeenThrough = (1ul << 4) | (1ul << 5);

    public const float HeadHeight = 60f;
    public const float BodyHeight = 74f;
    public const float JumpingEyeHeight = 150f;
    private const int WalkedParts = 4;

    // The middle of the picture. A short keeps only the middle third of it, and
    // a time is wider than the body under it.
    public const float HalfAcross = 19.5f;
    public const float HalfUp = 31f;
    private const float BurstAcross = 30f;

    // The time over a head, in degrees: taller than it looks, as it has a gap.
    private const float LabelUp = 9f;
    private const float LabelsApart = 9.5f;

    // Eight in a huddle say no more than three do: where it reaches is the
    // question, so each one counts for more in a place of its own.
    private const float OwnPlace = 280f;
    private const float OwnPlaceShown = 14f;

    // From higher up the ground between them reads as a place. Past this it is a
    // map, and nobody plays from there.
    private const float SeenFromAbove = 28f;
    private const float GroundShown = 9f;

    private const float TooClose = 260f;
    private const float TooFar = 1100f;
    private const float FullSize = 420f;
    private const float FloorBelow = 520f;
    private const float PairWithin = 1000f;
    private const int MostCentres = 4;

    private static readonly float[] Distances = { 340f, 480f, 640f, 820f };
    private static readonly float[] Heights = { 200f, 300f, 420f };

    public readonly record struct Blinded(int Bot, Vec3 Feet, float Yaw, float Seconds);

    public readonly record struct View(Vec3 Eye, Vec3 Look, IReadOnlyList<Blinded> Bots, bool ShowsBurst);

    private readonly record struct Seen(Blinded Bot, float Away, float Yaw, float Pitch, float Top);

    // One slot stays free: the engine keeps one for a player to join, and kicks
    // a bot that takes it.
    public static int Room(int slots, int others)
    {
        return Math.Max(0, slots - others - 1);
    }

    public static Vec3 At(LineupBot spot)
    {
        return new Vec3(spot.x, spot.y, spot.z);
    }

    /// <summary>
    /// The places worth a bot: those the burst can be seen from, whoever would
    /// be blinded longest first. The order is a guess, and the rehearsal says.
    /// </summary>
    public static List<LineupBot> Tried(
        IReadOnlyList<LineupBot> sent,
        int most,
        Vec3 burst,
        Func<Vec3, Vec3, float, Vec3?> hit
    )
    {
        var tried = new List<LineupBot>();

        foreach (LineupBot spot in sent.OrderByDescending(spot => Caught(spot, burst)))
        {
            if (tried.Count >= Math.Min(most, MostTried))
            {
                break;
            }

            if (
                tried.All(other => (At(other) - At(spot)).Length() >= Apart)
                && hit(burst, At(spot) + new Vec3(0f, 0f, HeadHeight), 0f) == null
            )
            {
                tried.Add(spot);
            }
        }

        return tried;
    }

    /// <summary>
    /// The places worth a bot, and the check that found them: the one that
    /// stops at clips, or the one that sees through them when that finds none.
    /// </summary>
    public static (List<LineupBot> spots, Func<Vec3, Vec3, float, Vec3?> hit) Tried(
        IReadOnlyList<LineupBot> sent,
        int most,
        Vec3 burst,
        Func<Vec3, Vec3, float, Vec3?> hit,
        Func<Vec3, Vec3, float, Vec3?> sight
    )
    {
        List<LineupBot> tried = Tried(sent, most, burst, hit);

        return tried.Count > 0 ? (tried, hit) : (Tried(sent, most, burst, sight), sight);
    }

    // The game's own steps: how squarely it is looked at, then how far it is.
    private static float Caught(LineupBot spot, Vec3 burst)
    {
        Vec3 way = burst - (At(spot) + new Vec3(0f, 0f, HeadHeight));
        float square = RenderDirectorUtility.Forward(0f, spot.yaw).Dot(way.Normalized());
        float share = square switch
        {
            >= 0.6f => 1f,
            >= 0.3f => 0.7f,
            >= -0.2f => 0.4f,
            _ => 0.2f,
        };

        return share * MathF.Max(0f, 1f - (way.Length() / 3000f));
    }

    public static string Label(float seconds)
    {
        return $"{Seconds(seconds)}s";
    }

    // A hundredth of the width is twenty pixels.
    public static string Share(float share)
    {
        return share.ToString("0.0000", CultureInfo.InvariantCulture);
    }

    public static string Seconds(float seconds)
    {
        return seconds.ToString("0.0", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The view that best explains the flash: the most of those it blinds, over
    /// the most ground, with the burst over them when that fits too, from
    /// somewhere above it. Null when none of them can be shown.
    /// </summary>
    public static View? Vantage(
        IReadOnlyList<Blinded> readings,
        Vec3 burst,
        Func<Vec3, Vec3, float, Vec3?> hit,
        Func<Vec3, float?> floorUnder
    )
    {
        List<Blinded> bots = readings
            .Where(bot => bot.Seconds >= ShortestBlind)
            .OrderByDescending(bot => bot.Seconds)
            .ToList();
        var eyes = new List<(Vec3 eye, float hoped)>();

        foreach (Vec3 centre in Centres(bots))
        {
            foreach (float distance in Distances)
            {
                for (int bearing = 0; bearing < 360; bearing += 24)
                {
                    Vec3 beside = centre + (RenderDirectorUtility.Forward(0f, bearing) * distance);

                    foreach (float height in Heights)
                    {
                        Vec3 eye = beside + new Vec3(0f, 0f, height);
                        float hoped = Shot(eye, bots, burst)?.score ?? 0f;

                        if (hoped > 0f)
                        {
                            eyes.Add((eye, hoped));
                        }
                    }
                }
            }
        }

        View? best = null;
        float bestScore = 0f;

        // What is in the way can only take from a view, so the most promising
        // are looked at first and the rest never cost a trace.
        foreach ((Vec3 eye, float hoped) in eyes.OrderByDescending(eye => eye.hoped))
        {
            if (hoped <= bestScore)
            {
                break;
            }

            List<Blinded> open = bots.Where(bot => InReach(eye, bot) && Open(eye, bot, hit)).ToList();

            if (open.Count == 0 || !Shot(eye, open, burst).HasValue)
            {
                continue;
            }

            (View view, float score)? shot = Shot(eye, open, hit(burst, eye, 0f) == null ? burst : null);

            // Over a floor somebody plays on, as the map is not drawn from over
            // the roofs. Against a wall, the wall is most of the picture.
            if (
                shot != null
                && shot.Value.score > bestScore
                && floorUnder(eye) is float floor
                && floor >= shot.Value.view.Bots.Min(bot => bot.Feet.z) - FloorBelow
                && floor <= shot.Value.view.Bots.Max(bot => bot.Feet.z) + BodyHeight
                && hit(shot.Value.view.Bots[0].Feet + new Vec3(0f, 0f, HeadHeight), eye, RenderChase.Body) == null
            )
            {
                bestScore = shot.Value.score;
                best = shot.Value.view;
            }
        }

        return best;
    }

    // Through the clips only when there is no view that stops at them.
    public static View? Vantage(
        IReadOnlyList<Blinded> readings,
        Vec3 burst,
        Func<Vec3, Vec3, float, Vec3?> hit,
        Func<Vec3, Vec3, float, Vec3?> sight,
        Func<Vec3, float?> floorUnder
    )
    {
        return Vantage(readings, burst, hit, floorUnder) ?? Vantage(readings, burst, sight, floorUnder);
    }

    /// <summary>
    /// Where the camera goes when no bot can be shown: over the ground the
    /// flash reaches, as if somebody stood on every place tried.
    /// </summary>
    public static View? Ground(
        IReadOnlyList<LineupBot> spots,
        Vec3 burst,
        Func<Vec3, Vec3, float, Vec3?> hit,
        Func<Vec3, Vec3, float, Vec3?> sight,
        Func<Vec3, float?> floorUnder
    )
    {
        List<Blinded> stood = spots.Select((spot, bot) => new Blinded(bot, At(spot), spot.yaw, ShortestBlind)).ToList();

        return Vantage(stood, burst, hit, sight, floorUnder) is View view ? view with { Bots = [] } : null;
    }

    /// <summary>
    /// Where the thrower is from the opening shot to the throw: the start of
    /// the run-up, a few places along it, and where they let go.
    /// </summary>
    public static List<Vec3> Walked(Vec3 stance, IReadOnlyList<ApproachSample>? approach)
    {
        var walked = new List<Vec3> { RenderDirectorUtility.StageAt(stance, approach) };

        if (approach != null && approach.Count >= 2)
        {
            for (int part = 1; part < WalkedParts; part++)
            {
                walked.Add(approach[part * (approach.Count - 1) / WalkedParts].pos);
            }

            walked.Add(stance);
        }

        return walked;
    }

    /// <summary>
    /// Every place the film looks from before the bots are stood: the eyes all
    /// the way to the throw, as high as a jump takes them, and the camera of
    /// the opening shot.
    /// </summary>
    public static List<Vec3> Watching(IReadOnlyList<Vec3> walked, float yaw, Func<Vec3, Vec3, Vec3> clear)
    {
        return walked
            .SelectMany(feet => new[] { RenderDirectorUtility.StandingEyeHeight, JumpingEyeHeight }.Select(height =>
                feet + new Vec3(0f, 0f, height)
            ))
            .Append(RenderDirectorUtility.SpotShot(walked[0], yaw, clear).eye)
            .ToList();
    }

    /// <summary>
    /// Where the bots wait to be filmed, first choice first: as many as asked
    /// for, or as many as there are out of sight, clear of each other and clear
    /// of the thrower.
    /// </summary>
    public static List<Vec3> WaitingPlaces(
        IEnumerable<Vec3> places,
        int most,
        IReadOnlyList<Vec3> walked,
        IReadOnlyList<Vec3> watching,
        Func<Vec3, Vec3, bool> sees
    )
    {
        var taken = new List<Vec3>();

        foreach (Vec3 place in places)
        {
            if (taken.Count >= most)
            {
                break;
            }

            if (
                taken.Concat(walked).All(other => (other - place).Length() >= Apart)
                && !watching.Any(eye =>
                    sees(eye, place + new Vec3(0f, 0f, HeadHeight)) || sees(eye, place + new Vec3(0f, 0f, 8f))
                )
            )
            {
                taken.Add(place);
            }
        }

        return taken;
    }

    // Each of the longest blinded, and halfway between two who fit one picture:
    // those nearest the middle of everybody.
    private static IEnumerable<Vec3> Centres(IReadOnlyList<Blinded> bots)
    {
        if (bots.Count == 0)
        {
            return Array.Empty<Vec3>();
        }

        Vec3 middle = bots.Aggregate(new Vec3(0f, 0f, 0f), (sum, bot) => sum + bot.Feet) * (1f / bots.Count);
        IEnumerable<Vec3> alone = bots.Select(bot => bot.Feet);
        IEnumerable<Vec3> pairs = bots.SelectMany(
            (one, place) =>
                bots.Skip(place + 1)
                    .Where(other => (other.Feet - one.Feet).Length() <= PairWithin)
                    .Select(other => (one.Feet + other.Feet) * 0.5f)
        );

        return alone.Take(MostCentres).Concat(pairs.OrderBy(pair => (pair - middle).Length()).Take(MostCentres * 2));
    }

    private static bool InReach(Vec3 eye, Blinded bot)
    {
        return (bot.Feet - eye).Length() is >= TooClose and <= TooFar;
    }

    private static bool Open(Vec3 eye, Blinded bot, Func<Vec3, Vec3, float, Vec3?> hit)
    {
        return new[] { 10f, HeadHeight / 2f, HeadHeight }.All(height =>
            hit(bot.Feet + new Vec3(0f, 0f, height), eye, 0f) == null
        );
    }

    private static (View view, float score)? Shot(Vec3 eye, IReadOnlyList<Blinded> bots, Vec3? burst)
    {
        List<Seen> seen = bots.Where(bot => InReach(eye, bot)).Select(bot => From(eye, bot)).ToList();
        (View view, float score)? best = null;

        // A picture for each bot being the one furthest left in it.
        foreach (Seen first in seen)
        {
            var shown = new List<Seen> { first };

            foreach (Seen other in seen)
            {
                float turn = RenderDirectorUtility.AngleDelta(first.Yaw, other.Yaw);

                if (
                    shown.Count < MostShown
                    && other != first
                    && turn is >= 0f and <= HalfAcross * 2f
                    && shown.All(one => ReadApart(one, other))
                )
                {
                    shown.Add(other);
                }
            }

            (Vec3 look, bool withBurst)? framed = Framed(eye, first.Yaw, shown, burst);

            if (framed == null)
            {
                continue;
            }

            float score =
                shown.Sum(Worth)
                + (framed.Value.withBurst ? 10f : 0f)
                + shown.Sum(one => OwnPlaceShown * Alone(one, shown))
                + (GroundShown * MathF.Min(1f, shown.Average(one => one.Pitch) / SeenFromAbove));

            if (best == null || score > best.Value.score)
            {
                Blinded[] in_it = shown.Select(one => one.Bot).OrderByDescending(bot => bot.Seconds).ToArray();

                best = (new View(eye, framed.Value.look, in_it, framed.Value.withBurst), score);
            }
        }

        return best;
    }

    private static float Alone(Seen one, List<Seen> shown)
    {
        float nearest = shown
            .Where(other => other != one)
            .Select(other => (one.Bot.Feet - other.Bot.Feet).Length())
            .DefaultIfEmpty(OwnPlace)
            .Min();

        return MathF.Min(1f, nearest / OwnPlace);
    }

    private static Seen From(Vec3 eye, Blinded bot)
    {
        (float pitch, float yaw) = RenderDirectorUtility.LookAt(eye, bot.Feet);
        float top = RenderDirectorUtility.LookAt(eye, bot.Feet + new Vec3(0f, 0f, BodyHeight)).pitch;

        return new Seen(bot, (bot.Feet - eye).Length(), yaw, pitch, top - LabelUp);
    }

    // Neither time is over the other, or over the other's body.
    private static bool ReadApart(Seen one, Seen other)
    {
        return MathF.Abs(RenderDirectorUtility.AngleDelta(one.Yaw, other.Yaw)) >= LabelsApart
            || one.Top >= other.Pitch
            || other.Top >= one.Pitch;
    }

    // Another one blinded says more about a flash than anything else does.
    private static float Worth(Seen seen)
    {
        float size = MathF.Min(1f, FullSize / seen.Away);
        Vec3 front = RenderDirectorUtility.Forward(0f, seen.Bot.Yaw);
        float facing = -front.Dot(RenderDirectorUtility.Forward(0f, seen.Yaw));

        return (12f * MathF.Min(1f, 0.5f + (seen.Bot.Seconds / 4f))) + (6f * size) + facing;
    }

    // Where to look for all of these to be in the picture, or null. The burst
    // tips the camera up but never turns it: the bots stay in the middle.
    private static (Vec3 look, bool withBurst)? Framed(Vec3 eye, float left, List<Seen> shown, Vec3? burst)
    {
        float across = shown.Max(one => RenderDirectorUtility.AngleDelta(left, one.Yaw));
        float yaw = left - (across / 2f);
        float up = shown.Min(one => one.Top);
        float down = shown.Max(one => one.Pitch);
        bool withBurst = false;

        if (down - up > HalfUp * 2f)
        {
            return null;
        }

        if (burst != null)
        {
            (float pitch, float toBurst) = RenderDirectorUtility.LookAt(eye, burst.Value);

            if (
                MathF.Abs(RenderDirectorUtility.AngleDelta(toBurst, yaw)) <= BurstAcross
                && down - pitch <= HalfUp * 2f
                && pitch <= down
            )
            {
                withBurst = true;
                up = MathF.Min(up, pitch);
            }
        }

        return (eye + (RenderDirectorUtility.Forward((up + down) / 2f, yaw) * 400f), withBurst);
    }

    // Where a point is in the picture, as shares of its width and height, for a
    // camera with the game's own field of view.
    public static (float x, float y) OnScreen(View view, Vec3 point)
    {
        (float pitch, float yaw) = RenderDirectorUtility.LookAt(view.Eye, view.Look);
        Vec3 ahead = RenderDirectorUtility.Forward(pitch, yaw);
        Vec3 right = RenderDirectorUtility.Forward(0f, yaw - 90f);
        Vec3 up = RenderDirectorUtility.Forward(pitch - 90f, yaw);
        Vec3 to = point - view.Eye;
        float depth = MathF.Max(to.Dot(ahead), 1f);

        return (0.5f + (to.Dot(right) / depth / HalfWidth / 2f), 0.5f - (to.Dot(up) / depth / HalfHeight / 2f));
    }

    // Field of view is given for a 4:3 picture, and a wider one shows more.
    private const float HalfHeight = 0.75f;
    private const float HalfWidth = HalfHeight * 16f / 9f;

    // How strongly a blinded bot still glows: all of it at first, none of it
    // when its sight is back.
    public static float Glow(float seconds, float since)
    {
        return seconds <= 0f ? 0f : Math.Clamp(1f - (since / seconds), 0f, 1f);
    }
}
