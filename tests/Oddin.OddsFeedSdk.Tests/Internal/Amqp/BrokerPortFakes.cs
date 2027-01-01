using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>A fake connection of the client library, for what a real broker cannot show.</summary>
internal sealed class FakeConnection
{
    private readonly FakeConnectionState _state = new();

    internal FakeConnection()
    {
        Instance = DispatchProxy.Create<IConnection, ConnectionProxy>();
        ((ConnectionProxy)(object)Instance).State = _state;
    }

    internal IConnection Instance { get; }

    internal bool IsOpen
    {
        get => _state.IsOpen;
        set => _state.IsOpen = value;
    }

    internal Func<CancellationToken, Task<IChannel>> CreateChannel
    {
        get => _state.CreateChannel;
        set => _state.CreateChannel = value;
    }

    internal Func<ushort, string, TimeSpan, bool, CancellationToken, Task> CloseAsync
    {
        get => _state.CloseAsync;
        set => _state.CloseAsync = value;
    }

    internal Func<Task> DisposeAsync
    {
        get => _state.DisposeAsync;
        set => _state.DisposeAsync = value;
    }

    internal IReadOnlyList<(ushort Code, string Text, TimeSpan Timeout, bool Abort)> CloseCalls => _state.CloseCalls;

    internal int DisposeCalls => Volatile.Read(ref _state.DisposeCalls);

    internal Task ShutdownAsync(ShutdownEventArgs reason) =>
        _state.ShutdownHandler?.Invoke(Instance, reason) ?? Task.CompletedTask;

    internal Task RaiseCallbackExceptionAsync(Exception exception, string context) =>
        _state.CallbackExceptionHandler?.Invoke(
            Instance,
            CallbackExceptionEventArgs.Build(exception, context)) ?? Task.CompletedTask;
}

[SuppressMessage(
    "Performance",
    "CA1852:Seal internal types",
    Justification = "DispatchProxy creates a subclass of the proxy type.")]
internal class ConnectionProxy : DispatchProxy
{
    internal FakeConnectionState State { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        return State.Invoke(targetMethod, args);
    }
}

internal sealed class FakeConnectionState
{
    internal bool IsOpen { get; set; } = true;

    internal Func<CancellationToken, Task<IChannel>> CreateChannel { get; set; } =
        _ => Task.FromResult<IChannel>(new FakeChannel().Instance);

    internal Func<ushort, string, TimeSpan, bool, CancellationToken, Task> CloseAsync { get; set; } =
        (_, _, _, _, _) => Task.CompletedTask;

    internal Func<Task> DisposeAsync { get; set; } = () => Task.CompletedTask;

    internal List<(ushort Code, string Text, TimeSpan Timeout, bool Abort)> CloseCalls { get; } = [];

    internal int DisposeCalls;

    internal AsyncEventHandler<ShutdownEventArgs>? ShutdownHandler { get; set; }

    internal AsyncEventHandler<CallbackExceptionEventArgs>? CallbackExceptionHandler { get; set; }

    internal object? Invoke(MethodInfo method, object?[]? args)
    {
        switch (method.Name)
        {
            case "get_IsOpen":
                return IsOpen;
            case "CreateChannelAsync":
                {
                    CancellationToken token = args is { Length: > 1 } && args[1] is CancellationToken value
                        ? value
                        : CancellationToken.None;
                    return CreateChannel(token);
                }
            case "CloseAsync":
                {
                    ushort code = (ushort)args![0]!;
                    string text = (string)args[1]!;
                    TimeSpan timeout = (TimeSpan)args[2]!;
                    bool abort = (bool)args[3]!;
                    CancellationToken token = (CancellationToken)args[4]!;
                    CloseCalls.Add((code, text, timeout, abort));
                    return CloseAsync(code, text, timeout, abort, token);
                }
            case "DisposeAsync":
                Interlocked.Increment(ref DisposeCalls);
                return new ValueTask(DisposeAsync());
            case "add_ConnectionShutdownAsync":
                ShutdownHandler += (AsyncEventHandler<ShutdownEventArgs>)args![0]!;
                return null;
            case "remove_ConnectionShutdownAsync":
                ShutdownHandler -= (AsyncEventHandler<ShutdownEventArgs>)args![0]!;
                return null;
            case "add_CallbackExceptionAsync":
                CallbackExceptionHandler += (AsyncEventHandler<CallbackExceptionEventArgs>)args![0]!;
                return null;
            case "remove_CallbackExceptionAsync":
                CallbackExceptionHandler -= (AsyncEventHandler<CallbackExceptionEventArgs>)args![0]!;
                return null;
            default:
                throw new NotSupportedException("The fake connection does not handle " + method.Name + ".");
        }
    }
}

