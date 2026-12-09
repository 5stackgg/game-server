using System.Buffers;
using System.Text.Json;
using FiveStack.Enums;

namespace FiveStack.Utilities;

public struct RadarPlayer
{
    public ulong SteamId;
    public int Team;
    public bool Alive;
    public int Health;
    public float X;
    public float Y;
    public float Z;
    public float Yaw;
    public string? Weapon;
    public bool Bomb;
    public bool Defuser;
}

public struct RadarKill
{
    public long Time;
    public ulong Attacker;
    public ulong Victim;
    public string? Weapon;
    public bool Headshot;
    public bool HasAttackerPosition;
    public float AttackerX;
    public float AttackerY;
    public float AttackerZ;
    public float VictimX;
    public float VictimY;
    public float VictimZ;
}

// Kills land between frames, from the game event, and go out with the next one.
public sealed class RadarKills
{
    public const int Capacity = 16;

    private readonly RadarKill[] _kills = new RadarKill[Capacity];

    public int Count { get; private set; }

    public void Add(RadarKill kill)
    {
        if (Count >= Capacity)
        {
            return;
        }

        _kills[Count++] = kill;
    }

    public ReadOnlySpan<RadarKill> Pending => _kills.AsSpan(0, Count);

    public void Clear()
    {
        Count = 0;
    }
}

// Planted, defused and exploded come from the game's events and hold until the
// next round starts; carried and dropped are read off the C4 every frame.
public sealed class RadarBombState
{
    public eRadarBomb State { get; private set; } = eRadarBomb.None;

    public float X { get; private set; }

    public float Y { get; private set; }

    public float Z { get; private set; }

    public bool Settled =>
        State == eRadarBomb.Planted
        || State == eRadarBomb.Defused
        || State == eRadarBomb.Exploded;

    public void RoundStarted()
    {
        State = eRadarBomb.None;
    }

    public void Planted(float x, float y, float z)
    {
        State = eRadarBomb.Planted;
        X = x;
        Y = y;
        Z = z;
    }

    public void Defused()
    {
        State = eRadarBomb.Defused;
    }

    public void Exploded()
    {
        State = eRadarBomb.Exploded;
    }

    public void Carried(float x, float y, float z)
    {
        Seen(eRadarBomb.Carried, x, y, z);
    }

    public void Dropped(float x, float y, float z)
    {
        Seen(eRadarBomb.Dropped, x, y, z);
    }

    public void Missing()
    {
        if (!Settled)
        {
            State = eRadarBomb.None;
        }
    }

    private void Seen(eRadarBomb state, float x, float y, float z)
    {
        if (Settled)
        {
            return;
        }

        State = state;
        X = x;
        Y = y;
        Z = z;
    }
}

// One positions frame for the Studio radar, written straight into a reused
// buffer so the four frames a second allocate nothing of their own. Numbers are
// rounded to whole units and degrees: the radar draws at a few world units per
// pixel, so anything finer is bytes nobody sees.
public sealed class RadarFrameWriter
{
    public const float IntervalSeconds = 0.25f;

    public const int MaxPlayers = 24;

    public const string Event = "radar";

