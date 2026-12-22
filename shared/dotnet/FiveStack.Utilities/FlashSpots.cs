using System.Globalization;
using FiveStack.Entities.Practice;

namespace FiveStack.Utilities;

// The bots a flash preview shows being blinded: which of the places tried are
// kept, and where the camera goes to show them.
public static class FlashSpots
{
    public const int MostTried = 12;
    public const int MostShown = 3;

    // Less than this is a flicker, not somebody who can be pushed.
    public const float ShortestBlind = 1f;

    // Two bodies closer than this stand in each other.
    public const float Apart = 64f;

    // The camera is on the bots this long before the burst: the grenade comes
    // in and goes off in front of it.
    public const float LeadSeconds = 0.5f;
    public const float HoldSeconds = 4f;
    public const float StillSeconds = 0.8f;

    public const float HeadHeight = 60f;
    public const float LabelRise = 22f;

    // How tall a label is for each unit it is away, so all read the same size.
    public const float LabelPerUnit = 0.1f;

    // The middle of the picture. A short keeps only the middle third of it, and
    // a label is wider than the body under it.
    public const float HalfAcross = 16f;
    public const float HalfUp = 31f;
    private const float BurstAcross = 40f;
    private const float LabelsApart = 12f;

    private const float TooClose = 130f;
    private const float TooFar = 400f;
    private const float FullSize = 220f;
    private const float FloorAbove = 72f;
    private const float FloorBelow = 160f;
    private const int MostCentres = 8;

    private static readonly float[] Distances = { 160f, 210f, 260f, 320f };
    private static readonly float[] Heights = { 72f, 110f, 40f };

    public readonly record struct Blinded(int Bot, Vec3 Feet, float Yaw, float Seconds);

    public readonly record struct View(Vec3 Eye, Vec3 Look, IReadOnlyList<Blinded> Bots, bool ShowsBurst);

    public static List<LineupBot> Tried(IReadOnlyList<LineupBot> sent, int most)
    {
        var tried = new List<LineupBot>();

        foreach (LineupBot spot in sent)
        {
            if (tried.Count >= Math.Min(most, MostTried))
            {
                break;
            }

            if (tried.All(other => (At(other) - At(spot)).Length() >= Apart))
            {
                tried.Add(spot);
            }
        }

        return tried;
    }

    public static Vec3 At(LineupBot spot)
    {
        return new Vec3(spot.x, spot.y, spot.z);
    }

