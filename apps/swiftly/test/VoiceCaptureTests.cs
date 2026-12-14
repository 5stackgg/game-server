using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using FiveStack;
using FiveStack.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.NetMessages;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.ProtobufDefinitions;
using Xunit;

[Collection(FakeServerCollection.Name)]
public sealed class VoiceCaptureTests : IDisposable
{
    private const string Stranger = "76561198000000077";

    private sealed record Said(uint Tick, ulong SteamId, byte Format, uint SampleRate, byte[] Audio);

    private readonly FakeServer _server = new(eMapStatus.Warmup);

    public VoiceCaptureTests()
    {
        _server.Data.options.record_voice = true;

        foreach (string player in Players)
        {
            _server.Member(player).voice_opted_out = false;
        }
    }

    private static string[] Players =>
        [FakeServer.Player1, FakeServer.Player2, FakeServer.Player3, FakeServer.Player4];

    public void Dispose()
    {
        _server.Voice.Stop().Wait();
        _server.Dispose();
    }

    [Fact]
    public void AMatchThatDoesNotAsk_HasNoHook()
    {
        _server.Data.options.record_voice = false;

        _server.GoLive();

        Assert.False(_server.Microphones.Hooked);
        Assert.DoesNotContain("voice.recorded", _server.Told(_server.Player(FakeServer.Player1)));
        Assert.Empty(_server.VoiceLog.Warnings);
    }

    [Theory]
    [InlineData(eMapStatus.Overtime, true)]
    [InlineData(eMapStatus.Paused, true)]
    [InlineData(eMapStatus.Warmup, false)]
    [InlineData(eMapStatus.WaitingForTV, false)]
    public void ItListensOnlyWhileTheMapIsPlayed(eMapStatus next, bool listens)
    {
        _server.Voice.Refresh();
        Assert.False(_server.Microphones.Hooked);

        _server.GoLive();
        Assert.True(_server.Microphones.Hooked);

        _server.Match.UpdateMapStatus(next);
        Assert.Equal(listens, _server.Microphones.Hooked);
    }

    [Fact]
    public void AnotherMap_StopsIt()
    {
        _server.GoLive();

        _server.Demos.MapLoaded();
        _server.Voice.Refresh();

        Assert.False(_server.Microphones.Hooked);
    }

    [Fact]
    public void AMatchThatIsTakenOffTheServer_StopsIt()
    {
        System.Environment.SetEnvironmentVariable("RELAY_DOMAIN", "");
        _server.GoLive();
        Assert.True(_server.Microphones.Hooked);

        try
        {
            _server.Match.Reset();
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("RELAY_DOMAIN", null);
        }

        Assert.False(_server.Microphones.Hooked);
    }

    [Fact]
    public async Task TheFileIsTheFormatTheDemoParserReads()
    {
        _server.GoLive();
        _server.ServerTick = 70_000;
        Say(FakeServer.Player1, Message([1, 2, 3]));
        _server.ServerTick = 70_002;
        Say(FakeServer.Player3, Message([9], VoiceDataFormat_t.VOICEDATA_FORMAT_STEAM, 24_000));

        byte[] expected =
        [
            .. "5SVOICE1"u8,
            .. new byte[] { 0x70, 0x11, 0x01, 0x00 },
            .. BitConverter.GetBytes(76561198000000001UL),
            2,
            .. new byte[] { 0x80, 0xBB, 0x00, 0x00 },
            .. new byte[] { 0x03, 0x00 },
            1,
            2,
            3,
            .. new byte[] { 0x72, 0x11, 0x01, 0x00 },
            .. BitConverter.GetBytes(76561198000000003UL),
            0,
            .. new byte[] { 0xC0, 0x5D, 0x00, 0x00 },
            .. new byte[] { 0x01, 0x00 },
            9,
        ];

        Assert.Equal(expected, await Written());
        Assert.Equal($"{_server.Demos.Recording}.voice", VoicePath);
    }