    private static readonly JsonEncodedText EventKey = JsonEncodedText.Encode("event");
    private static readonly JsonEncodedText EventName = JsonEncodedText.Encode(Event);
    private static readonly JsonEncodedText DataKey = JsonEncodedText.Encode("data");
    private static readonly JsonEncodedText MatchKey = JsonEncodedText.Encode("matchId");
    private static readonly JsonEncodedText MapIdKey = JsonEncodedText.Encode("match_map_id");
    private static readonly JsonEncodedText FrameKey = JsonEncodedText.Encode("frame");
    private static readonly JsonEncodedText TimeKey = JsonEncodedText.Encode("t");
    private static readonly JsonEncodedText RoundKey = JsonEncodedText.Encode("r");
    private static readonly JsonEncodedText DelayKey = JsonEncodedText.Encode("d");
    private static readonly JsonEncodedText MapKey = JsonEncodedText.Encode("m");
    private static readonly JsonEncodedText PlayersKey = JsonEncodedText.Encode("p");
    private static readonly JsonEncodedText IdKey = JsonEncodedText.Encode("id");
    private static readonly JsonEncodedText TeamKey = JsonEncodedText.Encode("tm");
    private static readonly JsonEncodedText AliveKey = JsonEncodedText.Encode("al");
    private static readonly JsonEncodedText HealthKey = JsonEncodedText.Encode("hp");
    private static readonly JsonEncodedText XKey = JsonEncodedText.Encode("x");
    private static readonly JsonEncodedText YKey = JsonEncodedText.Encode("y");
    private static readonly JsonEncodedText ZKey = JsonEncodedText.Encode("z");
    private static readonly JsonEncodedText YawKey = JsonEncodedText.Encode("yaw");
    private static readonly JsonEncodedText WeaponKey = JsonEncodedText.Encode("w");
    private static readonly JsonEncodedText BombKey = JsonEncodedText.Encode("c4");
    private static readonly JsonEncodedText DefuserKey = JsonEncodedText.Encode("kit");
    private static readonly JsonEncodedText BombStateKey = JsonEncodedText.Encode("b");
    private static readonly JsonEncodedText StateKey = JsonEncodedText.Encode("s");
    private static readonly JsonEncodedText KillsKey = JsonEncodedText.Encode("k");
    private static readonly JsonEncodedText AttackerKey = JsonEncodedText.Encode("a");
    private static readonly JsonEncodedText VictimKey = JsonEncodedText.Encode("v");
    private static readonly JsonEncodedText HeadshotKey = JsonEncodedText.Encode("hs");
    private static readonly JsonEncodedText AttackerXKey = JsonEncodedText.Encode("ax");
    private static readonly JsonEncodedText AttackerYKey = JsonEncodedText.Encode("ay");
    private static readonly JsonEncodedText AttackerZKey = JsonEncodedText.Encode("az");
    private static readonly JsonEncodedText VictimXKey = JsonEncodedText.Encode("vx");
    private static readonly JsonEncodedText VictimYKey = JsonEncodedText.Encode("vy");
    private static readonly JsonEncodedText VictimZKey = JsonEncodedText.Encode("vz");

    private static readonly JsonEncodedText[] BombStates =
    {
        JsonEncodedText.Encode("none"),
        JsonEncodedText.Encode("carried"),
        JsonEncodedText.Encode("dropped"),
        JsonEncodedText.Encode("planted"),
        JsonEncodedText.Encode("defused"),
        JsonEncodedText.Encode("exploded"),
    };

    private readonly ArrayBufferWriter<byte> _buffer = new(4096);
    private readonly Utf8JsonWriter _json;

    public RadarFrameWriter()
    {
        _json = new Utf8JsonWriter(_buffer);
    }

    public static bool Streams(eMapStatus status)
    {
        return status == eMapStatus.Knife
            || status == eMapStatus.Live
            || status == eMapStatus.Overtime
            || status == eMapStatus.Paused;
    }

    public static ReadOnlySpan<char> WeaponName(string? designerName)
    {
        if (string.IsNullOrEmpty(designerName))
        {
            return ReadOnlySpan<char>.Empty;
        }

        ReadOnlySpan<char> name = designerName.AsSpan();

        return name.StartsWith("weapon_", StringComparison.Ordinal) ? name[7..] : name;
    }

