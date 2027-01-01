using OfferResult = Oddin.OddsFeedSdk.Internal.Amqp.Offer;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>What became of a delivery offered to a <see cref="SessionQueue"/>.</summary>
internal enum Offer
{
    /// <summary>The queue took the delivery.</summary>
    Queued,

    /// <summary>
    /// Refused for want of room. On a queue that breaks, this first refusal breaks the epoch; on the alive
    /// queue it is dropped and counted.
    /// </summary>
    Full,

    /// <summary>From a replaced channel, which is gone and took the delivery with it.</summary>
    Stale,

    /// <summary>After the queue closed for good, which took the delivery with it.</summary>
    Closed,

    /// <summary>Of an epoch that already broke: nothing more of it is admitted.</summary>
    Broken,
}

/// <summary>
/// A session's deliveries between the broker and the session's dispatcher. It holds as many as the
/// prefetch lets the broker send unacknowledged; before a new channel's consumer starts, the old
/// channel's deliveries are taken out, and a late one from the old channel is turned away, under the
/// same lock - so the new channel's room is its own and adding never waits. Should it be full all the
/// same, the delivery is counted and refused, never waited for: the consumer thread serves every
/// session.
/// </summary>
/// <remarks>
/// Safe for concurrent use: the broker's consumer thread adds, the session's dispatcher takes.
/// </remarks>
internal sealed class SessionQueue
{
    private readonly object _gate = new();
    private readonly Queue<RawDelivery> _deliveries = new();
    private readonly int _capacity;
    private readonly long? _maxBytes;
    private readonly bool _breaks;
    private long _bytes;
    private long _oldestEpoch;
    private long _brokenEpoch = long.MinValue;
    private bool _closed;
    private long _overflowed;
    private long _stale;
    private long _removed;

    /// <param name="capacity">How many deliveries it holds.</param>
    /// <param name="maxBytes">An optional limit over the bodies it holds; one that came without its body takes nothing.</param>
    /// <param name="breaks">
    /// Whether a delivery that finds no room breaks its epoch: from then on every delivery of that epoch is
    /// refused. The alive queue does not break; no room drops the delivery and counts it.
    /// </param>
    internal SessionQueue(int capacity, long? maxBytes = null, bool breaks = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
        _maxBytes = maxBytes;
        _breaks = breaks;
    }

    /// <summary>The lock that guards the queue, shared with the session side for its epoch and current link.</summary>
    internal object Gate => _gate;

    /// <summary>Whether a delivery that finds no room breaks its epoch.</summary>
    internal bool Breaks => _breaks;

    /// <summary>Adds without waiting, unless it is full, closed, broken or the delivery comes from a replaced channel.</summary>
    internal Offer Offer(RawDelivery delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        lock (_gate)
        {
            if (_closed)
                return OfferResult.Closed;
            if (delivery.Epoch < _oldestEpoch)
            {
                _stale++;
                return OfferResult.Stale;
            }

            if (delivery.Epoch <= _brokenEpoch)
                return OfferResult.Broken;

            if (_deliveries.Count >= _capacity || (_maxBytes is { } max && _bytes + HeldBytes(delivery) > max))
            {
                _overflowed++;
                if (_breaks && delivery.Epoch > _brokenEpoch)
                    _brokenEpoch = delivery.Epoch;
                return OfferResult.Full;
            }

            _deliveries.Enqueue(delivery);
            _bytes += HeldBytes(delivery);
            Monitor.PulseAll(_gate);
            return OfferResult.Queued;
        }
    }

    /// <summary>
    /// Counts a delivery its own channel turned away before it was copied: stale when the channel was
    /// replaced, as <see cref="Offer(RawDelivery)"/> counts it.
    /// </summary>
    internal void TurnAway(long epoch)
    {
        lock (_gate)
        {
            if (!_closed && epoch < _oldestEpoch)
                _stale++;
        }
    }

