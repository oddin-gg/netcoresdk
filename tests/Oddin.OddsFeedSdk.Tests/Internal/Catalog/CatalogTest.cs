using System.Collections.Concurrent;
using System.Globalization;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Loader;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Catalog;

/// <summary>
/// Refresh after write, stale serving with no age limit, the backoff of failed fetches, early
/// refreshes for missing items, clears and bounds, on a catalog of strings. Fetches run on the
/// reader's thread and background refreshes wait in a queue until the test runs them, unless a test
/// says otherwise.
/// </summary>
public partial class CatalogTest
{
    private static readonly TimeSpan RefreshAge = TimeSpan.FromHours(1);
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);

    private readonly HarnessClock _time = new(split: false);
    private readonly FeedClock _clock;
    private readonly List<Func<Task>> _queuedRefreshes = [];
    private readonly Lock _refreshLock = new();
    private readonly Counter _fetches = new();
    private Func<Task<string>> _answer = () => Task.FromResult("v1");
    private volatile bool _apiClosed;
    private Catalog<string, string> _catalog;

    public CatalogTest()
    {
        _clock = FeedClock.Following(_time);
        _catalog = NewCatalog(10, _clock);
    }

    [Fact]
    public async Task AReadFetchesWhatIsNotHeldAndServesItUntilTheRefreshAge()
    {
        Assert.Equal("v1", await Get("k"));
        _answer = () => Task.FromResult("v2");
        _time.Advance(RefreshAge);
        Assert.Equal("v1", await Get("k"));
        Assert.Equal(1, _fetches.Value);
        Assert.Equal(0, QueuedRefreshCount); // not stale yet
        Assert.Equal(0L, _catalog.Health().ServedStale);
    }

    [Fact]
    public async Task AValuePastTheRefreshAgeIsServedAtOnceAndRefreshedInTheBackground()
    {
        await Get("k");
        _answer = () => Task.FromResult("v2");
        _time.Advance(RefreshAge + Tick);

        Assert.Equal("v1", await Get("k"));
        Assert.Equal("v1", await Get("k"));
        Assert.Equal(1, _fetches.Value); // the reads did not wait for a fetch
        Assert.Equal(1, QueuedRefreshCount); // one refresh, however many reads
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(2L, _catalog.Health().ServedStale);
        Assert.Equal(TimeSpan.FromSeconds(5), _catalog.Health().StaleFor);

        await RunRefreshes();
        Assert.Equal(2, _fetches.Value);
        Assert.Equal("v2", await Get("k"));
        Assert.Equal(TimeSpan.Zero, _catalog.Health().StaleFor); // fresh again
        Assert.Equal(0, QueuedRefreshCount);
    }

    [Fact]
    public async Task AStaleValueIsServedWhileTheRefreshRuns()
    {
        Task? refreshed = null;
        _catalog.RunRefresh = refresh => refreshed = Task.Run(refresh);
        await Get("k");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async () =>
        {
            started.TrySetResult();
            await release.Task;
            return "v2";
        };
        _time.Advance(RefreshAge + Tick);

        Assert.Equal("v1", await Get("k"));
        await started.Task.OrHang("the refresh started");
        Assert.Equal("v1", await Get("k")); // still the refresh runs
        release.TrySetResult();
        await refreshed!.OrHang("the refresh");
        Assert.Equal("v2", await Get("k"));
        Assert.Equal(2, _fetches.Value);
    }

    [Fact]
    public async Task ConcurrentReadsOfAKeyNotHeldShareOneFetch()
    {
        _catalog = NewCatalog(10, _clock);
        var joins = new Counter();
        _catalog.Joined = _ => joins.Increment();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async () =>
        {
            await release.Task;
            return "v1";
        };
        var reads = new List<Task<string>>();
        for (var i = 0; i < 20; i++)
            reads.Add(Task.Run(() => Get("k")));
        // every reader waits for the one fetch before it is let go: one that came after it ended
        // would find nothing held yet and start another
        await WaitForJoins(joins, 20, reads);
        release.TrySetResult();
        foreach (var read in reads)
            Assert.Equal("v1", await read.OrHang("a reader"));
        Assert.Equal(1, _fetches.Value);
    }

    [Fact]
    public async Task AFailingRefreshLeavesTheStaleValueServedAndBacksOff()
    {
        await Get("k");
        _answer = () => throw new CommunicationException("down");
        _time.Advance(TimeSpan.FromHours(2));
        Assert.Equal("v1", await Get("k"));
        await RunRefreshes();
        Assert.Equal(1L, _catalog.Health().FailedFetches);
        Assert.Equal(1L, _catalog.Health().Failing);

        Assert.Equal("v1", await Get("k")); // served while it fails
        Assert.Equal(0, QueuedRefreshCount); // backing off for a second
        _time.Advance(Catalog<string, string>.FirstBackoff - Tick);
        await Get("k");
        Assert.Equal(0, QueuedRefreshCount); // not quite a second
        _time.Advance(Tick);
        await Get("k");
        Assert.Equal(1, QueuedRefreshCount);
        await RunRefreshes();

        _time.Advance((Catalog<string, string>.FirstBackoff * 2) - Tick);
        await Get("k");
        Assert.Equal(0, QueuedRefreshCount); // not quite two seconds after the second failure
        _time.Advance(Tick);
        await Get("k");
        Assert.Equal(1, QueuedRefreshCount);
        Assert.Equal(3, _fetches.Value);
        Assert.Equal(TimeSpan.FromSeconds(3), _catalog.Health().StaleFor); // since first served stale
    }

    [Fact]
    public async Task AValueIsServedForAsLongAsRefreshesFailHoweverOldItGets()
    {
        await Get("k");
        _answer = () => throw new CommunicationException("down");
        _time.Advance(RefreshAge + Tick);
        Assert.Equal("v1", await Get("k"));
        await RunRefreshes();
        for (var day = 1; day <= 30; day++)
        {
            _time.Advance(TimeSpan.FromDays(1));
            Assert.Equal("v1", await Get("k")); // day of the outage
            await RunRefreshes();
        }
        Assert.Equal(32, _fetches.Value); // a refresh a day, each failed
        var health = _catalog.Health();
        Assert.Equal(TimeSpan.FromDays(30), health.StaleFor);
        Assert.Equal(1L, health.Failing);
        Assert.Equal(31L, health.ServedStale);
        Assert.Equal("v1", _catalog.PeekAll()["k"]);
    }

    [Fact]
    public async Task AFetchThatFailsBecauseTheClientIsClosedIsNoFailedFetch()
    {
        var closed = new CommunicationException("the client is closed");
        _answer = () =>
        {
            _apiClosed = true;
            throw closed;
        };
        Assert.Same(closed, await Assert.ThrowsAsync<CommunicationException>(() => Get("k")));
        Assert.Equal(0L, _catalog.Health().FailedFetches); // failed fetches
        Assert.Equal(0L, _catalog.Health().Failing); // failing keys
    }

    [Fact]
    public async Task AReadWithNothingToServeFailsAtOnceWhileTheKeyBacksOff()
    {
        var down = new CommunicationException("down");
        _answer = () => throw down;
        Assert.Same(down, await Assert.ThrowsAsync<CommunicationException>(() => Get("k")));
        var refused = await Assert.ThrowsAsync<CommunicationException>(() => Get("k"));
        Assert.Contains("not fetched again before", refused.Message, StringComparison.Ordinal);
        Assert.Same(down, refused.InnerException);
        Assert.Equal(1, _fetches.Value);

        _time.Advance(Catalog<string, string>.FirstBackoff + Tick);
        Assert.Same(down, await Assert.ThrowsAsync<CommunicationException>(() => Get("k")));
        Assert.Equal(2, _fetches.Value);
        _time.Advance(Catalog<string, string>.FirstBackoff + Tick);
        var stillRefused = await Assert.ThrowsAsync<CommunicationException>(() => Get("k"));
        Assert.Same(down, stillRefused.InnerException);
        Assert.Equal(2, _fetches.Value); // two seconds after the second failure
        _time.Advance(Catalog<string, string>.FirstBackoff);
        Assert.Same(down, await Assert.ThrowsAsync<CommunicationException>(() => Get("k")));
        Assert.Equal(3, _fetches.Value);
        Assert.Same(down, await Assert.ThrowsAsync<CommunicationException>(() => Get("other"))); // another key does not back off
        Assert.Equal(4, _fetches.Value);
    }

    /// <summary>No reader waited for a preload: its failure backs off no read, though it is counted.</summary>
    [Fact]
    public async Task APreloadThatFailsBacksOffNoReadAndOneThatIsHeldFetchesNothing()
    {
        var down = new CommunicationException("down");
        _answer = () => throw down;
        Assert.Same(down, await Assert.ThrowsAsync<CommunicationException>(() => Preload("k")));
        Assert.Equal(1L, _catalog.Health().FailedFetches); // counted
        Assert.Equal(0L, _catalog.Health().Failing); // backing nothing off

        _answer = () => Task.FromResult("v1");
        Assert.Equal("v1", await Get("k")); // read at once after the failed preload
        Assert.Equal(2, _fetches.Value);
        await Preload("k");
        Assert.Equal(2, _fetches.Value); // held: no fetch

        _answer = () => throw down;
        Assert.Same(down, await Assert.ThrowsAsync<CommunicationException>(() => Get("other")));
        var refused = await Assert.ThrowsAsync<CommunicationException>(() => Preload("other"));
        Assert.Contains("not fetched again before", refused.Message, StringComparison.Ordinal); // a read's failure backs a preload off too
        Assert.Equal(3, _fetches.Value);
    }

    [Fact]
    public async Task AFailureNobodyTriesAgainForTheRefreshAgeIsForgotten()
    {
        _answer = () => throw new CommunicationException("down");
        Assert.Equal("down", (await Assert.ThrowsAsync<CommunicationException>(() => Get("k"))).Message);
        _time.Advance(RefreshAge - Tick);
        Assert.Equal(1L, _catalog.Health().Failing);
        _time.Advance(Tick);
        Assert.Equal(0L, _catalog.Health().Failing);
    }

    [Fact]
    public async Task TheBackoffDoublesUpToAMinute()
    {
        _answer = () => throw new CommunicationException("down");
        long[] seconds = [1, 2, 4, 8, 16, 32, 60, 60, 60];
        Assert.Equal("down", (await Assert.ThrowsAsync<CommunicationException>(() => Get("k"))).Message);
        for (var failure = 0; failure < seconds.Length; failure++)
        {
            var backoff = TimeSpan.FromSeconds(seconds[failure]);
            _time.Advance(backoff - Tick);
            var refused = await Assert.ThrowsAsync<CommunicationException>(() => Get("k"));
            Assert.Contains("not fetched again before", refused.Message, StringComparison.Ordinal);
            Assert.Equal(failure + 1, _fetches.Value); // still backing off after failure {failure + 1}
            _time.Advance(Tick);
            Assert.Equal("down", (await Assert.ThrowsAsync<CommunicationException>(() => Get("k"))).Message);
            Assert.Equal(failure + 2, _fetches.Value); // after failure {failure + 1}
        }
        Assert.Equal(seconds.Length + 1L, _catalog.Health().FailedFetches);
    }

    [Fact]
    public async Task ASuccessEndsTheBackoff()
    {
        _answer = () => throw new CommunicationException("down");
        for (var failure = 0; failure < 3; failure++)
        {
            await Assert.ThrowsAsync<CommunicationException>(() => Get("k"));
            _time.Advance(Catalog<string, string>.LongestBackoff);
        }
        _answer = () => Task.FromResult("v1");
        Assert.Equal("v1", await Get("k"));
        Assert.Equal(0L, _catalog.Health().Failing);

        _answer = () => throw new CommunicationException("down again");
        _time.Advance(RefreshAge + Tick);
        await Get("k");
        await RunRefreshes();
        _time.Advance(Catalog<string, string>.FirstBackoff + Tick);
        await Get("k");
        Assert.Equal(1, QueuedRefreshCount); // a second after the first failure since the success
    }

    [Fact]
    public async Task AReloadFetchesNowWhateverIsHeldAndWhileTheKeyBacksOff()
    {
        await Get("k");
        _answer = () => Task.FromResult("v2");
        Assert.Equal("v2", await Reload("k"));
        Assert.Equal("v2", await Get("k"));

        _answer = () => throw new CommunicationException("down");
        Assert.Equal("down", (await Assert.ThrowsAsync<CommunicationException>(() => Reload("k"))).Message);
        Assert.Equal("v2", await Get("k")); // what was held stays
        _answer = () => Task.FromResult("v3");
        Assert.Equal("v3", await Reload("k")); // backing off does not stop a reload
        Assert.Equal(4, _fetches.Value);
    }

    [Fact]
    public async Task AnItemMissingFromAValueRefetchesItWheneverTheValueIsAMinuteOld()
    {
        _answer = () => Task.FromResult("a,b");
        Assert.Null(await Find("c")); // the value is too young to fetch again
        Assert.Equal(1, _fetches.Value);

        _answer = () => Task.FromResult("a,b,c");
        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        Assert.Equal("c", await Find("c")); // new upstream
        Assert.Equal(2, _fetches.Value);

        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        Assert.Null(await Find("d"));
        Assert.Equal(3, _fetches.Value); // refetched for d
        Assert.Null(await Find("e")); // the value is too young again
        Assert.Equal(3, _fetches.Value);

        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        Assert.Null(await Find("d"));
        Assert.Equal(4, _fetches.Value); // d is still missing a minute later: refetched again, as often as it is a minute old

        _answer = () => Task.FromResult("a,b,c,d");
        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        Assert.Equal("d", await Find("d")); // upstream has it now
        Assert.Equal(5, _fetches.Value);
        Assert.Equal("d", await Find("d")); // held, no fetch
        Assert.Equal(5, _fetches.Value);
    }

    [Fact]
    public async Task ItemsThatAreNeverThereCostOneFetchOfTheKeyAMinute()
    {
        _answer = () => Task.FromResult("a,b");
        await Get("k");
        const int minutes = 5;
        for (var minute = 1; minute <= minutes; minute++)
        {
            _time.Advance(Catalog<string, string>.MissInterval + Tick);
            for (var item = 0; item < 500; item++)
            {
                Assert.Null(await Find("missing" + item.ToString(CultureInfo.InvariantCulture)));
            }
            Assert.Equal(1 + minute, _fetches.Value); // minute {minute}: one fetch for all the items
            _time.Advance(TimeSpan.FromSeconds(30));
            for (var item = 0; item < 500; item++)
            {
                Assert.Null(await Find("missing" + item.ToString(CultureInfo.InvariantCulture)));
            }
            Assert.Equal(1 + minute, _fetches.Value); // minute {minute}: the value is young
        }
    }

    [Fact]
    public async Task AnItemMissingWhileTheKeyBacksOffFetchesNothing()
    {
        _answer = () => Task.FromResult("a,b");
        await Get("k");
        _answer = () => throw new CommunicationException("down");
        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        Assert.Null(await Find("c")); // the failed refetch leaves it unknown
        Assert.Equal(2, _fetches.Value);
        Assert.Null(await Find("d"));
        Assert.Equal(2, _fetches.Value); // backing off
    }

    [Fact]
    public async Task ConcurrentReadsOfAMissingItemShareOneFetchOfTheValue()
    {
        _catalog = NewCatalog(10, _clock);
        _answer = () => Task.FromResult("a,b");
        await Get("k");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async () =>
        {
            await release.Task;
            return "a,b,c";
        };
        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        var joins = new Counter();
        _catalog.Joined = _ => joins.Increment();
        var reads = new List<Task<string?>>();
        for (var i = 0; i < 20; i++)
            reads.Add(Task.Run(() => Find("c")));
        // every reader waits for the one fetch before it is let go
        await WaitForJoins(joins, 20, reads);
        release.TrySetResult();
        foreach (var read in reads)
            Assert.Equal("c", await read.OrHang("a reader")); // found by the read that missed it
        Assert.Equal(2, _fetches.Value);
    }

    [Fact]
    public async Task ConcurrentReadsOfItemsMissedBeforeShareOneFetchOfTheValue()
    {
        _catalog = NewCatalog(10, _clock);
        _answer = () => Task.FromResult("a,b");
        await Get("k");
        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        Assert.Null(await Find("c")); // missed, and missing from the refetch too
        Assert.Null(await Find("d"));
        Assert.Equal(2, _fetches.Value);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async () =>
        {
            await release.Task;
            return "a,b,c,d";
        };
        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        var joins = new Counter();
        _catalog.Joined = _ => joins.Increment();
        var reads = new List<Task<string?>>();
        for (var i = 0; i < 20; i++)
        {
            var item = i % 2 == 0 ? "c" : "d";
            reads.Add(Task.Run(() => Find(item)));
        }
        try
        {
            // every reader waits for the one fetch before it is let go
            await WaitForJoins(joins, 20, reads);
        }
        finally
        {
            release.TrySetResult();
        }
        for (var i = 0; i < reads.Count; i++)
            Assert.Equal(i % 2 == 0 ? "c" : "d", await reads[i].OrHang("a reader")); // found by the read that missed it
        Assert.Equal(3, _fetches.Value); // one fetch for all of them
    }

    [Fact]
    public async Task AColdReadThatComesLateToAFailedFetchStartsNoOtherWhileTheKeyBacksOff()
    {
        var down = new CommunicationException("down");
        _answer = () => throw down;
        // before it asks the loader, another read's fetch fails and leaves it
        _catalog.InsideColdRead = async () =>
        {
            _catalog.InsideColdRead = null;
            Assert.Same(down, await Assert.ThrowsAsync<CommunicationException>(() => Get("k")));
        };
        var refused = await Assert.ThrowsAsync<CommunicationException>(() => Get("k"));
        Assert.Contains("not fetched again before", refused.Message, StringComparison.Ordinal);
        Assert.Same(down, refused.InnerException);
        Assert.Equal(1, _fetches.Value);
    }

    [Fact]
    public async Task AColdReadThatComesLateToAFetchThatWroteStartsNoOther()
    {
        // before it asks the loader, another read's fetch writes and leaves it
        _catalog.InsideColdRead = async () =>
        {
            _catalog.InsideColdRead = null;
            Assert.Equal("v1", await Get("k"));
        };
        Assert.Equal("v1", await Get("k"));
        Assert.Equal(1, _fetches.Value);
    }

    [Fact]
    public async Task AColdReadThatComesLateToAFetchThatWroteBeforeAClearStartsItsOwn()
    {
        _catalog.InsideColdRead = async () =>
        {
            _catalog.InsideColdRead = null;
            await Get("k");
            _catalog.Clear();
            _answer = () => Task.FromResult("v2");
        };
        Assert.Equal("v2", await Get("k")); // not the cleared value
        Assert.Equal(2, _fetches.Value);
    }

    [Fact]
    public async Task AMissingItemIsFoundInWhatAFetchWroteBetweenTheReadsLookAndItsFetch()
    {
        _answer = () => Task.FromResult("a,b");
        Assert.Null(await Find("c")); // missed while the value is young
        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        _answer = () => Task.FromResult("a,b,c");
        // the read has decided to fetch the key again; a reload of it ends first
        _catalog.InsideColdRead = async () =>
        {
            _catalog.InsideColdRead = null;
            await Reload("k");
        };
        Assert.Equal("c", await Find("c"));
        Assert.Equal(2, _fetches.Value); // the reload's fetch, no other
    }

    [Fact]
    public async Task TheDailyBatchOfMoreThanEightKeysRefreshesEveryKeyOnceAndNeverMoreThanEightAtOnce()
    {
        const int keys = 20;
        var fetches = new ConcurrentDictionary<string, int>();
        var inFlight = 0;
        var mostInFlight = 0;
        var maxLock = new Lock();
        var refreshing = new Counter();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = new List<Task>();
        var tasksLock = new Lock();
        var catalog = new Catalog<string, string>(
            "test catalog",
            keys,
            RefreshAge,
            async (key, _, _) =>
            {
                _fetches.Increment();
                var fetch = fetches.AddOrUpdate(key, 1, (_, count) => count + 1);
                var running = Interlocked.Increment(ref inFlight);
                lock (maxLock)
                    mostInFlight = Math.Max(mostInFlight, running);
                try
                {
                    if (fetch == 1)
                        return "v1";
                    refreshing.Increment();
                    await release.Task;
                    return "v2";
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            },
            TimeSpan.FromSeconds(10),
            _clock,
            () => _apiClosed);
        catalog.RunRefresh = refresh =>
        {
            lock (tasksLock)
                tasks.Add(Task.Run(refresh));
        };

        for (var i = 0; i < keys; i++)
            Assert.Equal("v1", await catalog.GetAsync("k" + i, cancellation: TestContext.Current.CancellationToken));
        _time.Advance(TimeSpan.FromDays(1));

        for (var i = 0; i < keys; i++)
            Assert.Equal("v1", await catalog.GetAsync("k" + i, cancellation: TestContext.Current.CancellationToken));

        await refreshing.WaitAsync(Catalog<string, string>.MaximumRefreshes).OrHang("the eight refreshes");
        Assert.Equal(Catalog<string, string>.MaximumRefreshes, mostInFlight);
        release.TrySetResult();
        Task[] runningRefreshes;
        lock (tasksLock)
            runningRefreshes = [.. tasks];
        await Task.WhenAll(runningRefreshes).OrHang("the refreshes");

        for (var i = 0; i < keys; i++)
        {
            var key = "k" + i;
            Assert.Equal("v2", catalog.Peek(key)); // refreshed
            Assert.Equal(2, fetches[key]); // the cold read and one refresh
        }
        Assert.Equal(keys * 2, _fetches.Value);
        Assert.Equal(Catalog<string, string>.MaximumRefreshes, mostInFlight); // never more than eight at once
    }

    [Fact]
    public async Task WaitingRefreshesRunInTheOrderTheyWereRead()
    {
        var counts = new Dictionary<string, int>();
        var order = new List<string>();
        var catalog = new Catalog<string, string>(
            "test catalog",
            20,
            RefreshAge,
            (key, _, _) =>
            {
                _fetches.Increment();
                counts[key] = counts.GetValueOrDefault(key) + 1;
                if (counts[key] > 1)
                    order.Add(key);
                return _answer();
            },
            TimeSpan.FromSeconds(10),
            _clock,
            () => _apiClosed);
        catalog.RunRefresh = AddRefresh;
        string[] keys = ["k0", "k1", "k2", "k3", "k4", "k5", "k6", "k7", "c", "a", "b"];
        foreach (var key in keys)
            await catalog.GetAsync(key, cancellation: TestContext.Current.CancellationToken);
        _time.Advance(RefreshAge + Tick);
        foreach (var key in keys)
            await catalog.GetAsync(key, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(8, QueuedRefreshCount); // the first eight run; c, a and b wait

        await RunRefreshes();
        string[] expected = ["k0", "c", "a", "b", "k1", "k2", "k3", "k4", "k5", "k6", "k7"];
        Assert.Equal(expected, order);
        foreach (var key in keys)
            Assert.Equal(2, counts[key]);
    }

    [Fact]
    public async Task AKeyReadTwiceWhileItWaitsIsRefreshedOnce()
    {
        for (var i = 0; i < 9; i++)
            await Get("k" + i);
        _time.Advance(RefreshAge + Tick);
        for (var i = 0; i < 8; i++)
            await Get("k" + i);
        Assert.Equal(8, QueuedRefreshCount);
        Assert.Equal("v1", await Get("k8"));
        Assert.Equal("v1", await Get("k8")); // read again while it waits
        Assert.Equal(8, QueuedRefreshCount);
        Assert.Equal(1, _catalog.WaitingRefreshes); // however often it is read, it waits once
        await RunRefreshes();
        Assert.Equal(18, _fetches.Value); // the nine cold reads and one refresh of each

        _time.Advance(RefreshAge + Tick);
        for (var i = 0; i < 8; i++)
            await Get("k" + i);
        Assert.Equal(8, QueuedRefreshCount);
        Assert.Equal("v1", await Get("k8")); // it waits again
        await RunRefreshes();
        Assert.Equal(27, _fetches.Value); // each key refreshed once more
    }

    [Fact]
    public async Task AKeyReadTwiceWhileItWaitsIsTakenOnce()
    {
        var counts = new Dictionary<string, int>();
        var k8Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var k8Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var k9Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new Catalog<string, string>(
            "test catalog",
            20,
            RefreshAge,
            async (key, _, _) =>
            {
                _fetches.Increment();
                int fetch;
                lock (counts)
                {
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                    fetch = counts[key];
                }

                if (fetch == 1)
                    return "v1";
                if (key == "k8")
                {
                    k8Started.TrySetResult();
                    await k8Release.Task;
                }
                else if (key == "k9")
                {
                    await k9Release.Task;
                }

                return "v2";
            },
            TimeSpan.FromSeconds(10),
            _clock,
            () => _apiClosed);
        catalog.RunRefresh = AddRefresh;
        var joined = new ConcurrentQueue<string>();
        var joins = new Counter();
        for (var i = 0; i < 10; i++)
            await catalog.GetAsync("k" + i, cancellation: TestContext.Current.CancellationToken);
        catalog.Joined = key =>
        {
            joined.Enqueue(key);
            joins.Increment();
        };
        _time.Advance(RefreshAge + Tick);
        for (var i = 0; i < 8; i++)
            await catalog.GetAsync("k" + i, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal("v1", await catalog.GetAsync("k8", cancellation: TestContext.Current.CancellationToken));
        Assert.Equal("v1", await catalog.GetAsync("k8", cancellation: TestContext.Current.CancellationToken));
        Assert.Equal("v1", await catalog.GetAsync("k9", cancellation: TestContext.Current.CancellationToken));

        var first = Task.Run(TakeRefresh(), TestContext.Current.CancellationToken);
        await joins.WaitAsync(2).OrHang("k0 and k8 joined");
        await k8Started.Task.OrHang("k8's refresh started");
        var second = Task.Run(TakeRefresh(), TestContext.Current.CancellationToken);
        await joins.WaitAsync(4).OrHang("the second refresh's next key");
        string[] expected = ["k0", "k8", "k1", "k9"];
        Assert.Equal(expected, joined.ToArray()); // k8 was taken once, then k9

        k8Release.TrySetResult();
        k9Release.TrySetResult();
        await Task.WhenAll(first, second).OrHang("the two refreshes");
        await RunRefreshes();
        for (var i = 0; i < 10; i++)
            Assert.Equal("v2", catalog.Peek("k" + i));
        Assert.Equal(20, _fetches.Value); // the ten cold reads and one refresh of each
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWaitingKeyWhoseValueWasClearedIsDropped(bool everything)
    {
        for (var i = 0; i < 9; i++)
            await Get("k" + i);
        _time.Advance(RefreshAge + Tick);
        for (var i = 0; i < 8; i++)
            await Get("k" + i);
        Assert.Equal("v1", await Get("k8")); // waits
        if (everything)
            _catalog.Clear();
        else
            _catalog.Clear(key => key == "k8");
        await RunRefreshes();
        Assert.Equal(17, _fetches.Value); // the nine cold reads and the eight refreshes; k8 not fetched
        Assert.Null(_catalog.Peek("k8"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADroppedWaitingKeyPassesItsTurnToTheKeyBehindIt(bool cleared)
    {
        for (var i = 0; i < 10; i++)
            await Get("k" + i);
        _time.Advance(RefreshAge + Tick);
        for (var i = 0; i < 10; i++)
            await Get("k" + i); // k8 and k9 wait
        Assert.Equal(2, _catalog.WaitingRefreshes);
        if (cleared)
        {
            _catalog.Clear(key => key == "k8");
        }
        else
        {
            _answer = () => throw new CommunicationException("down");
            await Assert.ThrowsAsync<CommunicationException>(() => Reload("k8")); // it backs off
        }

        _answer = () => Task.FromResult("v2");
        Func<Task> one;
        lock (_refreshLock)
            one = _queuedRefreshes[0];
        await one().OrHang("one refresh, the other seven slots stay taken");
        Assert.Equal("v2", _catalog.Peek("k9"));
        Assert.Equal(0, _catalog.WaitingRefreshes);
        Assert.Equal(cleared ? null : "v1", _catalog.Peek("k8"));
    }

    [Fact]
    public async Task AWaitingKeyWhoseValueWasEvictedIsDropped()
    {
        _catalog = NewCatalog(9, _clock);
        for (var i = 0; i < 9; i++)
            await Get("k" + i);
        _time.Advance(RefreshAge + Tick);
        for (var i = 0; i < 8; i++)
            await Get("k" + i);
        Assert.Equal("v1", await Get("k8")); // waits
        for (var i = 0; i < 8; i++)
            await Get("k" + i); // k8 is now the least recently used
        await Get("new"); // evicts k8
        Assert.Null(_catalog.Peek("k8"));
        Assert.Equal(1L, _catalog.Health().EvictedForRoom);
        await RunRefreshes();
        Assert.Equal(18, _fetches.Value); // the nine cold reads, the new key and the eight refreshes; k8 not fetched
    }

    [Fact]
    public async Task AWaitingKeyWhoseValueWasReplacedIsDropped()
    {
        for (var i = 0; i < 9; i++)
            await Get("k" + i);
        _time.Advance(RefreshAge + Tick);
        for (var i = 0; i < 8; i++)
            await Get("k" + i);
        Assert.Equal("v1", await Get("k8")); // waits
        _answer = () => Task.FromResult("v2");
        Assert.Equal("v2", await Reload("k8")); // replaces the value it waited with
        await RunRefreshes();
        Assert.Equal(18, _fetches.Value); // the nine cold reads, the reload and the eight refreshes; k8 not fetched again
        Assert.Equal("v2", await Get("k8")); // fresh, no refresh
    }

    [Fact]
    public async Task AWaitingKeyWhoseNewValueIsOldAgainWhenItsTurnComesIsRefreshed()
    {
        for (var i = 0; i < 9; i++)
            await Get("k" + i);
        _time.Advance(RefreshAge + Tick);
        for (var i = 0; i < 8; i++)
            await Get("k" + i);
        Assert.Equal("v1", await Get("k8")); // waits
        _answer = () => Task.FromResult("v2");
        Assert.Equal("v2", await Reload("k8"));
        _time.Advance(RefreshAge + Tick);
        Assert.Equal("v2", await Get("k8")); // old again, and waits still
        _answer = () => Task.FromResult("v3");
        await RunRefreshes();
        Assert.Equal("v3", _catalog.Peek("k8"));
        Assert.Equal(19, _fetches.Value); // the nine cold reads, the reload and nine refreshes
    }

    [Fact]
    public async Task AWaitingKeyThatBacksOffIsDropped()
    {
        for (var i = 0; i < 9; i++)
            await Get("k" + i);
        _time.Advance(RefreshAge + Tick);
        for (var i = 0; i < 8; i++)
            await Get("k" + i);
        Assert.Equal("v1", await Get("k8")); // waits
        _answer = () => throw new CommunicationException("down");
        await Assert.ThrowsAsync<CommunicationException>(() => Reload("k8")); // the key backs off
        _answer = () => Task.FromResult("v2");
        Assert.Equal(1L, _catalog.Health().Failing);
        var fetched = new ConcurrentQueue<string>();
        _catalog.BeforeFetch = key =>
        {
            fetched.Enqueue(key);
            return Task.CompletedTask;
        };
        await RunRefreshes();
        Assert.DoesNotContain("k8", fetched); // dropped: no fetch started for it
        Assert.Equal(18, _fetches.Value); // the nine cold reads, the failed reload and the eight refreshes

        // the backoff is over: it can wait again
        _time.Advance(RefreshAge + Tick);
        for (var i = 0; i < 8; i++)
            await Get("k" + i);
        Assert.Equal("v1", await Get("k8"));
        Assert.Equal(8, QueuedRefreshCount);
        await RunRefreshes();
        Assert.Equal("v2", _catalog.Peek("k8"));
        Assert.Equal(27, _fetches.Value); // one more refresh of each of the nine
    }

    [Fact]
    public async Task AWaitingKeyIsNotRefreshedAfterTheClientIsClosed()
    {
        for (var i = 0; i < 9; i++)
            await Get("k" + i);
        _time.Advance(RefreshAge + Tick);
        for (var i = 0; i < 8; i++)
            await Get("k" + i);
        Assert.Equal("v1", await Get("k8")); // waits
        _apiClosed = true;
        await RunRefreshes();
        Assert.Equal(17, _fetches.Value); // the nine cold reads and the eight refreshes; k8 not fetched
        Assert.Equal("v1", await Get("k8")); // still served
    }

    [Fact]
    public async Task AFailedRefreshPassesItsSlotToTheNextWaitingKey()
    {
        for (var i = 0; i < 9; i++)
            await Get("k" + i);
        _time.Advance(RefreshAge + Tick);
        for (var i = 0; i < 8; i++)
            await Get("k" + i);
        Assert.Equal("v1", await Get("k8")); // waits
        var calls = 0;
        _answer = () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                throw new CommunicationException("down");
            return Task.FromResult("v2");
        };
        await RunOneRefresh(); // k0's refresh fails; the slot goes to k8
        Assert.Equal("v2", _catalog.Peek("k8"));
        Assert.Equal(1L, _catalog.Health().FailedFetches);
        Assert.Equal(11, _fetches.Value); // the nine cold reads, the failed refresh and k8's
    }

    [Fact]
    public async Task ASlotTakenByAWaitingKeyIsNotFreeForAnotherStaleRead()
    {
        for (var i = 0; i < 10; i++)
            await Get("k" + i);
        _time.Advance(RefreshAge + Tick);
        for (var i = 0; i < 8; i++)
            await Get("k" + i);
        Assert.Equal("v1", await Get("k8")); // waits
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _catalog.BeforeFetch = async key =>
        {
            if (key == "k8")
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var first = Task.Run(TakeRefresh(), TestContext.Current.CancellationToken);
        await started.Task.OrHang("k8's refresh started");
        Assert.Equal("v1", await Get("k9")); // waits: the slot k8 took is not free
        Assert.Equal(7, QueuedRefreshCount); // k1 to k7 are queued; k8 took the slot and k9 waits
        release.TrySetResult();
        await first.OrHang("the refresh");
        await RunRefreshes();
        Assert.Equal(20, _fetches.Value); // the ten cold reads and one refresh of each
    }

    [Fact]
    public async Task AFetchIsGivenWhatIsHeldAsItsPreviousValue()
    {
        var previous = new List<string?>();
        var catalog = new Catalog<string, string>(
            "test catalog",
            10,
            RefreshAge,
            (key, prev, _) =>
            {
                _fetches.Increment();
                previous.Add(prev);
                return _answer();
            },
            TimeSpan.FromSeconds(10),
            _clock,
            () => _apiClosed);
        catalog.RunRefresh = AddRefresh;

        _answer = () => Task.FromResult("v1");
        Assert.Equal("v1", await catalog.GetAsync("k", cancellation: TestContext.Current.CancellationToken)); // cold read
        Assert.Null(previous[0]);

        _answer = () => Task.FromResult("v2");
        _time.Advance(RefreshAge + Tick);
        Assert.Equal("v1", await catalog.GetAsync("k", cancellation: TestContext.Current.CancellationToken)); // stale refresh
        await RunRefreshes();
        Assert.Equal("v1", previous[1]);

        _answer = () => Task.FromResult("v3");
        Assert.Equal("v3", await catalog.ReloadAsync("k", TestContext.Current.CancellationToken)); // reload
        Assert.Equal("v2", previous[2]);

        _answer = () => Task.FromResult("a,b");
        Assert.Equal("a,b", await catalog.ReloadAsync("k", TestContext.Current.CancellationToken));
        _answer = () => Task.FromResult("a,b,c");
        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        Assert.Equal(
            "c",
            await catalog.FindAsync(
                "k",
                "c",
                (value, wanted) => value.Split(',').Contains(wanted, StringComparer.Ordinal) ? wanted : null,
                cancellation: TestContext.Current.CancellationToken)); // refetch for a missing item
        Assert.Equal("a,b", previous[4]);

        catalog.Clear();
        _answer = () => Task.FromResult("fresh");
        Assert.Equal("fresh", await catalog.GetAsync("k", cancellation: TestContext.Current.CancellationToken)); // after a clear
        Assert.Null(previous[5]);
    }

    [Fact]
    public async Task AFetchThatRefusesAnEmptyAnswerLeavesTheOldValueServed()
    {
        var catalog = new Catalog<string, string>(
            "test catalog",
            10,
            RefreshAge,
            async (key, previous, _) =>
            {
                _fetches.Increment();
                string value = await _answer();
                if (previous is not null && value.Length == 0)
                    throw new CommunicationException("empty");
                return value;
            },
            TimeSpan.FromSeconds(10),
            _clock,
            () => _apiClosed);
        catalog.RunRefresh = AddRefresh;
        _answer = () => Task.FromResult("v1");
        Assert.Equal("v1", await catalog.GetAsync("k", cancellation: TestContext.Current.CancellationToken));

        _answer = () => Task.FromResult("");
        await Assert.ThrowsAsync<CommunicationException>(() => catalog.ReloadAsync("k", TestContext.Current.CancellationToken));
        Assert.Equal("v1", catalog.Peek("k")); // the old value stays

        _time.Advance(Catalog<string, string>.FirstBackoff + Tick);
        _time.Advance(RefreshAge + Tick);
        Assert.Equal("v1", await catalog.GetAsync("k", cancellation: TestContext.Current.CancellationToken)); // stale: a refresh starts
        Assert.Equal(1, QueuedRefreshCount);
        await RunRefreshes(); // it refuses the empty answer too
        Assert.Equal(2L, catalog.Health().FailedFetches);
        Assert.Equal("v1", catalog.Peek("k"));
        Assert.Equal("v1", await catalog.GetAsync("k", cancellation: TestContext.Current.CancellationToken)); // still served
    }

    [Fact]
    public async Task AReadProtectsItsValueFromEviction()
    {
        _catalog = NewCatalog(2, _clock);
        Assert.Equal("v1", await Get("a"));
        Assert.Equal("v1", await Get("b"));
        Assert.Equal("v1", await Get("a")); // a is held, so the read counts as a use
        Assert.Equal("v1", await Get("c"));
        Assert.Equal("v1", _catalog.Peek("a"));
        Assert.Null(_catalog.Peek("b"));
        Assert.Equal("v1", _catalog.Peek("c"));
        Assert.Equal(1L, _catalog.Health().EvictedForRoom);
    }

    [Fact]
    public async Task APreloadOfAnAbsentKeyHoldsTheValueAndTheNextReadFetchesNothing()
    {
        Assert.Null(_catalog.Peek("k"));
        await Preload("k");
        Assert.Equal("v1", _catalog.Peek("k"));
        Assert.Equal("v1", await Get("k"));
        Assert.Equal(1, _fetches.Value);
    }

    [Fact]
    public async Task AFindOfAnItemTheOldValueLacksJoinsTheBackgroundRefreshUnderWay()
    {
        _answer = () => Task.FromResult("a,b");
        await Get("k");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? refresh = null;
        _catalog.RunRefresh = r => refresh = Task.Run(r);
        var joins = new Counter();
        _catalog.Joined = _ => joins.Increment();
        _answer = async () =>
        {
            started.TrySetResult();
            await release.Task;
            return "a,b,c";
        };
        _time.Advance(RefreshAge + Tick);
        Assert.Equal("a,b", await Get("k")); // starts the refresh, served stale
        await started.Task.OrHang("the refresh started");
        await joins.WaitAsync(1).OrHang("the refresh itself");
        var find = Task.Run(() => Find("c"));
        await joins.WaitAsync(2).OrHang("the find joined");
        release.TrySetResult();
        Assert.Equal("c", await find.OrHang("the find"));
        await refresh!.OrHang("the refresh");
        Assert.Equal(2, _fetches.Value); // the first fetch and the refresh, no other
        Assert.Equal("a,b,c", await Get("k"));
    }

    /// <summary>The two clears, of everything and of the one key <c>k</c>.</summary>
    private enum Clear
    {
        Everything,
        TheKey,
    }

    private static void ClearOf(Clear clear, Catalog<string, string> catalog)
    {
        switch (clear)
        {
            case Clear.Everything:
                catalog.Clear();
                break;
            case Clear.TheKey:
                catalog.Clear(key => key == "k");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(clear), clear, null);
        }
    }

    private Task<string> Get(string key) =>
        _catalog.GetAsync(key, cancellation: TestContext.Current.CancellationToken).AsTask();

    private Task<string> Reload(string key) =>
        _catalog.ReloadAsync(key, TestContext.Current.CancellationToken);

    private Task Preload(string key) =>
        _catalog.PreloadAsync(key, TestContext.Current.CancellationToken);

    /// <summary>
    /// Waits for the readers to join, or for one of them to end first: a reader that failed before it
    /// joined leaves the test failing with its failure rather than waiting for a join that cannot come.
    /// </summary>
    private static async Task WaitForJoins(Counter joins, int count, IEnumerable<Task> reads)
    {
        var all = Task.WhenAll(reads);
        var joined = joins.WaitAsync(count);
        var first = await Task.WhenAny(joined, all).OrHang("the joins");
        if (first == joined)
        {
            await joined.OrHang("the joins");
            return;
        }
        await all;
    }

    private async Task<string?> Find(string item)
    {
        return await _catalog.FindAsync(
            "k",
            item,
            (value, wanted) => value.Split(',').Contains(wanted, StringComparer.Ordinal) ? wanted : null,
            cancellation: TestContext.Current.CancellationToken);
    }

    private Catalog<string, string> NewCatalog(long size, FeedClock clock)
    {
        var catalog = new Catalog<string, string>(
            "test catalog",
            size,
            RefreshAge,
            (_, _, _) =>
            {
                _fetches.Increment();
                return _answer();
            },
            TimeSpan.FromSeconds(10),
            clock,
            () => _apiClosed);
        catalog.RunRefresh = AddRefresh;
        return catalog;
    }

    private void AddRefresh(Func<Task> refresh)
    {
        lock (_refreshLock)
            _queuedRefreshes.Add(refresh);
    }

    private int QueuedRefreshCount
    {
        get
        {
            lock (_refreshLock)
                return _queuedRefreshes.Count;
        }
    }

    private async Task RunRefreshes()
    {
        List<Func<Task>> queued;
        lock (_refreshLock)
        {
            queued = [.. _queuedRefreshes];
            _queuedRefreshes.Clear();
        }

        foreach (var refresh in queued)
            await refresh().OrHang("a queued refresh");
    }

    private Func<Task> TakeRefresh()
    {
        lock (_refreshLock)
        {
            var refresh = _queuedRefreshes[0];
            _queuedRefreshes.RemoveAt(0);
            return refresh;
        }
    }

    private async Task RunOneRefresh()
    {
        await TakeRefresh()().OrHang("a queued refresh");
    }
}
