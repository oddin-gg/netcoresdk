using System.Threading.Channels;
using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryActor
{
    /// <summary>
    /// Puts a fact in one of the lesser queues, never waiting; false when it was dropped or the actor
    /// was closed before the write. A fact written is the actor's from then on, whatever the close says
    /// by the time the write returns. The essential facts go through <see cref="PostEssential"/>.
    /// </summary>
    private bool Post(Channel<Fact> queue, Fact fact)
    {
        if (_closed)
        {
            return false;
        }

        BeforePostWrite(fact);
        if (!queue.Writer.TryWrite(fact))
        {
            if (_closed)
            {
                return false;
            }

            Dropped(fact);
            return false;
        }

        AfterPostWrite(fact);
        _signal.Set();
        return true;
    }

    /// <summary>
    /// An essential fact, counted from before its look at the close until it is queued, so the
    /// closing actor, which waits until none is counted, finds every one queued before the close: a
    /// fact either sees the close, and is dropped as one posted after it, or is in the queue by then.
    /// Never taken back, since the actor then handles it. Its queue has no capacity of its own.
    /// </summary>
    private bool PostEssential(Fact fact)
    {
        Interlocked.Increment(ref _posting);
        try
        {
            if (_closed)
            {
                return false;
            }

            BeforeEssentialOffer();
            if (!_essential.Writer.TryWrite(fact))
            {
                return false;
            }

            AfterPostWrite(fact);
            return true;
        }
        finally
        {
            Interlocked.Decrement(ref _posting);
            _signal.Set();
        }
    }

    private void Dropped(Fact fact)
    {
        long dropped = _counters.IncrementFactsDropped();
        // the first, then one in a thousand: a full queue is a wedged actor, and the watchdog says so
        if (dropped == 1 || dropped % 1_000 == 0)
        {
            _log.QueueFull(fact.GetType().Name, dropped);
        }
    }

    /// <summary>Where a session's dispatcher posts its facts, bound to its session.</summary>
    private sealed class SessionFactPoster : ISessionFacts
    {
        private readonly RecoveryActor _actor;
        private readonly int _id;

        internal SessionFactPoster(RecoveryActor actor, int id)
        {
            _actor = actor;
            _id = id;
        }

        public void Processed(
            long producerId, long generatedAt, long markAt, Stamp taken, long queueEpoch, long requestId, long done)
            => _actor.Post(
                _actor._samples,
                new Fact.Processed(_id, producerId, generatedAt, markAt, taken, queueEpoch, requestId, done));

        public void Alive(long producerId, long generatedAt, long markAt, Stamp taken, long queueEpoch, bool subscribed)
            => _actor.Post(
                _actor._samples,
                new Fact.SessionAlive(_id, producerId, generatedAt, markAt, taken, queueEpoch, subscribed));

        public void SnapshotComplete(long producerId, long requestId, long queueEpoch)
        {
            // essential facts are never dropped, so a flood of them is stopped here: one of a
            // request this feed never asked for completes nothing, and one queued already is
            // all the actor needs of it
            if (!_actor._issued.ContainsKey(requestId))
            {
                _actor.StrayComplete(requestId, _actor._counters.IncrementUnknownCompletions());
                return;
            }

            var complete = new Fact.SnapshotComplete(_id, producerId, requestId, queueEpoch);
            if (_actor._completesQueued.TryAdd(complete, 0) && !_actor.PostEssential(complete))
            {
                _actor._completesQueued.TryRemove(complete, out _);
            }
        }

        public void RecoveryDiscarded(long producerId, long requestId)
        {
            // never dropped, as the completion it belongs to: a recovery counted as delivered is wrong. One of
            // a request this feed never asked for marks nothing, and the completion counts that
            if (!_actor._issued.TryGetValue(requestId, out bool isEvent))
            {
                return;
            }

            var discarded = new Fact.RecoveryDiscarded(_id, producerId, requestId, isEvent);
            if (_actor._discardsQueued.TryAdd(discarded, 0) && !_actor.PostEssential(discarded))
            {
                _actor._discardsQueued.TryRemove(discarded, out _);
            }
        }

        public void ChannelLost(long queueEpoch)
            => _actor.PostEssential(new Fact.ChannelLost(_id, queueEpoch));

        public void ChannelReopened(long queueEpoch)
            => _actor.PostEssential(new Fact.ChannelReopened(_id, queueEpoch));

        public void Closed() => _actor.PostEssential(new Fact.Closed(_id));
    }
}
