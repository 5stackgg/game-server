using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.NetMessages;
using SwiftlyS2.Shared.ProtobufDefinitions;

// SwiftlyS2's net messages with nobody on them but players talking.
public sealed class FakeVoice : INetMessageService
{
    private INetMessageService.ClientNetMessageHandler<CCLCMsg_VoiceData>? _hook;
    private Guid _id;

    public bool Hooked => _hook != null;

    // What the plugin asks SwiftlyS2 to make, and null when it can't.
    public CCLCMsg_VoiceData? Made;

    public HookResult Say(int playerId, CCLCMsg_VoiceData message)
    {
        return _hook?.Invoke(message, playerId) ?? HookResult.Continue;
    }

    public Guid HookClientMessage<T>(INetMessageService.ClientNetMessageHandler<T> callback)
        where T : ITypedProtobuf<T>, INetMessage<T>, IDisposable
    {
        _hook = (INetMessageService.ClientNetMessageHandler<CCLCMsg_VoiceData>)(object)callback;
        _id = Guid.NewGuid();

        return _id;
    }

    public void Unhook(Guid guid)
    {
        if (guid == _id)
        {
            _hook = null;
        }
    }

    public Guid HookServerMessage<T>(INetMessageService.ServerNetMessageHandler<T> callback)
        where T : ITypedProtobuf<T>, INetMessage<T>, IDisposable => throw new NotSupportedException();

    public Guid HookServerMessageInternal<T>(
        INetMessageService.ServerNetMessageInternalHandler<T> callback
    )
        where T : ITypedProtobuf<T>, INetMessage<T>, IDisposable => throw new NotSupportedException();

    public void UnhookClientMessage<T>()
        where T : ITypedProtobuf<T>, INetMessage<T>, IDisposable => throw new NotSupportedException();

    public void UnhookServerMessage<T>()
        where T : ITypedProtobuf<T>, INetMessage<T>, IDisposable => throw new NotSupportedException();

    public void UnhookServerMessageInternal<T>()
        where T : ITypedProtobuf<T>, INetMessage<T>, IDisposable => throw new NotSupportedException();

    public T Create<T>()
        where T : ITypedProtobuf<T>, INetMessage<T>, IDisposable =>
        (T)(object)(Made ?? throw new InvalidOperationException("no such message"));

    public void Send<T>(Action<T> configureMessage)
        where T : ITypedProtobuf<T>, INetMessage<T>, IDisposable => throw new NotSupportedException();
}

public sealed class WarningLog<T> : ILogger<T>
{
    public readonly ConcurrentQueue<string> Warnings = new();
    public readonly ConcurrentQueue<string> Lines = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    )
    {
        (logLevel >= LogLevel.Warning ? Warnings : Lines).Enqueue(formatter(state, exception));
    }
}
