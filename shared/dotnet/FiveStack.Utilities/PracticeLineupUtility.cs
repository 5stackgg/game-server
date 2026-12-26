using FiveStack.Entities.Practice;
using FiveStack.Enums;

namespace FiveStack.Utilities;

// Name tables and lookup helpers shared by both plugin runtimes.
public static class PracticeLineupUtility
{
    // designer name of the projectile entity -> e_utility_types value
    private static readonly Dictionary<string, string> ProjectileToUtility =
        new()
        {
            { "smokegrenade_projectile", "Smoke" },
            { "flashbang_projectile", "Flash" },
            { "hegrenade_projectile", "HighExplosive" },
            { "molotov_projectile", "Molotov" },
            { "incendiarygrenade_projectile", "Molotov" },
            { "decoy_projectile", "Decoy" },
        };

    // e_utility_types value -> the item a player is given to reproduce it
    private static readonly Dictionary<string, string> UtilityToWeapon =
        new()
        {
            { "Smoke", "weapon_smokegrenade" },
            { "Flash", "weapon_flashbang" },
            { "HighExplosive", "weapon_hegrenade" },
            { "Molotov", "weapon_molotov" },
            { "Decoy", "weapon_decoy" },
        };

    // e_utility_types value -> the world model shown floating over a lineup's
    // stance, so a player can see WHAT to throw before walking to the spot.
    private static readonly Dictionary<string, string> UtilityToModel =
        new()
        {
            { "Smoke", "weapons/models/grenade/smokegrenade/weapon_smokegrenade.vmdl" },
            { "Flash", "weapons/models/grenade/flashbang/weapon_flashbang.vmdl" },
            { "HighExplosive", "weapons/models/grenade/hegrenade/weapon_hegrenade.vmdl" },
            { "Molotov", "weapons/models/grenade/molotov/weapon_molotov.vmdl" },
            { "Decoy", "weapons/models/grenade/decoy/weapon_decoy.vmdl" },
        };

    // Everything that has to be in the map's precache list. A model the server
    // did not precache renders as the ERROR model, and precache only runs at
    // map load -- so this list has to be handed over from the precache hook,
    // not at the moment something wants to draw one.
    public static IEnumerable<string> AllUtilityModels()
    {
        return UtilityToModel.Values;
    }

    // Learned from any projectile that actually flies, because the engine's own
    // answer beats a guess: CS2 renamed these out of CS:GO's
    // models/weapons/w_eq_* scheme, and a path wrong by one character renders
    // as the ERROR model with no other complaint. The table above is what gets
    // precached, so it is what a map starts with.
    private static readonly Dictionary<string, string> LearnedModels = new();

    public static void LearnUtilityModel(string utilityType, string? model)
    {
        if (string.IsNullOrEmpty(model) || !model.EndsWith(".vmdl"))
        {
            return;
        }

        LearnedModels[utilityType] = model;
    }

    public static string? ModelForUtilityType(string utilityType)
    {
        if (LearnedModels.TryGetValue(utilityType, out string? learned))
        {
            return learned;
        }

        return UtilityToModel.TryGetValue(utilityType, out string? model)
            ? model
            : null;
    }

    private static readonly HashSet<string> GrenadeWeapons =
        new()
        {
            "weapon_smokegrenade",
            "weapon_flashbang",
            "weapon_hegrenade",
            "weapon_molotov",
            "weapon_incgrenade",
            "weapon_decoy",
        };

    public static string? UtilityTypeForProjectile(string designerName)
    {
        return ProjectileToUtility.TryGetValue(designerName, out string? type) ? type : null;
    }

    // Shortest way round the circle between two angles.
    public static float AngleGap(float a, float b)
    {
        float gap = Math.Abs(a - b) % 360f;

        return gap > 180f ? 360f - gap : gap;
    }

    // CS2's view heights above the feet, standing and fully crouched.
    public const float StandingEyeHeight = 64f;
    public const float CrouchedEyeHeight = 46f;

