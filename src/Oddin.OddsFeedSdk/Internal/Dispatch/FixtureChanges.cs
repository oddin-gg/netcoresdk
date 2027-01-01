using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Dispatch;

/// <summary>
/// The fixture changes the feed's sessions have delivered, so the same one reaches the client once,
/// whichever session it comes in: one set per feed, keyed as 0.0.x keyed it - producer, event id and
/// the change's timestamp - and remembered for an hour. The event id is the parsed one, and one longer
/// than <see cref="MaxEventId"/> characters, which no event of the feed has, is not remembered: what
/// the set holds is bounded in bytes as well as in entries, whatever the feed's text holds. It is
/// bounded; a change dropped for room before its hour is counted, and would be delivered again if it
/// came again.
///
/// <para>Safe for concurrent use.</para>
/// </summary>
internal sealed class FixtureChanges
{
    /// <summary>How long a change is remembered, on the feed's monotonic clock.</summary>
    internal static readonly TimeSpan Age = TimeSpan.FromHours(1);

    /// <summary>The most changes remembered at once.</summary>
    internal const long Capacity = 100_000;

    /// <summary>The longest event id remembered: a tournament's, with the largest number, is 33.</summary>
    internal const int MaxEventId = 64;

    private const long AgeNanos = 3_600L * 1_000_000_000L;

    private readonly FeedClock _clock;
    private readonly long _size;
    private readonly Lock _gate = new();
    private readonly Dictionary<Key, long> _delivered = new();
    private readonly Queue<Entry> _order = new();
    private long _evicted;

    /// <summary>With the feed's clock: the hour a change is remembered for is counted on its monotonic side.</summary>
    internal FixtureChanges(FeedClock clock)
        : this(Capacity, clock)
    {
    }

    /// <summary>With the size a test sets.</summary>
    internal FixtureChanges(long size, FeedClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        _clock = clock;
        _size = size;
    }

    /// <summary>Whether this change was delivered already, without remembering it.</summary>
    internal bool Delivered(long producerId, URN eventId, long timestamp)
    {
        ArgumentNullException.ThrowIfNull(eventId);
        if (IdLength(eventId) > MaxEventId)
        {
            return false;
        }

        var key = new Key(producerId, eventId.Prefix, eventId.Type, eventId.Id, timestamp);
        lock (_gate)
        {
            return _delivered.TryGetValue(key, out long expiresAt) && expiresAt > _clock.MonoNanos();
        }
    }

    /// <summary>
    /// Whether this change is new, remembering it: of two sessions offering the same, one gets true. An
    /// event id too long to remember is new every time.
    /// </summary>
    internal bool First(long producerId, URN eventId, long timestamp)
    {
        ArgumentNullException.ThrowIfNull(eventId);
        if (IdLength(eventId) > MaxEventId)
        {
            return true;
        }

        var key = new Key(producerId, eventId.Prefix, eventId.Type, eventId.Id, timestamp);
        lock (_gate)
        {
            long now = _clock.MonoNanos();
            CleanExpired(now);
            if (_delivered.ContainsKey(key))
            {
                return false;
            }

            while (_delivered.Count >= _size)
            {
                if (_order.Count == 0)
                {
                    break;
                }

                Entry oldest = _order.Dequeue();
                if (_delivered.TryGetValue(oldest.Key, out long current) && current == oldest.ExpiresAt)
                {
                    _delivered.Remove(oldest.Key);
                    Interlocked.Increment(ref _evicted);
                }
            }

            long expiresAt = now + AgeNanos;
            _delivered[key] = expiresAt;
            _order.Enqueue(new Entry(key, expiresAt));
            return true;
        }
    }

    /// <summary>Changes forgotten for room before their hour was up.</summary>
    internal long Evicted => Interlocked.Read(ref _evicted);

    /// <summary>The changes remembered now, for a test.</summary>
    internal long Size
    {
        get
        {
            lock (_gate)
            {
                CleanExpired(_clock.MonoNanos());
                return _delivered.Count;
            }
        }
    }

    /// <summary>Drops what was remembered for its whole time; under the lock.</summary>
    private void CleanExpired(long now)
    {
        while (_order.Count > 0 && _order.Peek().ExpiresAt <= now)
        {
            Entry expired = _order.Dequeue();
            if (_delivered.TryGetValue(expired.Key, out long current) && current == expired.ExpiresAt)
            {
                _delivered.Remove(expired.Key);
            }
        }
    }

    /// <summary>The length of the event id as <see cref="URN.ToString"/> writes it, without making the text.</summary>
    private static int IdLength(URN eventId)
    {
        long id = eventId.Id;
        int digits = id < 0 ? 2 : 1;
        ulong value = id < 0 ? (ulong)(-(id + 1)) + 1 : (ulong)id;
        while (value >= 10)
        {
            value /= 10;
            digits++;
        }

        return eventId.Prefix.Length + 1 + eventId.Type.Length + 1 + digits;
    }

    private readonly record struct Key(long ProducerId, string Prefix, string Type, long EventId, long Timestamp);

    private readonly record struct Entry(Key Key, long ExpiresAt);
}