    [Fact]
    public async Task OnlyPlayersOfTheTwoLineupsAreKept()
    {
        _server.Join(Stranger, Team.CT);
        _server.Staff(FakeServer.Coach, Team.CT);
        Fake.From(_server.Player(FakeServer.Player2).Controller).Values["Team"] = Team.Spectator;
        _server.GoLive();

        foreach (string speaker in (string[])[.. Players, Stranger, FakeServer.Coach])
        {
            Say(speaker, Message([1]));
        }

        Assert.Equal(
            [FakeServer.Player1, FakeServer.Player3, FakeServer.Player4],
            (await Kept()).Select(said => said.SteamId.ToString())
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task OnlyAPlayerTheApiSaysDidNotOptOut_IsKept(bool? optedOut)
    {
        _server.Member(FakeServer.Player1).voice_opted_out = optedOut;
        _server.GoLive();

        Say(FakeServer.Player1, Message([1]));
        Say(FakeServer.Player2, Message([2]));

        Assert.Equal([2], (await Kept()).Select(said => said.Audio[0]));
        Assert.DoesNotContain("voice.recorded", _server.Told(_server.Player(FakeServer.Player1)));
    }

    [Fact]
    public async Task OptingOutInTheMiddleOfAMap_StopsIt()
    {
        _server.GoLive();
        Say(FakeServer.Player1, Message([1]));

        _server.Member(FakeServer.Player1).voice_opted_out = true;
        _server.Refetch();
        Say(FakeServer.Player1, Message([2]));
        Say(FakeServer.Player2, Message([3]));

        Assert.Equal([1, 3], (await Kept()).Select(said => said.Audio[0]));
    }

    [Fact]
    public async Task AMutedPlayer_IsNotKept()
    {
        _server.GoLive();
        _server.Player(FakeServer.Player1).VoiceFlags = VoiceFlagValue.Muted;

        Say(FakeServer.Player1, Message([1]));

        Assert.Empty(await Kept());
    }

    [Fact]
    public async Task APlayerIsToldBeforeTheyAreKept()
    {
        _server.Leave(FakeServer.Player1);
        _server.GoLive();
        Assert.Contains("voice.recorded", _server.Told(_server.Player(FakeServer.Player2)));

        IPlayer late = _server.Join(FakeServer.Player1, Team.CT);
        Say(FakeServer.Player1, Message([1]));
        Assert.DoesNotContain("voice.recorded", _server.Told(late));

        _server.Voice.Refresh();
        Say(FakeServer.Player1, Message([2]));
        _server.Voice.Refresh();

        Assert.Equal(["voice.recorded"], _server.Told(late));
        Assert.Equal([2], (await Kept()).Select(said => said.Audio[0]));
    }

    [Theory]
    [InlineData("FiveStack.Events/PlayerConnected.cs", "_core.Scheduler.NextTick(_voiceCapture.Refresh);")]
    [InlineData("FiveStack.Events/MapChange.cs", "_gameDemos.MapLoaded();\n        _voiceCapture.Refresh();")]
    [InlineData("FiveStack.cs", "_voiceCapture.Stop().Wait(VoiceSaveWait);")]
    public void ItHearsOfAJoinAMapAndAnUnload(string file, string call)
    {
        Assert.Contains(call, File.ReadAllText(Path.Combine(SourceDir(), file)));
    }

    private static string SourceDir([CallerFilePath] string thisFile = "")
    {
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "src"));
    }

    [Fact]
    public async Task EachOpusPacketOfAMessage_IsItsOwnRecord()
    {
        _server.GoLive();

        Say(FakeServer.Player1, Message([1, 2, 3, 4, 5, 6], offsets: [2, 3, 6, 0], packets: 3));

        Assert.Equal([[1, 2], [3], [4, 5, 6]], (await Kept()).Select(said => said.Audio));
    }

