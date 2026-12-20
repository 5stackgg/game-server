using System.Buffers.Binary;
using System.Collections.Concurrent;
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
        _server.Data.options.record_game_voice = true;
        _server.Microphones.Made = Message([], offsets: [1, 2]);
    }

    private static string[] Players =>
        [FakeServer.Player1, FakeServer.Player2, FakeServer.Player3, FakeServer.Player4];

    // Live, with everyone in the game and told.
    private void Play()
    {
        _server.GoLive();

        foreach (string player in Players)
        {
            _server.Key(player);
        }
    }

    public void Dispose()
    {
        _server.Voice.Stop().Wait();
        _server.Dispose();
    }

    [Fact]
    public void AMatchThatDoesNotAsk_HasNoHook()
    {
        _server.Data.options.record_game_voice = false;

        _server.GoLive();

        Assert.False(_server.Microphones.Hooked);
        Assert.False(_server.WatchesKeys);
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
        Assert.Equal(listens, _server.WatchesKeys);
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
        Play();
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
    public async Task OnlyPlayersOfTheTwoLineupsAreToldAndKept()
    {
        IPlayer stranger = _server.Join(Stranger, Team.CT);
        IPlayer coach = _server.Staff(FakeServer.Coach, Team.CT);
        IPlayer spectator = _server.Player(FakeServer.Player2);
        Fake.From(spectator.Controller).Values["Team"] = Team.Spectator;
        Play();

        foreach (string speaker in (string[])[.. Players, Stranger, FakeServer.Coach])
        {
            _server.Key(speaker);
            Say(speaker, Message([1]));
        }

        Assert.All([stranger, coach, spectator], player => Assert.Equal(0, TimesTold(player)));
        Assert.Equal(
            [FakeServer.Player1, FakeServer.Player3, FakeServer.Player4],
            (await Kept()).Select(said => said.SteamId.ToString())
        );
    }

    [Fact]
    public async Task APlayerTakenOutOfTheLineup_IsNoLongerKept()
    {
        Play();
        Say(FakeServer.Player1, Message([1]));

        _server.Data.lineup_1.lineup_players.RemoveAll(player => player.steam_id == FakeServer.Player1);
        _server.Refetch();
        Say(FakeServer.Player1, Message([2]));
        Say(FakeServer.Player2, Message([3]));

        Assert.Equal([1, 3], (await Kept()).Select(said => said.Audio[0]));
    }

    [Fact]
    public async Task AMutedPlayer_IsNeitherToldNorKept()
    {
        IPlayer muted = _server.Player(FakeServer.Player1);
        muted.VoiceFlags = VoiceFlagValue.Muted;
        Play();

        Say(FakeServer.Player1, Message([1]));
        Say(FakeServer.Player1, Message([2]));

        Assert.Equal(0, TimesTold(muted));
        Assert.Empty(await Kept());
    }

    [Fact]
    public async Task OnANormalStart_EveryoneIsToldOnceAndKeptFromTheirFirstWord()
    {
        _server.GoLive();

        foreach (string player in Players)
        {
            _server.Key(player);
            _server.Key(player, pressed: false);
            _server.Key(player);
            Say(player, Message([1]));
        }

        Assert.All(Players, player => Assert.Equal(1, TimesTold(_server.Player(player))));
        Assert.Equal(Players, (await Kept()).Select(said => said.SteamId.ToString()));
    }

    [Fact]
    public async Task ALateJoinerStillLoading_IsToldByTheirFirstPacketAndKeptFromTheNext()
    {
        _server.Leave(FakeServer.Player1);
        _server.GoLive();

        IPlayer late = _server.Join(FakeServer.Player1, Team.CT);
        _server.Voice.Refresh();
        _server.Tick();
        _server.Key(FakeServer.Player1, pressed: false);
        Assert.Equal(0, TimesTold(late));

        Say(FakeServer.Player1, Message([1]));
        Assert.Equal(1, TimesTold(late));

        Say(FakeServer.Player1, Message([2]));
        _server.Key(FakeServer.Player1);
        Assert.Equal(0, TimesTold(late));
        Assert.Equal([2], (await Kept()).Select(said => said.Audio[0]));
    }

    [Fact]
    public async Task ALateJoinerInTheGame_IsToldBeforeTheyTalk()
    {
        _server.Leave(FakeServer.Player1);
        _server.GoLive();
        IPlayer late = _server.Join(FakeServer.Player1, Team.CT);

        _server.Key(FakeServer.Player1);
        Assert.Equal(1, TimesTold(late));

        Say(FakeServer.Player1, Message([1]));
        Assert.Equal(0, TimesTold(late));
        Assert.Equal([1], (await Kept()).Select(said => said.Audio[0]));
    }

    [Fact]
    public async Task EveryReconnect_IsToldAgainBeforeTheyAreKept()
    {
        Play();
        Say(FakeServer.Player1, Message([1]));

        foreach (byte word in (byte[])[2, 4])
        {
            _server.Leave(FakeServer.Player1);
            IPlayer back = _server.Join(FakeServer.Player1, Team.CT);

            Say(FakeServer.Player1, Message([word]));
            Say(FakeServer.Player1, Message([(byte)(word + 1)]));

            Assert.Equal(1, TimesTold(back));
        }

        Assert.Equal([1, 3, 5], (await Kept()).Select(said => said.Audio[0]));
    }

    [Fact]
    public async Task TheCodeForAPacketIsRunBeforeAnyoneTalks()
    {
        List<string> read = new();

        foreach (object part in (object[])[_server.Microphones.Made!.Audio, _server.Player(FakeServer.Player1)])
        {
            Func<string, object?[], object?>? answer = Fake.From(part).On;
            Fake.From(part).On = (name, args) =>
            {
                read.Add(name);
                return answer?.Invoke(name, args);
            };
        }

        _server.GoLive();

        Assert.Contains("get_VoiceData", read);
        Assert.Contains("get_VoiceFlags", read);
        Assert.All(Players, player => Assert.Equal(0, TimesTold(_server.Player(player))));
        Assert.Empty(await Kept());
        Assert.Contains(_server.VoiceLog.Lines, line => line.Contains("0 packets kept, 0 over the limits, 0 unreadable"));
    }

    [Fact]
    public async Task WithoutARehearsal_VoiceIsStillKept()
    {
        _server.Microphones.Made = null;
        Play();

        Say(FakeServer.Player1, Message([1]));

        Assert.Single(await Kept());
        Assert.Empty(_server.VoiceLog.Warnings);
    }

    [Theory]
    [InlineData("FiveStack.Events/MapChange.cs", "_gameDemos.MapLoaded();\n        _voiceCapture.Refresh();")]
    [InlineData("FiveStack.cs", "_voiceCapture.Stop().Wait(VoiceSaveWait);")]
    [InlineData("FiveStack.Events/GameEnd.cs", "_gameDemos.UploadDemos(_voiceCapture.Stop());")]
    [InlineData("FiveStack.Commands/Demo.cs", "_gameDemos.UploadDemos(_voiceCapture.Stop());")]
    public void ItHearsOfAMapAnUploadAndAnUnload(string file, string call)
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
        Play();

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
        Play();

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

        Play();

        Assert.Equal(HookResult.Continue, _server.Microphones.Say(_server.Slot(FakeServer.Player1), silent));
        Assert.Equal(HookResult.Continue, _server.Microphones.Say(_server.Slot(FakeServer.Player1), spoken));
        Assert.Contains("get_VoiceData", touched);
        Assert.DoesNotContain("silent get_Audio", touched);
        Assert.All(touched, name => Assert.Contains("get_", name));
    }

    [Fact]
    public async Task APlayerWhoSendsTooMuch_IsCutOffAndCounted()
    {
        Play();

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
        Play();
        Say(FakeServer.Player1, Message([1]));

        _server.Match.UpdateMapStatus(eMapStatus.Warmup);
        Say(FakeServer.Player1, Message([2]));
        _server.Match.UpdateMapStatus(eMapStatus.Live);
        _server.Key(FakeServer.Player1);
        Say(FakeServer.Player1, Message([3]));

        Assert.Equal([1, 3], (await Kept()).Select(said => said.Audio[0]));
    }

    [Fact]
    public async Task AFileThatCannotBeWritten_CostsOnlyTheVoice()
    {
        Play();
        await _server.Voice.Stop();
        File.Delete(VoicePath);
        Directory.CreateDirectory(VoicePath);

        _server.Voice.Refresh();
        await ((VoiceFile)FakeServer.Get(_server.Voice, "_file")!).Written;
        _server.Key(FakeServer.Player1);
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
        Play();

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

        VoiceFile file = new(path, NullLogger.Instance, Task.CompletedTask, goesOn: true);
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
        Play();
        Say(FakeServer.Player1, Message([1]));
        string path = VoicePath;

        for (int wait = 0; wait < 100 && (!File.Exists(path) || new FileInfo(path).Length < 28); wait++)
        {
            await Task.Delay(100);
        }

        Assert.True(_server.Microphones.Hooked);
        Assert.Equal(28, new FileInfo(path).Length);
    }

    // Nothing in the file means the server died at once, and the node's own
    // uploader can't send an empty file.
    [Fact]
    public async Task TheFileIsNeverEmpty()
    {
        string path = Path.Join(_server.GameDirectory, "new.voice");
        VoiceFile file = new(path, NullLogger.Instance, Task.CompletedTask);

        Assert.True(SpinWait.SpinUntil(() => File.Exists(path), 30_000));
        Assert.True(SpinWait.SpinUntil(() => new FileInfo(path).Length == 8, 2000));

        await file.Close();
    }

    [Fact]
    public async Task ThePingSaysThisPluginKeepsVoice()
    {
        using FakeApi api = new();
        GameServer gameServer = (GameServer)FakeServer.Get(_server.Demos, "_gameServer")!;
        FakeServer.Set(
            gameServer,
            "_steamService",
            RuntimeHelpers.GetUninitializedObject(typeof(SteamService))
        );

        gameServer.Ping("1.0.0");
        _server.Tick();

        Uri ping = await api.Pinged.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("/game-server-node/ping/server", ping.AbsolutePath);
        Assert.Contains("gameVoice=true", ping.Query.TrimStart('?').Split('&'));
    }

    [Fact]
    public async Task TheDemoIsUploadedBeforeItsVoice()
    {
        using FakeApi api = new();
        string[] files = await PlayedMap();

        await _server.Demos.UploadDemos(_server.Voice.Stop());

        Assert.Equal(3, api.Uploaded.Count);
        Assert.Equal(Path.GetFileName(files[0]), api.Uploaded.First());
        Assert.Matches("^[a-zA-Z0-9._-]+[.]voice$", Path.GetFileName(files[1]));
        Assert.Equal(files[0], Path.ChangeExtension(files[1], ".dem"));
        Assert.All(files, file => Assert.False(File.Exists(file)));
    }

    [Theory]
    [InlineData("pre-signed", 406, false)]
    [InlineData("pre-signed", 410, false)]
    [InlineData("pre-signed", 409, true)]
    [InlineData("pre-signed", 500, true)]
    [InlineData("storage", 403, true)]
    [InlineData("uploaded", 406, false)]
    [InlineData("uploaded", 410, false)]
    [InlineData("uploaded", 409, true)]
    [InlineData("uploaded", 500, true)]
    public async Task AVoiceFileStaysUntilTheApiIsDoneWithIt(string step, int answer, bool stays)
    {
        using FakeApi api = new();
        api.Answers[$"{step} .voice"] = answer;
        string[] files = await PlayedMap();

        await _server.Demos.UploadDemos(_server.Voice.Stop());

        Assert.Equal(Path.GetFileName(files[0]), Assert.Single(api.Uploaded));
        Assert.False(File.Exists(files[0]));
        Assert.All(files[1..], file => Assert.Equal(stays, File.Exists(file)));

        api.Answers.Clear();
        await _server.Demos.UploadDemos(_server.Voice.Stop());

        Assert.Equal(stays ? 3 : 1, api.Uploaded.Count);
        Assert.All(files, file => Assert.False(File.Exists(file)));
    }

    [Theory]
    [InlineData("storage", 403)]
    [InlineData("uploaded", 410)]
    public async Task ADemoThatFails_StaysAsBeforeAndItsVoiceStillGoes(string step, int answer)
    {
        using FakeApi api = new();
        api.Answers[$"{step} .dem"] = answer;
        string[] files = await PlayedMap();

        await _server.Demos.UploadDemos(_server.Voice.Stop());

        Assert.True(File.Exists(files[0]));
        Assert.Equal(2, api.Uploaded.Count);
        Assert.All(files[1..], file => Assert.False(File.Exists(file)));
    }

    [Fact]
    public async Task VoiceThatGetsNoAnswer_HoldsUpNeitherTheMapNorOtherVoice()
    {
        using FakeApi api = new();
        api.HoldsFirstVoice = true;
        FakeServer.Set(_server.Demos, "_voiceUploadWait", TimeSpan.FromSeconds(1));
        string[] files = await PlayedMap();

        await _server.Demos.UploadDemos(_server.Voice.Stop()).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.True(SpinWait.SpinUntil(() => api.Uploaded.Count == 2, 20_000));
        Assert.Equal(Path.GetFileName(files[0]), api.Uploaded.First());
    }

    [Fact]
    public async Task AFileThatIsStillOpen_IsNotSent()
    {
        using FakeApi api = new();
        Play();
        Say(FakeServer.Player1, Message([1]));
        string voice = VoicePath;
        File.WriteAllText(Path.ChangeExtension(voice, ".dem"), "a demo");
        Assert.True(SpinWait.SpinUntil(() => File.Exists(voice), 30_000));

        await _server.Demos.UploadDemos(Task.CompletedTask);

        Assert.EndsWith(".dem", Assert.Single(api.Uploaded));
        Assert.True(File.Exists(voice));

        await _server.Demos.UploadDemos(_server.Voice.Stop());

        Assert.Equal(28, api.Stored[Path.GetFileName(voice)]);
        Assert.False(File.Exists(voice));
    }

    [Fact]
    public async Task VoiceIsSentOnceAllOfItIsWritten_AndTheDemoDoesNotWait()
    {
        using FakeApi api = new();
        TaskCompletionSource written = new();
        string[] files = await PlayedMap();

        Task upload = _server.Demos.UploadDemos(written.Task);

        Assert.True(SpinWait.SpinUntil(() => api.Uploaded.Count == 1, 20_000));
        await Task.Delay(500);
        Assert.Equal(Path.GetFileName(files[0]), Assert.Single(api.Uploaded));
        Assert.False(upload.IsCompleted);

        written.SetResult();
        await upload;

        Assert.Equal(3, api.Uploaded.Count);
    }

    [Theory]
    [InlineData(eMapStatus.WaitingForTV)]
    [InlineData(eMapStatus.Surrendered)]
    [InlineData(eMapStatus.UploadingDemo)]
    [InlineData(null)]
    public void HoweverTheMapEnds_TheFileIsClosedWithAllOfItInside(eMapStatus? end)
    {
        Play();
        Say(FakeServer.Player1, Message([1]));
        string path = VoicePath;

        if (end is eMapStatus status)
        {
            _server.Match.UpdateMapStatus(status);
        }
        else
        {
            _server.Demos.MapLoaded();
            _server.Voice.Refresh();
        }

        Assert.True(SpinWait.SpinUntil(() => IsWhole(path), 2000));
    }

    private static bool IsWhole(string path)
    {
        try
        {
            using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

            return file.Length == 28;
        }
        catch (IOException)
        {
            return false;
        }
    }

    [Fact]
    public async Task AFileIsGoneOnWith_OnlyByTheServerThatBeganIt()
    {
        Play();
        Say(FakeServer.Player1, Message([1]));
        await _server.Voice.Stop();

        _server.Voice.Refresh();
        await _server.Voice.Stop();
        Assert.Equal(28, new FileInfo(VoicePath).Length);

        FakeServer.Set(_server.Voice, "_begun", null);
        _server.Voice.Refresh();
        await _server.Voice.Stop();

        Assert.Equal(8, new FileInfo(VoicePath).Length);
    }

    [Fact]
    public async Task VoiceNothingTookForAWeek_GoesWhenAMapLoads()
    {
        await _server.Demos.MapLoaded();

        string folder = Path.Join(_server.GameDirectory, "demos", "another-match", "map");
        Directory.CreateDirectory(folder);
        string Left(string name, int days)
        {
            string path = Path.Join(folder, name);
            File.AppendAllText(path, "left over");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-days));
            return path;
        }

        string old = Left("old.voice", 8);
        string[] kept = [Left("recent.voice", 6), Left("old.dem", 8)];
        string open = Path.Join(folder, "open.voice");
        VoiceFile recording = new(open, NullLogger.Instance, Task.CompletedTask);
        Assert.True(SpinWait.SpinUntil(() => File.Exists(open) && new FileInfo(open).Length == 8, 30_000));
        File.SetLastWriteTimeUtc(open, DateTime.UtcNow.AddDays(-8));

        await _server.Demos.MapLoaded();

        Assert.False(File.Exists(old));
        Assert.All([.. kept, open], file => Assert.True(File.Exists(file)));

        await recording.Close();
        await _server.Demos.MapLoaded();

        Assert.False(File.Exists(open));
        Assert.All(kept, file => Assert.True(File.Exists(file)));
    }

    // Its demo, its voice, and what an earlier server left of the same map.
    private async Task<string[]> PlayedMap()
    {
        Play();
        Say(FakeServer.Player1, Message([1]));
        await _server.Voice.Stop();
        string[] files =
        [
            $"{_server.Demos.Recording}.dem",
            VoicePath,
            $"{_server.Demos.Recording}0.voice",
        ];
        File.WriteAllText(files[0], "a demo");
        File.WriteAllText(files[2], "more voice");

        return files;
    }

    private sealed class FakeApi : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly string _address = $"http://127.0.0.1:{FreePort()}";
        private readonly Task _answering;
        private HttpListenerContext? _held;

        // By step and extension, where it is not a yes.
        public readonly ConcurrentDictionary<string, int> Answers = new();
        public readonly ConcurrentQueue<string> Uploaded = new();
        public readonly ConcurrentDictionary<string, long> Stored = new();
        public readonly TaskCompletionSource<Uri> Pinged = new();
        public bool HoldsFirstVoice;

        public FakeApi()
        {
            _listener.Prefixes.Add($"{_address}/");
            _listener.Start();
            Configure(_address, "server", "password");
            _answering = Answer();
        }

        public void Dispose()
        {
            Configure(null, null, null);
            _held?.Response.Abort();
            _listener.Stop();
            _answering.Wait();
        }

        private static void Configure(string? address, string? server, string? password)
        {
            System.Environment.SetEnvironmentVariable("API_DOMAIN", address);
            System.Environment.SetEnvironmentVariable("DEMOS_DOMAIN", address);
            System.Environment.SetEnvironmentVariable("SERVER_ID", server);
            System.Environment.SetEnvironmentVariable("SERVER_API_PASSWORD", password);
        }

        private static int FreePort()
        {
            using TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();

            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private async Task Answer()
        {
            try
            {
                while (true)
                {
                    HttpListenerContext call = await _listener.GetContextAsync();
                    string body = await new StreamReader(call.Request.InputStream).ReadToEndAsync();
                    Uri url = call.Request.Url!;

                    if (call.Request.HttpMethod == "GET")
                    {
                        Pinged.TrySetResult(url);
                        call.Response.Close();
                        continue;
                    }

                    bool toStorage = call.Request.HttpMethod == "PUT";
                    string step = toStorage ? "storage" : url.Segments[^1];
                    string name = toStorage
                        ? url.Segments[^1]
                        : JsonDocument.Parse(body).RootElement.GetProperty("demo").GetString()!;

                    if (toStorage)
                    {
                        Stored[name] = call.Request.ContentLength64;
                    }

                    if (HoldsFirstVoice && _held == null && name.EndsWith(".voice"))
                    {
                        _held = call;
                        continue;
                    }

                    if (Answers.TryGetValue($"{step} {Path.GetExtension(name)}", out int answer))
                    {
                        call.Response.StatusCode = answer;
                    }
                    else if (step == "pre-signed")
                    {
                        call.Response.OutputStream.Write(
                            JsonSerializer.SerializeToUtf8Bytes(
                                new { presignedUrl = $"{_address}/{name}" }
                            )
                        );
                    }
                    else if (step == "uploaded")
                    {
                        Uploaded.Enqueue(name);
                    }

                    call.Response.Close();
                }
            }
            catch (Exception) when (!_listener.IsListening) { }
        }
    }

    private string VoicePath => $"{_server.Demos.Recording}.voice";

    private int TimesTold(IPlayer player)
    {
        return _server.Told(player).Count(line => line == "voice.recorded");
    }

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
