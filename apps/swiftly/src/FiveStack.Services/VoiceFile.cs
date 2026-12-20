using System.Buffers.Binary;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace FiveStack;

public readonly record struct VoicePacket(
    uint Tick,
    ulong SteamId,
    byte Format,
    uint SampleRate,
    ReadOnlyMemory<byte> Audio
);

// demo-parser reads this file: "5SVOICE1", then one record per packet, little
// endian: u32 server tick, u64 steam id, u8 format, u32 sample rate, u16 length
// and the packet. A crash can leave the last record cut short.
public sealed class VoiceFile
{
    public const string Extension = ".voice";
    public const int RecordHeaderBytes = 19;
    public const long MaxFileBytes = 200_000_000;
    public const int MaxQueuedBytes = 4_000_000;

    public static ReadOnlySpan<byte> Magic => "5SVOICE1"u8;

    private static readonly TimeSpan FlushEvery = TimeSpan.FromSeconds(3);

    private readonly string _path;
    private readonly bool _goesOn;
    private readonly ILogger _logger;
    private readonly ConcurrentQueue<VoicePacket> _queue = new();
    private readonly CancellationTokenSource _closing = new();

    private long _queuedBytes;
    private long _fileBytes;
    private volatile bool _failed;

    // A file opened again waits for whoever was still writing it. What a server
    // that died left under the same name is written over: it counts other ticks,
    // and can end in the middle of a record.
    public VoiceFile(string path, ILogger logger, Task previous, bool goesOn = false)
    {
        _path = path;
        _goesOn = goesOn;
        _logger = logger;

        // Compiled now, and not by the first packet.
        Add(default);
        _queue.Clear();
        _queuedBytes = 0;

        Written = Task.Run(() => Write(previous));
    }

    public Task Written { get; }

    public bool Failed => _failed;

    public bool Add(VoicePacket packet)
    {
        int bytes = RecordHeaderBytes + packet.Audio.Length;
        long queued = Interlocked.Read(ref _queuedBytes);

        if (
            _failed
            || queued + bytes > MaxQueuedBytes
            || Interlocked.Read(ref _fileBytes) + queued + bytes > MaxFileBytes
        )
        {
            return false;
        }

        Interlocked.Add(ref _queuedBytes, bytes);
        _queue.Enqueue(packet);

        return true;
    }

    public Task Close()
    {
        _closing.Cancel();

        return Written;
    }

    private async Task Write(Task previous)
    {
        try
        {
            await previous;

            // The api keeps the first upload for good, so the file is locked until
            // it is closed. The lock goes with the process when a server dies.
            await using FileStream file = new(
                _path,
                _goesOn ? FileMode.Append : FileMode.Create,
                FileAccess.Write,
                FileShare.None
            );

            if (file.Length == 0)
            {
                file.Write(Magic);
                file.Flush();
            }

            Interlocked.Exchange(ref _fileBytes, file.Position);

            bool closing;

            do
            {
                await Task.Delay(FlushEvery, _closing.Token)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

                closing = _closing.IsCancellationRequested;
                Drain(file);
                file.Flush();
            } while (!closing);
        }
        catch (Exception ex)
        {
            _failed = true;
            _queue.Clear();
            _logger.LogWarning(ex, "The team voice of this map can't be saved, the rest of it is lost");
        }
    }

    private void Drain(FileStream file)
    {
        Span<byte> header = stackalloc byte[RecordHeaderBytes];

        while (_queue.TryDequeue(out VoicePacket packet))
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header, packet.Tick);
            BinaryPrimitives.WriteUInt64LittleEndian(header[4..], packet.SteamId);
            header[12] = packet.Format;
            BinaryPrimitives.WriteUInt32LittleEndian(header[13..], packet.SampleRate);
            BinaryPrimitives.WriteUInt16LittleEndian(header[17..], (ushort)packet.Audio.Length);

            file.Write(header);
            file.Write(packet.Audio.Span);

            int bytes = RecordHeaderBytes + packet.Audio.Length;

            Interlocked.Add(ref _fileBytes, bytes);
            Interlocked.Add(ref _queuedBytes, -bytes);
        }
    }
}