    [Theory]
    [InlineData(new uint[] { 2 })]
    [InlineData(new uint[] { 2, 2 })]
    [InlineData(new uint[] { 2, 3 })]
    [InlineData(new uint[] { 2, 9 })]
    public async Task AMessageWhosePacketsDoNotAddUp_IsDroppedAndCounted(uint[] offsets)
    {
        _server.GoLive();

        Say(FakeServer.Player1, Message([1, 2, 3, 4], offsets: offsets, packets: 2));

        Assert.Empty(await Kept());
        Assert.Contains(_server.VoiceLog.Lines, line => line.Contains("0 packets kept, 0 over the limits, 2 unreadable"));
    }

    [Fact]
    public void AMessageIsNeverChanged()
    {
        List<string> touched = new();
        CCLCMsg_VoiceData silent = Message(null);
        CCLCMsg_VoiceData spoken = Message([1, 2], offsets: [1, 2], packets: 2);

        foreach (object part in (object[])[silent, spoken, spoken.Audio, spoken.Audio.PacketOffsets])
        {
            Func<string, object?[], object?>? answer = Fake.From(part).On;
            Fake.From(part).On = (name, args) =>
            {
                touched.Add(part == silent ? $"silent {name}" : name);
                return answer?.Invoke(name, args);
            };
        }

        _server.GoLive();

        Assert.Equal(HookResult.Continue, _server.Microphones.Say(_server.Slot(FakeServer.Player1), silent));
        Assert.Equal(HookResult.Continue, _server.Microphones.Say(_server.Slot(FakeServer.Player1), spoken));
        Assert.Contains("get_VoiceData", touched);
        Assert.DoesNotContain("silent get_Audio", touched);
        Assert.All(touched, name => Assert.Contains("get_", name));
    }

    [Fact]
    public async Task APlayerWhoSendsTooMuch_IsCutOffAndCounted()
    {
        _server.GoLive();

        for (int at = 0; at < VoiceCapture.MaxPacketsPerSecond + 50; at++)
        {
            Say(FakeServer.Player1, Message([1]));
        }

        Say(FakeServer.Player2, Message(new byte[VoiceCapture.MaxMessageBytes + 1]));
        Say(FakeServer.Player3, Message([3]));

        List<Said> kept = await Kept();

        Assert.InRange(
            kept.Count(said => said.SteamId.ToString() == FakeServer.Player1),
            VoiceCapture.MaxPacketsPerSecond,
            VoiceCapture.MaxPacketsPerSecond + 49
        );
        Assert.DoesNotContain(kept, said => said.SteamId.ToString() == FakeServer.Player2);
        Assert.Contains(kept, said => said.SteamId.ToString() == FakeServer.Player3);
        Assert.DoesNotContain(_server.VoiceLog.Lines, line => line.Contains(" 0 over the limits"));
    }

    [Fact]
    public async Task ARoundPlayedAgain_KeepsWhatWasSaidBothTimes()
    {
        _server.GoLive();
        Say(FakeServer.Player1, Message([1]));

        _server.Match.UpdateMapStatus(eMapStatus.Warmup);
        Say(FakeServer.Player1, Message([2]));
        _server.Match.UpdateMapStatus(eMapStatus.Live);
        Say(FakeServer.Player1, Message([3]));

        Assert.Equal([1, 3], (await Kept()).Select(said => said.Audio[0]));
    }

    [Fact]
    public async Task AFileThatCannotBeWritten_CostsOnlyTheVoice()
    {
        _server.GoLive();
        await _server.Voice.Stop();
        File.Delete(VoicePath);
        Directory.CreateDirectory(VoicePath);

        _server.Voice.Refresh();
        await ((VoiceFile)FakeServer.Get(_server.Voice, "_file")!).Written;
        Assert.Equal(HookResult.Continue, _server.Microphones.Say(_server.Slot(FakeServer.Player1), Message([1])));
        _server.Voice.Refresh();

        Assert.False(_server.Microphones.Hooked);
        Assert.Single(_server.VoiceLog.Warnings);
        Assert.Equal(eMapStatus.Live, _server.Match.GetCurrentMapStatus());
        Assert.NotNull(_server.Demos.Recording);
        Assert.DoesNotContain("tv_stoprecord", _server.Commands);
    }