    public ReadOnlySpan<byte> Write(
        Guid matchId,
        Guid mapId,
        long serverTimeMs,
        int round,
        int tvDelay,
        string map,
        ReadOnlySpan<RadarPlayer> players,
        RadarBombState bomb,
        ReadOnlySpan<RadarKill> kills
    )
    {
        _buffer.ResetWrittenCount();
        _json.Reset(_buffer);

        _json.WriteStartObject();
        _json.WriteString(EventKey, EventName);
        _json.WriteStartObject(DataKey);
        _json.WriteString(MatchKey, matchId);
        _json.WriteString(MapIdKey, mapId);
        _json.WriteStartObject(FrameKey);
        _json.WriteNumber(TimeKey, serverTimeMs);
        _json.WriteNumber(RoundKey, round);
        _json.WriteNumber(DelayKey, tvDelay);
        _json.WriteString(MapKey, map);

        _json.WriteStartArray(PlayersKey);
        foreach (RadarPlayer player in players)
        {
            _json.WriteStartObject();
            WriteSteamId(IdKey, player.SteamId);
            _json.WriteNumber(TeamKey, player.Team);
            _json.WriteNumber(AliveKey, player.Alive ? 1 : 0);
            _json.WriteNumber(HealthKey, Math.Clamp(player.Health, 0, 100));
            _json.WriteNumber(XKey, Whole(player.X));
            _json.WriteNumber(YKey, Whole(player.Y));
            _json.WriteNumber(ZKey, Whole(player.Z));
            _json.WriteNumber(YawKey, Degrees(player.Yaw));
            _json.WriteString(WeaponKey, WeaponName(player.Weapon));
            _json.WriteNumber(BombKey, player.Bomb ? 1 : 0);
            _json.WriteNumber(DefuserKey, player.Defuser ? 1 : 0);
            _json.WriteEndObject();
        }
        _json.WriteEndArray();

        if (bomb.State == eRadarBomb.None)
        {
            _json.WriteNull(BombStateKey);
        }
        else
        {
            _json.WriteStartObject(BombStateKey);
            _json.WriteString(StateKey, BombStates[(int)bomb.State]);
            _json.WriteNumber(XKey, Whole(bomb.X));
            _json.WriteNumber(YKey, Whole(bomb.Y));
            _json.WriteNumber(ZKey, Whole(bomb.Z));
            _json.WriteEndObject();
        }

        _json.WriteStartArray(KillsKey);
        foreach (RadarKill kill in kills)
        {
            _json.WriteStartObject();
            _json.WriteNumber(TimeKey, kill.Time);
            if (kill.Attacker == 0)
            {
                _json.WriteNull(AttackerKey);
            }
            else
            {
                WriteSteamId(AttackerKey, kill.Attacker);
            }
            WriteSteamId(VictimKey, kill.Victim);
            _json.WriteString(WeaponKey, WeaponName(kill.Weapon));
            _json.WriteNumber(HeadshotKey, kill.Headshot ? 1 : 0);
            if (kill.HasAttackerPosition)
            {
                _json.WriteNumber(AttackerXKey, Whole(kill.AttackerX));
                _json.WriteNumber(AttackerYKey, Whole(kill.AttackerY));
                _json.WriteNumber(AttackerZKey, Whole(kill.AttackerZ));
            }
            _json.WriteNumber(VictimXKey, Whole(kill.VictimX));
            _json.WriteNumber(VictimYKey, Whole(kill.VictimY));
            _json.WriteNumber(VictimZKey, Whole(kill.VictimZ));
            _json.WriteEndObject();
        }
        _json.WriteEndArray();

        _json.WriteEndObject();
        _json.WriteEndObject();
        _json.WriteEndObject();
        _json.Flush();

        return _buffer.WrittenSpan;
    }

    private void WriteSteamId(JsonEncodedText key, ulong steamId)
    {
        Span<char> digits = stackalloc char[20];
        steamId.TryFormat(digits, out int written);
        _json.WriteString(key, digits[..written]);
    }

    private static int Whole(float value)
    {
        return float.IsFinite(value) ? (int)MathF.Round(value) : 0;
    }

    // CS2 hands yaw back anywhere in -180..180, and sometimes past it.
    private static int Degrees(float yaw)
    {
        if (!float.IsFinite(yaw))
        {
            return 0;
        }

        int whole = (int)MathF.Round(yaw) % 360;

        return whole < 0 ? whole + 360 : whole;
    }
}
