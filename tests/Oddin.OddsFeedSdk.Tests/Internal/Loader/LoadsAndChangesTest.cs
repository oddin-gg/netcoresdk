using System.Collections.Concurrent;
using System.Globalization;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;
using static Oddin.OddsFeedSdk.Tests.Internal.Loader.LoaderTestSupport;

namespace Oddin.OddsFeedSdk.Tests.Internal.Loader;

/// <summary>A loader and a real entity cache together: what a change during a load writes and who reads it.</summary>
public class LoadsAndChangesTest
{
    private static readonly TimeSpan DeadlineBudget = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(200);
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly Field<string> Status = Field<string>.Shared("status");
    private static readonly Endpoint Summary = new("summary", [Status], [Status]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnInvalidatedLoadWritesNothingAndTheNextCallerStartsAFresh(bool oldFinishesFirst)
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var cache = NewCache(clock);
        var fetches = new Counter();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new ConcurrentDictionary<int, bool>();
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                var stamp = cache.Stamp(key, scope.Abandoned);
                var fetch = fetches.Increment();
                if (fetch == 1)
                {
                    firstStarted.TrySetResult();
                    await firstRelease.Task.WaitAsync(scope.Token); // a REST call would end if the change cancelled it
                    Assert.False(scope.Token.IsCancellationRequested);
                    writes[1] = cache.WriteAuthoritative(key, SummaryWrite("old"), stamp);
                    return "old";
                }
                secondStarted.TrySetResult();
                await secondRelease.Task;
                writes[2] = cache.WriteAuthoritative(key, SummaryWrite("new"), stamp);
                return "new";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(1).OrHang("the first join");
        await firstStarted.Task.OrHang("the first fetch started");

        cache.Invalidate("m1");
        loader.Forget(k => k == "m1");

        var second = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(2).OrHang("the second join");
        await secondStarted.Task.OrHang("the second fetch started");
        Assert.Equal(2, fetches.Value);

        if (oldFinishesFirst)
        {
            firstRelease.TrySetResult();
            Assert.Equal("old", await first.OrHang("the first caller"));
            Assert.Null(Cached(cache, "m1"));
            secondRelease.TrySetResult();
            Assert.Equal("new", await second.OrHang("the second caller"));
            Assert.Equal("new", Cached(cache, "m1"));
        }
        else
        {
            secondRelease.TrySetResult();
            Assert.Equal("new", await second.OrHang("the second caller"));
            Assert.Equal("new", Cached(cache, "m1"));
            firstRelease.TrySetResult();
            Assert.Equal("old", await first.OrHang("the first caller"));
            Assert.Equal("new", Cached(cache, "m1"));
        }

        Assert.False(writes[1]);
        Assert.True(writes[2]);
        Assert.Equal(0, loader.InFlight);
    }

