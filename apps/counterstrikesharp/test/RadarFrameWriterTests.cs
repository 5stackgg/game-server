using System.Text;
using System.Text.Json;
using FiveStack.Enums;
using FiveStack.Utilities;
using Xunit;

// The api cleans every frame against this shape, and the Studio radar reads it.
public class RadarFrameWriterTests
{
    private static readonly Guid Match = Guid.Parse("6f1f7c39-6c69-4c7e-9b56-3c8a0b1f2d11");
    private static readonly Guid Map = Guid.Parse("0d7f6a1e-4b4f-4f39-9a0e-2a5e3c1b9f22");

    private static RadarPlayer Player(ulong steamId, int team, bool bomb = false)
    {
        return new RadarPlayer
        {
            SteamId = steamId,
            Team = team,
            Alive = true,
            Health = 87,
            X = -1234.6f,
            Y = 567.4f,
            Z = -160.2f,
            Yaw = -90.4f,
            Weapon = "weapon_ak47",
            Bomb = bomb,
            Defuser = team == 3,
        };
    }

    private static JsonElement Written(
        RadarBombState bomb,
        RadarPlayer[] players,
        RadarKill[]? kills = null
    )
    {
        RadarFrameWriter writer = new();

        ReadOnlySpan<byte> bytes = writer.Write(
            Match,
            Map,
            1_765_230_000_123,
            7,
            90,
            "de_mirage",
            players,
            bomb,
            kills ?? Array.Empty<RadarKill>()
        );

        return JsonDocument.Parse(Encoding.UTF8.GetString(bytes)).RootElement;
    }

    [Fact]
    public void TheMessageIsARadarEventForTheMatchAndMap()
    {
        JsonElement sent = Written(new RadarBombState(), new[] { Player(76561198000000001, 2) });

        Assert.Equal("radar", sent.GetProperty("event").GetString());
        JsonElement data = sent.GetProperty("data");
        Assert.Equal(Match.ToString(), data.GetProperty("matchId").GetString());
        Assert.Equal(Map.ToString(), data.GetProperty("match_map_id").GetString());
    }

    [Fact]
    public void AFrameCarriesTimeRoundDelayAndMap()
    {
        JsonElement frame = Written(new RadarBombState(), Array.Empty<RadarPlayer>())
            .GetProperty("data")
            .GetProperty("frame");

        Assert.Equal(1_765_230_000_123, frame.GetProperty("t").GetInt64());
        Assert.Equal(7, frame.GetProperty("r").GetInt32());
        Assert.Equal(90, frame.GetProperty("d").GetInt32());
        Assert.Equal("de_mirage", frame.GetProperty("m").GetString());
        Assert.Equal(JsonValueKind.Null, frame.GetProperty("b").ValueKind);
        Assert.Equal(0, frame.GetProperty("k").GetArrayLength());
    }

    [Fact]
    public void APlayerIsRoundedAndKeepsItsSteamIdAsText()
    {
        JsonElement player = Written(new RadarBombState(), new[] { Player(76561198000000001, 3) })
            .GetProperty("data")
            .GetProperty("frame")
            .GetProperty("p")[0];

        Assert.Equal(
            new[] { "id", "tm", "al", "hp", "x", "y", "z", "yaw", "w", "c4", "kit" },
            player.EnumerateObject().Select(property => property.Name).ToArray()
        );
        Assert.Equal("76561198000000001", player.GetProperty("id").GetString());
        Assert.Equal(3, player.GetProperty("tm").GetInt32());
        Assert.Equal(1, player.GetProperty("al").GetInt32());
        Assert.Equal(87, player.GetProperty("hp").GetInt32());
        Assert.Equal(-1235, player.GetProperty("x").GetInt32());
        Assert.Equal(567, player.GetProperty("y").GetInt32());
        Assert.Equal(-160, player.GetProperty("z").GetInt32());
        Assert.Equal(270, player.GetProperty("yaw").GetInt32());
        Assert.Equal("ak47", player.GetProperty("w").GetString());
        Assert.Equal(1, player.GetProperty("kit").GetInt32());
    }