    public static string Label(float seconds)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{seconds:0.0}s");
    }

    /// <summary>
    /// The view that best shows somebody being blinded: close, from the front,
    /// with the burst in it when there is one that has. Whoever is not in it is
    /// not worth a bot. Null when none of them can be shown.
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
                for (int bearing = 0; bearing < 360; bearing += 30)
                {
                    Vec3 beside = centre + (RenderDirectorUtility.Forward(0f, bearing) * distance);
                    float? floor = floorUnder(new Vec3(beside.x, beside.y, centre.z + FloorAbove));

                    if (floor == null || floor > centre.z + FloorAbove || floor < centre.z - FloorBelow)
                    {
                        continue;
                    }

                    foreach (float height in Heights)
                    {
                        var eye = new Vec3(beside.x, beside.y, floor.Value + height);

                        eyes.Add((eye, Shot(eye, bots, burst)?.score ?? 0f));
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

            List<Blinded> seen = bots.Where(bot => InReach(eye, bot) && Open(eye, bot, hit)).ToList();
            (View view, float score)? shot = Shot(eye, seen, hit(burst, eye, 0f) == null ? burst : null);

            // Against a wall, the wall is most of the picture.
            if (
                shot != null
                && shot.Value.score > bestScore
                && hit(shot.Value.view.Bots[0].Feet + new Vec3(0f, 0f, HeadHeight), eye, RenderChase.Body) == null
            )
            {
                bestScore = shot.Value.score;
                best = shot.Value.view;
            }
        }

        return best;
    }

    // Each of the longest blinded, and halfway between two who fit one picture.
    private static IEnumerable<Vec3> Centres(IReadOnlyList<Blinded> bots)
    {
        IEnumerable<Vec3> alone = bots.Select(bot => bot.Feet);
        IEnumerable<Vec3> pairs = bots.SelectMany(
            (one, place) =>
                bots.Skip(place + 1)
                    .Where(other => (other.Feet - one.Feet).Length() <= TooFar)
                    .Select(other => (one.Feet + other.Feet) * 0.5f)
        );

        return alone.Take(MostCentres / 2).Concat(pairs.Take(MostCentres / 2));
    }

    private static bool InReach(Vec3 eye, Blinded bot)
    {
        return (bot.Feet - eye).Length() is >= TooClose and <= TooFar;
    }

    private static bool Open(Vec3 eye, Blinded bot, Func<Vec3, Vec3, float, Vec3?> hit)
    {
        return new[] { 10f, HeadHeight / 2f, HeadHeight, HeadHeight + LabelRise }.All(height =>
            hit(bot.Feet + new Vec3(0f, 0f, height), eye, 0f) == null
        );
    }

    private static (View view, float score)? Shot(Vec3 eye, IReadOnlyList<Blinded> bots, Vec3? burst)
    {
        var shown = new List<Blinded>();

        foreach (Blinded bot in bots)
        {
            if (
                shown.Count < MostShown
                && InReach(eye, bot)
                && shown.All(other => MathF.Abs(Turn(eye, bot.Feet, other.Feet)) >= LabelsApart)
                && Framed(eye, shown.Append(bot).ToList(), null) != null
            )
            {
                shown.Add(bot);
            }
        }

        if (shown.Count == 0)
        {
            return null;
        }

        Vec3? withBurst = burst == null ? null : Framed(eye, shown, burst);
        Vec3 look = withBurst ?? Framed(eye, shown, null)!.Value;
        float score = shown.Sum(bot => Worth(eye, bot)) + (withBurst != null ? 8f : 0f);

        return (new View(eye, look, shown, withBurst != null), score);
    }

    private static float Worth(Vec3 eye, Blinded bot)
    {
        Vec3 toEye = (eye - bot.Feet) with { z = 0f };
        float size = MathF.Pow(MathF.Min(1f, FullSize / (bot.Feet - eye).Length()), 1.5f);
        Vec3 front = RenderDirectorUtility.Forward(0f, bot.Yaw);
        float facing = ((front.x * toEye.x) + (front.y * toEye.y)) / MathF.Max(toEye.Length(), 1f);

        return (3f + (15f * size) + (4f * facing)) * MathF.Min(1f, bot.Seconds / 3f);
    }

    private static float Turn(Vec3 eye, Vec3 to, Vec3 from)
    {
        return RenderDirectorUtility.AngleDelta(
            RenderDirectorUtility.LookAt(eye, to).yaw,
            RenderDirectorUtility.LookAt(eye, from).yaw
        );
    }

    // Where to look for all of these to be in the picture, or null. The burst
    // tips the camera up but never turns it: the bots stay in the middle.
    private static Vec3? Framed(Vec3 eye, IReadOnlyList<Blinded> bots, Vec3? burst)
    {
        float[] turns = bots.Select(bot => Turn(eye, bot.Feet, bots[0].Feet)).ToArray();
        float yaw = RenderDirectorUtility.LookAt(eye, bots[0].Feet).yaw + ((turns.Min() + turns.Max()) / 2f);
        List<float> pitches = bots
            .SelectMany(bot =>
                new[] { bot.Feet, bot.Feet + new Vec3(0f, 0f, HeadHeight + LabelRise + LabelHeight(eye, bot.Feet)) }
            )
            .Select(point => RenderDirectorUtility.LookAt(eye, point).pitch)
            .ToList();

        if (burst != null)
        {
            (float pitch, float toBurst) = RenderDirectorUtility.LookAt(eye, burst.Value);

            if (MathF.Abs(RenderDirectorUtility.AngleDelta(toBurst, yaw)) > BurstAcross)
            {
                return null;
            }

            pitches.Add(pitch);
        }

        if (turns.Max() - turns.Min() > HalfAcross * 2f || pitches.Max() - pitches.Min() > HalfUp * 2f)
        {
            return null;
        }

        return eye + (RenderDirectorUtility.Forward((pitches.Min() + pitches.Max()) / 2f, yaw) * 400f);
    }

    public static float LabelHeight(Vec3 eye, Vec3 feet)
    {
        return (feet - eye).Length() * LabelPerUnit;
    }

    // How strongly a blinded bot still glows: all of it at first, none of it
    // when its sight is back.
    public static float Glow(float seconds, float since)
    {
        return seconds <= 0f ? 0f : Math.Clamp(1f - (since / seconds), 0f, 1f);
    }
}