    // How far outside those a recorded eye may sit and still be believed.
    private const float EyeHeightSlack = 2f;

    // How high the eye is, above the feet, when a throw is lined up.
    //
    // Thrown standing still, a grenade is released from where it was aimed, so
    // the eye it recorded IS the eye it was aimed from, crouched or standing.
    // A throw made in the air or on the move was aimed before either began, and
    // what it recorded at release is somewhere else: for those the stance says.
    public static float AimEyeHeight(LineupRecord lineup)
    {
        ThrowKeys keys = PracticeThrowKeys.For(lineup);
        float recorded = lineup.release.eye_position.z - lineup.release.feet_position.z;

        if (
            !keys.Jump
            && keys.Move.Count == 0
            && recorded >= CrouchedEyeHeight - EyeHeightSlack
            && recorded <= StandingEyeHeight + EyeHeightSlack
        )
        {
            return recorded;
        }

        return keys.Crouch ? CrouchedEyeHeight : StandingEyeHeight;
    }

    // The furthest down the game lets anybody look. It is short of straight
    // down, so the crosshair lands a little in front of the feet, not on them.
    public const float MaxPitchDegrees = 89f;

    // Where the crosshair lands on the floor, looking as far down as the game
    // allows while facing the way this throw is made. A mark on the feet sat
    // an inch behind it, where no crosshair could ever be put.
    public static Vec3 LookDownPoint(LineupRecord lineup, Vec3 feet)
    {
        float shortOf = (90f - MaxPitchDegrees) * MathF.PI / 180f;
        float ahead = AimEyeHeight(lineup) * MathF.Tan(shortOf);
        float yaw = lineup.release.yaw * MathF.PI / 180f;

        return new Vec3(
            feet.x + (MathF.Cos(yaw) * ahead),
            feet.y + (MathF.Sin(yaw) * ahead),
            feet.z
        );
    }

    // How wrong the crosshair is for this throw, in degrees: the worse of the
    // two axes, because being dead on the yaw does not help if the pitch is off.
    // The view angles that put the crosshair on a point from this eye, in
    // CS2's convention: yaw from +x towards +y, pitch negative looking up.
    public static (float yaw, float pitch) AnglesTo(Vec3 eye, Vec3 point)
    {
        Vec3 d = point - eye;

        return (
            MathF.Atan2(d.y, d.x) * 180f / MathF.PI,
            -MathF.Atan2(d.z, d.LengthXY()) * 180f / MathF.PI
        );
    }

    public static float AimError(float eyeYaw, float eyePitch, float yaw, float pitch)
    {
        return Math.Max(AngleGap(eyeYaw, yaw), AngleGap(eyePitch, pitch));
    }

    // 0 when the crosshair is inside the lineup's tolerance, 1 when it is a
    // long way outside, and a ramp between the two. What the reticle's colour
    // is a picture of: green means throw it, red means keep looking.
    public static float AimMiss(float error, float tolerance)
    {
        if (tolerance <= 0f)
        {
            tolerance = DefaultAimTolerance;
        }

        if (error <= tolerance)
        {
            return 0f;
        }

        // Red at the point where the crosshair is nowhere near, not at some
        // multiple of a tolerance that may itself be tiny -- otherwise a 0.1
        // degree lineup would read fully red one degree off, which is where
        // almost every attempt starts.
        float span = Math.Max(AimMissSpanDegrees - tolerance, 0.01f);

        return Math.Clamp((error - tolerance) / span, 0f, 1f);
    }

    // The same green-to-red idea as the aim, for where the player's feet are.
    // Position and angle are the two halves of a lineup and a player has no way
    // to tell which one they have wrong, so both say so the same way.
    public static float StanceMiss(float distance)
    {
        if (distance <= StanceToleranceUnits)
        {
            return 0f;
        }

        return Math.Clamp(
            (distance - StanceToleranceUnits) / (StanceMissSpanUnits - StanceToleranceUnits),
            0f,
            1f
        );
    }