    [Fact]
    public void ACarriedBombSaysWhoAndWhere()
    {
        RadarBombState bomb = new();
        bomb.Carried(100, 200, 10);

        JsonElement frame = Written(bomb, new[] { Player(76561198000000002, 2, bomb: true) })
            .GetProperty("data")
            .GetProperty("frame");

        Assert.Equal("carried", frame.GetProperty("b").GetProperty("s").GetString());
        Assert.Equal(100, frame.GetProperty("b").GetProperty("x").GetInt32());
        Assert.Equal(1, frame.GetProperty("p")[0].GetProperty("c4").GetInt32());
    }

    [Fact]
    public void APlantedBombHoldsUntilTheNextRound()
    {
        RadarBombState bomb = new();
        bomb.Planted(-300, -2100, -160);
        bomb.Dropped(0, 0, 0);
        bomb.Missing();

        Assert.Equal(eRadarBomb.Planted, bomb.State);
        Assert.Equal(-300, bomb.X);

        bomb.Exploded();
        Assert.Equal(eRadarBomb.Exploded, bomb.State);

        bomb.RoundStarted();
        Assert.Equal(eRadarBomb.None, bomb.State);
    }

    [Fact]
    public void AKillCarriesBothEndsOfTheAngle()
    {
        RadarKill kill = new()
        {
            Time = 1_765_230_000_000,
            Attacker = 76561198000000001,
            Victim = 76561198000000002,
            Weapon = "awp",
            Headshot = true,
            HasAttackerPosition = true,
            AttackerX = 10,
            AttackerY = 20,
            AttackerZ = 30,
            VictimX = 40,
            VictimY = 50,
            VictimZ = 60,
        };

        JsonElement sent = Written(new RadarBombState(), Array.Empty<RadarPlayer>(), new[] { kill })
            .GetProperty("data")
            .GetProperty("frame")
            .GetProperty("k")[0];

        Assert.Equal("76561198000000001", sent.GetProperty("a").GetString());
        Assert.Equal("76561198000000002", sent.GetProperty("v").GetString());
        Assert.Equal("awp", sent.GetProperty("w").GetString());
        Assert.Equal(1, sent.GetProperty("hs").GetInt32());
        Assert.Equal(10, sent.GetProperty("ax").GetInt32());
        Assert.Equal(60, sent.GetProperty("vz").GetInt32());
    }

    [Fact]
    public void AWorldKillHasNoAttacker()
    {
        RadarKill kill = new() { Victim = 76561198000000002, Weapon = "world" };

        JsonElement sent = Written(new RadarBombState(), Array.Empty<RadarPlayer>(), new[] { kill })
            .GetProperty("data")
            .GetProperty("frame")
            .GetProperty("k")[0];

        Assert.Equal(JsonValueKind.Null, sent.GetProperty("a").ValueKind);
        Assert.False(sent.TryGetProperty("ax", out _));
    }

    [Fact]
    public void KillsStopAtCapacity()
    {
        RadarKills kills = new();

        for (int i = 0; i < RadarKills.Capacity + 5; i++)
        {
            kills.Add(new RadarKill { Victim = (ulong)i });
        }

        Assert.Equal(RadarKills.Capacity, kills.Count);

        kills.Clear();
        Assert.Equal(0, kills.Pending.Length);
    }

    [Fact]
    public void TheWriterReusesItsBufferBetweenFrames()
    {
        RadarFrameWriter writer = new();
        RadarBombState bomb = new();

        int first = writer
            .Write(Match, Map, 1, 1, 90, "de_mirage", new[] { Player(1, 2), Player(2, 3) }, bomb, default)
            .Length;
        int second = writer
            .Write(Match, Map, 2, 1, 90, "de_mirage", new[] { Player(1, 2) }, bomb, default)
            .Length;

        Assert.True(second < first);
    }

    [Theory]
    [InlineData(eMapStatus.Knife, true)]
    [InlineData(eMapStatus.Live, true)]
    [InlineData(eMapStatus.Overtime, true)]
    [InlineData(eMapStatus.Paused, true)]
    [InlineData(eMapStatus.Warmup, false)]
    [InlineData(eMapStatus.WaitingForTV, false)]
    [InlineData(eMapStatus.Finished, false)]
    public void OnlyAPlayedMapStreams(eMapStatus status, bool streams)
    {
        Assert.Equal(streams, RadarFrameWriter.Streams(status));
    }
}
