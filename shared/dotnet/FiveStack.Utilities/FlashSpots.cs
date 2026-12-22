using System.Globalization;
using FiveStack.Entities.Practice;

namespace FiveStack.Utilities;

// The bots a flash preview shows being blinded: which of the places tried are
// kept, and where the camera goes to show them.
public static class FlashSpots
{
    public const int MostTried = 12;
    public const int MostShown = 5;
    public const int AlwaysShown = 3;

    // Less than this is a flicker nobody would notice.
    public const float ShortestBlind = 0.4f;

    // Past the first few, only somebody properly blinded is worth a place.
    public const float ProperlyBlind = 1.5f;

    // Two bodies closer than this stand in each other.
    public const float Apart = 64f;

    public const float HoldSeconds = 5f;
    public const float StillSeconds = 2.2f;

    public const float HeadHeight = 60f;

    // The middle of the picture: what is inside it is never cut by the edge.
    public const float HalfAcross = 45f;
    public const float HalfUp = 29f;

    private const float TooClose = 140f;
    private const float FloorRise = 96f;

    private static readonly float[] Distances = { 420f, 580f, 760f };
    private static readonly float[] Heights = { 230f, 150f };

    public readonly record struct Blinded(int Bot, Vec3 Feet, float Seconds);

    public readonly record struct View(Vec3 Eye, Vec3 Look, int Shown, bool ShowsBurst);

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

    public static List<Blinded> Kept(IEnumerable<Blinded> readings)
    {
        return readings
            .Where(reading => reading.Seconds >= ShortestBlind)
            .OrderByDescending(reading => reading.Seconds)
            .Take(MostShown)
            .Where((reading, place) => place < AlwaysShown || reading.Seconds >= ProperlyBlind)
            .ToList();
    }

    public static string Label(float seconds)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{seconds:0.0}s");
    }

    /// <summary>
    /// The view that shows the most of these bots and the burst, from above a
    /// floor somebody plays on: the map is not drawn from over the roofs. Null
    /// when none of them can be shown.
    /// </summary>
    public static View? Vantage(
        IReadOnlyList<Blinded> bots,
        Vec3 burst,
        Vec3 stance,
        Func<Vec3, Vec3, float, Vec3?> hit,
        Func<Vec3, float?> floorUnder
    )
    {
        if (bots.Count == 0)
        {
            return null;
        }

        float played = MathF.Max(stance.z, bots.Max(bot => bot.Feet.z)) + FloorRise;
        View? best = null;
        float bestScore = 0f;

        foreach (Vec3 centre in Centres(bots))
        {
            foreach (float distance in Distances)
            {
                for (int bearing = 0; bearing < 360; bearing += 30)
                {
                    Vec3 beside = centre + (RenderDirectorUtility.Forward(0f, bearing) * distance);
                    float? floor = floorUnder(new Vec3(beside.x, beside.y, played + FloorRise));

                    if (floor == null || floor > played)
                    {
                        continue;
                    }

                    foreach (float height in Heights)
                    {
                        var eye = new Vec3(beside.x, beside.y, floor.Value + height);
                        (View view, float score)? seen = Seen(eye, bots, burst, hit);

                        if (seen != null && seen.Value.score > bestScore)
                        {
                            bestScore = seen.Value.score;
                            best = seen.Value.view;
                        }
                    }
                }
            }
        }

        return best;
    }

    private static IEnumerable<Vec3> Centres(IReadOnlyList<Blinded> bots)
    {
        var sum = new Vec3(0f, 0f, 0f);

        foreach (Blinded bot in bots)
        {
            sum += bot.Feet;
        }

        yield return sum * (1f / bots.Count);

        // Spread too far for one picture, the longest blinded is still shown.
        if (bots.Count > 1)
        {
            yield return bots.MaxBy(bot => bot.Seconds).Feet;
        }
    }

    private static (View view, float score)? Seen(
        Vec3 eye,
        IReadOnlyList<Blinded> bots,
        Vec3 burst,
        Func<Vec3, Vec3, float, Vec3?> hit
    )
    {
        List<Blinded> visible = bots
            .Where(bot =>
                (bot.Feet - eye).Length() >= TooClose
                && hit(bot.Feet + new Vec3(0f, 0f, HeadHeight), eye, 0f) == null
                && hit(bot.Feet + new Vec3(0f, 0f, HeadHeight / 2f), eye, 0f) == null
            )
            .OrderByDescending(bot => bot.Seconds)
            .ToList();

        // Against a wall, the wall is most of the picture.
        if (
            visible.Count == 0
            || hit(visible[0].Feet + new Vec3(0f, 0f, HeadHeight), eye, RenderChase.Body) != null
        )
        {
            return null;
        }

        bool burstOpen = hit(burst, eye, 0f) == null;

        for (int shown = visible.Count; shown > 0; shown--)
        {
            List<Vec3> points = visible
                .Take(shown)
                .SelectMany(bot => new[] { bot.Feet, bot.Feet + new Vec3(0f, 0f, HeadHeight + 30f) })
                .ToList();

            Vec3? withBurst = burstOpen ? Framed(eye, points.Append(burst).ToList()) : null;
            Vec3? look = withBurst ?? Framed(eye, points);

            if (look == null)
            {
                continue;
            }

            float away = visible.Take(shown).Average(bot => (bot.Feet - eye).Length());
            float score = (shown * 10f) + (withBurst != null ? 12f : 0f) - (away / 200f);

            return (new View(eye, look.Value, shown, withBurst != null), score);
        }

        return null;
    }

    // Where to look for all of these to be in the picture, or null.
    private static Vec3? Framed(Vec3 eye, IReadOnlyList<Vec3> points)
    {
        (float firstPitch, float firstYaw) = RenderDirectorUtility.LookAt(eye, points[0]);
        float left = 0f;
        float right = 0f;
        float up = firstPitch;
        float down = firstPitch;

        foreach (Vec3 point in points)
        {
            (float pitch, float yaw) = RenderDirectorUtility.LookAt(eye, point);
            float turn = RenderDirectorUtility.AngleDelta(yaw, firstYaw);

            left = MathF.Min(left, turn);
            right = MathF.Max(right, turn);
            up = MathF.Min(up, pitch);
            down = MathF.Max(down, pitch);
        }

        if (right - left > HalfAcross * 2f || down - up > HalfUp * 2f)
        {
            return null;
        }

        return eye
            + (RenderDirectorUtility.Forward((up + down) / 2f, firstYaw + ((left + right) / 2f)) * 400f);
    }
}
