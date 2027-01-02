using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>
/// What an entity cache test needs: the fake API, a real REST client over it, a clock the test moves
/// and the profile caches, built the way the feed will build them. One per test.
/// </summary>
internal sealed class EntityWorld : IAsyncDisposable
{
    private const int WarmWorkers = 4;

    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly CultureInfo DefaultLocale = CultureInfo.GetCultureInfo("en");

    private readonly RestTransport _transport;
    private readonly ApiResults _results;
    private readonly SideLoads _sideLoads;
    private readonly CacheSizes _sizes;
    private readonly TimeSpan _budget;
    private readonly ILoggerFactory _loggers;
    private MatchCaches? _matches;

    private EntityWorld(
        FakeRestServer api,
        FakeTime time,
        FeedClock clock,
        RestTransport transport,
        ApiResults results,
        ApiClient client,
        ProfileCaches profiles,
        SideLoads sideLoads,
        CacheSizes sizes,
        TimeSpan budget,
        ILoggerFactory loggers)
    {
        Api = api;
        Time = time;
        Clock = clock;
        _transport = transport;
        _results = results;
        Client = client;
        Profiles = profiles;
        _sideLoads = sideLoads;
        _sizes = sizes;
        _budget = budget;
        _loggers = loggers;
    }

    internal FakeRestServer Api { get; }

    internal FakeTime Time { get; }

    internal FeedClock Clock { get; }

    internal ApiClient Client { get; }

    internal ProfileCaches Profiles { get; }

    /// <summary>The match status catalog, as far as the tests need it: status 1 is "Ended", in German "Beendet".</summary>
    internal IMatchStatusDescriptions Statuses { get; } = new FakeStatusDescriptions();

    internal SideLoads SideLoads => _sideLoads;

    /// <summary>The match caches, built on the first use so that profile tests need no match cache.</summary>
    internal MatchCaches Matches => _matches ??= new MatchCaches(
        Client,
        Profiles,
        _sideLoads,
        _sizes,
        DefaultLocale,
        _budget,
        Clock,
        _loggers);

    internal static async Task<EntityWorld> StartAsync(
        TimeSpan? timeout = null,
        CacheSizes? sizes = null,
        int sideLoadCapacity = 100,
        int sideLoadWorkers = 2,
        ILoggerFactory? loggers = null)
    {
        var api = await FakeRestServer.StartAsync();
        RestTransport? transport = null;
        ApiResults? results = null;
        SideLoads? sideLoads = null;
        try
        {
            var budget = timeout ?? Timeout;
            var cacheSizes = sizes ?? CacheSizes.Defaults;
            var time = new FakeTime();
            var clock = FeedClock.Following(time);
            var settings = RestTestSupport.Settings(api.ApiHost, budget);
            transport = RestTestSupport.Transport(settings, clock);
            results = new ApiResults(NullLoggerFactory.Instance);
            var client = new ApiClient(new ApiReader(transport, settings, new LastSuccess()), settings, results);
            var profiles = new ProfileCaches(client, cacheSizes, budget, clock);
            sideLoads = new SideLoads(sideLoadCapacity, sideLoadWorkers, budget, clock);
            return new EntityWorld(
                api,
                time,
                clock,
                transport,
                results,
                client,
                profiles,
                sideLoads,
                cacheSizes,
                budget,
                loggers ?? NullLoggerFactory.Instance);
        }
        catch
        {
            sideLoads?.Close();
            transport?.Dispose();
            results?.Dispose();
            await api.DisposeAsync();
            throw;
        }
    }

    /// <summary>With the side-loads a summary starts: four workers and room for a long list of warm-ups.</summary>
    internal static Task<EntityWorld> WarmAsync() => StartAsync(sideLoadCapacity: 1000, sideLoadWorkers: WarmWorkers);

    /// <summary>With side-loads of this capacity and these workers, for a test of what they take and drop.</summary>
    internal static Task<EntityWorld> WithSideLoadsAsync(int capacity, int workers) =>
        StartAsync(sideLoadCapacity: capacity, sideLoadWorkers: workers);