    /// <summary>
    /// From the first delivery that found no room, or an exception while admitting, everything of
    /// <paramref name="epoch"/> is refused. What the queue holds of the epoch already stays: it is the
    /// prefix without a gap. The alive queue does not break.
    /// </summary>
    internal void Break(long epoch)
    {
        lock (_gate)
        {
            if (!_breaks)
                return;
            if (epoch > _brokenEpoch)
                _brokenEpoch = epoch;
        }
    }

    /// <summary>
    /// From now on only deliveries of <paramref name="epoch"/> or later: those of older channels are taken
    /// out, and turned away when they come late. What a channel replacement does first.
    /// </summary>
    internal void RemoveEpochsBefore(long epoch)
    {
        lock (_gate)
        {
            long oldest = Math.Max(_oldestEpoch, epoch);
            if (_deliveries.Count == 0)
            {
                _oldestEpoch = oldest;
                return;
            }

            // built before anything is changed, so a failure leaves the queue as it was
            RawDelivery[] all = _deliveries.ToArray();
            var kept = new List<RawDelivery>(all.Length);
            long bytes = 0;
            long removed = 0;
            foreach (RawDelivery delivery in all)
            {
                if (delivery.Epoch < oldest)
                {
                    removed++;
                }
                else
                {
                    kept.Add(delivery);
                    bytes += HeldBytes(delivery);
                }
            }

            _oldestEpoch = oldest;
            _deliveries.Clear();
            foreach (RawDelivery delivery in kept)
                _deliveries.Enqueue(delivery);
            _bytes = bytes;
            _removed += removed;
        }
    }

    /// <summary>
    /// Its channel closed for good: what it holds is dropped, and so is what comes late. Nobody takes from
    /// it any more, and a closed feed, which stays reachable for its health, would otherwise keep up to the
    /// prefetch of message bodies. The broker let them go with the channel.
    /// </summary>
    internal void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _deliveries.Clear();
            _bytes = 0;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>The next delivery without waiting, if there is one.</summary>
    internal bool TryTake(out RawDelivery delivery)
    {
        lock (_gate)
        {
            if (_deliveries.Count == 0)
            {
                delivery = null!;
                return false;
            }

            delivery = _deliveries.Dequeue();
            _bytes -= HeldBytes(delivery);
            return true;
        }
    }

    /// <summary>
    /// The next delivery, blocking the caller until one comes or the queue closes (null). One reader; no
    /// timeout and no polling.
    /// </summary>
    internal RawDelivery? Take()
    {
        lock (_gate)
        {
            while (_deliveries.Count == 0 && !_closed)
                Monitor.Wait(_gate);
            if (_deliveries.Count == 0)
                return null;
            RawDelivery delivery = _deliveries.Dequeue();
            _bytes -= HeldBytes(delivery);
            return delivery;
        }
    }

    /// <summary>Not the delivery's size: a body over the maximum is not copied, only its size is known.</summary>
    private static int HeldBytes(RawDelivery delivery) => delivery.Body?.Length ?? 0;

    internal int Size
    {
        get
        {
            lock (_gate)
                return _deliveries.Count;
        }
    }

    /// <summary>Deliveries refused because the queue was full, which the prefetch should never let happen.</summary>
    internal long Overflowed
    {
        get
        {
            lock (_gate)
                return _overflowed;
        }
    }

    /// <summary>Deliveries of a replaced channel that arrived after it was replaced.</summary>
    internal long Stale
    {
        get
        {
            lock (_gate)
                return _stale;
        }
    }

    /// <summary>Deliveries of a replaced channel that a replacement took out of the queue.</summary>
    internal long Removed
    {
        get
        {
            lock (_gate)
                return _removed;
        }
    }

    /// <summary>
    /// Deliveries of a replaced channel that the session never got: those still queued when it was
    /// replaced, taken out, and those that arrived after, turned away. The broker let them go with the
    /// channel; recovery covers them.
    /// </summary>
    internal long EpochDiscards
    {
        get
        {
            lock (_gate)
                return _removed + _stale;
        }
    }
}
