using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Loader;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Catalog;

/// <summary>
/// Behaviour Java has no need of: a reader's own cancellation, the client's close, a parent's passed
/// deadline, a failed background refresh, an old fetch overtaken by a clear, the bound on refreshes,
/// a fetch ended by its deadline, another failure than a communication one, and a fresh held value
/// served without a wait.
/// </summary>
public class CatalogAsyncTest
{
    private static readonly TimeSpan RefreshAge = TimeSpan.FromHours(1);
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);

    private readonly HarnessClock _time = new(split: false);
    private readonly FeedClock _clock;
    private readonly List<Func<Task>> _queuedRefreshes = [];
    private readonly Lock _refreshLock = new();
    private readonly Counter _fetches = new();
    private Func<LoadScope, Task<string>> _answer = _ => Task.FromResult("v1");
    private volatile bool _apiClosed;
    private Catalog<string, string> _catalog;

    public CatalogAsyncTest()
    {
        _clock = FeedClock.Following(_time);
        _catalog = NewCatalog(10, _clock);
    }

    [Fact]
    public async Task ACancelledReaderGetsOperationCanceledExceptionAndTheFetchGoesOnAndIsHeld()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async _ =>
        {
            started.TrySetResult();
            await release.Task;
            return "v1";
        };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var read = Task.Run(() => _catalog.GetAsync("k", cancellation: cancellation.Token).AsTask());
        await WaitFor(started.Task, read, "the fetch started");
        await cancellation.CancelAsync();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => read.OrHang("the cancelled reader"));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        release.TrySetResult();
        Assert.Equal("v1", await Get("k")); // the fetch went on
        Assert.Equal(1, _fetches.Value);
        Assert.Equal("v1", _catalog.Peek("k")); // and its value is held
    }

    [Fact]
    public async Task ACancelledFindWithAValueHeldGetsOperationCanceledExceptionNotNull()
    {
        _answer = _ => Task.FromResult("a,b");
        await Get("k");
        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async _ =>
        {
            started.TrySetResult();
            await release.Task;
            return "a,b,c";
        };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var read = Task.Run(() => _catalog.FindAsync(
            "k",
            "c",
            (value, wanted) => value.Split(',').Contains(wanted, StringComparer.Ordinal) ? wanted : null,
            cancellation: cancellation.Token).AsTask());
        await WaitFor(started.Task, read, "the fetch started");
        await cancellation.CancelAsync();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => read.OrHang("the cancelled find"));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        release.TrySetResult();
        Assert.Equal("c", await Find("c")); // the fetch went on and its value is held
        Assert.Equal(2, _fetches.Value);
    }

    [Fact]
    public async Task AfterTheClientIsClosedAColdReadThrowsTheFetchesObjectDisposedExceptionAndNothingIsCounted()
    {
        var disposed = new ObjectDisposedException("api");
        _apiClosed = true;
        _answer = _ => throw disposed;
        Assert.Same(disposed, await Assert.ThrowsAsync<ObjectDisposedException>(() => Get("k")));
        Assert.Equal(1, _fetches.Value);
        Assert.Equal(0L, _catalog.Health().FailedFetches);
        Assert.Equal(0L, _catalog.Health().Failing);
        Assert.Null(_catalog.Peek("k"));
    }

    [Fact]
    public async Task AfterTheClientIsClosedAFindThatHasToFetchAgainThrowsTheFetchesObjectDisposedException()
    {
        _answer = _ => Task.FromResult("a,b");
        await Get("k");
        var disposed = new ObjectDisposedException("api");
        _apiClosed = true;
        _answer = _ => throw disposed;

        Assert.Equal("a,b", await Get("k")); // a held value is still served
        Assert.Equal(1, _fetches.Value);

        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        Assert.Same(disposed, await Assert.ThrowsAsync<ObjectDisposedException>(() => Find("c")));
        Assert.Equal(2, _fetches.Value);
        Assert.Equal(0L, _catalog.Health().FailedFetches);
        Assert.Equal(0L, _catalog.Health().Failing);
    }

    [Fact]
    public async Task AKeyBackingOffWhenTheClientClosedAsksTheFetchAgainAndGivesItsObjectDisposedException()
    {
        var down = new CommunicationException("down");
        _answer = _ => throw down;
        Assert.Same(down, await Assert.ThrowsAsync<CommunicationException>(() => Get("k")));
        Assert.Equal(1L, _catalog.Health().FailedFetches);
        Assert.Equal(1L, _catalog.Health().Failing);

        var disposed = new ObjectDisposedException("api");
        _apiClosed = true;
        _answer = _ => throw disposed;
        Assert.Same(disposed, await Assert.ThrowsAsync<ObjectDisposedException>(() => Get("k")));
        Assert.Equal(2, _fetches.Value); // asked again, not refused by the backoff
        Assert.Equal(1L, _catalog.Health().FailedFetches); // the closed fetch is not counted
    }

    [Fact]
    public async Task AColdReadWhoseParentsDeadlineHasPassedFailsWithCommunicationExceptionAndStartsNoFetch()
    {
        var deadline = Deadline.In(TimeSpan.FromSeconds(1), _clock.MonoNanos);
        _time.Advance(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<CommunicationException>(
            () => _catalog.GetAsync("k", within: deadline, cancellation: TestContext.Current.CancellationToken).AsTask());
        Assert.Equal(0, _fetches.Value);
        Assert.Null(_catalog.Peek("k"));
    }

    [Fact]
    public async Task ABackgroundRefreshThatFailsLeavesNoUnobservedExceptionAndItsMarkIsGone()
    {
        await Get("k");
        _answer = _ => throw new CommunicationException("down");
        _time.Advance(RefreshAge + Tick);
        Assert.Equal("v1", await Get("k"));
        Assert.Equal(1, QueuedRefreshCount);
        await RunRefreshes(); // the refresh task ends normally, not faulted
        Assert.Equal(1L, _catalog.Health().FailedFetches);

        Assert.Equal("v1", await Get("k")); // backing off: no refresh
        Assert.Equal(0, QueuedRefreshCount);
        _time.Advance(Catalog<string, string>.FirstBackoff + Tick);
        Assert.Equal("v1", await Get("k"));
        Assert.Equal(1, QueuedRefreshCount); // the mark is gone: another refresh starts
        await RunRefreshes();
        Assert.Equal(3, _fetches.Value);
    }

    [Fact]
    public async Task AnOldFetchOvertakenByAClearWhoseOwnFetchFailedWritesNothingAndLeavesTheLaterFailure()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async _ =>
        {
            started.TrySetResult();
            await release.Task;
            return "old";
        };
        var old = Task.Run(() => Get("k"));
        await WaitFor(started.Task, old, "the old fetch started");
        _catalog.Clear(key => key == "k");
        var newer = new CommunicationException("newer down");
        _answer = _ => throw newer;
        Assert.Same(newer, await Assert.ThrowsAsync<CommunicationException>(() => Get("k")));
        release.TrySetResult();
        Assert.Equal("old", await old.OrHang("the old read")); // its reader has it
        Assert.Null(_catalog.Peek("k")); // the old fetch wrote nothing
        var refused = await Assert.ThrowsAsync<CommunicationException>(() => Get("k"));
        Assert.Contains("1 fetches in a row failed", refused.Message, StringComparison.Ordinal);
        Assert.Same(newer, refused.InnerException); // the later failure stands
        Assert.Equal(2, _fetches.Value);
    }

    [Theory]
    [InlineData(Clear.Everything)]
    [InlineData(Clear.TheKey)]
    public async Task AReaderAfterAClearNeverGetsTheRefusalOfABackoffFromBeforeIt(Clear clear)
    {
        var down = new CommunicationException("down");
        _answer = _ => throw down;
        Assert.Same(down, await Assert.ThrowsAsync<CommunicationException>(() => Get("k")));
        var refused = await Assert.ThrowsAsync<CommunicationException>(() => Get("k"));
        Assert.Contains("not fetched again before", refused.Message, StringComparison.Ordinal); // backing off before the clear
        ClearOf(clear, _catalog);
        _answer = _ => Task.FromResult("v1");
        Assert.Equal("v1", await Get("k")); // not the refusal from before the clear
        Assert.Equal(2, _fetches.Value);
        Assert.Equal(0L, _catalog.Health().Failing);
    }

    [Fact]
    public async Task AStaleValueReadAfterTheClientWasClosedIsServedAndStartsNoRefresh()
    {
        await Get("k");
        _apiClosed = true;
        _time.Advance(RefreshAge + Tick);
        Assert.Equal("v1", await Get("k"));
        Assert.Equal(0, QueuedRefreshCount);
        Assert.Equal(1, _fetches.Value);
    }

    [Fact]
    public async Task WhileEightRefreshesRunAStaleReadOfANinthKeyWaitsAndIsRefreshedByTheOneThatEnds()
    {
        for (var i = 0; i < 9; i++)
            await Get("k" + i);
        _answer = _ => Task.FromResult("v2");
        _time.Advance(RefreshAge + Tick);
        for (var i = 0; i < 8; i++)
        {
            Assert.Equal("v1", await Get("k" + i));
            Assert.Equal(i + 1, QueuedRefreshCount);
        }

        Assert.Equal("v1", await Get("k8")); // served, and waits its turn
        Assert.Equal(8, QueuedRefreshCount); // no ninth refresh while eight run

        await RunOneRefresh(); // one ends and refreshes the ninth
        Assert.Equal("v2", await Get("k8")); // refreshed by the one that ended
        Assert.Equal(7, QueuedRefreshCount);
        Assert.Equal(11, _fetches.Value); // the nine cold reads and the two refreshes that ran
    }

    [Theory]
    [InlineData("control")]
    [InlineData("long")]
    [InlineData("ordinary")]
    public async Task ADeadlineMessageThatALaterBackoffCarriesQuotesAndCutsItsKey(string kind)
    {
        string key = kind switch
        {
            "control" => "k\n1",
            "long" => new string('k', 150),
            _ => "k",
        };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async scope =>
        {
            started.TrySetResult();
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (scope.Token.Register(() => cancelled.TrySetResult()))
                await cancelled.Task;
            scope.Token.ThrowIfCancellationRequested();
            return "never";
        };
        var read = Task.Run(() => Get(key));
        await WaitFor(started.Task, read, "the fetch started");
        _time.Advance(TimeSpan.FromSeconds(10)); // the fetch's deadline
        await Assert.ThrowsAsync<CommunicationException>(() => read.OrHang("the read"));

        var refused = await Assert.ThrowsAsync<CommunicationException>(() => Get(key));
        string quoted = Quoted.Short(key);
        Assert.StartsWith(
            "test catalog " + quoted + ": not fetched again before ",
            refused.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain(refused.Message, c => char.IsControl(c));
        var cause = Assert.IsType<CommunicationException>(refused.InnerException);
        Assert.Equal(
            "test catalog " + quoted + " not loaded within 11000 ms of its fetch starting",
            cause.Message);
        Assert.IsType<TimeoutException>(cause.InnerException);
        Assert.Equal(1, _fetches.Value);
    }

    [Fact]
    public async Task AKeyWithNoTextIsShownAsEmptyInTheBackoff()
    {
        var time = new SilentClock();
        var clock = FeedClock.Of(time);
        var catalog = new Catalog<NullTextKey, string>(
            "test catalog",
            10,
            RefreshAge,
            (_, _, _) => throw new CommunicationException("down"),
            TimeSpan.FromSeconds(10),
            clock,
            () => false);
        var key = new NullTextKey();
        await Assert.ThrowsAsync<CommunicationException>(
            () => catalog.GetAsync(key, cancellation: TestContext.Current.CancellationToken).AsTask());
        var refused = await Assert.ThrowsAsync<CommunicationException>(
            () => catalog.GetAsync(key, cancellation: TestContext.Current.CancellationToken).AsTask());
        Assert.StartsWith("test catalog : not fetched again before ", refused.Message, StringComparison.Ordinal);
    }

    private sealed class NullTextKey
    {
        public override string? ToString() => null;
    }

    [Fact]
    public async Task AFindOfAMissingItemWithAPassedDeadlineReturnsNullAndStartsNoFetch()
    {
        _answer = _ => Task.FromResult("a,b");
        await Get("k");
        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        var deadline = Deadline.In(TimeSpan.FromSeconds(1), _clock.MonoNanos);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Null(await _catalog.FindAsync(
            "k",
            "c",
            (value, wanted) => value.Split(',').Contains(wanted, StringComparer.Ordinal) ? wanted : null,
            within: deadline,
            cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(1, _fetches.Value);
    }

    [Fact]
    public async Task AClearOfOneKeyIsOneStepWithTheLoadersForget()
    {
        _answer = _ => Task.FromResult("v1");
        await Get("k");
        LoadScope? scope = null;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async s =>
        {
            scope = s;
            started.TrySetResult();
            await release.Task;
            return "old";
        };
        var reload = Task.Run(() => _catalog.ReloadAsync("k", TestContext.Current.CancellationToken));
        await WaitFor(started.Task, reload, "the reload started");
        var abandoned = new List<bool>();
        _catalog.Clear(key =>
        {
            Assert.True(_catalog.LoaderGate.IsHeldByCurrentThread); // so no fetch starts in between
            abandoned.Add(scope!.Abandoned());
            return key == "k";
        });
        // asked under the loader's gate before the abandon, then under the catalog's lock after it
        bool[] expected = [false, true];
        Assert.Equal(expected, abandoned);
        Assert.True(scope!.Abandoned());
        release.TrySetResult();
        Assert.Equal("old", await reload.OrHang("the reload"));
        Assert.Null(_catalog.Peek("k")); // the old fetch wrote nothing
    }

    [Fact]
    public async Task AFetchThatEndsWithOperationCanceledExceptionAtItsDeadlineBacksItsKeyOff()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = async scope =>
        {
            started.TrySetResult();
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (scope.Token.Register(() => cancelled.TrySetResult()))
                await cancelled.Task;
            scope.Token.ThrowIfCancellationRequested();
            return "never";
        };
        var read = Task.Run(() => Get("k"));
        await WaitFor(started.Task, read, "the fetch started");
        _time.Advance(TimeSpan.FromSeconds(10)); // the fetch's deadline
        await Assert.ThrowsAsync<CommunicationException>(() => read.OrHang("the read"));
        Assert.Equal(1L, _catalog.Health().FailedFetches);

        var refused = await Assert.ThrowsAsync<CommunicationException>(() => Get("k"));
        Assert.Contains("not fetched again before", refused.Message, StringComparison.Ordinal);
        var cause = Assert.IsType<CommunicationException>(refused.InnerException);
        Assert.IsType<TimeoutException>(cause.InnerException);
        Assert.Equal(1, _fetches.Value);
    }

    [Fact]
    public async Task AFetchThatEndsWithACancellationAtItsDeadlineWithoutATimerBacksOffWithATimeout()
    {
        var time = new SilentClock();
        var clock = FeedClock.Of(time);
        var fetches = new Counter();
        var catalog = new Catalog<string, string>(
            "test catalog",
            10,
            RefreshAge,
            (_, _, scope) =>
            {
                fetches.Increment();
                time.Advance(TimeSpan.FromSeconds(10)); // exactly at the deadline
                throw new OperationCanceledException();
            },
            TimeSpan.FromSeconds(10),
            clock,
            () => false);
        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => catalog.GetAsync("k", cancellation: TestContext.Current.CancellationToken).AsTask());
        Assert.IsType<TimeoutException>(failure.InnerException);
        Assert.Equal(1, fetches.Value);

        var refused = await Assert.ThrowsAsync<CommunicationException>(
            () => catalog.GetAsync("k", cancellation: TestContext.Current.CancellationToken).AsTask());
        Assert.Contains("not fetched again before", refused.Message, StringComparison.Ordinal);
        var cause = Assert.IsType<CommunicationException>(refused.InnerException);
        Assert.IsType<TimeoutException>(cause.InnerException);
        Assert.Equal(1, fetches.Value);
    }

    [Fact]
    public async Task AFetchCancelledByATimerThatIsAheadOfTheClockBacksOffWithATimeout()
    {
        var time = new SilentClock();
        var clock = FeedClock.Of(time);
        var thrown = new OperationCanceledException("the fetch's own cancellation");
        var cancelled = false;
        var passed = true;
        var fetches = new Counter();
        var catalog = new Catalog<string, string>(
            "test catalog",
            10,
            RefreshAge,
            (_, _, scope) =>
            {
                fetches.Increment();
                // a system timer can fire slightly before the monotonic clock reaches the deadline;
                // the due time picks the fetch's timer, not the caller's wait (deadline plus margin)
                time.Fire(TimeSpan.FromSeconds(10));
                cancelled = scope.Token.IsCancellationRequested;
                passed = scope.Deadline.Passed;
                throw thrown;
            },
            TimeSpan.FromSeconds(10),
            clock,
            () => false);
        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => catalog.GetAsync("k", cancellation: TestContext.Current.CancellationToken).AsTask());
        var timeout = Assert.IsType<TimeoutException>(failure.InnerException);
        Assert.Same(thrown, timeout.InnerException);
        Assert.True(cancelled);
        Assert.False(passed);
        Assert.Equal(1, fetches.Value);

        var refused = await Assert.ThrowsAsync<CommunicationException>(
            () => catalog.GetAsync("k", cancellation: TestContext.Current.CancellationToken).AsTask());
        Assert.Contains("not fetched again before", refused.Message, StringComparison.Ordinal);
        var cause = Assert.IsType<CommunicationException>(refused.InnerException);
        var causeTimeout = Assert.IsType<TimeoutException>(cause.InnerException);
        Assert.Same(thrown, causeTimeout.InnerException);
        Assert.Equal(1, fetches.Value);
    }

    [Fact]
    public async Task AFetchThatEndsWithACancellationBeforeItsDeadlineKeepsItBare()
    {
        var time = new SilentClock();
        var clock = FeedClock.Of(time);
        var thrown = new OperationCanceledException("the fetch's own cancellation");
        var fetches = new Counter();
        var catalog = new Catalog<string, string>(
            "test catalog",
            10,
            RefreshAge,
            (_, _, scope) =>
            {
                fetches.Increment();
                time.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromTicks(1)); // one tick before the deadline
                throw thrown;
            },
            TimeSpan.FromSeconds(10),
            clock,
            () => false);
        var failure = await Assert.ThrowsAsync<OperationCanceledException>(
            () => catalog.GetAsync("k", cancellation: TestContext.Current.CancellationToken).AsTask());
        Assert.Same(thrown, failure);

        var refused = await Assert.ThrowsAsync<CommunicationException>(
            () => catalog.GetAsync("k", cancellation: TestContext.Current.CancellationToken).AsTask());
        Assert.Same(thrown, refused.InnerException);
        Assert.Equal(1, fetches.Value);
    }

    [Fact]
    public async Task AFindThatFetchesAndFailsWithAnotherExceptionGetsItAsItIs()
    {
        _answer = _ => Task.FromResult("a,b");
        await Get("k");
        _time.Advance(Catalog<string, string>.MissInterval + Tick);
        var failure = new InvalidOperationException("broken");
        _answer = _ => throw failure;
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => Find("c")));
        Assert.Equal(2, _fetches.Value);
    }

    [Fact]
    public async Task AFreshHeldValueIsGivenByAnAlreadyCompletedValueTask()
    {
        await Get("k");
        var read = _catalog.GetAsync("k", cancellation: TestContext.Current.CancellationToken);
        Assert.True(read.IsCompletedSuccessfully);
        Assert.Equal("v1", await read);
        Assert.Equal(1, _fetches.Value);
    }

    [Fact]
    public async Task AnItemMissingFromAValueIsRefetchedAtExactlyTheMissInterval()
    {
        _answer = _ => Task.FromResult("a,b");
        Assert.Null(await Find("c"));
        Assert.Equal(1, _fetches.Value);

        _answer = _ => Task.FromResult("a,b,c");
        _time.Advance(Catalog<string, string>.MissInterval);
        Assert.Equal("c", await Find("c"));
        Assert.Equal(2, _fetches.Value);
    }

    [Fact]
    public async Task ABackgroundRefreshStartsByItselfOnEachWayOfReading()
    {
        _catalog.RunRefresh = null;
        await Get("k");
        await Get("held");
        _time.Advance(RefreshAge + Tick);
        Assert.Equal("v1", await Get("k"));
        await _fetches.WaitAsync(3).OrHang("the refresh of the read");
        Assert.Equal("v1", _catalog.GetHeld("held"));
        await _fetches.WaitAsync(4).OrHang("the refresh of the look");
    }

    /// <summary>The two clears, of everything and of the one key <c>k</c>.</summary>
    public enum Clear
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

    private Task<string?> Find(string item) =>
        _catalog.FindAsync(
            "k",
            item,
            (value, wanted) => value.Split(',').Contains(wanted, StringComparer.Ordinal) ? wanted : null,
            cancellation: TestContext.Current.CancellationToken).AsTask();

    private Catalog<string, string> NewCatalog(long size, FeedClock clock)
    {
        var catalog = new Catalog<string, string>(
            "test catalog",
            size,
            RefreshAge,
            (_, _, scope) =>
            {
                _fetches.Increment();
                return _answer(scope);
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

    private async Task RunOneRefresh()
    {
        Func<Task> refresh;
        lock (_refreshLock)
        {
            refresh = _queuedRefreshes[0];
            _queuedRefreshes.RemoveAt(0);
        }

        await refresh().OrHang("a queued refresh");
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
}
