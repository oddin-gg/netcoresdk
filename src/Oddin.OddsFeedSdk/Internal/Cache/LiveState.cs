using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Cache;

/// <summary>
/// The fields the feed owns - live status, scores, period scores, the match clock, the winner - of
/// each entity, kept with the watermarks that say who may write them: the feed, or REST once the feed
/// has gone quiet on the entity; while it is live, REST only fills what the feed has not sent. They
/// are not in an <see cref="EntityCache{TKey}"/>: there one endpoint owns each field, and these have two
/// writers whose order only the watermarks know. A value and its watermark change in one step, so neither
/// writer can put an older value over a newer one. A feed message's write never waits for a load: only a
/// summary's write looks into an entity cache, to ask in the same step whether it is outdated.
///
/// <para>The watermark is the timestamp of the last live message that wrote, per entity and producer,
/// with when the SDK received it. A message older than the watermark of its producer does not write;
/// it is still delivered. One exception: a watermark that no delivery delay explains must not hold the
/// correct messages that follow back, so a message older than it writes, and takes the watermark down
/// to its own timestamp, when it was received after every message that wrote, was generated so much
/// before the watermark's that the two deliveries' delays cannot account for the gap (see <see cref="Takeover"/>), is itself timely,
/// and is not older than the timestamp the watermark had before a write ahead of its producer's clock raised it. A replayed message writes in the order it comes. The feed's and the API's
/// clocks are never compared: REST writes only when the entity has no watermark younger than
/// <see cref="StatusAgeMillis"/> by the SDK's own clock, and a message whose corrected age is over the same limit
/// writes nothing either, being a delayed backlog message REST has since taken over from. That
/// clock is the feed's monotonic one, read in millis: how long ago the SDK received a message, or
/// wrote a response, is a duration between two local events, so a step of the wall clock changes
/// none of them. The message's own timestamp is the producer's and is only compared with the
/// producer's.</para>
///
/// <para>One lock guards it all; what it guards is a map lookup and a few small copies. A record lives 24
/// hours after its last write. Those the feed owns - wrote within the status age - are kept apart
/// from the others, in the order the feed wrote them, and join the others, as their newest, when
/// that ends. Over <c>maximumSize</c>, the oldest of the others goes - by its last REST write, or by
/// when the feed stopped owning it - and never the one just written: its reader loads
/// the summary again. One the feed owns stays, so REST does not take over a live entity for want of
/// room; past twice the bound, with no other left to go, the oldest the feed owns go, and are
/// counted.</para>
///
/// <para>Safe for concurrent use.</para>
/// </summary>
/// <param name="maximumSize">how many records it holds before the oldest of those the feed does not own go</param>
/// <param name="clock">the feed's clock, of which the monotonic side counts every age here</param>
/// <param name="takeover">the margins of the exception to the watermark's order</param>
internal sealed class LiveState<TKey>(long maximumSize, FeedClock clock, Takeover takeover)
    where TKey : notnull
{
    /// <summary>The match status age: how long the feed owns an entity after its last live message.</summary>
    internal const long StatusAgeMillis = 20 * 60 * 1000;

    internal const long AgeMillis = 24 * 60 * 60 * 1000;

    /// <summary>A reading that was never taken: the feed's monotonic clock reads 1 or more.</summary>
    private const long Never = 0;

    /// <summary>A mark with no stamp before a stamp ahead to keep: no takeover is bound below any.</summary>
    private const long NoFloor = long.MinValue;

    /// <summary>
    /// A mark whose first stamp was ahead of its producer's now: there is no stamp before it to keep
    /// a takeover above, and a stamp ahead that follows it must not make that one the floor, so it
    /// records none either. It holds no takeover back: every stamp of one is above it.
    /// </summary>
    private const long AheadFromStart = long.MinValue + 1;

    private readonly long _maximumSize = CheckMaximumSize(maximumSize);
    private readonly FeedClock _clock = clock;
    private readonly Takeover _takeover = takeover;
    private readonly Lock _gate = new();

    /// <summary>Those the feed owns, in the order it wrote them, oldest first; under the lock.</summary>
    private readonly OrderedMap<Live> _owned = new();

    /// <summary>
    /// The others, in the order of their last write or of when the feed stopped owning them, oldest
    /// first; under the lock.
    /// </summary>
    private readonly OrderedMap<Live> _others = new();

    private long _dropped;

    /// <summary>With the feed's clock, of which the monotonic side counts every age here.</summary>
    internal LiveState(long maximumSize, FeedClock clock)
        : this(maximumSize, clock, Takeover.Defaults)
    {
    }

    /// <summary>The one lock that guards it all; for a test.</summary>
    internal Lock Gate => _gate;

    /// <summary>
    /// Writes a live message's values for <paramref name="entity"/>, and records its watermark, unless it is
    /// older than the last one from its producer, with the exception of <see cref="Takeover"/>, or its
    /// corrected age is over <see cref="StatusAgeMillis"/>. For a message that may take the watermark over.
    /// </summary>
    /// <param name="entity">the entity the message is about</param>
    /// <param name="producer">the producer the message came from</param>
    /// <param name="timestamp">the message's timestamp, the feed's clock</param>
    /// <param name="ageMillis">the message's corrected age, in millis on the producer's clock, less its offset</param>
    /// <param name="receivedAt">when the SDK received it, in millis on the feed's monotonic clock</param>
    /// <param name="write">the values the message carries</param>
    /// <returns>whether it wrote</returns>
    internal bool FeedWriteIfNewer(
        TKey entity,
        long producer,
        long timestamp,
        long ageMillis,
        long receivedAt,
        LiveWrite write) =>
        FeedWriteIfNewer(entity, producer, timestamp, ageMillis, receivedAt, true, write);

    /// <summary>
    /// As above, for a message that <paramref name="mayTakeOver"/> the watermark of a later timestamp, or not:
    /// then it is refused when older than the watermark, whatever else is true of it.
    /// </summary>
    /// <param name="entity">the entity the message is about</param>
    /// <param name="producer">the producer the message came from</param>
    /// <param name="timestamp">the message's timestamp, the feed's clock</param>
    /// <param name="ageMillis">the message's corrected age, in millis on the producer's clock, less its offset</param>
    /// <param name="receivedAt">when the SDK received it, in millis on the feed's monotonic clock</param>
    /// <param name="mayTakeOver">whether the message may replace the watermark of a later timestamp</param>
    /// <param name="write">the values the message carries</param>
    /// <returns>whether it wrote</returns>
    internal bool FeedWriteIfNewer(
        TKey entity,
        long producer,
        long timestamp,
        long ageMillis,
        long receivedAt,
        bool mayTakeOver,
        LiveWrite write)
    {
        if (ageMillis > StatusAgeMillis)
        {
            return false;
        }

        return FeedWrite(entity, producer, timestamp, receivedAt, mayTakeOver ? ageMillis : null, write, true);
    }

    /// <summary>
    /// Writes a replayed message's values for <paramref name="entity"/> whatever its timestamp and its age: a
    /// replay's messages are old by design, and a run played again repeats the timestamps of the one
    /// before, so they write in the order they come, as 0.0.x wrote every message. The watermark
    /// keeps the newest timestamp that wrote.
    /// </summary>
    /// <param name="entity">the entity the message is about</param>
    /// <param name="producer">the producer the message came from</param>
    /// <param name="timestamp">the message's timestamp, the feed's clock</param>
    /// <param name="receivedAt">when the SDK received it, in millis on the feed's monotonic clock</param>
    /// <param name="write">the values the message carries</param>
    internal void FeedWriteReplayed(TKey entity, long producer, long timestamp, long receivedAt, LiveWrite write) =>
        FeedWrite(entity, producer, timestamp, receivedAt, null, write, false);

    /// <summary>
    /// A feed write, refused when <paramref name="inOrder"/> and older than its producer's watermark, unless
    /// <paramref name="correctedAge"/> is given and <see cref="Takeover"/> allows the message to replace the watermark.
    /// </summary>
    private bool FeedWrite(
        TKey entity,
        long producer,
        long timestamp,
        long receivedAt,
        long? correctedAge,
        LiveWrite write,
        bool inOrder)
    {
        lock (_gate)
        {
            long now = _clock.MonoMillis();
            Live? current = Current(entity, now);
            Mark? last = current?.Marks.GetValueOrDefault(producer);
            bool older = false;
            long floor = last is null ? NoFloor : last.Floor;
            if (inOrder && last is not null && last.Timestamp > timestamp)
            {
                if (correctedAge is not { } age
                    || !_takeover.Allows(
                        last.Timestamp,
                        last.NewestReceivedAt,
                        floor,
                        timestamp,
                        receivedAt,
                        age))
                {
                    return false;
                }

                older = true;
                // the message is believed over the watermark: the next jump is judged from it
                floor = NoFloor;
            }
            else if (inOrder)
            {
                if (correctedAge is not { } age)
                {
                    // a replayed message or a recovery's answer says nothing of the producer's now: by the jump
                    if (last is not null
                        && floor == NoFloor
                        && _takeover.Jumped(last.Timestamp, last.NewestReceivedAt, timestamp, receivedAt))
                    {
                        floor = last.Timestamp;
                    }
                }
                else if (_takeover.Ahead(age))
                {
                    // the stamp before the first one ahead: what an older message that is yet to come
                    // must not go below, kept through the stamps ahead that follow
                    if (floor == NoFloor)
                    {
                        floor = last is null ? AheadFromStart : last.Timestamp;
                    }
                }
                else if (_takeover.AtProducersNow(age))
                {
                    // the watermark is the producer's now: a stamp from before it is stale, and no
                    // takeover can pass it
                    floor = NoFloor;
                }
            }

            var marks = current is null
                ? new Dictionary<long, Mark>()
                : new Dictionary<long, Mark>(current.Marks);
            // a message that took the watermark over lowers it: the next one is judged by this one
            long newest = last is null || older ? timestamp : Math.Max(last.Timestamp, timestamp);
            // never moved back: a write received earlier than one before it, by a session that took
            // the lock later, leaves the latest receipt where it was
            long latest = last is null ? receivedAt : Math.Max(last.NewestReceivedAt, receivedAt);
            marks[producer] = new Mark(newest, receivedAt, latest, floor);
            Put(
                entity,
                new Live(
                    marks,
                    write.ApplyTo(ValuesOf(current)),
                    now,
                    now,
                    current is null ? Never : current.RestAt),
                true,
                now);
            return true;
        }
    }

    /// <summary>
    /// Writes a REST response's values for <paramref name="entity"/> if no producer has written within
    /// <see cref="StatusAgeMillis"/> of now, by the SDK's clock. A live message admitted meanwhile either comes
    /// first, and this does not write, or comes after and overwrites it: a REST answer from before the
    /// feed resumed cannot replace what the feed wrote. Nor can a fetch its loader abandoned replace
    /// what a newer one wrote: <paramref name="abandoned"/> is asked in the same step as the write.
    /// </summary>
    /// <param name="entity">the entity the response is about</param>
    /// <param name="write">the values the response carries</param>
    /// <param name="abandoned">whether the fetch the values came from was abandoned</param>
    /// <returns>whether it wrote</returns>
    internal bool RestWriteIfQuiet(TKey entity, LiveWrite write, Func<bool> abandoned)
    {
        lock (_gate)
        {
            long now = _clock.MonoMillis();
            long quietSince = now - StatusAgeMillis;
            Live? current = Current(entity, now);
            bool quiet = current is null
                || current.Marks.Values.All(mark => mark.NewestReceivedAt < quietSince);
            if (!quiet || abandoned())
            {
                return false;
            }

            Put(
                entity,
                new Live(
                    current is null ? new Dictionary<long, Mark>() : current.Marks,
                    write.ApplyTo(ValuesOf(current)),
                    now,
                    current is null ? Never : current.FeedAt,
                    now),
                false,
                now);
            return true;
        }
    }

    /// <summary>The same, for a write no loader can abandon; for a test.</summary>
    /// <param name="entity">the entity the response is about</param>
    /// <param name="write">the values the response carries</param>
    /// <returns>whether it wrote</returns>
    internal bool RestWriteIfQuiet(TKey entity, LiveWrite write) => RestWriteIfQuiet(entity, write, () => false);

    /// <summary>
    /// Fills the fields the entity's record has no value for from a REST response, whoever owns it:
    /// for a value a live feed may never send, such as a match's winner, which REST may have first.
    /// It clears nothing, and changes neither the watermarks nor how fresh the values are, so it
    /// takes nothing over from the feed. An entity with no record gets none: its next read loads the
    /// summary anyway. Nor does a fetch its loader abandoned fill anything. It cannot tell a value the
    /// feed cleared from one it never sent, so it is for fields no feed message clears.
    /// </summary>
    /// <param name="entity">the entity the response is about</param>
    /// <param name="write">the values the response carries</param>
    /// <param name="abandoned">whether the fetch the values came from was abandoned</param>
    /// <returns>whether it filled anything</returns>
    internal bool RestFill(TKey entity, LiveWrite write, Func<bool> abandoned)
    {
        lock (_gate)
        {
            Live? current = Current(entity, _clock.MonoMillis());
            if (current is null || abandoned())
            {
                return false;
            }

            var (values, added) = write.Fill(current.Values);
            if (!added)
            {
                return false;
            }

            // in its place: a fill is no write, and moves nothing nearer to or further from eviction
            (_owned.ContainsKey(entity) ? _owned : _others)
                .Put(
                    entity,
                    new Live(current.Marks, values, current.ChangedAt, current.FeedAt, current.RestAt));
            return true;
        }
    }

    /// <summary>The entity's live values, or null when it has no record: then its summary is loaded again.</summary>
    internal LiveValues? Get(TKey entity)
    {
        Live? live;
        lock (_gate)
        {
            live = Current(entity, _clock.MonoMillis());
        }

        if (live is null)
        {
            return null;
        }

        long lastFeed = live.Marks.Count == 0
            ? Never
            : live.Marks.Values.Max(mark => mark.NewestReceivedAt);
        return new LiveValues(live.Values, lastFeed, live.RestAt);
    }

    /// <summary>Records the feed owned that did not fit even past the bound, and were dropped.</summary>
    internal long Dropped() => Interlocked.Read(ref _dropped);

    /// <summary>How many records it holds before the oldest of those the feed does not own go.</summary>
    internal long MaximumSize() => _maximumSize;

    /// <summary>How many entities it holds a record for.</summary>
    internal long Size()
    {
        lock (_gate)
        {
            return (long)_owned.Count + _others.Count;
        }
    }

    /// <summary>Whether it holds the entity; for a test.</summary>
    internal bool Holds(TKey entity) => Get(entity) is not null;

    /// <summary>The entity's record, unless it aged out; under the lock.</summary>
    private Live? Current(TKey entity, long now)
    {
        if (!_owned.TryGet(entity, out Live? live))
        {
            _others.TryGet(entity, out live);
        }

        return live is null || Aged(live, now) ? null : live;
    }

    /// <summary>Writes the record as the newest, with those the feed owns or the others, and keeps the bound.</summary>
    private void Put(TKey entity, Live live, bool byFeed, long now)
    {
        _owned.Remove(entity);
        _others.Remove(entity);
        (byFeed ? _owned : _others).Put(entity, live);
        Trim(entity, now);
    }

    /// <summary>
    /// Moves those the feed stopped owning to the others, drops what aged out, then, over the bound,
    /// the oldest of the others but <paramref name="written"/>; past twice the bound, with none of those left, the
    /// oldest the feed owns, counted. Under the lock.
    /// </summary>
    private void Trim(TKey written, long now)
    {
        // the feed wrote these in this order, so those it no longer owns are the oldest
        for (var oldest = _owned.Oldest; oldest is not null;)
        {
            var next = oldest.Next;
            if (Owns(oldest.Value, now))
            {
                break;
            }

            _owned.Remove(oldest);
            _others.Put(oldest.Key, oldest.Value);
            oldest = next;
        }

        // none the feed still owns is that old
        DropAged(_others, now);
        while (_owned.Count + _others.Count > _maximumSize)
        {
            if (DropOldestBut(_others, written))
            {
                continue;
            }

            if (_owned.Count + _others.Count <= 2 * _maximumSize || !DropOldestBut(_owned, written))
            {
                return;
            }

            Interlocked.Increment(ref _dropped);
        }
    }

    private static void DropAged(OrderedMap<Live> records, long now)
    {
        for (var oldest = records.Oldest; oldest is not null;)
        {
            var next = oldest.Next;
            if (!Aged(oldest.Value, now))
            {
                return;
            }

            records.Remove(oldest);
            oldest = next;
        }
    }

    /// <summary>Drops the oldest record but <paramref name="kept"/> of an insertion-ordered map; false when there is none.</summary>
    private static bool DropOldestBut(OrderedMap<Live> records, TKey kept)
    {
        var oldest = records.Oldest;
        for (int looked = 0; looked < 2 && oldest is not null; looked++)
        {
            var next = oldest.Next;
            if (!EqualityComparer<TKey>.Default.Equals(oldest.Key, kept))
            {
                records.Remove(oldest);
                return true;
            }

            oldest = next;
        }

        return false;
    }

    /// <summary>Whether the feed wrote the entity within the status age: whether it owns it.</summary>
    private static bool Owns(Live live, long now) =>
        live.Marks.Count > 0 && now - live.FeedAt <= StatusAgeMillis;

    private static bool Aged(Live live, long now) => now - live.ChangedAt > AgeMillis;

    private static Dictionary<Field, object> ValuesOf(Live? live) =>
        live is null ? new Dictionary<Field, object>() : live.Values;

    private static long CheckMaximumSize(long maximumSize)
    {
        if (maximumSize < 1)
        {
            throw new ArgumentException("a live state holds one record at least");
        }

        return maximumSize;
    }

    /// <summary>
    /// A producer's last live message on an entity: its timestamp, the producer's clock, and when the
    /// SDK received it, on the feed's monotonic clock; and the latest receipt of any message that wrote
    /// for the producer, which only grows; and the stamp the watermark had before the first write ahead
    /// of the producer's now, or before a jump, <see cref="NoFloor"/> if there is none.
    /// </summary>
    private sealed record Mark(long Timestamp, long ReceivedAt, long NewestReceivedAt, long Floor);

    /// <summary>
    /// An entity's watermarks and values.
    /// </summary>
    /// <param name="Marks">the watermarks by producer</param>
    /// <param name="Values">the live values by field</param>
    /// <param name="ChangedAt">when it was last written, on the feed's monotonic clock: what its age counts from</param>
    /// <param name="FeedAt">when the feed last wrote it, the same; meaningless while it has no marks</param>
    /// <param name="RestAt">when REST last wrote it, the same; <see cref="Never"/> for never</param>
    private sealed record Live(
        Dictionary<long, Mark> Marks,
        Dictionary<Field, object> Values,
        long ChangedAt,
        long FeedAt,
        long RestAt);

    /// <summary>
    /// Two ordered maps of records, oldest first: a dictionary to nodes and a linked list, so every
    /// operation is in constant time. Replacing the value of a key that is there keeps its place.
    /// </summary>
    private sealed class OrderedMap<TValue>
        where TValue : class
    {
        private readonly Dictionary<TKey, Node> _nodes = new();
        private Node? _head;
        private Node? _tail;

        internal int Count => _nodes.Count;

        internal Node? Oldest => _head;

        internal bool ContainsKey(TKey key) => _nodes.ContainsKey(key);

        internal bool TryGet(TKey key, out TValue? value)
        {
            if (_nodes.TryGetValue(key, out Node? node))
            {
                value = node.Value;
                return true;
            }

            value = null;
            return false;
        }

        internal void Put(TKey key, TValue value)
        {
            if (_nodes.TryGetValue(key, out Node? node))
            {
                node.Value = value;
                return;
            }

            var added = new Node(key, value);
            _nodes.Add(key, added);
            if (_tail is null)
            {
                _head = added;
            }
            else
            {
                added.Prev = _tail;
                _tail.Next = added;
            }

            _tail = added;
        }

        internal bool Remove(TKey key)
        {
            if (!_nodes.Remove(key, out Node? node))
            {
                return false;
            }

            Unlink(node);
            return true;
        }

        internal void Remove(Node node)
        {
            _nodes.Remove(node.Key);
            Unlink(node);
        }

        private void Unlink(Node node)
        {
            if (node.Prev is not null)
            {
                node.Prev.Next = node.Next;
            }
            else
            {
                _head = node.Next;
            }

            if (node.Next is not null)
            {
                node.Next.Prev = node.Prev;
            }
            else
            {
                _tail = node.Prev;
            }

            node.Prev = null;
            node.Next = null;
        }

        internal sealed class Node(TKey key, TValue value)
        {
            internal TKey Key { get; } = key;

            internal TValue Value { get; set; } = value;

            internal Node? Prev { get; set; }

            internal Node? Next { get; set; }
        }
    }

    /// <summary>An entity's live values at one moment, from one write and the fills since, and how recent they are.</summary>
    internal sealed class LiveValues
    {
        private readonly Dictionary<Field, object> _values;
        private readonly long _lastFeed;
        private readonly long _lastRest;

        internal LiveValues(Dictionary<Field, object> values, long lastFeed, long lastRest)
        {
            _values = values;
            _lastFeed = lastFeed;
            _lastRest = lastRest;
        }

        internal T? Get<T>(Field<T> field) => (T?)_values.GetValueOrDefault(field);

        /// <summary>
        /// Whether the feed or REST wrote them within <see cref="StatusAgeMillis"/> of <paramref name="now"/>, in
        /// millis on the feed's monotonic clock: if not, the match summary is loaded again - a match the feed is
        /// quiet on is as old as REST's last word on it.
        /// </summary>
        internal bool IsFresh(long now)
        {
            long since = now - StatusAgeMillis;
            return (_lastFeed != Never && _lastFeed >= since) || (_lastRest != Never && _lastRest >= since);
        }
    }
}