    // Close enough to stand. Deliberately far tighter than SpotRadius, which
    // asks "are these the same place" -- this asks "are you ON it".
    public const float StanceToleranceUnits = 8f;

    // Fully red this far from the recorded spot.
    public const float StanceMissSpanUnits = 48f;

    // Which of the colour steps a miss lands on. Step 0 is reserved for a miss
    // of exactly zero -- inside tolerance -- so "the crosshair is green" and
    // "LINED UP" can never disagree: a naive miss*steps split would show full
    // green from over a degree out while the text still said no. Everything
    // outside tolerance ramps across the remaining steps.
    public static int MissBucket(float miss, int buckets)
    {
        if (miss <= 0f)
        {
            return 0;
        }

        return 1 + Math.Clamp((int)(miss * (buckets - 1)), 0, buckets - 2);
    }

    // How a player is told to move. Every value of eThrowTechnique must appear
    // here: the switch this replaced matched "Run" and "Walk" while the enum
    // says Running and Walking, and omitted WalkJump entirely -- so three of
    // eight techniques quietly instructed the player to STAND STILL for a
    // throw that only lands while moving.
    public static string TechniqueLabel(string? technique)
    {
        return technique switch
        {
            nameof(eThrowTechnique.Stationary) => "STAND STILL",
            nameof(eThrowTechnique.Walking) => "WALK AND THROW",
            nameof(eThrowTechnique.Running) => "RUN AND THROW",
            nameof(eThrowTechnique.Crouch) => "CROUCH THROW",
            nameof(eThrowTechnique.Jump) => "JUMP THROW",
            nameof(eThrowTechnique.RunJump) => "RUN + JUMP THROW",
            nameof(eThrowTechnique.WalkJump) => "WALK + JUMP THROW",
            nameof(eThrowTechnique.CrouchJump) => "CROUCH + JUMP THROW",
            _ => "STAND STILL",
        };
    }

    public static string StrengthLabel(string? strength)
    {
        return strength switch
        {
            nameof(eThrowStrength.Half) => "LEFT + RIGHT CLICK",
            nameof(eThrowStrength.Drop) => "RIGHT CLICK",
            _ => "LEFT CLICK",
        };
    }

    // Title Case, for the two panels that are read as prose rather than barked
    // as instructions. Shouting is reserved for the step line, which is the
    // only one telling the player to DO something -- a name and a technique
    // are just labels, and labels in block capitals are harder to read, not
    // more important. Only whitespace separates words, so "write-up" keeps its
    // lower half rather than becoming "Write-Up".
    public static string TitleCase(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        string[] words = text.Split(' ');

        for (int index = 0; index < words.Length; index += 1)
        {
            string word = words[index];

            if (word.Length == 0)
            {
                continue;
            }

            words[index] = char.ToUpperInvariant(word[0]) + word[1..].ToLowerInvariant();
        }

        return string.Join(" ", words);
    }

    // Captions are set in mono uppercase on wide tracking, and neither text
    // channel has letter-spacing, so the spacing goes into the string.
    public static string Tracked(string text)
    {
        return string.Join(" ", text.ToUpperInvariant().ToCharArray());
    }

    // The same tracking, for the HTML panel. Markup collapses runs of
    // whitespace, so the three spaces separating two words become one and the
    // words run together -- letter spacing survives and word spacing does not.
    public static string TrackedHtml(string text)
    {
        return Tracked(text).Replace(" ", "&nbsp;");
    }

    // A lineup that never said how precise it is.
    public const float DefaultAimTolerance = 0.35f;

    // Fully red this far off the recorded angle.
    public const float AimMissSpanDegrees = 6f;