    /// <summary>
    /// Waits until every side-load queued so far has ended, and every warm-up those queued; for a world
    /// of <see cref="WarmAsync"/>. As many loads as there are places run at once only when all before
    /// them have ended.
    /// </summary>
    internal async Task SideLoadsEndAsync()
    {
        await TakeEveryPlaceAsync(WarmWorkers, SideLoads.Offer);
        await TakeEveryPlaceAsync(WarmWorkers / 2, SideLoads.OfferWhenIdle);
    }

    private static async Task TakeEveryPlaceAsync(int places, Func<SideLoad, bool> offer)
    {
        var left = places;
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        for (var place = 0; place < places; place++)
        {
            Assert.True(offer((_, _) =>
            {
                if (Interlocked.Decrement(ref left) == 0)
                {
                    all.TrySetResult();
                }

                return all.Task;
            }));
        }

        await all.Task.OrHang("every place of the side-loads free");
    }

    /// <summary>The entities over this world's caches, with the strategy and fan-out limit a test asks for.</summary>
    internal Entities Entities(ExceptionHandlingStrategy strategy, int fanOutLimit = 16) =>
        new(Matches, Profiles, Statuses, new Strategy(strategy, _loggers.CreateLogger("Entities")), fanOutLimit);

    /// <summary>The sport data provider over this world's caches, with the strategy a test asks for.</summary>
    internal ISportDataProvider Provider(ExceptionHandlingStrategy strategy) =>
        Provider(strategy, _loggers.CreateLogger("SportDataProvider"));

    /// <summary>The sport data provider over this world's caches, logging where a test asks it to.</summary>
    internal ISportDataProvider Provider(ExceptionHandlingStrategy strategy, ILogger logger) =>
        new SportDataProvider(Entities(strategy), Client, DefaultLocale, logger);

    /// <summary>Writes a competitor's entry as its profile would, for a field the API sends only one of.</summary>
    internal void WriteCompetitor(URN id, Write write) => WriteProfile("_competitors", id, write);

    /// <summary>Writes a sport's entry as the sport list would, for a field the API sends only one of.</summary>
    internal void WriteSport(URN id, Write write) => WriteProfile("_sports", id, write);

    private void WriteProfile(string cacheField, URN id, Write write)
    {
        var cache = (EntityCache<URN>)typeof(ProfileCaches)
            .GetField(cacheField, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(Profiles)!;
        cache.WriteAuthoritative(id, write, cache.Stamp(id));
    }

    internal IReadOnlyList<RecordedRequest> Requests(string method, string path)
    {
        return Api.Requests()
            .Where(request => string.Equals(request.Method, method, StringComparison.Ordinal)
                              && string.Equals(request.Path, path, StringComparison.Ordinal))
            .ToArray();
    }

    internal IReadOnlyList<RecordedRequest> Requests() => Api.Requests();

    /// <summary>Closes the REST client as the feed's close does: a request under way ends as closed.</summary>
    internal void CloseClient() => _transport.Dispose();

    public async ValueTask DisposeAsync()
    {
        _sideLoads.Close();
        await _sideLoads.Ended.OrHang("the side-loads");
        _transport.Dispose();
        _results.Dispose();
        await Api.DisposeAsync();
    }

    /// <summary>The match status catalog, answering from a dictionary, as far as the tests need it.</summary>
    private sealed class FakeStatusDescriptions : IMatchStatusDescriptions
    {
        private static readonly Dictionary<long, IReadOnlyDictionary<CultureInfo, string>> Known =
            new Dictionary<long, IReadOnlyDictionary<CultureInfo, string>>
            {
                [1] = new Dictionary<CultureInfo, string>
                {
                    [CultureInfo.GetCultureInfo("en")] = "Ended",
                    [CultureInfo.GetCultureInfo("de")] = "Beendet",
                },
            };

        public ValueTask<ILocalizedNamedValue?> DescribeAsync(
            long id,
            IReadOnlyList<CultureInfo> locales,
            CancellationToken cancellation = default)
        {
            ArgumentNullException.ThrowIfNull(locales);
            if (!Known.TryGetValue(id, out IReadOnlyDictionary<CultureInfo, string>? byLocale))
            {
                return new ValueTask<ILocalizedNamedValue?>((ILocalizedNamedValue?)null);
            }

            var descriptions = new Dictionary<CultureInfo, string>();
            string? first = null;
            foreach (CultureInfo locale in locales)
            {
                if (locale is not null && byLocale.TryGetValue(locale, out string? description))
                {
                    first ??= description;
                    descriptions[locale] = description;
                }
            }

            return new ValueTask<ILocalizedNamedValue?>(
                first is null ? null : new DescribedStatus(id, first, descriptions));
        }

        private sealed class DescribedStatus : ILocalizedNamedValue
        {
            private readonly string _description;

            internal DescribedStatus(long id, string description, IReadOnlyDictionary<CultureInfo, string> descriptions)
            {
                Id = id;
                _description = description;
                Descriptions = descriptions;
            }

            public long Id { get; }

            public string? Description => _description;

            public IReadOnlyDictionary<CultureInfo, string> Descriptions { get; }

            public string? GetDescription(CultureInfo culture)
            {
                ArgumentNullException.ThrowIfNull(culture);
                return Descriptions.GetValueOrDefault(culture);
            }
        }
    }
}

/// <summary>
/// One clock for a test to move: the wall and monotonic sides move together, and one-shot timers fire
/// on the thread that advances it.
/// </summary>
internal sealed class FakeTime : TimeProvider
{
    private const long NanosPerMilli = 1_000_000L;

