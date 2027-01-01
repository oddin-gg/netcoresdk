using System.Diagnostics.CodeAnalysis;
using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>
/// One opened channel of the transport: its epoch, its own channel, its first loss and the acknowledgements
/// being sent on it. It is the channel's listener.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The token source is cancelled when the link ends and left to the garbage collector so an acknowledgement still in flight can read its token.")]
internal sealed class BrokerLink : IChannelListener
{
    private static readonly BrokerFailure AdmissionBroken =
        new(Failure.Network, 0, "the session's queue refused a delivery", null);

    private static readonly BrokerFailure AckFailure =
        new(Failure.Network, 0, "an acknowledgement failed", null);

    private readonly object _gate = new();
    private readonly BrokerTransport _transport;
    private readonly ConnectionState _connectionState;
    private readonly FeedClock _clock;
    private readonly int _maxMessageSize;
    private readonly CancellationTokenSource _ackCts = new();
    private IBrokerChannel? _channel;
    private Task? _closeTask;
    private TaskCompletionSource? _acksIdle;
    private int _acksInFlight;
    private bool _published;
    private volatile bool _wasPublished;
    private volatile bool _consumed;
    private volatile bool _retired;
    private volatile bool _lost;
    private BrokerFailure? _loss;
    private volatile bool _lossTold;

    internal BrokerLink(
        long epoch,
        ChannelEntry entry,
        FeedClock clock,
        int maxMessageSize,
        BrokerTransport transport,
        ConnectionState connectionState)
    {
        Epoch = epoch;
        Entry = entry;
        _clock = clock;
        _maxMessageSize = maxMessageSize;
        _transport = transport;
        _connectionState = connectionState;
    }

    internal long Epoch { get; }

    internal ChannelEntry Entry { get; }

    /// <summary>The connection this link was opened on: its loss reports go to that connection's state.</summary>
    internal ConnectionState ConnectionState => _connectionState;

    internal bool IsConsumed => _consumed;

    /// <summary>Whether the link was ever the current one: only the loss of such a link is told.</summary>
    internal bool WasPublished => _wasPublished;

    internal bool IsRetired => _retired;

    internal bool IsLost => _lost;

    internal bool LossTold
    {
        get => _lossTold;
        set => _lossTold = value;
    }

    internal BrokerFailure? Loss
    {
        get
        {
            lock (_gate)
                return _loss;
        }
    }

    internal void SetChannel(IBrokerChannel channel)
    {
        lock (_gate)
            _channel = channel;
    }

    /// <summary>Makes the link the current one of its channel, unless it was lost or retired meanwhile.</summary>
    internal bool TryPublish()
    {
        lock (_gate)
        {
            if (_retired || _lost)
                return false;
            _published = true;
            _wasPublished = true;
            return true;
        }
    }

    internal void MarkConsumed() => _consumed = true;

    /// <summary>Retires the link: its deliveries are refused and its acknowledgements skipped.</summary>
    internal void Retire()
    {
        lock (_gate)
        {
            _retired = true;
            _published = false;
        }
    }

    /// <summary>Marks the link lost, keeping the first reason; false when it was retired or already lost.</summary>
    internal bool MarkLost(BrokerFailure failure)
    {
        lock (_gate)
        {
            if (_retired || _lost)
                return false;
            _lost = true;
            _loss = failure;
            _published = false;
            return true;
        }
    }

    public void Lost(BrokerFailure failure, bool connectionLost)
    {
        ArgumentNullException.ThrowIfNull(failure);
        // Before the link is marked: who sees the link lost must see whose loss it is.
        if (connectionLost)
            _connectionState.ReportLost(failure);
        if (MarkLost(failure))
            _transport.Wake();
    }

