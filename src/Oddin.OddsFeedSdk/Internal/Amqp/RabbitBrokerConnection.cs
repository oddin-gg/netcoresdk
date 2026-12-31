using Oddin.OddsFeedSdk.Internal.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>One connection to the broker: opens channels, tells of its loss and closes leaving no socket.</summary>
internal sealed class RabbitBrokerConnection : IBrokerConnection
{
    private readonly IConnection _connection;
    private readonly SocketTracker _tracker;
    private readonly AmqpSettings _settings;
    private readonly TokenMask _mask;
    private readonly TimeProvider _time;
    private readonly IConnectionListener _listener;
    private readonly BrokerCallbackHandler _callbacks;
    private readonly object _gate = new();
    private readonly List<RabbitBrokerChannel> _channels = [];
    private bool _lost;
    private bool _closeRequested;
    private Task<CloseReport>? _closeTask;

    internal RabbitBrokerConnection(
        IConnection connection,
        SocketTracker tracker,
        AmqpSettings settings,
        TokenMask mask,
        TimeProvider time,
        IConnectionListener listener,
        BrokerCallbackHandler callbacks)
    {
        _connection = connection;
        _tracker = tracker;
        _settings = settings;
        _mask = mask;
        _time = time;
        _listener = listener;
        _callbacks = callbacks;
        _connection.CallbackExceptionAsync += _callbacks.OnCallbackExceptionAsync;
        _connection.ConnectionShutdownAsync += OnConnectionShutdownAsync;
    }

    /// <summary>Whether the connection is gone or going.</summary>
    internal bool IsGone
    {
        get
        {
            lock (_gate)
                return _lost || _closeRequested || !_connection.IsOpen;
        }
    }

    /// <summary>Whether the SDK itself has asked the connection to end.</summary>
    internal bool IsClosing
    {
        get
        {
            lock (_gate)
                return _closeRequested;
        }
    }