    // Groups stance positions that are close enough to be the same place to
    // stand, and reports the distinct kinds of grenade thrown from each. What
    // floats over a spot answers "what do I bring here" -- so two smokes from
    // one position are one smoke, and a smoke plus a flash are two.
    public static List<(float x, float y, float z, List<string> types)> UtilityBySpot(
        IEnumerable<(float x, float y, float z, string utilityType)> throws,
        float radius,
        float height
    )
    {
        var spots = new List<(float x, float y, float z, List<string> types)>();

        foreach ((float x, float y, float z, string utilityType) throwFrom in throws)
        {
            List<string>? types = null;

            foreach ((float x, float y, float z, List<string> types) spot in spots)
            {
                float dx = spot.x - throwFrom.x;
                float dy = spot.y - throwFrom.y;

                if (
                    Math.Sqrt((dx * dx) + (dy * dy)) <= radius
                    && Math.Abs(spot.z - throwFrom.z) <= height
                )
                {
                    types = spot.types;
                    break;
                }
            }

            if (types == null)
            {
                types = new List<string>();
                spots.Add((throwFrom.x, throwFrom.y, throwFrom.z, types));
            }

            if (!types.Contains(throwFrom.utilityType))
            {
                types.Add(throwFrom.utilityType);
            }
        }

        return spots;
    }

    // Each side has its own firebomb, and the game never puts the other side's
    // in a player's hand.
    public static string? WeaponForUtilityType(string utilityType, bool isCt)
    {
        if (isCt && utilityType == "Molotov")
        {
            return "weapon_incgrenade";
        }

        return UtilityToWeapon.TryGetValue(utilityType, out string? weapon) ? weapon : null;
    }

    public static bool IsGrenadeWeapon(string designerName)
    {
        return GrenadeWeapons.Contains(designerName);
    }

    // What the grenade in a player's hand would record as, so a command that
    // takes no utility argument can read the intent off the loadout instead of
    // guessing at a smoke. weapon_incgrenade has no entry in the table above --
    // it is the CT molotov, and it is a Molotov lineup either way.
    public static string? UtilityTypeForWeapon(string designerName)
    {
        if (designerName == "weapon_incgrenade")
        {
            return "Molotov";
        }

        foreach ((string utilityType, string weapon) in UtilityToWeapon)
        {
            if (weapon == designerName)
            {
                return utilityType;
            }
        }

        return null;
    }

    // The API's spelling is the one that counts, and the mismatch that matters
    // is "HE": the demo parser emits it, the panel's enum does not have it, and
    // a wrong value here stores a lineup nobody can find rather than failing.
    private static readonly Dictionary<string, string> UtilityTypeAliases =
        new(StringComparer.OrdinalIgnoreCase)
        {
            { "HE", "HighExplosive" },
            { "HEGrenade", "HighExplosive" },
            { "HighExplosive", "HighExplosive" },
            { "Smoke", "Smoke" },
            { "SmokeGrenade", "Smoke" },
            { "Flash", "Flash" },
            { "Flashbang", "Flash" },
            { "Molotov", "Molotov" },
            { "Incendiary", "Molotov" },
            { "Decoy", "Decoy" },
        };

    public static string NormalizeUtilityType(string utilityType)
    {
        return UtilityTypeAliases.TryGetValue(utilityType, out string? normalized)
            ? normalized
            : utilityType;
    }

    // Everything a query could have meant, nearest first, so .next and .prev
    // walk the same set the player was thinking of. Resolve picks one out of
    // this; it does not narrow it further.
    /// <summary>
    /// Exact lookup, for a load the panel asked for rather than one a player
    /// typed. `.load` matches names loosely because a human is guessing at one;
    /// a panel already knows exactly which lineup it means, and picking a
    /// near-miss there would stand somebody on the wrong throw without saying
    /// so.
    ///
    /// Both keys are checked: a saved lineup is addressed by its panel `id`,
    /// and a scratch throw sent for a test has only the plugin-side
    /// `client_id`.
    /// </summary>
    public static LineupRecord? ById(IEnumerable<LineupRecord> lineups, string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return lineups.FirstOrDefault(lineup =>
            string.Equals(lineup.id, id, StringComparison.OrdinalIgnoreCase)
            || string.Equals(lineup.client_id, id, StringComparison.OrdinalIgnoreCase)
        );
    }