    public void Delivered(in BrokerDelivery delivery)
    {
        if (_retired || _lost)
        {
            Entry.Queue.TurnAway(Epoch);
            return;
        }

        try
        {
            Stamp receivedAt = _clock.Stamp();
            long atReceipt = 0;
            if (Entry.AtReceipt is { } reading)
            {
                try
                {
                    atReceipt = reading();
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref Entry.HandlerFailures);
                }
            }

            int size = delivery.Body.Length;
            byte[]? body = size > _maxMessageSize ? null : delivery.Body.ToArray();
            var raw = new RawDelivery(
                body,
                size,
                delivery.RoutingKey,
                delivery.ContentEncoding,
                delivery.DeliveryTag,
                Epoch,
                receivedAt,
                delivery.SentAt,
                atReceipt,
                this);
            Offer offered = Entry.Queue.Offer(raw);
            switch (offered)
            {
                case Offer.Queued:
                    if (Entry.Queued is { } hook)
                    {
                        try
                        {
                            hook(delivery.RoutingKey);
                        }
                        catch (Exception)
                        {
                            Interlocked.Increment(ref Entry.HandlerFailures);
                        }
                    }

                    break;
                case Offer.Full:
                    if (Entry.Queue.Breaks)
                    {
                        Entry.Queue.Break(Epoch);
                        if (MarkLost(AdmissionBroken))
                            _transport.Wake();
                    }

                    break;
                default:
                    break;
            }
        }
        catch (Exception)
        {
            Entry.Queue.Break(Epoch);
            if (MarkLost(AdmissionBroken))
                _transport.Wake();
        }
    }

    /// <summary>Counts an acknowledgement in, only while the link is current and not closed.</summary>
    internal bool TryBeginAck(long deliveryEpoch)
    {
        lock (_gate)
        {
            if (!_published || deliveryEpoch != Epoch || _transport.IsClosed)
                return false;
            _acksInFlight++;
            return true;
        }
    }

    internal Task SendAckAsync(ulong deliveryTag)
    {
        IBrokerChannel? channel;
        lock (_gate)
            channel = _channel;
        if (channel is null)
            return Task.FromException(new InvalidOperationException("the channel is gone"));
        return channel.AckAsync(deliveryTag, _ackCts.Token);
    }

    internal void EndAck()
    {
        lock (_gate)
        {
            _acksInFlight--;
            if (_acksInFlight == 0 && _acksIdle is { } idle)
            {
                _acksIdle = null;
                idle.TrySetResult();
            }
        }
    }

    /// <summary>An acknowledgement failed on a current link: a credit may be gone, so the link is lost.</summary>
    internal void AckFailed(Exception exception)
    {
        if (exception is BrokerException { ConnectionLost: true } broker)
            _connectionState.ReportLost(broker.Failure);
        if (MarkLost(AckFailure))
            _transport.Wake();
    }

    internal async Task<bool> WaitForAcksAsync(
        TimeSpan limit,
        TimeProvider time,
        CancellationToken cancellationToken = default)
    {
        Task idle;
        lock (_gate)
        {
            if (_acksInFlight == 0)
                return true;
            _acksIdle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            idle = _acksIdle.Task;
        }

        try
        {
            await idle.WaitAsync(limit, time, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    internal void CancelAcks()
    {
        Task? cancellation;
        try
        {
            cancellation = _ackCts.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _ = cancellation.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Waits for the acknowledgements being sent, no longer than the step limit, then closes the channel.
    /// Called once per link; a second call returns the same task. Cancelling
    /// <paramref name="cancellationToken"/> leaves the close without waiting for the channel.
    /// </summary>
    internal Task CloseAsync(
        TimeSpan stepLimit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        TaskCompletionSource? start = null;
        Task task;
        lock (_gate)
        {
            if (_closeTask is null)
            {
                start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _closeTask = start.Task;
            }

            task = _closeTask;
        }

        if (start is not null)
            _ = RunCloseAsync(start, stepLimit, time, cancellationToken);
        return task;
    }

    private async Task RunCloseAsync(
        TaskCompletionSource completion,
        TimeSpan stepLimit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        try
        {
            bool ended = await WaitForAcksAsync(stepLimit, time, cancellationToken).ConfigureAwait(false);
            if (!ended)
                CancelAcks();
            if (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetResult();
                return;
            }

            IBrokerChannel? channel;
            lock (_gate)
            {
                channel = _channel;
                _channel = null;
            }

            if (channel is not null)
            {
                Task closing = channel.CloseAsync();
                try
                {
                    await closing.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    RabbitBrokerConnection.Observe(closing);
                    completion.TrySetResult();
                    return;
                }
            }

            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }
}