    public async Task<IBrokerChannel> OpenChannelAsync(
        IChannelListener listener,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(listener);
        cancellationToken.ThrowIfCancellationRequested();

        Task<IChannel> opening;
        try
        {
            opening = _connection.CreateChannelAsync(cancellationToken: cancellationToken);
        }
        catch (Exception exception)
        {
            throw TranslateOpen(exception, cancellationToken);
        }

        IChannel channel;
        try
        {
            channel = await opening.WaitAsync(_settings.StepLimit, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Observe(opening);
            throw TimedOut("the channel could not be opened in time", IsGone);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Observe(opening);
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException exception)
        {
            Observe(opening);
            throw new BrokerException(
                new BrokerFailure(
                    Failure.Network,
                    0,
                    _mask.Text("the channel could not be opened in time"),
                    _mask.Exception(exception)),
                timedOut: true,
                connectionLost: IsGone);
        }
        catch (Exception exception)
        {
            throw TranslateOpen(exception, cancellationToken);
        }

        var brokerChannel = new RabbitBrokerChannel(
            channel,
            this,
            listener,
            _settings,
            _mask,
            _time,
            _callbacks);
        bool closeRequested;
        lock (_gate)
        {
            closeRequested = _closeRequested;
            if (!closeRequested)
                _channels.Add(brokerChannel);
        }

        if (closeRequested)
            brokerChannel.CloseRequested();
        return brokerChannel;
    }

    public void Cut()
    {
        List<RabbitBrokerChannel> channels;
        lock (_gate)
        {
            _closeRequested = true;
            channels = [.. _channels];
        }

        foreach (RabbitBrokerChannel channel in channels)
            channel.CloseRequested();
        _tracker.Cut();
    }

    public Task<CloseReport> CloseAsync()
    {
        TaskCompletionSource<CloseReport>? starting = null;
        Task<CloseReport> task;
        lock (_gate)
        {
            if (_closeTask is null)
            {
                _closeRequested = true;
                starting = new TaskCompletionSource<CloseReport>(TaskCreationOptions.RunContinuationsAsynchronously);
                _closeTask = starting.Task;
            }

            task = _closeTask;
        }

        if (starting is not null)
            _ = RunCloseAsync(starting);
        return task;
    }

    private async Task RunCloseAsync(TaskCompletionSource<CloseReport> completion)
    {
        try
        {
            completion.TrySetResult(await CloseCoreAsync().ConfigureAwait(false));
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }

    internal void RemoveChannel(RabbitBrokerChannel channel)
    {
        lock (_gate)
            _channels.Remove(channel);
    }

    internal static void Observe(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task<CloseReport> CloseCoreAsync()
    {
        List<RabbitBrokerChannel> channels;
        lock (_gate)
            channels = [.. _channels];
        foreach (RabbitBrokerChannel channel in channels)
            channel.CloseRequested();

        Task? normal = null;
        if (_connection.IsOpen)
        {
            normal = StartLibraryClose(abort: false, _settings.CloseGrace);
            long graceStarted = _time.GetTimestamp();
            bool normalEnded = await WaitWithinAsync(normal, graceStarted, _settings.CloseGrace, _time)
                .ConfigureAwait(false);
            if (!normalEnded)
                Observe(normal);
        }

        _tracker.Cut();
        long closeStarted = _time.GetTimestamp();
        Task abort = StartLibraryClose(abort: true, _settings.CloseLimit);
        bool closeEnded = await WaitWithinAsync(abort, closeStarted, _settings.CloseLimit, _time)
            .ConfigureAwait(false);
        if (!closeEnded)
            Observe(abort);
        if (normal is not null)
        {
            if (!await WaitWithinAsync(normal, closeStarted, _settings.CloseLimit, _time).ConfigureAwait(false))
                closeEnded = false;
        }

        Task disposeTask = StartConnectionDispose();
        bool disposeEnded = await WaitWithinAsync(disposeTask, closeStarted, _settings.CloseLimit, _time)
            .ConfigureAwait(false);
        if (!disposeEnded)
            Observe(disposeTask);

        List<RabbitBrokerChannel> remainingChannels;
        lock (_gate)
            remainingChannels = [.. _channels];
        foreach (RabbitBrokerChannel channel in remainingChannels)
        {
            Task ending = channel.EndAsync();
            bool ended = await WaitWithinAsync(ending, closeStarted, _settings.CloseLimit, _time)
                .ConfigureAwait(false);
            if (!ended)
                disposeEnded = false;
        }

        return new CloseReport(closeEnded, disposeEnded);
    }

    private Task StartLibraryClose(bool abort, TimeSpan timeout)
    {
        try
        {
            return _connection.CloseAsync(
                200,
                "Normal shutdown",
                timeout,
                abort,
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            return Task.FromException(exception);
        }
    }

    private Task StartConnectionDispose()
    {
        try
        {
            return _connection.DisposeAsync().AsTask();
        }
        catch (Exception exception)
        {
            return Task.FromException(exception);
        }
    }

    internal static async Task<bool> WaitWithinAsync(Task task, long started, TimeSpan limit, TimeProvider time)
    {
        if (task.IsCompleted)
        {
            Observe(task);
            return true;
        }

        TimeSpan remaining = limit - time.GetElapsedTime(started);
        if (remaining <= TimeSpan.Zero)
            return task.IsCompleted;
        try
        {
            await task.WaitAsync(remaining, time).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return task.IsCompleted;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private Task OnConnectionShutdownAsync(object sender, ShutdownEventArgs reason)
    {
        lock (_gate)
        {
            if (_lost || _closeRequested)
                return Task.CompletedTask;
            _lost = true;
        }

        BrokerFailure failure = Failures.FromShutdown(reason, _mask);
        _listener.Lost(failure);
        return Task.CompletedTask;
    }

    private BrokerException TranslateOpen(Exception exception, CancellationToken callerToken)
    {
        if (exception is OperationCanceledException && callerToken.IsCancellationRequested)
            throw new OperationCanceledException(callerToken);
        BrokerFailure failure = Failures.FromException(exception, _mask);
        bool timedOut = Failures.IsTimeout(exception, callerToken);
        bool connectionLost = exception is ChannelAllocationException || IsGone;
        return new BrokerException(failure, timedOut, connectionLost);
    }

    private BrokerException TimedOut(string text, bool connectionLost) =>
        new(
            new BrokerFailure(Failure.Network, 0, _mask.Text(text), null),
            timedOut: true,
            connectionLost);
}
