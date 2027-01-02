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
}
