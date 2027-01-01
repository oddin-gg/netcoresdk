using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Cache;

/// <summary>
/// A bounded cache of entities by key: at most <c>maximumSize</c> entries, each dropped <c>age</c>
/// after it last changed, and each authoritative endpoint of an entry fresh in a locale for <c>age</c>
/// after its own fetch in that locale, whatever the others. It does no I/O, and a write waits for
/// nothing but the cache's one lock.
///
/// <para>Writes follow the write rule: an authoritative response replaces and marks the fields its
/// endpoint is authoritative for, unless the entry was invalidated since its fetch started; a
/// response from any other endpoint only fills what is absent and unmarked.</para>
///
/// <para>Safe for concurrent use. No logger, no client callback, no I/O, no wait.</para>
/// </summary>
/// <typeparam name="TKey">the type of the key</typeparam>
internal sealed class EntityCache<TKey>
    where TKey : notnull
{
    /// <summary>
    /// How many more invalidations than entries are remembered: they are held only as long as a fetch
    /// runs, so this many within that time is a flood, and the size bound evicting one is counted.
    /// </summary>
    private const int InvalidationsPerEntry = 4;

    private readonly string _name;
    private readonly TimeSpan _age;
    private readonly long _maximumSize;
    private readonly FeedClock _clock;
    private readonly BoundedStore<TKey, Entry> _entries;
    private readonly BoundedStore<TKey, Invalidation> _invalidated;
    private readonly Lock _gate = new();

    /// <summary>The order fetches start in, to tell an older response of one entity from a newer one.</summary>
    private long _fetches;

    /// <summary>Where generations come from: no two entries of this cache, past or present, share one.</summary>
    private long _generations;

    /// <summary>
    /// The newest invalidation that may be forgotten: one whose record aged out or the size bound
    /// evicted, or a clear. A fetch that started on no entry before it gives way, since it cannot tell
    /// whether that invalidation was of its key.
    /// </summary>
    private long _forgotten;

    private long _forgottenForRoom;

    /// <summary>Fetch results not written, since the entry changed under them or their loader gave them up.</summary>
    private long _discarded;

    /// <summary>A test's hook: runs inside a write that has passed its check, before the entry is there.</summary>
    private volatile Action? _insideWrite;

    /// <param name="name">for messages, such as <c>competitor</c></param>
    /// <param name="maximumSize">how many entries it holds at most</param>
    /// <param name="age">how long an entry lives after it last changed, and how long an endpoint's fetch stays fresh</param>
    /// <param name="longestFetch">
    /// how long a fetch of an entry can run: its loader's deadline plus margin, which an invalidation
    /// of a key with no entry is remembered for
    /// </param>
    /// <param name="clock">
    /// the feed's clock: its monotonic side counts every age here and the fetch times the entries
    /// keep, so a step of the wall clock moves none of them
    /// </param>
    internal EntityCache(string name, long maximumSize, TimeSpan age, TimeSpan longestFetch, FeedClock clock)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(age, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(longestFetch, TimeSpan.Zero);
        _name = name;
        _age = age;
        _maximumSize = maximumSize;
        _clock = clock;
        _entries = new BoundedStore<TKey, Entry>(maximumSize, age);
        long invalidations = maximumSize > long.MaxValue / InvalidationsPerEntry
            ? long.MaxValue
            : maximumSize * InvalidationsPerEntry;
        _invalidated = new BoundedStore<TKey, Invalidation>(invalidations, longestFetch, OnInvalidationDropped);
    }

    internal string Name => _name;

    internal TimeSpan Age => _age;

    /// <summary>The one lock that guards every method of the cache; for a test.</summary>
    internal Lock Gate => _gate;

    /// <summary>A test's hook: runs inside a write that has passed its check, before the entry is there.</summary>
    internal Action? InsideWrite
    {
        get => _insideWrite;
        set => _insideWrite = value;
    }

    /// <summary>The entry, a tombstone included, or null when there is none.</summary>
    internal Entry? Get(TKey key)
    {
        lock (_gate)
        {
            return _entries.Get(key, _clock.MonoNanos());
        }
    }

    /// <summary>Whether <paramref name="endpoint"/> was fetched for the entry in <paramref name="locale"/> within the cache's age.</summary>
    internal bool IsFresh(TKey key, Endpoint endpoint, CultureInfo locale)
    {
        lock (_gate)
        {
            long now = _clock.MonoNanos();
            Entry? entry = _entries.Get(key, now);
            return entry is not null && entry.IsFresh(endpoint, locale, now, _age);
        }
    }

    /// <summary>What a fetch remembers when it starts, to tell whether its result still applies.</summary>
    internal Stamp Stamp(TKey key) => Stamp(key, static () => false);

    /// <summary>
    /// The same, for a fetch its loader can abandon: once <paramref name="abandoned"/> says so, its
    /// result is not written, since a newer fetch of the key may have written already.
    /// <paramref name="abandoned"/> is called under the cache's lock: it may read a flag and a clock,
    /// take no lock and run no client code.
    /// </summary>
    internal Stamp Stamp(TKey key, Func<bool> abandoned)
    {
        ArgumentNullException.ThrowIfNull(abandoned);
        lock (_gate)
        {
            long now = _clock.MonoNanos();
            long fetch = NextFetch();
            long startedAt = _generations;
            long lastInvalidation = LastInvalidation(key, now);
            Entry? entry = _entries.Get(key, now);
            return entry is null
                ? new Stamp(false, 0, lastInvalidation, startedAt, fetch, abandoned)
                : new Stamp(true, entry.Generation, lastInvalidation, startedAt, fetch, abandoned);
        }
    }

    /// <summary>
    /// What a fetch of many entities - a schedule, a list - remembers when it starts, before it knows
    /// their keys: whatever it writes gives way to any invalidation of a key since, as for a fetch
    /// that started on no entry. Generations only grow, so one given out by then was before it.
    /// <paramref name="abandoned"/> is called under the cache's lock: it may read a flag and a clock,
    /// take no lock and run no client code.
    /// </summary>
    internal Stamp StampForMany(Func<bool> abandoned)
    {
        ArgumentNullException.ThrowIfNull(abandoned);
        lock (_gate)
        {
            long startedAt = _generations;
            return new Stamp(false, 0, startedAt, startedAt, NextFetch(), abandoned);
        }
    }

    /// <summary>
    /// Whether what a fetch from <paramref name="started"/> got of <paramref name="endpoint"/> is still the
    /// newest word on the key: the entry was not invalidated or dropped since, the loader did not
    /// abandon the fetch, and no fetch of the endpoint that started later has written the entry's
    /// shared fields. For what the same response writes elsewhere, such as a match's live state.
    /// </summary>
    internal bool IsNewest(TKey key, Endpoint endpoint, Stamp started)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(started);
        lock (_gate)
        {
            long now = _clock.MonoNanos();
            Entry? current = _entries.Get(key, now);
            return !Stale(key, current, started, now)
                   && (current is null || current.SharedFrom(endpoint) <= started.Fetch);
        }
    }

    /// <summary>
    /// Whether a clear - or a forgotten invalidation, which could be any key's - came since
    /// <paramref name="started"/>: for what a fetch of many records next to the cache, to drop it when one did.
    /// </summary>
    internal bool ClearedSince(Stamp started)
    {
        ArgumentNullException.ThrowIfNull(started);
        lock (_gate)
        {
            // drops aged-out records first, so a forgotten invalidation counts at once
            _invalidated.Count(_clock.MonoNanos());
            return _forgotten > started.StartedAt;
        }
    }

    /// <summary>
    /// Writes an authoritative response, unless the entry was invalidated or dropped since
    /// <paramref name="started"/>: then nothing is written, and the caller reads the entry again.
    /// Generations are never reused, so an entry dropped and made again is not taken for the one the
    /// fetch started with, and a fetch that started on no entry gives way to an invalidation of its
    /// key since.
    /// </summary>
    /// <returns>whether it was written</returns>
    internal bool WriteAuthoritative(TKey key, Write write, Stamp started)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(started);
        lock (_gate)
        {
            long now = _clock.MonoNanos();
            Entry? current = _entries.Peek(key, now);
            if (Stale(key, current, started, now))
            {
                _discarded++;
                return false;
            }

            _insideWrite?.Invoke();
            Entry baseEntry = current ?? Entry.Empty(NextGeneration());
            Entry next = baseEntry.Authoritative(write, now, started.Fetch);
            _entries.Set(key, next, now);
            return true;
        }
    }

    /// <summary>
    /// Writes what another endpoint carries: only fields absent and never marked authoritative, and
    /// nothing when the entry was invalidated or dropped since <paramref name="started"/>, as for an
    /// authoritative write - else a side-load from before an invalidation would fill its tombstone.
    /// </summary>
    /// <returns>whether it was applied</returns>
    internal bool Fill(TKey key, Write write, Stamp started)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(started);
        lock (_gate)
        {
            long now = _clock.MonoNanos();
            Entry? current = _entries.Peek(key, now);
            if (Stale(key, current, started, now))
            {
                _discarded++;
                return false;
            }

            Entry baseEntry = current ?? Entry.Empty(NextGeneration());
            Entry filled = baseEntry.Fill(write, now);
            // a fill that adds nothing to nothing leaves nothing behind, and one that adds nothing keeps the entry's age
            if (!ReferenceEquals(filled, baseEntry))
            {
                _entries.Set(key, filled, now);
            }

            return true;
        }
    }

    /// <summary>
    /// Drops the entry's values and leaves a tombstone with a new generation, so a fetch that started
    /// before throws its result away. A key with no entry gets no tombstone: its invalidation is
    /// remembered for as long as a fetch can run.
    /// </summary>
    internal void Invalidate(TKey key)
    {
        lock (_gate)
        {
            long now = _clock.MonoNanos();
            long generation = NextGeneration();
            // remembered before the tombstone is there, so no fetch can miss both
            _invalidated.Set(key, new Invalidation(generation), now);
            Entry? current = _entries.Peek(key, now);
            if (current is not null)
            {
                _entries.Set(key, current.Invalidated(generation, now), now);
            }
        }
    }

    /// <summary>
    /// Invalidates every entry, and every fetch running, those that started on no entry included. It
    /// waits for the writes under way, so none of them can make an entry after it has looked.
    /// </summary>
    internal void Clear()
    {
        lock (_gate)
        {
            long now = _clock.MonoNanos();
            _forgotten = Math.Max(_forgotten, NextGeneration());
            foreach (TKey key in _entries.Keys(now))
            {
                long generation = NextGeneration();
                _invalidated.Set(key, new Invalidation(generation), now);
                Entry? current = _entries.Peek(key, now);
                if (current is not null)
                {
                    _entries.Set(key, current.Invalidated(generation, now), now);
                }
            }
        }
    }

    /// <summary>
    /// Invalidations the size bound dropped while a fetch could still be running: each stopped every
    /// fetch that started on no entry before it, of whatever key.
    /// </summary>
    internal long ForgottenForRoom
    {
        get
        {
            lock (_gate)
            {
                return _forgottenForRoom;
            }
        }
    }

    /// <summary>
    /// Fetch results thrown away as stale: the entry was invalidated, cleared or dropped since the
    /// fetch started, or its loader abandoned it. The reader reads the entry again; for the health.
    /// </summary>
    internal long Discarded
    {
        get
        {
            lock (_gate)
            {
                return _discarded;
            }
        }
    }

    /// <summary>The generation of the key's last invalidation as remembered, 0 for none; for a test.</summary>
    internal long InvalidationOf(TKey key)
    {
        lock (_gate)
        {
            return LastInvalidation(key, _clock.MonoNanos());
        }
    }

    /// <summary>Whether the key's invalidation is still remembered; for a test of the size bound.</summary>
    internal bool RemembersInvalidation(TKey key)
    {
        lock (_gate)
        {
            return _invalidated.Peek(key, _clock.MonoNanos()) is not null;
        }
    }

    /// <summary>How many entries it holds at most.</summary>
    internal long MaximumSize => _maximumSize;

    /// <summary>How many entries it holds, tombstones included.</summary>
    internal long Size
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count(_clock.MonoNanos());
            }
        }
    }

    /// <summary>Whether a fetch's result no longer applies; asked under the cache's lock, as the write happens.</summary>
    private bool Stale(TKey key, Entry? current, Stamp started, long now)
    {
        if (started.Abandoned())
        {
            return true;
        }

        return started.Present
            ? current is null || current.Generation != started.Generation
            // only a newer invalidation: the one the fetch saw may age out under it, which says nothing new
            : LastInvalidation(key, now) > started.LastInvalidation || _forgotten > started.StartedAt;
    }

    private long LastInvalidation(TKey key, long now)
    {
        return _invalidated.Peek(key, now)?.Generation ?? 0;
    }

    private long NextGeneration() => ++_generations;

    private long NextFetch() => ++_fetches;

    private void OnInvalidationDropped(TKey key, Invalidation value, bool forRoom)
    {
        // aged out, it stops only fetches older than any fetch runs; dropped for room, it must stop
        // all the same, and the flood that dropped it is counted
        if (forRoom)
        {
            _forgottenForRoom++;
        }

        _forgotten = Math.Max(_forgotten, value.Generation);
    }

    /// <summary>A remembered invalidation: the generation of a key's last invalidation.</summary>
    private sealed record Invalidation(long Generation);
}
