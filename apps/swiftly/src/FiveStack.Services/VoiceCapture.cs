using System.Diagnostics;
using FiveStack.Entities;
using FiveStack.Enums;
using FiveStack.Utilities;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.NetMessages;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.ProtobufDefinitions;

namespace FiveStack;

public class VoiceCapture
{
    public const int MaxMessageBytes = 8192;
    public const int MaxPacketsPerSecond = 200;

    private sealed class Speaker
    {
        public long SecondStartedMs;
        public int Packets;
    }

    private readonly ISwiftlyCore _core;
    private readonly ILogger<VoiceCapture> _logger;
    private readonly MatchService _matchService;
    private readonly GameServer _gameServer;
    private readonly GameDemos _gameDemos;

    // By connection: what a player was told before a reconnect may never have shown.
    private readonly Dictionary<ulong, Speaker> _told = new();
    private HashSet<ulong> _players = [];

    private VoiceFile? _file;
    private string? _recording;
    private string? _begun;
    private string? _lost;
    private bool _warnedWithoutDemo;
    private Guid _hook;
    private Task _written = Task.CompletedTask;

    private long _messages;
    private long _kept;
    private long _overLimit;
    private long _unreadable;
    private long _cost;
    private long _worstCost;

    public VoiceCapture(
        ISwiftlyCore core,
        ILogger<VoiceCapture> logger,
        MatchService matchService,
        GameServer gameServer,
        GameDemos gameDemos
    )
    {
        _core = core;
        _logger = logger;
        _matchService = matchService;
        _gameServer = gameServer;
        _gameDemos = gameDemos;
    }

    public void Refresh()
    {
        try
        {
            MatchManager? match = _matchService.GetCurrentMatch();
            MatchData? matchData = match?.GetMatchData();
            string? recording = _gameDemos.Recording;

            if (_file?.Failed == true)
            {
                _lost = _recording;
            }

            if (
                match == null
                || matchData == null
                || !matchData.options.record_game_voice
                || MatchPhaseUtility.PhaseOf(match.GetCurrentMapStatus()) != eMatchPhase.InPlay
                || recording == null
                || recording == _lost
            )
            {
                Stop();
                return;
            }

            _players = matchData
                .lineup_1.lineup_players.Concat(matchData.lineup_2.lineup_players)
                .Select(member => ulong.TryParse(member.steam_id, out ulong steamId) ? steamId : 0)
                .Where(steamId => steamId != 0)
                .ToHashSet();

            if (recording != _recording)
            {
                Stop();
                Start(recording);
            }
        }
        catch (Exception ex)
        {
            Lose(ex);
        }
    }

    // A demo this process did not start has no name to file the voice under.
    public void DemoStarted()
    {
        if (
            _gameDemos.Recording == null
            && !_warnedWithoutDemo
            && _matchService.GetCurrentMatch()?.GetMatchData()?.options.record_game_voice == true
        )
        {
            _warnedWithoutDemo = true;
            _logger.LogWarning(
                "Team voice can't be recorded: the demo was started before this plugin loaded"
            );
        }

        Refresh();
    }

    public Task Stop()
    {
        if (_file == null)
        {
            return _written;
        }

        _written = _file.Close();
        _file = null;
        _recording = null;
        _told.Clear();
        _core.Event.OnClientKeyStateChanged -= OnKey;
        _core.NetMessage.Unhook(_hook);

        _logger.LogInformation(
            "Team voice off: {Kept} packets kept, {OverLimit} over the limits, {Unreadable} unreadable, {Average:F1} us a message, {Worst:F0} us at worst",
            _kept,
            _overLimit,
            _unreadable,
            _messages == 0 ? 0 : Microseconds(_cost) / _messages,
            Microseconds(_worstCost)
        );

        return _written;
    }

    private void Start(string recording)
    {
        Rehearse();
        _messages = _kept = _overLimit = _unreadable = _cost = _worstCost = 0;
        _recording = recording;
        _file = new VoiceFile(
            $"{recording}{VoiceFile.Extension}",
            _logger,
            _written,
            goesOn: recording == _begun
        );
        _begun = recording;
        _hook = _core.NetMessage.HookClientMessage<CCLCMsg_VoiceData>(OnVoice);
        _core.Event.OnClientKeyStateChanged += OnKey;

        _logger.LogInformation("Team voice on");
    }

    // .NET compiles code the first time it runs, and the first packet paid for
    // that with 7 ms of a round. There is no file yet, so this one is not saved.
    private void Rehearse()
    {
        try
        {
            using CCLCMsg_VoiceData message = _core.NetMessage.Create<CCLCMsg_VoiceData>();
            CMsgVoiceAudio audio = message.Audio;
            audio.Format = VoiceDataFormat_t.VOICEDATA_FORMAT_OPUS;
            audio.VoiceData = [1, 2];
            audio.NumPackets = 2;
            audio.PacketOffsets.Add(1);
            audio.PacketOffsets.Add(2);

            OnVoice(message, -1);
            Keep(message, 0, new Speaker());
            MatchUtility.Players().ForEach(player => MayRecord(player));
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Team voice starts without a rehearsal");
        }
    }