    [Fact]
    public async Task ForgetLeavesTheFlightsOfOtherKeysAlone()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var cache = NewCache(clock);
        var fetches = new Counter();
        var m1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var m2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new ConcurrentDictionary<string, bool>();
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                var stamp = cache.Stamp(key, scope.Abandoned);
                fetches.Increment();
                if (key == "m1")
                    m1Started.TrySetResult();
                else
                    m2Started.TrySetResult();
                await release.Task;
                writes[key] = cache.WriteAuthoritative(key, SummaryWrite("value of " + key), stamp);
                return "value of " + key;
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var m1 = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        var m2 = Task.Run(() => loader.LoadAsync("m2", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(2).OrHang("both joins");
        await m1Started.Task.OrHang("the m1 fetch started");
        await m2Started.Task.OrHang("the m2 fetch started");

        loader.Forget(k => k == "m1");
        Assert.Equal(1, loader.InFlight);
        Assert.Equal("m2", Assert.Single(loader.Keys()));

        release.TrySetResult();
        Assert.Equal("value of m1", await m1.OrHang("the m1 caller"));
        Assert.Equal("value of m2", await m2.OrHang("the m2 caller"));
        Assert.False(writes["m1"]);
        Assert.True(writes["m2"]);
        Assert.Null(Cached(cache, "m1"));
        Assert.Equal("value of m2", Cached(cache, "m2"));
        Assert.Equal(2, fetches.Value);
        Assert.Equal(0, loader.InFlight);
    }

    [Fact]
    public async Task ClearWithForgetAllEndsAll()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var cache = NewCache(clock);
        var fetches = new Counter();
        var m1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var m2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var m1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var m2Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new ConcurrentDictionary<int, bool>();
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                var stamp = cache.Stamp(key, scope.Abandoned);
                var fetch = fetches.Increment();
                if (fetch <= 2)
                {
                    if (key == "m1")
                    {
                        m1Started.TrySetResult();
                        await m1Release.Task.WaitAsync(scope.Token);
                        writes[fetch] = cache.WriteAuthoritative(key, SummaryWrite("old m1"), stamp);
                        return "old m1";
                    }
                    m2Started.TrySetResult();
                    await m2Release.Task.WaitAsync(scope.Token);
                    writes[fetch] = cache.WriteAuthoritative(key, SummaryWrite("old m2"), stamp);
                    return "old m2";
                }
                writes[fetch] = cache.WriteAuthoritative(key, SummaryWrite("fresh"), stamp);
                return "fresh";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var m1 = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        var m2 = Task.Run(() => loader.LoadAsync("m2", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(2).OrHang("both joins");
        await m1Started.Task.OrHang("the m1 fetch started");
        await m2Started.Task.OrHang("the m2 fetch started");

        cache.Clear();
        loader.Forget(_ => true);
        Assert.Equal(0, loader.InFlight);
        Assert.Empty(loader.Keys());

        m1Release.TrySetResult();
        m2Release.TrySetResult();
        Assert.Equal("old m1", await m1.OrHang("the m1 caller"));
        Assert.Equal("old m2", await m2.OrHang("the m2 caller"));
        Assert.False(writes[1]);
        Assert.False(writes[2]);
        Assert.Null(Cached(cache, "m1"));
        Assert.Null(Cached(cache, "m2"));

        Assert.Equal("fresh", await loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken).OrHang("a fresh fetch"));
        Assert.Equal(3, fetches.Value);
        Assert.True(writes[3]);
        Assert.Equal("fresh", Cached(cache, "m1"));
    }

    [Fact]
    public async Task AForgottenFetchWhoseEntryWasNotInvalidatedWritesNothingEither()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var cache = NewCache(clock);
        var fetches = new Counter();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new ConcurrentDictionary<int, bool>();
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                var stamp = cache.Stamp(key, scope.Abandoned);
                var fetch = fetches.Increment();
                if (fetch == 1)
                {
                    firstStarted.TrySetResult();
                    await firstRelease.Task;
                    writes[1] = cache.WriteAuthoritative(key, SummaryWrite("value 1"), stamp);
                    return "value 1";
                }
                writes[fetch] = cache.WriteAuthoritative(key, SummaryWrite("value 2"), stamp);
                return "value 2";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(1).OrHang("the first join");
        await firstStarted.Task.OrHang("the first fetch started");

        loader.Forget(k => k == "m1");

        firstRelease.TrySetResult();
        Assert.Equal("value 1", await first.OrHang("the first caller"));
        Assert.False(writes[1]); // the abandoned flag alone refuses the write
        Assert.Null(Cached(cache, "m1"));

        Assert.Equal("value 2", await loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken).OrHang("the next fetch"));
        Assert.Equal(2, fetches.Value);
        Assert.True(writes[2]);
        Assert.Equal("value 2", Cached(cache, "m1"));
    }

    [Fact]
    public async Task AFailedLoadLeavesTheCacheAsItWasAndEveryCallerGetsTheFailure()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var cache = NewCache(clock);
        cache.WriteAuthoritative("m1", SummaryWrite("kept"), cache.Stamp("m1"));
        var fetches = new Counter();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thrown = new CommunicationException("the fetch failed");
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                var fetch = fetches.Increment();
                if (fetch == 1)
                {
                    started.TrySetResult();
                    await release.Task;
                    throw thrown;
                }
                var stamp = cache.Stamp(key, scope.Abandoned);
                cache.WriteAuthoritative(key, SummaryWrite("fresh"), stamp);
                return "fresh";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(1).OrHang("the first join");
        var second = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(2).OrHang("the second join");
        await started.Task.OrHang("the fetch started");

        release.TrySetResult();
        var firstFailure = await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the first caller"));
        var secondFailure = await Assert.ThrowsAsync<CommunicationException>(() => second.OrHang("the second caller"));
        Assert.Same(thrown, firstFailure);
        Assert.Same(thrown, secondFailure);
        Assert.Equal("kept", Cached(cache, "m1"));

        Assert.Equal("fresh", await loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken).OrHang("the next fetch"));
        Assert.Equal(2, fetches.Value);
        Assert.Equal("fresh", Cached(cache, "m1"));
    }

    [Fact]
    public async Task TwoCallersAtOnceMakeOneFetchAndOneWrite()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var cache = NewCache(clock);
        var fetches = new Counter();
        var writes = new Counter();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                var stamp = cache.Stamp(key, scope.Abandoned);
                fetches.Increment();
                started.TrySetResult();
                await release.Task;
                Assert.True(cache.WriteAuthoritative(key, SummaryWrite("shared"), stamp));
                writes.Increment();
                return "shared";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        var second = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(2).OrHang("both joins");
        await started.Task.OrHang("the fetch started");
        release.TrySetResult();
        Assert.Equal("shared", await first.OrHang("the first caller"));
        Assert.Equal("shared", await second.OrHang("the second caller"));
        Assert.Equal(1, fetches.Value);
        Assert.Equal(1, writes.Value);
        Assert.Equal("shared", Cached(cache, "m1"));
    }

    [Fact]
    public async Task ANestedLoadHoldsNoLockAndItsInvalidatedParentWritesNothing()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var cache = NewCache(clock);
        var parentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nestedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatesChecked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nestedRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentWrote = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nestedWrote = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Loader<string, string> parent = null!;
        Loader<string, string> nested = null!;

        nested = new Loader<string, string>(
            "competitor",
            async (key, scope) =>
            {
                var stamp = cache.Stamp(key, scope.Abandoned);
                nestedStarted.TrySetResult();
                // inside the nested fetch neither the cache's gate nor either loader's gate is held
                var checker = new Thread(() =>
                {
                    var cacheEntered = cache.Gate.TryEnter();
                    if (cacheEntered)
                        cache.Gate.Exit();
                    var parentEntered = parent.Gate.TryEnter();
                    if (parentEntered)
                        parent.Gate.Exit();
                    var nestedEntered = nested.Gate.TryEnter();
                    if (nestedEntered)
                        nested.Gate.Exit();
                    gatesChecked.TrySetResult(cacheEntered && parentEntered && nestedEntered);
                })
                { IsBackground = true };
                checker.Start();
                checker.Join();
                await nestedRelease.Task;
                nestedWrote.TrySetResult(cache.WriteAuthoritative(key, SummaryWrite("nested"), stamp));
                return "nested";
            },
            DeadlineBudget,
            Margin,
            clock);
        parent = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                var stamp = cache.Stamp(key, scope.Abandoned);
                parentStarted.TrySetResult();
                var child = await nested.LoadAsync("c1", scope.Deadline, cancellation: TestContext.Current.CancellationToken);
                parentWrote.TrySetResult(cache.WriteAuthoritative(key, SummaryWrite("parent of " + child), stamp));
                return "parent of " + child;
            },
            DeadlineBudget,
            Margin,
            clock);
        var parentJoins = CountJoins(parent);
        var nestedJoins = CountJoins(nested);
        var caller = Task.Run(() => parent.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await parentJoins.WaitAsync(1).OrHang("the parent join");
        await parentStarted.Task.OrHang("the parent fetch started");
        await nestedJoins.WaitAsync(1).OrHang("the nested join");
        await nestedStarted.Task.OrHang("the nested fetch started");
        Assert.True(await gatesChecked.Task.OrHang("the nested fetch's gate check"));

        cache.Invalidate("m1");
        parent.Forget(k => k == "m1");
        nestedRelease.TrySetResult();
        Assert.Equal("parent of nested", await caller.OrHang("the parent caller"));
        Assert.False(await parentWrote.Task.OrHang("the parent's write"));
        Assert.True(await nestedWrote.Task.OrHang("the nested write"));
        Assert.Null(Cached(cache, "m1"));
        Assert.Equal("nested", Cached(cache, "c1"));
        Assert.Equal(0, parent.InFlight);
        Assert.Equal(0, nested.InFlight);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFeedMessageDuringALoadKeepsItsValueAndAForgottenLoadWritesNone(bool message)
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var live = new LiveState<string>(10, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, bool>(
            "match",
            async (key, scope) =>
            {
                started.TrySetResult();
                await release.Task;
                return live.RestWriteIfQuiet(key, LiveWrite.Of().Put(Status, "not started"), scope.Abandoned);
            },
            DeadlineBudget,
            Margin,
            clock);
        var caller = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await started.Task.OrHang("the fetch started");

        if (message)
            Assert.True(live.FeedWriteIfNewer("m1", 2, 1_000, 10, clock.MonoMillis(), LiveWrite.Of().Put(Status, "live")));
        else
            loader.Forget(k => k == "m1");
        release.TrySetResult();

        Assert.False(await caller.OrHang("the caller")); // the summary wrote nothing
        Assert.Equal(message ? "live" : null, live.Get("m1")?.Get(Status));
    }

    private static EntityCache<string> NewCache(FeedClock clock) =>
        new("match", 100, TimeSpan.FromHours(1), DeadlineBudget + Margin, clock);

    private static Write SummaryWrite(string value) => Write.From(Summary, En).Put(Status, value);

    private static string? Cached(EntityCache<string> cache, string key) => cache.Get(key)?.Get(Status, null);
}