    [Fact]
    public void APacketThatThrows_CostsOnlyTheVoice()
    {
        CCLCMsg_VoiceData message = Message([1]);
        Fake.From(message).On = (_, _) => throw new InvalidOperationException("not a message");
        _server.GoLive();

        Assert.Equal(HookResult.Continue, _server.Microphones.Say(_server.Slot(FakeServer.Player1), message));
        _server.Voice.Refresh();

        Assert.False(_server.Microphones.Hooked);
        Assert.Single(_server.VoiceLog.Warnings);
        Assert.NotNull(_server.Demos.Recording);
    }

    [Fact]
    public void ADemoStartedBeforeThePluginLoaded_HasNoVoiceAndSaysSoOnce()
    {
        _server.Match.UpdateMapStatus(eMapStatus.Live);
        _server.Tick();
        _server.Match.UpdateMapStatus(eMapStatus.Paused);
        _server.Match.UpdateMapStatus(eMapStatus.Live);
        _server.Tick();

        Assert.False(_server.Microphones.Hooked);
        Assert.Single(_server.VoiceLog.Warnings);
    }

    [Fact]
    public async Task TheFileNeverGrowsPastItsLimit()
    {
        string path = Path.Join(_server.GameDirectory, "full.voice");

        using (FileStream full = File.Create(path))
        {
            full.SetLength(VoiceFile.MaxFileBytes - 100);
        }

        VoiceFile file = new(path, NullLogger.Instance, Task.CompletedTask);
        Assert.True(SpinWait.SpinUntil(() => (long)FakeServer.Get(file, "_fileBytes")! > 0, 5000));

        Assert.True(file.Add(Packet(60)));
        Assert.False(file.Add(Packet(60)));

        await file.Close();
        Assert.Equal(VoiceFile.MaxFileBytes - 100 + 79, new FileInfo(path).Length);
    }

    [Fact]
    public async Task ADiskThatIsStuck_HoldsOnlySoMuch()
    {
        TaskCompletionSource stuck = new();
        VoiceFile file = new(
            Path.Join(_server.GameDirectory, "stuck.voice"),
            NullLogger.Instance,
            stuck.Task
        );
        int held = 0;

        while (held < 1000 && file.Add(Packet(8000)))
        {
            held++;
        }

        Assert.Equal(VoiceFile.MaxQueuedBytes / 8019, held);

        stuck.SetResult();
        await file.Close();
    }

    [Fact]
    public async Task WhatIsSaidReachesTheDiskDuringTheMap()
    {
        _server.GoLive();
        Say(FakeServer.Player1, Message([1]));
        string path = VoicePath;

        for (int wait = 0; wait < 100 && (!File.Exists(path) || new FileInfo(path).Length < 28); wait++)
        {
            await Task.Delay(100);
        }

        Assert.True(_server.Microphones.Hooked);
        Assert.Equal(28, new FileInfo(path).Length);
    }

    [Fact]
    public async Task TheDemoIsUploadedBeforeItsVoice()
    {
        using HttpListener api = new();
        string address = $"http://127.0.0.1:{FreePort()}";
        api.Prefixes.Add($"{address}/");
        api.Start();
        List<string> uploaded = new();
        Task answering = Answer(api, address, uploaded);

        System.Environment.SetEnvironmentVariable("DEMOS_DOMAIN", address);
        System.Environment.SetEnvironmentVariable("SERVER_ID", "server");
        System.Environment.SetEnvironmentVariable("SERVER_API_PASSWORD", "password");

        try
        {
            _server.GoLive();
            Say(FakeServer.Player1, Message([1]));
            await _server.Voice.Stop();
            string[] files = [VoicePath, $"{_server.Demos.Recording}.dem", $"{_server.Demos.Recording}0.voice"];
            File.WriteAllText(files[1], "a demo");
            File.WriteAllText(files[2], "more voice");

            await _server.Demos.UploadDemos();

            Assert.Equal(3, uploaded.Count);
            Assert.EndsWith(".dem", uploaded[0]);
            Assert.All(files, file => Assert.False(File.Exists(file)));
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("DEMOS_DOMAIN", null);
            System.Environment.SetEnvironmentVariable("SERVER_ID", null);
            System.Environment.SetEnvironmentVariable("SERVER_API_PASSWORD", null);
            api.Stop();
            await answering;
        }
    }

