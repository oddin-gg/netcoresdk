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

public partial class CatalogTest
{
    [Fact]
    public async Task ARefreshThatComesLateToAFetchThatWroteSinceStartsNoOther()
    {
        await Get("k");
        _answer = () => Task.FromResult("v2");
        _time.Advance(RefreshAge + Tick);
        // the read found v1 stale; a reload writes v2 before the refresh it started runs
        _catalog.InsideStaleRead = async () => await Reload("k");
        Assert.Equal("v1", await Get("k"));
        _catalog.InsideStaleRead = null;
        await RunRefreshes();
        Assert.Equal(2, _fetches.Value); // the first, and the reload; the refresh found v2 held
        Assert.Equal("v2", await Get("k"));
    }

    [Fact]
    public async Task ARefreshAfterAClearStartsItsOwnFetch()
    {
        await Get("k");
        _answer = () => Task.FromResult("v2");
        _time.Advance(RefreshAge + Tick);
        _catalog.InsideStaleRead = async () =>
        {
            await Reload("k");
            _catalog.Clear();
        };
        Assert.Equal("v1", await Get("k"));
        _catalog.InsideStaleRead = null;
        await RunRefreshes();
        Assert.Equal(3, _fetches.Value); // the first, the reload, and the refresh: nothing is held
    }