    private readonly Lock _lock = new();
    private readonly List<FakeTimer> _timers = [];
    private readonly List<TimeSpan> _dueTimes = [];
    private readonly List<TimeSpan> _disposedDueTimes = [];
    private readonly List<(int Wanted, TimeSpan ShorterThan, TaskCompletionSource Signal)> _shortTimers = [];
    private readonly List<(int Wanted, TimeSpan LongerThan, TaskCompletionSource Signal)> _disposedTimers = [];
    private DateTimeOffset _now = new(2026, 8, 26, 17, 0, 0, TimeSpan.Zero);
    private Hook? _hook;

    public override long TimestampFrequency => 1_000_000_000L;

    public override DateTimeOffset GetUtcNow()
    {
        RunHook();
        lock (_lock)
            return _now;
    }

    public override long GetTimestamp()
    {
        RunHook();
        lock (_lock)
            return _now.ToUnixTimeMilliseconds() * NanosPerMilli;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (period != Timeout.InfiniteTimeSpan)
            throw new NotSupportedException("the fake clock has no periodic timers");
        var timer = new FakeTimer(this, callback, state);
        lock (_lock)
        {
            timer.DueNanos = dueTime == Timeout.InfiniteTimeSpan
                ? long.MaxValue
                : NowMonoLocked() + Math.Max(0, dueTime.Ticks * 100L);
            timer.DueTime = dueTime == Timeout.InfiniteTimeSpan ? TimeSpan.MaxValue : dueTime;
            _timers.Add(timer);
            _dueTimes.Add(timer.DueTime);
            for (int index = _shortTimers.Count - 1; index >= 0; index--)
            {
                if (ShortTimers(_shortTimers[index].ShorterThan) >= _shortTimers[index].Wanted)
                {
                    TaskCompletionSource signal = _shortTimers[index].Signal;
                    _shortTimers.RemoveAt(index);
                    signal.TrySetResult();
                }
            }
        }

        return timer;
    }

    /// <summary>
    /// Waits until <paramref name="count"/> timers shorter than <paramref name="limit"/> have been
    /// created, such as the backoff of a retry; the test then advances the clock past them.
    /// </summary>
    internal Task WaitForShortTimersAsync(int count, TimeSpan limit, string what)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (ShortTimers(limit) >= count)
            {
                return Task.CompletedTask;
            }

            _shortTimers.Add((count, limit, reached));
        }