    private static int FreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();

        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task Answer(HttpListener api, string address, List<string> uploaded)
    {
        try
        {
            while (true)
            {
                HttpListenerContext call = await api.GetContextAsync();
                string body = await new StreamReader(call.Request.InputStream).ReadToEndAsync();

                if (call.Request.Url!.AbsolutePath.EndsWith("/pre-signed"))
                {
                    call.Response.OutputStream.Write(
                        JsonSerializer.SerializeToUtf8Bytes(new { presignedUrl = $"{address}/bucket" })
                    );
                }
                else if (call.Request.Url.AbsolutePath.EndsWith("/uploaded"))
                {
                    uploaded.Add(JsonDocument.Parse(body).RootElement.GetProperty("demo").GetString()!);
                }

                call.Response.Close();
            }
        }
        catch (Exception) when (!api.IsListening) { }
    }

    private string VoicePath => $"{_server.Demos.Recording}.voice";

    private void Say(string steamId, CCLCMsg_VoiceData message)
    {
        _server.Microphones.Say(_server.Slot(steamId), message);
    }

    private static VoicePacket Packet(int bytes)
    {
        return new VoicePacket(1, 2, 2, 48_000, new byte[bytes]);
    }

    private async Task<byte[]> Written()
    {
        await _server.Voice.Stop();

        return await File.ReadAllBytesAsync(VoicePath);
    }

    private async Task<List<Said>> Kept()
    {
        byte[] file = await Written();
        Assert.Equal("5SVOICE1", Encoding.ASCII.GetString(file, 0, 8));

        List<Said> kept = new();
        int at = 8;

        while (at < file.Length)
        {
            ReadOnlySpan<byte> record = file.AsSpan(at);
            int length = BinaryPrimitives.ReadUInt16LittleEndian(record[17..]);
            kept.Add(
                new Said(
                    BinaryPrimitives.ReadUInt32LittleEndian(record),
                    BinaryPrimitives.ReadUInt64LittleEndian(record[4..]),
                    record[12],
                    BinaryPrimitives.ReadUInt32LittleEndian(record[13..]),
                    record.Slice(19, length).ToArray()
                )
            );
            at += 19 + length;
        }

        return kept;
    }

    private static CCLCMsg_VoiceData Message(
        byte[]? audio,
        VoiceDataFormat_t format = VoiceDataFormat_t.VOICEDATA_FORMAT_OPUS,
        uint sampleRate = 48_000,
        uint[]? offsets = null,
        uint packets = 1
    )
    {
        return Fake.Of<CCLCMsg_VoiceData>(message =>
        {
            message.Values["Accessor"] = Fake.Of<IProtobufAccessor>(accessor =>
                accessor.On = (name, args) => name == "HasField" && (string)args[0]! == "audio" && audio != null
            );
            message.Values["Audio"] = Fake.Of<CMsgVoiceAudio>(voice =>
            {
                voice.Values["Format"] = format;
                voice.Values["VoiceData"] = audio;
                voice.Values["SampleRate"] = sampleRate;
                voice.Values["NumPackets"] = packets;
                voice.Values["PacketOffsets"] = Fake.Of<IProtobufRepeatedFieldValueType<uint>>(field =>
                    field.On = (name, args) =>
                        name switch
                        {
                            "get_Count" => offsets?.Length ?? 0,
                            "get_Item" => offsets![(int)args[0]!],
                            _ => null,
                        }
                );
            });
        });
    }
}