/// <summary>A channel of the client library that is already shut when its shutdown handler is added.</summary>
[SuppressMessage(
    "Performance",
    "CA1852:Seal internal types",
    Justification = "DispatchProxy creates a subclass of the proxy type.")]
internal class ShutChannelProxy : DispatchProxy
{
    private ShutdownEventArgs _reason = null!;

    internal static IChannel Create(ShutdownEventArgs reason)
    {
        IChannel channel = DispatchProxy.Create<IChannel, ShutChannelProxy>();
        ((ShutChannelProxy)(object)channel)._reason = reason;
        return channel;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod!.Name)
        {
            case "get_IsOpen":
                return false;
            case "add_ChannelShutdownAsync":
                // As Impl/Channel.cs of the library does for a channel that is no longer open.
                _ = ((AsyncEventHandler<ShutdownEventArgs>)args![0]!)(this, _reason);
                return null;
            case "add_CallbackExceptionAsync":
                return null;
            case "DisposeAsync":
                return ValueTask.CompletedTask;
            default:
                throw new NotSupportedException(targetMethod.Name);
        }
    }
}

/// <summary>A fake channel of the client library, for what a real broker cannot show.</summary>
internal sealed class FakeChannel
{
    private readonly FakeChannelState _state = new();

    internal FakeChannel()
    {
        Instance = DispatchProxy.Create<IChannel, ChannelProxy>();
        ((ChannelProxy)(object)Instance).State = _state;
    }

    internal IChannel Instance { get; }

    internal bool IsOpen
    {
        get => _state.IsOpen;
        set => _state.IsOpen = value;
    }

    internal Func<CancellationToken, Task<QueueDeclareOk>> QueueDeclareAsync
    {
        get => _state.QueueDeclareAsync;
        set => _state.QueueDeclareAsync = value;
    }

    internal Func<ulong, bool, CancellationToken, Task> BasicAckAsync
    {
        get => _state.BasicAckAsync;
        set => _state.BasicAckAsync = value;
    }

    internal Func<ushort, string, bool, CancellationToken, Task> CloseAsync
    {
        get => _state.CloseAsync;
        set => _state.CloseAsync = value;
    }

    internal Func<Task> DisposeAsync
    {
        get => _state.DisposeAsync;
        set => _state.DisposeAsync = value;
    }

    internal int CloseCalls => _state.CloseCalls;

    internal int DisposeCalls => Volatile.Read(ref _state.DisposeCalls);

    internal int DeclareCalls => Volatile.Read(ref _state.DeclareCalls);

    internal int AckCalls => Volatile.Read(ref _state.AckCalls);

    internal int ConsumeCalls => Volatile.Read(ref _state.ConsumeCalls);

    internal int BindCalls => Volatile.Read(ref _state.BindCalls);

    internal int QosCalls => Volatile.Read(ref _state.QosCalls);

    internal int DeleteCalls => Volatile.Read(ref _state.DeleteCalls);

    internal IAsyncBasicConsumer? Consumer => _state.Consumer;

    internal Task ShutdownAsync(ShutdownEventArgs reason) =>
        _state.ShutdownHandler?.Invoke(Instance, reason) ?? Task.CompletedTask;

    internal Task RaiseCallbackExceptionAsync(Exception exception, string context) =>
        _state.CallbackExceptionHandler?.Invoke(
            Instance,
            CallbackExceptionEventArgs.Build(exception, context)) ?? Task.CompletedTask;
}

[SuppressMessage(
    "Performance",
    "CA1852:Seal internal types",
    Justification = "DispatchProxy creates a subclass of the proxy type.")]
