using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;

namespace Oddin.OddsFeedSdk.Internal.Catalog;

/// <summary>
/// Values a catalog endpoint is asked for by key - a locale's list of market descriptions, one
/// dynamic market variant in one locale - that refresh after write, at most <c>maximumSize</c> of
/// them.
///
/// <list type="bullet">
/// <item><description>A value younger than the refresh age is served as it is.</description></item>
/// <item><description>An older one is served still, and a refresh starts in the background, at most
/// <see cref="MaximumRefreshes"/> at once: a stale read over that waits its turn in the order it
/// was read, and a slot that ends is taken by the next waiting key that still needs it, so a slot
/// is free only when no key waits. It is served while the refresh runs and for as long as refreshes
/// fail, however old it gets, as 0.0.x served what it had. Its health says how long it has been
/// served stale. A value goes only when a fetch replaces it, a clear drops it, or the size bound
/// evicts it.</description></item>
/// <item><description>A read with nothing to serve fetches and waits, and fails when the fetch
/// does.</description></item>
/// <item><description>A failed fetch backs off its key, from a second doubling to a minute: until
/// then no refresh of it starts, and a read with nothing to serve fails at once with the failure it
/// had.</description></item>
/// </list>
///
/// <para>Ages count from when the fetch started, so they are the ages of the data. Fetching is
/// single-flight through a <see cref="Loader{TKey, TValue}"/>: the reads and the refreshes of one
/// key share one fetch, under one deadline; a reload has its own. A clear drops what is held and
/// the backoff of the keys it clears. A fetch of such a key asked for before it writes nothing,
/// neither a value nor a failure, even one still waiting to run, and a read after it does not join
/// that fetch but starts its own; the fetches of the other keys go on as they were.</para>
///
/// <para>Safe for concurrent use.</para>
/// </summary>
/// <typeparam name="TKey">the type of the key</typeparam>
/// <typeparam name="TValue">the type of the value a fetch returns</typeparam>
internal sealed class Catalog<TKey, TValue>
    where TKey : notnull
    where TValue : class
{
    /// <summary>Fetches the key's value, failing when it cannot.</summary>
    /// <param name="key">the key to fetch</param>
    /// <param name="previous">
    /// what is held for the key, however old, or null: a fetch can refuse an answer that would
    /// replace it with nothing
    /// </param>
    /// <param name="scope">the fetch's one deadline, for every REST call it makes</param>
    internal delegate Task<TValue> Fetch(TKey key, TValue? previous, LoadScope scope);

    /// <summary>How long a failed fetch backs its key off at first; it doubles with each failure in a row.</summary>
    internal static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(1);

    /// <summary>The longest a failed fetch backs its key off.</summary>
    internal static readonly TimeSpan LongestBackoff = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How old a value must be before an item missing from it refreshes it early: a market new
    /// upstream shows up within about this long, however often it was asked for before, and items
    /// that are never there cost one fetch of their key a minute at most.
    /// </summary>
    internal static readonly TimeSpan MissInterval = TimeSpan.FromMinutes(1);

    /// <summary>How much longer than its deadline a reader waits for a fetch.</summary>
    internal static readonly TimeSpan Margin = TimeSpan.FromSeconds(1);

    /// <summary>
    /// At most this many background refreshes of a catalog run at once. A stale read over that waits
    /// its turn in the order it was read, and a slot that ends is taken by the next waiting key that
    /// still needs its refresh, so a slot is free only when no key waits. A waiting key is dropped
    /// when the value it was asked for is gone or replaced, when the key backs off, or when the client
    /// is closed.
    /// </summary>
    internal const int MaximumRefreshes = 8;

    /// <summary>A reading that was never taken: the feed's monotonic clock reads 1 or more.</summary>
    private const long Never = 0;

    private static readonly long FirstBackoffMillis = FirstBackoff.Ticks / TimeSpan.TicksPerMillisecond;
    private static readonly long LongestBackoffMillis = LongestBackoff.Ticks / TimeSpan.TicksPerMillisecond;
    private static readonly long MissIntervalMillis = MissInterval.Ticks / TimeSpan.TicksPerMillisecond;

    private readonly string _name;
    private readonly long _refreshAgeMillis;
    private readonly Fetch _fetch;
    private readonly FeedClock _clock;
    private readonly Func<bool> _closed;
    private readonly string _startingLimit;
    private readonly Loader<LoaderKey, TValue> _loader;
    private readonly Lock _lock = new();
    private readonly BoundedStore<TKey, HeldValue> _held;

    /// <summary>The last failure of each key whose last fetch failed.</summary>
    private readonly BoundedStore<TKey, Failure> _failures;

    /// <summary>Orders the starts of fetches, which the clock cannot: two can fall on one instant.</summary>
    private long _order;

    /// <summary>The keys a background refresh was started for and has not ended.</summary>
    private readonly HashSet<TKey> _refreshing = [];

    /// <summary>
    /// The stale keys a background refresh was asked for while the most ran, in the order they were
    /// read.
    /// </summary>
    private readonly Queue<TKey> _waiting = new();

    /// <summary>
    /// The keys in <see cref="_waiting"/>, a key waits once, each with the start of the fetch whose
    /// value was held when its refresh was last asked for.
    /// </summary>
    private readonly Dictionary<TKey, long> _waitingFor = [];

    private long _servedStale;
    private long _failedFetches;
    private long _evictedForRoom;
    private Action<TKey>? _joined;

    /// <param name="name">the catalog's name, for messages</param>
    /// <param name="maximumSize">how many values it holds at most</param>
    /// <param name="refreshAge">how old a value may be before a background refresh starts</param>
    /// <param name="fetch">fetches the value of one key</param>
    /// <param name="timeout">the HTTP client timeout, each fetch's deadline</param>
    /// <param name="clock">the feed's clock</param>
    /// <param name="closed">whether the feed's API client is closed: a fetch that fails then is no failure</param>
    internal Catalog(
        string name,
        long maximumSize,
        TimeSpan refreshAge,
        Fetch fetch,
        TimeSpan timeout,
        FeedClock clock,
        Func<bool> closed)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(closed);
        _name = name;
        _refreshAgeMillis = refreshAge.Ticks / TimeSpan.TicksPerMillisecond;
        _fetch = fetch;
        _clock = clock;
        _closed = closed;
        _startingLimit = string.Create(
            CultureInfo.InvariantCulture,
            $"{(long)(timeout + Margin).TotalMilliseconds} ms of its fetch starting");
        _loader = new Loader<LoaderKey, TValue>(name, FetchAsync, timeout, Margin, clock);
        _held = new BoundedStore<TKey, HeldValue>(
            maximumSize,
            Timeout.InfiniteTimeSpan,
            (_, _, forRoom) =>
            {
                if (forRoom)
                    _evictedForRoom++;
            });
        _failures = new BoundedStore<TKey, Failure>(maximumSize, refreshAge);
    }

    /// <summary>The catalog's name, for messages.</summary>
    internal string Name => _name;

    /// <summary>
    /// The key's value: what is held, however old - a refresh started when it is older than the
    /// refresh age - else fetched now.
    /// </summary>
    internal ValueTask<TValue> GetAsync(TKey key, Deadline? within = null, CancellationToken cancellation = default)
    {
        TValue? value = ReadHeld(key, out HeldValue? seen, out long now, out bool stale);
        if (value is null)
            return new ValueTask<TValue>(FetchNowAsync(key, within, null, cancellation));
        if (!stale)
            return new ValueTask<TValue>(value);
        Func<Task>? hook = InsideStaleRead;
        if (hook is null)
        {
            RefreshInBackground(key, now, seen!);
            return new ValueTask<TValue>(value);
        }

        return new ValueTask<TValue>(ServeStaleAsync(hook, key, value, seen!, now));
    }

    /// <summary>
    /// What is held for the key, as <see cref="GetAsync"/> serves it - a refresh started when it is
    /// older than the refresh age, and the read counted stale - or null when nothing is held; it
    /// fetches nothing.
    /// </summary>
    internal TValue? GetHeld(TKey key)
    {
        TValue? value = ReadHeld(key, out HeldValue? seen, out long now, out bool stale);
        if (value is null)
            return null;
        if (stale)
            RefreshInBackground(key, now, seen!);
        return value;
    }

    /// <summary>
    /// An item of the key's value, such as one market of a locale's list. When the value lacks it,
    /// the value is fetched again and the read waits for it, as a read with nothing to serve does -
    /// whenever the value was fetched at least <see cref="MissInterval"/> ago, for any item and however
    /// often it was missed before - so that what is new upstream is found by the read that asks for it,
    /// and no item stays unknown for longer than that. Reads of items that are never there cost one
    /// fetch of the key per interval, and reads that miss together share it. While the key's last fetch
    /// failed, the read does not wait: it starts a refresh in the background, unless the key backs off,
    /// and the item is found by a later read. Null when it is not there even then, or that fetch fails.
    /// </summary>
    internal ValueTask<TResult?> FindAsync<TItem, TResult>(
        TKey key,
        TItem item,
        Func<TValue, TItem, TResult?> finder,
        Deadline? within = null,
        CancellationToken cancellation = default)
        where TResult : class
    {
        ArgumentNullException.ThrowIfNull(finder);
        ValueTask<TValue> getting = GetAsync(key, within, cancellation);
        if (!getting.IsCompletedSuccessfully)
            return new ValueTask<TResult?>(FindAfterGetAsync(getting, key, item, finder, within, cancellation));
        // The value task has completed.
#pragma warning disable VSTHRD103
        TResult? found = finder(getting.Result, item);
#pragma warning restore VSTHRD103
        if (found is not null)
            return new ValueTask<TResult?>(found);
        return new ValueTask<TResult?>(FindAfterMissAsync(key, item, finder, within, cancellation));
    }

    /// <summary>
    /// The key's value fetched now, whatever is held and whether or not the key is backing off, as a
    /// client's reload asks. What was held stays when the fetch fails.
    /// </summary>
    internal Task<TValue> ReloadAsync(TKey key, CancellationToken cancellation = default)
        => _loader.LoadAsync(new LoaderKey(key, LoadKind.Reload), cancellation: cancellation);

    /// <summary>
    /// The key's value fetched unless it is held, for no reader. Unlike a read's, a failure of this
    /// fetch backs the key off for no one; it is counted all the same.
    /// </summary>
    internal Task PreloadAsync(TKey key, CancellationToken cancellation = default)
        => _loader.LoadAsync(
            new LoaderKey(key, LoadKind.Preload),
            held: HeldNewerThan(key, null),
            cancellation: cancellation);

    /// <summary>What is held for the key, fetching nothing.</summary>
    internal TValue? Peek(TKey key)
    {
        lock (_lock)
            return _held.Peek(key, _clock.MonoNanos())?.Value;
    }

    /// <summary>Every value held, fetching nothing. A copy.</summary>
    internal IReadOnlyDictionary<TKey, TValue> PeekAll()
    {
        lock (_lock)
        {
            long nanos = _clock.MonoNanos();
            List<TKey> keys = _held.Keys(nanos);
            var all = new Dictionary<TKey, TValue>(keys.Count);
            foreach (TKey key in keys)
            {
                HeldValue? held = _held.Peek(key, nanos);
                if (held is not null)
                    all[key] = held.Value;
            }

            return all;
        }
    }

    /// <summary>
    /// Drops the values of the keys <paramref name="which"/> accepts, and their backoff, so the next
    /// read fetches them; a fetch of one of them asked for before, running or still waiting to run,
    /// then writes nothing, neither a value nor a failure. The other keys and their fetches are left
    /// alone. <paramref name="which"/> is asked under the locks of the loader and of the catalog and
    /// may be asked twice for a key, so it only compares keys: quick, the same answer each time,
    /// nothing that waits.
    /// </summary>
    internal void Clear(Func<TKey, bool> which)
    {
        ArgumentNullException.ThrowIfNull(which);
        _loader.Forget(
            flight => which(flight.Key),
            () =>
            {
                lock (_lock)
                {
                    long nanos = _clock.MonoNanos();
                    foreach (TKey key in _held.Keys(nanos))
                    {
                        if (which(key))
                            _held.Remove(key);
                    }

                    foreach (TKey key in _failures.Keys(nanos))
                    {
                        if (which(key))
                            _failures.Remove(key);
                    }
                }
            });
    }

    /// <summary>Drops every value; every fetch under way then writes nothing.</summary>
    internal void Clear() => Clear(static _ => true);

    /// <summary>What the catalog reports about stale serving and its fetches.</summary>
    internal CatalogHealth Health()
    {
        lock (_lock)
        {
            long now = _clock.MonoMillis();
            long staleFor = 0;
            long nanos = _clock.MonoNanos();
            // only the values held now, and still read: one replaced, cleared or evicted is stale no
            // longer, and one nobody read for the refresh age is not being served
            foreach (TKey key in _held.Keys(nanos))
            {
                HeldValue? value = _held.Peek(key, nanos);
                if (value is null)
                    continue;
                long since = value.StaleSince;
                long lastRead = value.LastStaleRead;
                if (since != Never && lastRead != Never && now - lastRead <= _refreshAgeMillis)
                    staleFor = Math.Max(staleFor, now - since);
            }

            return new CatalogHealth(
                _name,
                _servedStale,
                TimeSpan.FromMilliseconds(staleFor),
                _failedFetches,
                _failures.Count(nanos),
                _evictedForRoom);
        }
    }

    // tests' hooks; none of them runs under a lock; null in production

    /// <summary>A test's hook: in a read with nothing to serve, before it asks the loader.</summary>
    internal Func<Task>? InsideColdRead { get; set; }

    /// <summary>A test's hook: in a read that did not find its item, before it looks at the value held again.</summary>
    internal Func<Task>? InsideMiss { get; set; }

    /// <summary>
    /// A test's hook: in a read that found its value stale and marked it, before it starts the
    /// refresh; <see cref="GetHeld"/> does not call it.
    /// </summary>
    internal Func<Task>? InsideStaleRead { get; set; }

    /// <summary>
    /// A test's hook: in a fetch as the loader runs it, before it looks at the backoff and takes its
    /// order number.
    /// </summary>
    internal Func<TKey, Task>? BeforeFetch { get; set; }

    /// <summary>
    /// A test's hook: handed a background refresh in place of its start; the refresh ends when the
    /// task does.
    /// </summary>
    internal Action<Func<Task>>? RunRefresh { get; set; }

    /// <summary>For a test: the loader's lock, to see that a clear holds it throughout.</summary>
    internal Lock LoaderGate => _loader.Gate;

    /// <summary>For a test: how many refreshes wait for a slot.</summary>
    internal int WaitingRefreshes
    {
        get
        {
            lock (_lock)
                return _waiting.Count;
        }
    }

    /// <summary>A test's hook: told the key when a caller has joined or started a fetch of it.</summary>
    internal Action<TKey>? Joined
    {
        get => _joined;
        set
        {
            _joined = value;
            _loader.Joined = value is null ? null : key => value(key.Key);
        }
    }

    /// <summary>
    /// Takes the value and marks it stale, in one hold of the lock: the counter, the first and the
    /// last stale read. The mark is on the value served, so a value replaced, cleared or evicted
    /// since takes its mark along.
    /// </summary>
    private TValue? ReadHeld(TKey key, out HeldValue? seen, out long now, out bool stale)
    {
        lock (_lock)
        {
            now = _clock.MonoMillis();
            HeldValue? current = _held.Get(key, _clock.MonoNanos());
            if (current is null)
            {
                seen = null;
                stale = false;
                return null;
            }

            stale = now - current.FetchedAt > _refreshAgeMillis;
            if (stale)
            {
                _servedStale++;
                if (current.StaleSince == Never)
                    current.StaleSince = now;
                current.LastStaleRead = now;
            }

            seen = current;
            return current.Value;
        }
    }

    private async Task<TValue> ServeStaleAsync(Func<Task> hook, TKey key, TValue value, HeldValue seen, long now)
    {
        await hook().ConfigureAwait(false);
        RefreshInBackground(key, now, seen);
        return value;
    }

    private async Task<TResult?> FindAfterGetAsync<TItem, TResult>(
        ValueTask<TValue> getting,
        TKey key,
        TItem item,
        Func<TValue, TItem, TResult?> finder,
        Deadline? within,
        CancellationToken cancellation)
        where TResult : class
    {
        TValue value = await getting.ConfigureAwait(false);
        TResult? found = finder(value, item);
        if (found is not null)
            return found;
        return await FindAfterMissAsync(key, item, finder, within, cancellation).ConfigureAwait(false);
    }

    private async Task<TResult?> FindAfterMissAsync<TItem, TResult>(
        TKey key,
        TItem item,
        Func<TValue, TItem, TResult?> finder,
        Deadline? within,
        CancellationToken cancellation)
        where TResult : class
    {
        if (InsideMiss is { } hook)
            await hook().ConfigureAwait(false);
        long now;
        HeldValue? current;
        lock (_lock)
        {
            now = _clock.MonoMillis();
            current = _held.Peek(key, _clock.MonoNanos());
        }

        if (current is null)
            return null;
        // a fetch since may have brought it; looking again costs less than telling the values apart
        TResult? found = finder(current.Value, item);
        if (found is not null)
            return found;
        if (now - current.FetchedAt < MissIntervalMillis)
            return null;
        bool failed;
        lock (_lock)
            failed = _failures.Peek(key, _clock.MonoNanos()) is not null;
        if (failed)
        {
            // the API failed the last time: a reader waiting on it would wait a timeout each time the
            // backoff ends, for as long as an outage lasts
            RefreshInBackground(key, now, current);
            return null;
        }

        try
        {
            TValue value = await FetchNowAsync(key, within, current, cancellation).ConfigureAwait(false);
            return finder(value, item);
        }
        catch (CommunicationException)
        {
            // counted where it failed; the item is as unknown as it was
            return null;
        }
    }

    /// <summary>
    /// A fetch the reader waits for; one that would start while the key backs off fails at once. A
    /// fetch of the key that wrote since the reader looked, and found <paramref name="seen"/> held,
    /// is not repeated: the reader takes what it wrote.
    /// </summary>
    private async Task<TValue> FetchNowAsync(TKey key, Deadline? within, HeldValue? seen, CancellationToken cancellation)
    {
        if (InsideColdRead is { } hook)
            await hook().ConfigureAwait(false);
        return await _loader.LoadAsync(
            new LoaderKey(key, LoadKind.Read),
            within,
            HeldNewerThan(key, seen),
            cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// The value held for the key when a fetch newer than <paramref name="seen"/>, or any when
    /// <paramref name="seen"/> is null, has written it since the caller looked: what the loader asks
    /// as it finds no fetch to join, so that one that wrote and left in between is not repeated.
    /// Null when none has - a clear or a failure leaves the key as the caller found it - and the
    /// caller's own fetch starts.
    /// </summary>
    private Held<TValue> HeldNewerThan(TKey key, HeldValue? seen)
        => ([MaybeNullWhen(false)] out TValue value) =>
        {
            lock (_lock)
            {
                HeldValue? now = _held.Peek(key, _clock.MonoNanos());
                if (now is not null && (seen is null || now.StartedAs > seen.StartedAs))
                {
                    value = now.Value;
                    return true;
                }
            }

            value = null!;
            return false;
        };

    private void RefreshInBackground(TKey key, long now, HeldValue seen)
    {
        lock (_lock)
        {
            if (_closed() || BackingOff(key, now) is not null || _refreshing.Contains(key))
                return;
            if (_refreshing.Count >= MaximumRefreshes)
            {
                if (!_waitingFor.ContainsKey(key))
                    _waiting.Enqueue(key);
                _waitingFor[key] = seen.StartedAs;
                return;
            }

            _refreshing.Add(key);
        }

        Func<Task> refresh = () => RefreshAsync(key, seen);
        if (RunRefresh is { } run)
        {
            run(refresh);
            return;
        }

        _ = refresh();
    }

    private async Task RefreshAsync(TKey key, HeldValue seen)
    {
        while (true)
        {
            try
            {
                await _loader.LoadAsync(
                    new LoaderKey(key, LoadKind.Read),
                    held: HeldNewerThan(key, seen)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // counted where it failed; the stale value is served until the next try
            }

            lock (_lock)
            {
                _refreshing.Remove(key);
                // a slot is free only when no key waits: the next waiting key that still needs it
                // takes the slot in the same hold of the lock, so no stale read starts another
                if (_closed() || !TakeWaiting(out key, out seen))
                    return;
                _refreshing.Add(key);
            }
        }
    }

    /// <summary>
    /// Takes the next waiting key that still needs its refresh, under the lock: the value it was
    /// last asked for is held still, and the key does not back off. False when none does.
    /// </summary>
    private bool TakeWaiting(out TKey key, out HeldValue seen)
    {
        long now = _clock.MonoMillis();
        long nanos = _clock.MonoNanos();
        while (_waiting.Count > 0)
        {
            TKey waiting = _waiting.Dequeue();
            _waitingFor.Remove(waiting, out long askedFor);
            if (BackingOff(waiting, now) is not null)
                continue;
            HeldValue? held = _held.Peek(waiting, nanos);
            if (held is null || held.StartedAs != askedFor)
                continue;
            key = waiting;
            seen = held;
            return true;
        }

        key = default!;
        seen = null!;
        return false;
    }

    /// <summary>The key's last failure while it still backs the key off, else null.</summary>
    private Failure? BackingOff(TKey key, long now)
    {
        Failure? failure = _failures.Peek(key, _clock.MonoNanos());
        return failure is not null && failure.RetryAt() > now ? failure : null;
    }

    private CommunicationException BackingOff(TKey key, Failure failure)
        => new(
            KeyText(key) + ": not fetched again before " + FeedClock.WallText(failure.RetryAtWall()) + ", "
                + failure.Attempts + " fetches in a row failed, the last at " + FeedClock.WallText(failure.WallAt),
            null,
            failure.Cause);

    private string KeyText(TKey key) => _name + " " + Quoted.Short(key.ToString() ?? string.Empty);

    /// <summary>
    /// One fetch, as the loader runs it: the value written unless a clear or a newer fetch came
    /// first. A flight that is no reload does not start while its key backs off. It is checked here,
    /// as the flight starts, because a reader that checked before can be late: a flight that failed
    /// in the meantime has recorded its failure before it left the loader.
    /// </summary>
    private async Task<TValue> FetchAsync(LoaderKey flight, LoadScope scope)
    {
        TKey key = flight.Key;
        if (BeforeFetch is { } beforeFetch)
            await beforeFetch(key).ConfigureAwait(false);

        long startedAs;
        long startedAt;
        TValue? previous;
        lock (_lock)
        {
            if (flight.Kind != LoadKind.Reload)
            {
                Failure? failure = BackingOff(key, _clock.MonoMillis());
                if (failure is not null && !_closed())
                    throw BackingOff(key, failure);
            }

            startedAs = ++_order;
            startedAt = _clock.MonoMillis();
            previous = _held.Peek(key, _clock.MonoNanos())?.Value;
        }

        TValue value;
        try
        {
            value = await _fetch(key, previous, scope).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Exception cause = e is OperationCanceledException && scope.PastDeadline
                ? new CommunicationException(
                    KeyText(key) + " not loaded within " + _startingLimit,
                    null,
                    new TimeoutException("the load did not finish in time", e))
                : e;
            lock (_lock)
            {
                // a fetch the feed's close cut short failed of the shutdown:
                // no failure to count or back off from, as the preloads of the feed say
                if (!_closed())
                {
                    _failedFetches++;
                    // a fetch from before a clear backs nothing off: the clear asked for a fetch; nor
                    // does a preload, which no reader waited for
                    if (flight.Kind != LoadKind.Preload && !scope.Abandoned())
                    {
                        long nanos = _clock.MonoNanos();
                        HeldValue? newer = _held.Peek(key, nanos);
                        Failure? last = _failures.Peek(key, nanos);
                        // an older fetch that fails after a newer one succeeded, or failed, records nothing
                        if ((newer is null || newer.StartedAs <= startedAs)
                            && (last is null || last.StartedAs <= startedAs))
                        {
                            long failedAt = _clock.MonoMillis();
                            long failedAtWall = _clock.WallMillis();
                            long attempts = last is null ? 1 : last.Attempts + 1;
                            _failures.Set(
                                key,
                                new Failure(failedAt, failedAtWall, attempts, cause, startedAs),
                                _clock.MonoNanos());
                        }
                    }
                }
            }

            throw;
        }

        lock (_lock)
        {
            if (!scope.Abandoned())
            {
                long nanos = _clock.MonoNanos();
                HeldValue? current = _held.Peek(key, nanos);
                if (current is null || current.StartedAs <= startedAs)
                    _held.Set(key, new HeldValue(value, startedAt, startedAs), _clock.MonoNanos());
                // a newer fetch's failure stands
                Failure? last = _failures.Peek(key, nanos);
                if (last is not null && last.StartedAs <= startedAs)
                    _failures.Remove(key);
            }
        }

        // the callers have what they asked for, written or not
        return value;
    }

    private enum LoadKind
    {
        Read,
        Reload,
        Preload,
    }

    /// <summary>
    /// What the loader fetches: a key, whether it is a reload, which does not wait out a backoff,
    /// and whether it is a preload, whose failure backs nothing off, since no reader waited for it.
    /// Its text is the key's, for the loader's messages.
    /// </summary>
    private readonly record struct LoaderKey(TKey Key, LoadKind Kind)
    {
        public override string ToString() => Key.ToString() ?? string.Empty;
    }

    /// <summary>
    /// A value, when the fetch that got it started - on the feed's monotonic clock, and in
    /// <see cref="_order"/> - and when it was first and last served stale, on the same clock,
    /// <see cref="Never"/> until it is.
    /// </summary>
    private sealed class HeldValue
    {
        internal HeldValue(TValue value, long fetchedAt, long startedAs)
        {
            Value = value;
            FetchedAt = fetchedAt;
            StartedAs = startedAs;
        }

        internal TValue Value { get; }

        internal long FetchedAt { get; }

        internal long StartedAs { get; }

        internal long StaleSince { get; set; }

        internal long LastStaleRead { get; set; }
    }

    /// <summary>
    /// A key's last failed fetch - when it failed on the feed's monotonic clock, which the backoff
    /// counts from, and by the wall clock, which only the message of a read it refuses tells -, how
    /// many failed in a row, when the next may start, and when the fetch started, in
    /// <see cref="_order"/>.
    /// </summary>
    private sealed record Failure(long At, long WallAt, long Attempts, Exception Cause, long StartedAs)
    {
        internal long Backoff()
            => Math.Min(FirstBackoffMillis << (int)Math.Min(Attempts - 1, 30), LongestBackoffMillis);

        /// <summary>When the next fetch may start, on the monotonic clock.</summary>
        internal long RetryAt() => At + Backoff();

        /// <summary>The same as the wall clock told it, for a message.</summary>
        internal long RetryAtWall() => WallAt + Backoff();
    }
}