    // A client that is still loading never shows a chat line, and has no keys to
    // press yet.
    private void OnKey(IOnClientKeyStateChangedEvent key)
    {
        try
        {
            if (key.Pressed && _core.PlayerManager.GetPlayer(key.PlayerId) is IPlayer player)
            {
                Tell(player);
            }
        }
        catch (Exception ex)
        {
            Lose(ex);
        }
    }

    private void Tell(IPlayer player)
    {
        if (_told.ContainsKey(player.SessionId) || !MayRecord(player))
        {
            return;
        }

        _gameServer.Message(
            MessageType.Chat,
            _gameServer.LocalizerFor(player)["voice.recorded"],
            player
        );
        _told[player.SessionId] = new Speaker();
    }

    private bool MayRecord(IPlayer player)
    {
        return _players.Contains(player.SteamID)
            && player.Controller.Team is Team.T or Team.CT
            && !player.VoiceFlags.HasFlag(VoiceFlagValue.Muted);
    }

    private HookResult OnVoice(CCLCMsg_VoiceData message, int playerId)
    {
        long started = Stopwatch.GetTimestamp();

        try
        {
            Hear(message, playerId);
        }
        catch (Exception ex)
        {
            Lose(ex);
            return HookResult.Continue;
        }

        long cost = Stopwatch.GetTimestamp() - started;
        _messages++;
        _cost += cost;
        _worstCost = Math.Max(_worstCost, cost);

        return HookResult.Continue;
    }

    private void Hear(CCLCMsg_VoiceData message, int playerId)
    {
        if (_file?.Failed == true)
        {
            Refresh();
            return;
        }

        IPlayer? player = _core.PlayerManager.GetPlayer(playerId);

        if (player == null || !MayRecord(player))
        {
            return;
        }

        if (!_told.TryGetValue(player.SessionId, out Speaker? speaker))
        {
            Tell(player);
            return;
        }

        Keep(message, player.SteamID, speaker);
    }

    private void Keep(CCLCMsg_VoiceData message, ulong steamId, Speaker speaker)
    {
        // Reading Audio from a message without any adds an empty one to it, and
        // the engine then gets a message the player never sent.
        if (!message.Accessor.HasField("audio"))
        {
            return;
        }

        CMsgVoiceAudio audio = message.Audio;
        int packets = (int)Math.Clamp(audio.NumPackets, 1u, MaxPacketsPerSecond + 1u);
        long now = Environment.TickCount64;

        if (now - speaker.SecondStartedMs >= 1000)
        {
            speaker.SecondStartedMs = now;
            speaker.Packets = 0;
        }

        if (speaker.Packets + packets > MaxPacketsPerSecond)
        {
            _overLimit += packets;
            return;
        }

        speaker.Packets += packets;

        byte[] data = audio.VoiceData;

        if (data.Length == 0)
        {
            return;
        }

        if (data.Length > MaxMessageBytes)
        {
            // Its size shows only once SwiftlyS2 has copied it, so one a second is enough.
            speaker.Packets = MaxPacketsPerSecond;
            _overLimit += packets;
            return;
        }

        VoiceDataFormat_t format = audio.Format;

        if (!Enum.IsDefined(format) || !TrySplit(audio, format, packets, data, out int[] ends))
        {
            _unreadable += packets;
            return;
        }

        uint tick = (uint)_core.Engine.GlobalVars.TickCount;
        uint sampleRate = audio.SampleRate;
        int start = 0;

        foreach (int end in ends)
        {
            VoicePacket packet = new(
                tick,
                steamId,
                (byte)format,
                sampleRate,
                data.AsMemory(start, end - start)
            );

            if (_file?.Add(packet) == true)
            {
                _kept++;
            }
            else
            {
                _overLimit++;
            }

            start = end;
        }
    }

    // A message holds up to a few Opus packets end to end. packet_offsets says
    // where each one ends, and has spare entries past num_packets.
    private static bool TrySplit(
        CMsgVoiceAudio audio,
        VoiceDataFormat_t format,
        int packets,
        byte[] data,
        out int[] ends
    )
    {
        if (format != VoiceDataFormat_t.VOICEDATA_FORMAT_OPUS || packets == 1)
        {
            ends = [data.Length];
            return true;
        }

        ends = new int[packets];

        IProtobufRepeatedFieldValueType<uint> offsets = audio.PacketOffsets;

        if (offsets.Count < packets)
        {
            return false;
        }

        int start = 0;

        for (int at = 0; at < packets; at++)
        {
            uint end = offsets[at];

            if (end <= start || end > data.Length)
            {
                return false;
            }

            ends[at] = start = (int)end;
        }

        return start == data.Length;
    }

    private void Lose(Exception ex)
    {
        _logger.LogWarning(ex, "The team voice of this map can't be recorded, the rest of it is lost");
        _lost = _gameDemos.Recording;
        Stop();
    }

    private static double Microseconds(long cost)
    {
        return Stopwatch.GetElapsedTime(0, cost).TotalMicroseconds;
    }
}