internal class ChannelProxy : DispatchProxy
{
    internal FakeChannelState State { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        return State.Invoke(targetMethod, args);
    }
}

internal sealed class FakeChannelState
{
    internal bool IsOpen { get; set; } = true;

    internal Func<CancellationToken, Task<QueueDeclareOk>> QueueDeclareAsync { get; set; } =
        _ => Task.FromResult(new QueueDeclareOk("queue", 0, 0));

    internal Func<ulong, bool, CancellationToken, Task> BasicAckAsync { get; set; } =
        (_, _, _) => Task.CompletedTask;

    internal Func<ushort, string, bool, CancellationToken, Task> CloseAsync { get; set; } =
        (_, _, _, _) => Task.CompletedTask;

    internal Func<Task> DisposeAsync { get; set; } = () => Task.CompletedTask;

    internal int CloseCalls;

    internal int DisposeCalls;

    internal int DeclareCalls;

    internal int AckCalls;

    internal int ConsumeCalls;

    internal int BindCalls;

    internal int QosCalls;

    internal int DeleteCalls;

    internal IAsyncBasicConsumer? Consumer { get; set; }

    internal AsyncEventHandler<ShutdownEventArgs>? ShutdownHandler { get; set; }

    internal AsyncEventHandler<CallbackExceptionEventArgs>? CallbackExceptionHandler { get; set; }

    internal object? Invoke(MethodInfo method, object?[]? args)
    {
        switch (method.Name)
        {
            case "get_IsOpen":
                return IsOpen;
            case "get_IsClosed":
                return !IsOpen;
            case "get_ChannelNumber":
                return 1;
            case "QueueDeclareAsync":
                {
                    Interlocked.Increment(ref DeclareCalls);
                    CancellationToken token = args is { Length: > 7 } && args[7] is CancellationToken value
                        ? value
                        : CancellationToken.None;
                    return QueueDeclareAsync(token);
                }
            case "QueueBindAsync":
                Interlocked.Increment(ref BindCalls);
                return Task.CompletedTask;
            case "BasicQosAsync":
                Interlocked.Increment(ref QosCalls);
                return Task.CompletedTask;
            case "BasicConsumeAsync":
                Interlocked.Increment(ref ConsumeCalls);
                Consumer = (IAsyncBasicConsumer)args![6]!;
                return Task.FromResult("consumer-tag");
            case "BasicAckAsync":
                {
                    Interlocked.Increment(ref AckCalls);
                    ulong deliveryTag = (ulong)args![0]!;
                    bool multiple = (bool)args[1]!;
                    CancellationToken token = (CancellationToken)args[2]!;
                    return new ValueTask(BasicAckAsync(deliveryTag, multiple, token));
                }
            case "QueueDeleteAsync":
                Interlocked.Increment(ref DeleteCalls);
                return Task.FromResult(0u);
            case "CloseAsync":
                {
                    ushort replyCode = (ushort)args![0]!;
                    string replyText = (string)args[1]!;
                    bool abort = (bool)args[2]!;
                    CancellationToken token = (CancellationToken)args[3]!;
                    Interlocked.Increment(ref CloseCalls);
                    return CloseAsync(replyCode, replyText, abort, token);
                }
            case "DisposeAsync":
                Interlocked.Increment(ref DisposeCalls);
                return new ValueTask(DisposeAsync());
            case "add_ChannelShutdownAsync":
                ShutdownHandler += (AsyncEventHandler<ShutdownEventArgs>)args![0]!;
                return null;
            case "remove_ChannelShutdownAsync":
                ShutdownHandler -= (AsyncEventHandler<ShutdownEventArgs>)args![0]!;
                return null;
            case "add_CallbackExceptionAsync":
                CallbackExceptionHandler += (AsyncEventHandler<CallbackExceptionEventArgs>)args![0]!;
                return null;
            case "remove_CallbackExceptionAsync":
                CallbackExceptionHandler -= (AsyncEventHandler<CallbackExceptionEventArgs>)args![0]!;
                return null;
            default:
                throw new NotSupportedException("The fake channel does not handle " + method.Name + ".");
        }
    }
}