    /// <summary>
    /// Whether an id is one the panel owns a row for.
    ///
    /// A scratch throw -- a meta spot or a draft still being written, sent over
    /// for a test -- is deliberately given a non-uuid id so nothing downstream
    /// can mistake it for something it can load, edit or delete. That makes the
    /// shape of the id the only thing that has to be checked, and it is the
    /// same question on both sides of the wire: the panel rejects a
    /// practice-result whose lineup id is not a uuid.
    /// </summary>
    public static bool IsPanelId(string? id)
    {
        return !string.IsNullOrWhiteSpace(id) && Guid.TryParse(id, out _);
    }

    /// <summary>
    /// The radius a throw is judged against when the panel has not said.
    ///
    /// Mirrors the API's own default. Only ever reached for a throw the panel
    /// never sees -- everything with a row behind it is judged by the radius
    /// the panel hands back, because a number invented here would tell a player
    /// they missed a throw the panel counted.
    /// </summary>
    public const float FallbackSuccessRadius = 96f;

    /// <summary>
    /// A distance in source units, said the way a person would say it.
    ///
    /// "2171u, needs 96u" is two numbers in a unit nobody thinks in -- it does
    /// not say whether the throw was close or nowhere near, which is the only
    /// thing the line exists to answer. A source unit is three quarters of an
    /// inch, so the same throw is 41m out needing 1.8m, and 41-versus-2 is a
    /// verdict rather than a measurement.
    /// </summary>
    public const float MetresPerUnit = 0.01905f;

    public static string Metres(float units)
    {
        float metres = Math.Abs(units) * MetresPerUnit;

        // Under ten metres the decimal is the whole point: a smoke half a metre
        // off is a good throw and one three metres off is not, and both round
        // to the same whole number. Past that the decimal is noise.
        return metres < 10f
            ? $"{metres:0.0}m"
            : $"{metres:0}m";
    }

    public static List<LineupRecord> Filter(
        IEnumerable<LineupRecord> lineups,
        string query,
        Vec3? near = null
    )
    {
        IEnumerable<LineupRecord> matches = lineups;

        if (!string.IsNullOrWhiteSpace(query))
        {
            matches = matches.Where(lineup =>
                lineup.name.Contains(query, StringComparison.OrdinalIgnoreCase)
            );
        }

        if (near == null)
        {
            return matches.ToList();
        }

        Vec3 from = near.Value;

        return matches
            .OrderBy(lineup => (lineup.release.feet_position - from).Length())
            .ToList();
    }

    // Exact name, then unique prefix, then nearest to the player. Resolution
    // order matters: a player who typed the whole name should never be handed
    // something else because they happen to be standing next to another lineup.
    public static LineupRecord? Resolve(
        IEnumerable<LineupRecord> lineups,
        string query,
        Vec3? near = null
    )
    {
        var candidates = lineups.ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            LineupRecord? exact = candidates.FirstOrDefault(lineup =>
                string.Equals(lineup.name, query, StringComparison.OrdinalIgnoreCase)
            );
            if (exact != null)
            {
                return exact;
            }

            var prefixed = candidates
                .Where(lineup =>
                    lineup.name.StartsWith(query, StringComparison.OrdinalIgnoreCase)
                )
                .ToList();
            if (prefixed.Count == 1)
            {
                return prefixed[0];
            }

            var contained = candidates
                .Where(lineup =>
                    lineup.name.Contains(query, StringComparison.OrdinalIgnoreCase)
                )
                .ToList();
            if (contained.Count == 1)
            {
                return contained[0];
            }

            candidates = prefixed.Count > 0 ? prefixed : contained;
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        if (near == null)
        {
            return candidates[0];
        }

        Vec3 from = near.Value;
        return candidates
            .OrderBy(lineup => (lineup.release.feet_position - from).Length())
            .First();
    }
}
