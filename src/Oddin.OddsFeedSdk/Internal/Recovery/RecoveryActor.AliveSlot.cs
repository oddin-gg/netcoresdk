using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryActor
{
    /// <summary>
    /// The alives of one producer the actor has not taken yet, as much of them as the machine needs:
    /// the last subscribed one before the first unsubscribed one, where a gap starts; that first
    /// unsubscribed one, which opens the gap; and the latest. And, for the machine's first alive of the
    /// producer, the first, received earliest, and the one that shows the producer's clock earliest at
    /// its own receipt. Those count: they came while the producer was enabled, in one period between a
    /// disable and the next, and an alive after a disable and an enable forgets them. And every alive,
    /// also one that came while the client had the producer disabled, the newest
    /// <see cref="RecoveryMachine.MaxOffsetsKept"/> of a flood, for the offsets the stateful recovery
    /// window's start is read by: the producer's clock runs whatever the client's state of it. Guarded
    /// by its map's lock. Not private for a test: the machine keeps no more offsets either, so the
    /// slot's own cap, which bounds what a flood holds, shows nowhere else.
    /// </summary>
    internal sealed class AliveSlot
    {
        internal sealed record Seen(
            long GeneratedAt, long MarkAt, Stamp Received, bool Subscribed, long EnableEpoch)
        {
            /// <summary>The producer's clock as this alive shows it at its receipt, as the machine places a point.</summary>
            internal long Point() => Math.Min(MarkAt, Received.Wall);
        }

        /// <summary>Which slot of its producer this is: a fact hands over the slot it was queued for, not one started since.</summary>
        private long _id;

        /// <summary>Whether its fact found it waiting for a change, which hands it over then: no fact of it is queued.</summary>
        private bool _waiting;

        /// <summary>The alive that came first of those that count, null while none has, or since they were forgotten.</summary>
        private Seen? _first;

        /// <summary>
        /// The first unsubscribed alive that came while the producer was enabled and is no alive that counts,
        /// since a disable and an enable came after it: it tells the producer had stopped sending. None for an
        /// alive of the disabled time.
        /// </summary>
        private Seen? _heldUnsubscribed;

        /// <summary>
        /// The alives <see cref="StartAgain"/> set aside, oldest first, the newest
        /// <see cref="RecoveryMachine.MaxOffsetsKept"/>: their offsets are told by the fact queued for the slot
        /// before, which finds the slot started again and has nothing else of it to hand over.
        /// </summary>
        private readonly Queue<Seen> _earlier = new();

        private Seen? _latest;
        private Seen? _lastSubscribedBeforeUnsubscribed;
        private Seen? _firstUnsubscribed;

        /// <summary>Whether an alive came after the first unsubscribed one.</summary>
        private bool _afterUnsubscribed;

        /// <summary>
        /// The alive that counts with the earliest point, the earlier received of two that tie; none without a
        /// positive stamp.
        /// </summary>
        private Seen? _lowest;

        /// <summary>Every alive, oldest first, the newest <see cref="RecoveryMachine.MaxOffsetsKept"/> of them.</summary>
        private readonly Queue<Seen> _all = new();

        internal AliveSlot(long id) => _id = id;

        internal long Id() => _id;

        /// <summary>Its fact found it waiting for a change: the change's fact hands it over.</summary>
        internal void Waits() => _waiting = true;

        internal bool Waiting() => _waiting;

        /// <summary>
        /// Started again under a new id, with a fact of its own to come: the alives that count are forgotten,
        /// their offsets kept, and it waits for nothing until that fact finds it.
        /// </summary>
        internal void StartAgain(long id)
        {
            _id = id;
            _waiting = false;
            if (_heldUnsubscribed == null)
            {
                // counted when it came, so the producer was enabled then
                _heldUnsubscribed = _firstUnsubscribed;
            }

            // the offsets of what came before are told by the fact queued for the slot's earlier id, which comes
            // before any queued since, and not again with this slot's
            foreach (Seen alive in _all)
            {
                _earlier.Enqueue(alive);
            }

            while (_earlier.Count > RecoveryMachine.MaxOffsetsKept)
            {
                _earlier.Dequeue();
            }

            _all.Clear();
            ForgetStatus();
        }

        /// <summary>An unsubscribed alive of an earlier enabled period that no longer counts, for what it says of the gap.</summary>
        internal void HoldUnsubscribed(Seen alive)
        {
            _heldUnsubscribed ??= alive;
        }

        internal Seen? HeldUnsubscribed() => _heldUnsubscribed;

        /// <summary>The alives <see cref="StartAgain"/> set aside, taken: none the next time.</summary>
        internal List<Seen> TakeEarlier()
        {
            if (_earlier.Count == 0)
            {
                return new List<Seen>();
            }

            var taken = new List<Seen>(_earlier);
            _earlier.Clear();
            return taken;
        }

        /// <summary>
        /// An alive joins: for its offset always, and, when it <paramref name="counts"/>, as an alive of the
        /// producer: it came in an enable epoch the producer was enabled in.
        /// </summary>
        internal void Add(Seen alive, bool counts)
        {
            _all.Enqueue(alive);
            if (_all.Count > RecoveryMachine.MaxOffsetsKept)
            {
                _all.Dequeue();
            }

            if (!counts)
            {
                return;
            }

            _first ??= alive;
            if (alive.GeneratedAt > 0 && (_lowest == null || alive.Point() < _lowest.Point()))
            {
                _lowest = alive;
            }

            if (_firstUnsubscribed != null)
            {
                _afterUnsubscribed = true;
            }
            else if (alive.Subscribed)
            {
                _lastSubscribedBeforeUnsubscribed = alive;
            }
            else
            {
                _firstUnsubscribed = alive;
            }

            _latest = alive;
        }

        /// <summary>The alives that count are forgotten; their offsets are kept.</summary>
        internal void ForgetStatus()
        {
            _first = null;
            _lowest = null;
            _latest = null;
            _lastSubscribedBeforeUnsubscribed = null;
            _firstUnsubscribed = null;
            _afterUnsubscribed = false;
        }

        /// <summary>Every alive, in the order they came, the newest <see cref="RecoveryMachine.MaxOffsetsKept"/> of a flood.</summary>
        internal IEnumerable<Seen> All() => _all;

        /// <summary>The alive that came first of those that count, or null for none.</summary>
        internal Seen? First() => _first;

        /// <summary>The alive that counts that shows the producer's clock earliest at its receipt, or null for none.</summary>
        internal Seen? Lowest() => _lowest;

        /// <summary>
        /// The earliest receipt of the alives the slot holds: those kept for their offsets, the held
        /// unsubscribed one, the first, the last ones and the lowest, or null without one.
        /// </summary>
        internal Stamp? EarliestReceipt()
        {
            Stamp? earliest = null;
            foreach (Seen alive in _all)
            {
                earliest = Earlier(earliest, alive.Received);
            }

            if (_heldUnsubscribed != null)
            {
                earliest = Earlier(earliest, _heldUnsubscribed.Received);
            }

            if (_first != null)
            {
                earliest = Earlier(earliest, _first.Received);
            }

            foreach (Seen alive in InOrder())
            {
                earliest = Earlier(earliest, alive.Received);
            }

            if (_lowest != null)
            {
                earliest = Earlier(earliest, _lowest.Received);
            }

            return earliest;
        }

        private static Stamp Earlier(Stamp? first, Stamp received)
            => first == null || received.Mono < first.Value.Mono ? received : first.Value;

        /// <summary>What to hand the machine of the alives that count, in the order they came; none when none counts.</summary>
        internal List<Seen> InOrder()
        {
            var seen = new List<Seen>(3);
            Seen? before = _lastSubscribedBeforeUnsubscribed;
            Seen? unsubscribed = _firstUnsubscribed;
            Seen? last = _latest;
            if (unsubscribed == null)
            {
                if (last != null)
                {
                    seen.Add(last);
                }

                return seen;
            }

            if (before != null)
            {
                seen.Add(before);
            }

            seen.Add(unsubscribed);
            if (_afterUnsubscribed && last != null)
            {
                seen.Add(last);
            }

            return seen;
        }
    }
}
