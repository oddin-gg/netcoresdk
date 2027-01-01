using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using OfferResult = Oddin.OddsFeedSdk.Internal.Amqp.Offer;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// A session's deliveries for a test: a real queue, an epoch the test sets, the acknowledgements
/// recorded, and an acknowledgement the test can hold until the channel ends.
/// </summary>
internal sealed class FakeDeliveries : ISessionDeliveries
{
    private readonly object _gate = new();
    private readonly SessionQueue _queue = new(10);
    private readonly List<ulong> _acked = new();
    private readonly TaskCompletionSource _firstAck = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _epoch;
    private TaskCompletionSource? _held;

    /// <summary>Completes when the first acknowledgement is recorded.</summary>
    internal Task WhenAckedAsync() => _firstAck.Task;

    /// <summary>Runs at the start of every acknowledgement, before it is recorded.</summary>
    internal Action? OnAck { get; set; }

    /// <summary>Runs on the acknowledging thread once the ack is recorded, outside the lock, before its task is returned.</summary>
    internal Action? OnAcked { get; set; }

    /// <summary>The channel's current epoch; the test sets it.</summary>
    internal long CurrentEpoch
    {
        get => Volatile.Read(ref _epoch);
        set => Volatile.Write(ref _epoch, value);
    }

    /// <summary>The delivery tags acknowledged, in order.</summary>
    internal IReadOnlyList<ulong> Acked
    {
        get
        {
            lock (_gate)
            {
                return [.. _acked];
            }
        }
    }

    internal SessionQueue Queue => _queue;

    internal void ClearAcks()
    {
        lock (_gate)
        {
            _acked.Clear();
        }
    }

    /// <summary>Holds the next acknowledgement until the test releases it or the channel ends.</summary>
    internal void HoldAck()
    {
        lock (_gate)
        {
            _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    internal void ReleaseAck()
    {
        lock (_gate)
        {
            _held?.TrySetResult();
            _held = null;
        }
    }

    /// <summary>Replaces the channel: moves the epoch and takes the old deliveries out of the queue.</summary>
    internal void ReplaceChannel(long epoch)
    {
        Volatile.Write(ref _epoch, epoch);
        _queue.RemoveEpochsBefore(epoch);
    }

    internal OfferResult Offer(RawDelivery delivery) => _queue.Offer(delivery);

    public RawDelivery? Take() => _queue.Take();

    public void StopTaking()
    {
        _queue.Close();
        lock (_gate)
        {
            _held?.TrySetResult();
            _held = null;
        }
    }

    public long Epoch() => Volatile.Read(ref _epoch);

    public Task AckAsync(RawDelivery delivery)
    {
        OnAck?.Invoke();
        Task ack;
        lock (_gate)
        {
            _acked.Add(delivery.DeliveryTag);
            _firstAck.TrySetResult();
            ack = _held?.Task ?? Task.CompletedTask;
        }

        OnAcked?.Invoke();
        return ack;
    }
}