        return reached.Task.OrHang(what);
    }

    private int ShortTimers(TimeSpan limit)
    {
        var count = 0;
        foreach (TimeSpan due in _dueTimes)
        {
            if (due < limit)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Waits until <paramref name="count"/> timers with a due time longer than
    /// <paramref name="longerThan"/> have been disposed, such as the waits of callers after they end.
    /// </summary>
    internal Task WaitForDisposedTimersAsync(int count, TimeSpan longerThan, string what)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (DisposedTimers(longerThan) >= count)
            {
                return Task.CompletedTask;
            }

            _disposedTimers.Add((count, longerThan, reached));
        }

        return reached.Task.OrHang(what);
    }

    private int DisposedTimers(TimeSpan longerThan)
    {
        var count = 0;
        foreach (TimeSpan due in _disposedDueTimes)
        {
            if (due > longerThan)
            {
                count++;
            }
        }

        return count;
    }

    internal void Advance(TimeSpan by)
    {
        List<FakeTimer>? due = null;
        lock (_lock)
        {
            _now = _now.Add(by);
            long now = NowMonoLocked();
            foreach (FakeTimer timer in _timers)
            {
                if (!timer.Disposed && !timer.Fired && timer.DueNanos - now <= 0)
                {
                    timer.Fired = true;
                    (due ??= []).Add(timer);
                }
            }
        }

        if (due is null)
            return;
        foreach (FakeTimer timer in due)
        {
            timer.Callback(timer.State);
            timer.Dispose();
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> once, the next time the calling thread asks for the time:
    /// inside a read it makes, between what the read has looked at and what it decides from it.
    /// <paramref name="skip"/> readings of the calling thread are let through first.
    /// </summary>
    internal void OnNextInstant(Action action, int skip = 0)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        Volatile.Write(ref _hook, new Hook(Environment.CurrentManagedThreadId, action, skip));
    }

    private void RunHook()
    {
        Hook? hook = Volatile.Read(ref _hook);
        if (hook is null || hook.ThreadId != Environment.CurrentManagedThreadId)
            return;
        if (hook.Skip > 0)
        {
            hook.Skip--;
            return;
        }

        if (ReferenceEquals(Interlocked.CompareExchange(ref _hook, null, hook), hook))
        {
            hook.Action();
        }
    }

    private long NowMonoLocked() => _now.ToUnixTimeMilliseconds() * NanosPerMilli;

    private sealed class Hook
    {
        internal Hook(int threadId, Action action, int skip)
        {
            ThreadId = threadId;
            Action = action;
            Skip = skip;
        }

        internal int ThreadId { get; }

        internal Action Action { get; }

        internal int Skip { get; set; }
    }

    private sealed class FakeTimer : ITimer
    {
        private readonly FakeTime _clock;

        internal FakeTimer(FakeTime clock, TimerCallback callback, object? state)
        {
            _clock = clock;
            Callback = callback;
            State = state;
        }

        internal TimerCallback Callback { get; }

        internal object? State { get; }

        internal long DueNanos { get; set; }

        internal TimeSpan DueTime { get; set; }

        internal bool Fired { get; set; }

        internal bool Disposed { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan)
                throw new NotSupportedException("the fake clock has no periodic timers");
            lock (_clock._lock)
            {
                if (Disposed)
                    return false;
                Fired = false;
                DueNanos = dueTime == Timeout.InfiniteTimeSpan
                    ? long.MaxValue
                    : _clock.NowMonoLocked() + Math.Max(0, dueTime.Ticks * 100L);
                DueTime = dueTime == Timeout.InfiniteTimeSpan ? TimeSpan.MaxValue : dueTime;
                return true;
            }
        }

        public void Dispose()
        {
            lock (_clock._lock)
            {
                if (Disposed)
                    return;
                Disposed = true;
                _clock._timers.Remove(this);
                _clock._disposedDueTimes.Add(DueTime);
                for (int index = _clock._disposedTimers.Count - 1; index >= 0; index--)
                {
                    if (_clock.DisposedTimers(_clock._disposedTimers[index].LongerThan)
                        >= _clock._disposedTimers[index].Wanted)
                    {
                        TaskCompletionSource signal = _clock._disposedTimers[index].Signal;
                        _clock._disposedTimers.RemoveAt(index);
                        signal.TrySetResult();
                    }
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