    [Theory]
    [InlineData((int)Clear.Everything)]
    [InlineData((int)Clear.TheKey)]
    public async Task AReadAfterAClearDoesNotJoinAFetchFromBeforeIt(int clear)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async () =>
        {
            started.TrySetResult();
            await release.Task;
            return "before the clear";
        };
        var before = Task.Run(() => Get("k"));
        await WaitFor(started.Task, before, "the fetch started");
        ClearOf((Clear)clear, _catalog);
        _answer = () => Task.FromResult("after the clear");
        Assert.Equal(
            "after the clear",
            await Task.Run(() => Get("k")).OrHang("the read after the clear")); // its own fetch, while the old one still runs
        release.TrySetResult();
        Assert.Equal("before the clear", await before.OrHang("the read before the clear"));
        Assert.Equal("after the clear", _catalog.Peek("k"));
    }

    [Fact]
    public async Task DuringAnOutageAMissingItemDoesNotWaitEachTimeTheBackoffEnds()
    {
        _answer = () => Task.FromResult("a,b");
        await Get("k");
        _answer = () => throw new CommunicationException("down");
        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        Assert.Null(await Find("c")); // the first read pays, the API looked well
        Assert.Equal(2, _fetches.Value);
        for (var cycle = 0; cycle < 5; cycle++)
        {
            _time.Advance(Catalog<string, string>.LongestBackoff + Tick);
            Assert.Null(await Find("c"));
            Assert.Null(await Find("d"));
            Assert.Equal(2 + cycle, _fetches.Value); // no read waited, cycle {cycle}
            Assert.Equal(1, QueuedRefreshCount); // one refresh in the background
            await RunRefreshes();
        }

        _answer = () => Task.FromResult("a,b,c");
        _time.Advance(Catalog<string, string>.LongestBackoff + Tick);
        Assert.Null(await Find("c"));
        await RunRefreshes();
        Assert.Equal("c", await Find("c")); // back, found by a later read
        Assert.Equal(0L, _catalog.Health().Failing);
    }

    [Fact]
    public async Task ARefreshAMissingItemAskedForWaitsItsTurnAndIsMade()
    {
        for (var i = 0; i < 8; i++)
            await Get("k" + i);
        _time.Advance(RefreshAge + Tick);
        _answer = () => Task.FromResult("a,b");
        await Get("k"); // a young value: only the missing item asks for its refresh
        _answer = () => throw new CommunicationException("down");
        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        Assert.Null(await Find("c")); // fails: from now on a missing item is asked for in the background
        _time.Advance(Catalog<string, string>.LongestBackoff + Tick);
        for (var i = 0; i < 8; i++)
            await Get("k" + i); // every slot is taken
        _answer = () => Task.FromResult("a,b,c");
        Assert.Null(await Find("c"));
        Assert.Equal(8, QueuedRefreshCount); // it waits
        await RunRefreshes();
        Assert.Equal("c", await Find("c"));
        Assert.Equal(19, _fetches.Value); // nine cold reads, the failed search and nine refreshes
    }

    [Fact]
    public async Task AMissingItemIsFoundInWhatAFetchWroteSinceTheReadLooked()
    {
        _answer = () => Task.FromResult("a,b");
        Assert.Null(await Find("c")); // missed while the value is young
        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        _answer = () => Task.FromResult("a,b,c");
        _catalog.InsideMiss = async () =>
        {
            _catalog.InsideMiss = null;
            await Reload("k");
        };
        Assert.Equal("c", await Find("c"));
        Assert.Equal(2, _fetches.Value); // the reload's fetch, no other
    }

    [Fact]
    public async Task AnOlderFetchThatEndsAfterANewerOneWritesNothingAndRecordsNoFailure()
    {
        Task? refreshed = null;
        _catalog.RunRefresh = refresh => refreshed = Task.Run(refresh);
        await Get("k");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async () =>
        {
            started.TrySetResult();
            await release.Task;
            throw new CommunicationException("down");
        };
        _time.Advance(RefreshAge + Tick);
        await Get("k");
        await started.Task.OrHang("the refresh started");
        _answer = () => Task.FromResult("new");
        Assert.Equal("new", await Reload("k"));
        release.TrySetResult();
        await refreshed!.OrHang("the refresh ended");
        Assert.Equal("new", _catalog.Peek("k"));
        Assert.Equal(0L, _catalog.Health().Failing); // the newer fetch did well
    }

    [Fact]
    public async Task AnOlderFetchThatSucceedsAfterANewerOneDoesNotReplaceItsValueOrClearItsFailure()
    {
        Task? refreshed = null;
        _catalog.RunRefresh = refresh => refreshed = Task.Run(refresh);
        await Get("k");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async () =>
        {
            started.TrySetResult();
            await release.Task;
            return "old";
        };
        _time.Advance(RefreshAge + Tick);
        await Get("k");
        await started.Task.OrHang("the refresh started");
        _answer = () => Task.FromResult("new");
        Assert.Equal("new", await Reload("k"));
        _answer = () => throw new CommunicationException("down");
        Assert.Equal("down", (await Assert.ThrowsAsync<CommunicationException>(() => Reload("k"))).Message);
        release.TrySetResult();
        await refreshed!.OrHang("the refresh ended");
        Assert.Equal("new", _catalog.Peek("k")); // the newer fetch wins
        Assert.Equal(1L, _catalog.Health().Failing); // the newest fetch failed
    }

    [Fact]
    public async Task AClearOfOneKeyLeavesTheFetchOfAnotherToWriteItsValue()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async () =>
        {
            started.TrySetResult();
            await release.Task;
            return "b1";
        };
        var read = Task.Run(() => Get("b"));
        await WaitFor(started.Task, read, "the fetch started");
        _catalog.Clear(key => key == "a");
        release.TrySetResult();
        Assert.Equal("b1", await read.OrHang("the read"));
        Assert.Equal("b1", _catalog.Peek("b")); // written
    }

    [Fact]
    public async Task AClearOfOneKeyLeavesTheFetchOfAnotherToRecordItsFailure()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var down = new CommunicationException("down");
        _answer = async () =>
        {
            started.TrySetResult();
            await release.Task;
            throw down;
        };
        var read = Task.Run(() => Get("b"));
        await WaitFor(started.Task, read, "the fetch started");
        _catalog.Clear(key => key == "a");
        release.TrySetResult();
        Assert.Same(down, await Assert.ThrowsAsync<CommunicationException>(() => read.OrHang("the read")));
        var refused = await Assert.ThrowsAsync<CommunicationException>(() => Get("b"));
        Assert.Contains("not fetched again before", refused.Message, StringComparison.Ordinal); // backing off, no other fetch
        Assert.Same(down, refused.InnerException);
        Assert.Equal(1, _fetches.Value);
    }

    [Fact]
    public async Task AClearOfAKeyBeingFetchedForTheFirstTimeStopsThatFetchFromWriting()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async () =>
        {
            started.TrySetResult();
            await release.Task;
            return "before the clear";
        };
        var read = Task.Run(() => Get("k"));
        await WaitFor(started.Task, read, "the fetch started");
        _catalog.Clear(key => key == "k");
        release.TrySetResult();
        Assert.Equal("before the clear", await read.OrHang("the read"));
        Assert.Null(_catalog.Peek("k")); // nothing was held, yet the clear found the fetch
    }

    [Fact]
    public async Task AStaleValueNobodyReadsForTheRefreshAgeIsNotReportedStale()
    {
        await Get("k");
        _answer = () => throw new CommunicationException("down");
        _time.Advance(RefreshAge + Tick);
        await Get("k");
        await RunRefreshes();
        _time.Advance(RefreshAge);
        Assert.Equal(RefreshAge, _catalog.Health().StaleFor); // read a refresh age ago
        _time.Advance(Tick);
        Assert.Equal(TimeSpan.Zero, _catalog.Health().StaleFor); // no longer served
        await Get("k");
        Assert.Equal(RefreshAge + Tick, _catalog.Health().StaleFor); // served again
    }

    [Fact]
    public async Task AnOlderFetchThatFailsAfterANewerOneFailedLeavesTheNewerFailure()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var older = new CommunicationException("older down");
        var newer = new CommunicationException("newer down");
        _answer = async () =>
        {
            started.TrySetResult();
            await release.Task;
            throw older;
        };
        var read = Task.Run(() => Get("k"));
        await WaitFor(started.Task, read, "the fetch started");
        _answer = () => throw newer;
        Assert.Same(newer, await Assert.ThrowsAsync<CommunicationException>(() => Reload("k")));
        release.TrySetResult();
        Assert.Same(older, await Assert.ThrowsAsync<CommunicationException>(() => read.OrHang("the read")));
        var refused = await Assert.ThrowsAsync<CommunicationException>(() => Get("k"));
        Assert.Contains("1 fetches in a row failed", refused.Message, StringComparison.Ordinal);
        Assert.Same(newer, refused.InnerException);
    }

    [Fact]
    public async Task AClearDropsWhatIsHeldAndAFetchUnderWayWritesNothing()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async () =>
        {
            started.TrySetResult();
            await release.Task;
            return "before the clear";
        };
        var read = Task.Run(() => Get("k"));
        await WaitFor(started.Task, read, "the fetch started");
        _catalog.Clear();
        release.TrySetResult();
        Assert.Equal("before the clear", await read.OrHang("the read")); // its reader has it
        Assert.Null(_catalog.Peek("k")); // but it was not written

        _answer = () => Task.FromResult("after the clear");
        Assert.Equal("after the clear", await Get("k"));
        _catalog.Clear(key => key == "other");
        Assert.Equal("after the clear", _catalog.Peek("k")); // a clear of another key
        _catalog.Clear(key => key == "k");
        Assert.Null(_catalog.Peek("k"));
    }

    [Fact]
    public async Task AValueReplacedWhileAReadMarksItStaleIsNotReportedStale()
    {
        await Get("k");
        _answer = () => Task.FromResult("v2");
        _time.Advance(RefreshAge + Tick);
        _catalog.InsideStaleRead = async () => await Reload("k");
        Assert.Equal("v1", await Get("k"));
        _catalog.InsideStaleRead = null;
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(TimeSpan.Zero, _catalog.Health().StaleFor); // v2 is fresh
        Assert.Equal("v2", await Get("k"));
    }

    [Fact]
    public async Task AValueClearedWhileAReadMarksItStaleIsNotReportedStale()
    {
        await Get("k");
        _time.Advance(RefreshAge + Tick);
        _catalog.InsideStaleRead = () =>
        {
            _catalog.Clear();
            return Task.CompletedTask;
        };
        Assert.Equal("v1", await Get("k"));
        _catalog.InsideStaleRead = null;
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(TimeSpan.Zero, _catalog.Health().StaleFor); // nothing is held
    }

    [Fact]
    public async Task AClearEndsTheBackoffOfTheKeysItClears()
    {
        _answer = () => throw new CommunicationException("down");
        Assert.Equal("down", (await Assert.ThrowsAsync<CommunicationException>(() => Get("k"))).Message);
        Assert.Equal("down", (await Assert.ThrowsAsync<CommunicationException>(() => Get("other"))).Message);
        _catalog.Clear(key => key == "k");
        Assert.Equal(1L, _catalog.Health().Failing);
        _answer = () => Task.FromResult("v1");
        Assert.Equal("v1", await Get("k")); // fetched at once
        var refused = await Assert.ThrowsAsync<CommunicationException>(() => Get("other"));
        Assert.Contains("not fetched again before", refused.Message, StringComparison.Ordinal); // still backing off
        Assert.Equal(3, _fetches.Value);
    }

    [Theory]
    [InlineData((int)Clear.Everything)]
    [InlineData((int)Clear.TheKey)]
    public async Task AFetchFromBeforeAClearThatFailsAfterItBacksNothingOff(int clear)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var down = new CommunicationException("down");
        _answer = async () =>
        {
            started.TrySetResult();
            await release.Task;
            throw down;
        };
        var read = Task.Run(() => Get("k"));
        await WaitFor(started.Task, read, "the fetch started");
        ClearOf((Clear)clear, _catalog);
        release.TrySetResult();
        Assert.Same(down, await Assert.ThrowsAsync<CommunicationException>(() => read.OrHang("the read")));
        Assert.Equal(0L, _catalog.Health().Failing);
        _answer = () => Task.FromResult("v1");
        Assert.Equal("v1", await Get("k")); // fetched at once
    }

    [Theory]
    [InlineData((int)Clear.Everything)]
    [InlineData((int)Clear.TheKey)]
    public async Task AClearOfAKeyWhoseFetchWaitsToRunStopsItFromWritingAndFromBeingJoined(int clear)
    {
        var holds = new ConcurrentQueue<TaskCompletionSource>();
        var queued = new Counter();
        _catalog.BeforeFetch = _ =>
        {
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            holds.Enqueue(hold);
            queued.Increment();
            return hold.Task;
        };
        _answer = () => Task.FromResult("fetch " + _fetches.Value);
        var before = Task.Run(() => Get("k"));
        var first = await NextHold(holds, queued, 1, before);

        ClearOf((Clear)clear, _catalog);
        var after = Task.Run(() => Get("k"));
        var second = await NextHold(holds, queued, 2, after);
        second.TrySetResult();
        Assert.Equal("fetch 1", await after.OrHang("the read after the clear"));
        // it runs after the newer one, so it would win were it allowed to write
        first.TrySetResult();
        Assert.Equal("fetch 2", await before.OrHang("the read before the clear")); // its reader has it
        Assert.Equal("fetch 1", _catalog.Peek("k"));
    }

    [Fact]
    public async Task TheSizeBoundDropsTheValuesOverItAndCountsThem()
    {
        _catalog = NewCatalog(3, _clock);
        for (var i = 0; i < 10; i++)
            await Get("k" + i);
        Assert.Equal(3, _catalog.PeekAll().Count);
        Assert.Equal(7L, _catalog.Health().EvictedForRoom);
    }

    [Theory]
    [InlineData(120L)]
    [InlineData(-120L)]
    public async Task AStepOfTheWallClockMakesNoValueStale(long minutes)
    {
        var split = new HarnessClock(split: true);
        _catalog = NewCatalog(10, FeedClock.Of(split));
        await Get("k");

        split.StepWall(TimeSpan.FromMinutes(minutes));
        Assert.Equal("v1", await Get("k"));
        Assert.Equal(0, QueuedRefreshCount); // not stale by the monotonic clock
        Assert.Equal(0L, _catalog.Health().ServedStale);
    }

    [Theory]
    [InlineData(180L)]
    [InlineData(0L)]
    [InlineData(-180L)]
    public async Task AValueIsStaleAndServedStaleForAsLongAsTheMonotonicClockSaysWhateverTheWallClockSays(long minutes)
    {
        var split = new HarnessClock(split: true);
        _catalog = NewCatalog(10, FeedClock.Of(split));
        await Get("k");
        split.AdvanceMono(RefreshAge + Tick);
        split.StepWall(TimeSpan.FromMinutes(minutes));

        Assert.Equal("v1", await Get("k"));
        Assert.Equal(1, QueuedRefreshCount); // stale: a refresh starts
        split.AdvanceMono(TimeSpan.FromSeconds(5));
        split.StepWall(TimeSpan.FromMinutes(-minutes));
        Assert.Equal(1L, _catalog.Health().ServedStale);
        Assert.Equal(TimeSpan.FromSeconds(5), _catalog.Health().StaleFor); // how long the health counts it stale, which a step of the wall clock does not change
    }

    [Fact]
    public async Task ABackoffAndItsEndAreCountedOnTheMonotonicClock()
    {
        var split = new HarnessClock(split: true);
        _catalog = NewCatalog(10, FeedClock.Of(split));
        _answer = () => throw new CommunicationException("down");
        var failedAt = split.GetUtcNow();
        var failedAtText = failedAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var retryAtText = failedAt.Add(Catalog<string, string>.FirstBackoff)
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        await Assert.ThrowsAsync<CommunicationException>(() => Get("k"));

        split.StepWall(TimeSpan.FromHours(1));
        var refused = await Assert.ThrowsAsync<CommunicationException>(() => Get("k"));
        Assert.Contains(
            "not fetched again before " + retryAtText + ", 1 fetches in a row failed, the last at " + failedAtText,
            refused.Message,
            StringComparison.Ordinal); // a step forward of the wall clock does not end the backoff
        Assert.Equal(1, _fetches.Value);

        split.AdvanceMono(Catalog<string, string>.FirstBackoff + Tick);
        split.StepWall(TimeSpan.FromHours(-1));
        Assert.Equal("down", (await Assert.ThrowsAsync<CommunicationException>(() => Get("k"))).Message); // a step back does not hold the next fetch back
        Assert.Equal(2, _fetches.Value);
    }

    [Fact]
    public async Task AnItemMissingFromAValueRefreshesItOnlyOnceTheMissIntervalHasPassedByTheMonotonicClock()
    {
        var split = new HarnessClock(split: true);
        _catalog = NewCatalog(10, FeedClock.Of(split));
        Assert.Null(await Find("b")); // not in the first value
        Assert.Equal(1, _fetches.Value);

        _answer = () => Task.FromResult("v2,b");
        split.StepWall(Catalog<string, string>.MissInterval + TimeSpan.FromMinutes(30));
        Assert.Null(await Find("b")); // the value is as young as it was
        Assert.Equal(1, _fetches.Value);

        split.AdvanceMono(Catalog<string, string>.MissInterval + Tick);
        split.StepWall(TimeSpan.FromHours(-2));
        Assert.Equal("b", await Find("b")); // a minute old by the monotonic clock: new upstream
        Assert.Equal(2, _fetches.Value);
    }

    /// <summary>
    /// Waits for <paramref name="signal"/> while <paramref name="reader"/> runs; a reader that ends
    /// first fails the test with its failure rather than waiting for a signal that cannot come.
    /// </summary>
    private static async Task WaitFor(Task signal, Task reader, string what)
    {
        var first = await Task.WhenAny(signal, reader).OrHang(what);
        if (first == reader)
        {
            await reader;
            Assert.Fail("the reader ended before " + what);
        }

        await signal.OrHang(what);
    }

    /// <summary>
    /// Waits for the <paramref name="count"/>th fetch to be held by <c>BeforeFetch</c>, or for the
    /// reader to end first with its failure.
    /// </summary>
    private static async Task<TaskCompletionSource> NextHold(
        ConcurrentQueue<TaskCompletionSource> holds,
        Counter queued,
        int count,
        Task reader)
    {
        var ready = queued.WaitAsync(count);
        var first = await Task.WhenAny(ready, reader).OrHang("the next held fetch");
        if (first == reader)
        {
            await reader;
            Assert.Fail("the reader ended before the fetch was held");
        }

        await ready.OrHang("the next held fetch");
        if (!holds.TryDequeue(out var hold))
            throw new InvalidOperationException("no fetch was held");
        return hold;
    }
}
