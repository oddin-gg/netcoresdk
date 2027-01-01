using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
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

/// <summary>Single-flight, the deadlines of waiters, and loads that wait for each other.</summary>
public class LoaderTest
{
    private static readonly TimeSpan DeadlineBudget = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(200);
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");

    [Fact]
    public async Task ConcurrentMissesShareOneFetch()
    {
        var clock = NewClock();
        var fetches = new Counter();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, _) =>
            {
                fetches.Increment();
                await release.Task;
                return "value of " + key;
            },
            TimeSpan.FromSeconds(5),
            Margin,
            clock);
        var joins = CountJoins(loader);

        var callers = new List<Task<string>>();
        for (var i = 0; i < 20; i++)
            callers.Add(Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken)));
        await joins.WaitAsync(20).OrHang("20 joins");
        release.TrySetResult();
        foreach (var caller in callers)
            Assert.Equal("value of m1", await caller.OrHang("a caller"));
        Assert.Equal(1, fetches.Value);
        Assert.Equal(0, loader.InFlight);

        Assert.Equal("value of m1", await loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(2, fetches.Value); // a later miss fetches afresh
    }

    [Fact]
    public async Task ACallerWhoseNeedAFetchMetSinceItLookedStartsNone()
    {
        var fetches = new Counter();
        var written = new ConcurrentDictionary<string, string>();
        var loader = Writing(fetches, written, NewClock());
        var joins = CountJoins(loader);

        Assert.Equal("value of m1", await loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(
            "value of m1",
            await loader.LoadAsync("m1", null, HeldIn(written, "m1"), TestContext.Current.CancellationToken));
        Assert.Equal(1, fetches.Value); // the answer is what the first fetch wrote
        Assert.Equal(1, joins.Value); // the second caller neither joined nor started a flight
        Assert.Equal(0, loader.InFlight);
    }

    [Fact]
    public async Task ACallerWhoseNeedIsStillOpenStartsItsOwnFetch()
    {
        var fetches = new Counter();
        var loader = Writing(fetches, new ConcurrentDictionary<string, string>(), NewClock());

        Assert.Equal("value of m1", await loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        // a fetch that wrote nothing, or an invalidation since, leaves the cache as the caller needs it
        Assert.Equal("value of m1", await loader.LoadAsync("m1", null, Nothing<string>(), TestContext.Current.CancellationToken));
        Assert.Equal(2, fetches.Value);
    }

    [Fact]
    public async Task AFetchUnderWayIsJoinedWithoutLookingAgain()
    {
        var fetches = new Counter();
        var written = new ConcurrentDictionary<string, string>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, _) =>
            {
                fetches.Increment();
                await release.Task;
                written[key] = "value of " + key;
                return "value of " + key;
            },
            TimeSpan.FromSeconds(5),
            Margin,
            NewClock());
        var joins = CountJoins(loader);
        var asked = new Counter();

        var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        try
        {
            await joins.WaitAsync(1).OrHang("the first join");
            var second = Task.Run(() => loader.LoadAsync("m1", null, ([MaybeNullWhen(false)] out string value) =>
            {
                asked.Increment();
                value = "a value of its own";
                return true;
            }, TestContext.Current.CancellationToken));
            await joins.WaitAsync(2).OrHang("the second join");
            release.TrySetResult();
            Assert.Equal("value of m1", await second.OrHang("the second caller")); // the fetch's, not its own
            Assert.Equal("value of m1", await first.OrHang("the first caller"));
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(0, asked.Value); // a fetch under way has written nothing yet
        Assert.Equal(1, fetches.Value);
        Assert.Equal(["m1"], written.Keys);
    }

    [Fact]
    public async Task TheCallersNeedIsLookedAtAgainInTheStepThatFindsNoFetchToJoin()
    {
        var fetches = new Counter();
        var written = new ConcurrentDictionary<string, string>();
        var loader = Writing(fetches, written, NewClock());
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateHeld = false;
        Task<string>? first = null;
        Task<string>? second = null;
        Exception? firstFailure = null;
        Exception? secondFailure = null;

        // the first caller found nothing written, and the answer it gives is that one however long it is held
#pragma warning disable VSTHRD002 // The test blocks the caller inside held to hold the loader's gate.
        var firstThread = new Thread(() =>
        {
            try
            {
                first = loader.LoadAsync("m1", null, ([MaybeNullWhen(false)] out string value) =>
                {
                    var seen = written.TryGetValue("m1", out var found) ? found : null;
                    gateHeld = loader.Gate.IsHeldByCurrentThread;
                    looked.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                    value = seen!;
                    return seen is not null;
                }, TestContext.Current.CancellationToken);
            }
            catch (Exception exception)
            {
                firstFailure = exception;
            }
        })
        { IsBackground = true };
#pragma warning restore VSTHRD002
        firstThread.Start();
        try
        {
            await looked.Task.OrHang("the first caller's look");
            var secondThread = new Thread(() =>
            {
                try
                {
                    secondStarted.TrySetResult();
                    // late to the flight, if the first caller's fetch has ended by the time it is let in: it looks too
                    second = loader.LoadAsync("m1", null, HeldIn(written, "m1"), TestContext.Current.CancellationToken);
                }
                catch (Exception exception)
                {
                    secondFailure = exception;
                }
            })
            { IsBackground = true };
            secondThread.Start();
            await secondStarted.Task.OrHang("the second caller to start");
            // the loader decides the key's flight in one step: a second caller either waits for it, or -
            // were the first caller still deciding outside it - fetches and writes before the first caller is let go
            release.TrySetResult();
            firstThread.Join();
            secondThread.Join();
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Null(firstFailure);
        Assert.Null(secondFailure);
        Assert.True(gateHeld);
        Assert.Equal("value of m1", await first!.OrHang("the first caller"));
        Assert.Equal("value of m1", await second!.OrHang("the second caller"));
        Assert.Equal(1, fetches.Value); // the second caller joined the flight the first started, or took what it wrote
    }

    [Fact]
    public async Task WaitersThatRunOutOfTimeFailAndStartNoFetchOfTheirOwn()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var fetches = new Counter();
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, _) =>
            {
                fetches.Increment();
                await never.Task;
                return "late";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        try
        {
            var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
            await joins.WaitAsync(1).OrHang("the first join");
            var second = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
            await joins.WaitAsync(2).OrHang("the second join");
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            time.AdvanceMono(DeadlineBudget + Margin + TimeSpan.FromMilliseconds(1));
            var firstFailure = await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the first caller"));
            Assert.Equal("match m1 not loaded within 700 ms of its fetch starting", firstFailure.Message);
            var secondFailure = await Assert.ThrowsAsync<CommunicationException>(() => second.OrHang("the second caller"));
            Assert.NotNull(secondFailure);
            Assert.Equal(1, fetches.Value); // the second caller joined the first fetch
        }
        finally
        {
            never.TrySetResult();
        }
    }

    [Fact]
    public async Task AFetchThatOverranEveryWaiterIsLetGo()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var fetches = new Counter();
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, _) =>
            {
                if (fetches.Increment() == 1)
                {
                    firstStarted.TrySetResult();
                    await never.Task;
                }
                return "value";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        try
        {
            var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
            await joins.WaitAsync(1).OrHang("the first join");
            await firstStarted.Task.OrHang("the first fetch started");
            time.AdvanceMono(DeadlineBudget + Margin + TimeSpan.FromMilliseconds(1));
            await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the first caller"));
            Assert.Equal("value", await loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken).OrHang("a fresh fetch, not the one still stuck"));
            Assert.Equal(2, fetches.Value);
        }
        finally
        {
            never.TrySetResult();
        }
    }

    [Fact]
    public async Task ManyWaitersThatRunOutOfTimeTogetherLeaveTheFetchToTheNextMiss()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var fetches = new Counter();
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, _) =>
            {
                if (fetches.Increment() == 1)
                {
                    firstStarted.TrySetResult();
                    await never.Task;
                    firstDone.TrySetResult();
                }
                return "value";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        try
        {
            var waiters = new List<Task<string>>();
            for (var i = 0; i < 20; i++)
                waiters.Add(Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken)));
            await joins.WaitAsync(20).OrHang("20 joins");
            await firstStarted.Task.OrHang("the first fetch started");
            time.AdvanceMono(DeadlineBudget + Margin + TimeSpan.FromMilliseconds(1));
            foreach (var waiter in waiters)
                await Assert.ThrowsAsync<CommunicationException>(() => waiter.OrHang("a waiter"));
            Assert.Equal(1, loader.InFlight); // left until a miss replaces it
            Assert.Equal("value", await loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken).OrHang("a fresh fetch"));
            Assert.Equal(2, fetches.Value);
            never.TrySetResult();
            await firstDone.Task.OrHang("the old fetch to end");
        }
        finally
        {
            never.TrySetResult();
        }
    }

    [Fact]
    public async Task AFlightLeftPastItsDeadlineIsAbandonedAndReplacedByTheNextMiss()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var fetches = new Counter();
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<bool>? firstAbandoned = null;
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                if (fetches.Increment() == 1)
                {
                    firstAbandoned = scope.Abandoned;
                    firstStarted.TrySetResult();
                    await never.Task;
                    return "late";
                }
                return "fresh";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var caller = Task.Run(() => loader.LoadAsync("m1", cancellation: cancellation.Token));
            await joins.WaitAsync(1).OrHang("the join");
            await firstStarted.Task.OrHang("the first fetch started");
            await cancellation.CancelAsync();
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => caller.OrHang("the cancelled caller"));
            Assert.Equal(cancellation.Token, failure.CancellationToken);
            Assert.Equal(1, loader.InFlight); // left without running out of time

            time.AdvanceMono(DeadlineBudget + Margin + TimeSpan.FromMilliseconds(1));
            Assert.Equal("fresh", await loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken).OrHang("a fresh fetch, not the expired one"));
            Assert.Equal(2, fetches.Value);
            Assert.NotNull(firstAbandoned);
            Assert.True(firstAbandoned!()); // the expired fetch was abandoned
        }
        finally
        {
            never.TrySetResult();
        }
    }

    [Fact]
    public async Task ACallerThatJoinsLateSharesTheFlightsDeadline()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // three seconds in all, the late caller two seconds in: wide enough for a loaded runner
        var loader = new Loader<string, string>(
            "match",
            async (key, _) =>
            {
                await never.Task;
                return "late";
            },
            TimeSpan.FromMilliseconds(2_500),
            TimeSpan.FromMilliseconds(500),
            clock);
        var joins = CountJoins(loader);
        var failedAt = new ConcurrentDictionary<string, long>();
        try
        {
            var first = Task.Run(() => FailsAt(loader, "first", failedAt, clock), TestContext.Current.CancellationToken);
            await joins.WaitAsync(1).OrHang("the first join");
            time.AdvanceMono(TimeSpan.FromSeconds(2));
            var late = Task.Run(() => FailsAt(loader, "late", failedAt, clock), TestContext.Current.CancellationToken);
            await joins.WaitAsync(2).OrHang("the late join");
            Assert.False(first.IsCompleted);
            Assert.False(late.IsCompleted);
            time.AdvanceMono(TimeSpan.FromSeconds(1) + TimeSpan.FromMilliseconds(1));
            await first.OrHang("the first caller");
            await late.OrHang("the late caller");
            // with a deadline of its own the late caller would fail some 2 s after the first
            Assert.True(
                Math.Abs(failedAt["late"] - failedAt["first"]) < 1_000_000_000L,
                "both at the flight's one deadline");
        }
        finally
        {
            never.TrySetResult();
        }
    }

    [Fact]
    public async Task TheFetchIsGivenItsFlightsOneDeadlineForEveryCallItMakes()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var given = new ConcurrentQueue<Deadline>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                given.Enqueue(scope.Deadline);
                await release.Task;
                return "value";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var before = clock.MonoNanos();
        var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(1).OrHang("the first join");
        var after = clock.MonoNanos();
        var second = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(2).OrHang("the second join");
        release.TrySetResult();
        Assert.Equal("value", await first.OrHang("the first caller"));
        Assert.Equal("value", await second.OrHang("the second caller"));

        var deadline = Assert.Single(given); // one fetch, one deadline
        Assert.Equal(DeadlineBudget, deadline.Budget);
        Assert.InRange(
            deadline.EndNanos,
            before + (DeadlineBudget.Ticks * 100L),
            after + (DeadlineBudget.Ticks * 100L)); // the HTTP client timeout from when the flight started, without the callers' margin
    }

    [Fact]
    public async Task AFetchPastItsCallersTimeIsAbandonedThoughNothingReplacedIt()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandonedAtTheEnd = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                var before = scope.Abandoned();
                started.TrySetResult();
                await release.Task;
                abandonedAtTheEnd.TrySetResult(!before && scope.Abandoned());
                return "late";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        try
        {
            var caller = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
            await joins.WaitAsync(1).OrHang("the join");
            await started.Task.OrHang("the fetch started");
            time.AdvanceMono(DeadlineBudget + Margin + TimeSpan.FromMilliseconds(1));
            await Assert.ThrowsAsync<CommunicationException>(() => caller.OrHang("the caller"));
            Assert.False(abandonedAtTheEnd.Task.IsCompleted);
            release.TrySetResult();
            // not before its time, and abandoned after it with no newer miss
            Assert.True(await abandonedAtTheEnd.Task.OrHang("the fetch end"));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ALoadInsideAFetchWaitsNoLongerThanThatFetchsDeadline()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var competitorDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var competitors = new Loader<string, string>(
            "competitor",
            async (key, _) =>
            {
                await never.Task;
                competitorDone.TrySetResult();
                return "late";
            },
            TimeSpan.FromSeconds(10),
            Margin,
            clock);
        var matches = new Loader<string, string>(
            "match",
            (key, scope) => competitors.LoadAsync("c1", scope.Deadline, cancellation: TestContext.Current.CancellationToken),
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(competitors);
        try
        {
            var caller = Task.Run(() => matches.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
            await joins.WaitAsync(1).OrHang("the competitor join");
            // the match fetch's deadline, not the competitor's ten seconds
            time.AdvanceMono(DeadlineBudget + TimeSpan.FromMilliseconds(1));
            var failure = await Assert.ThrowsAsync<CommunicationException>(() => caller.OrHang("the match caller"));
            Assert.Equal("competitor c1 not loaded within its caller's deadline", failure.Message);
        }
        finally
        {
            never.TrySetResult();
        }
        await competitorDone.Task.OrHang("the competitor fetch to end");
    }

    [Fact]
    public async Task AFailedFetchFailsEveryWaiterAndTheNextMissStartsAfresh()
    {
        var fetches = new Counter();
        var thrown = new CommunicationException("Failed to get data: 503");
        var loader = new Loader<string, string>(
            "match",
            (key, _) =>
            {
                if (fetches.Increment() == 1)
                    throw thrown;
                return Task.FromResult("value");
            },
            DeadlineBudget,
            Margin,
            NewClock());
        var failure = await Assert.ThrowsAsync<CommunicationException>(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        Assert.Same(thrown, failure);
        Assert.Contains("503", failure.Message, StringComparison.Ordinal);
        Assert.Equal("value", await loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnErrorFromAFetchReachesTheCallerAsItWas()
    {
        var thrown = new FetchError("the binding did not load");
        var loader = new Loader<string, string>(
            "match",
            (key, _) => throw thrown,
            DeadlineBudget,
            Margin,
            NewClock());
        var failure = await Assert.ThrowsAsync<FetchError>(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        Assert.Equal("the binding did not load", failure.Message);
        Assert.Same(thrown, failure);
    }

    [Fact]
    public async Task AFetchThatOverranAndFinishesLateLeavesTheNewerFetchAlone()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var fetches = new Counter();
        var lateEnded = false;
        // completed without RunContinuationsAsynchronously: releasing it runs the late fetch and its
        // cleanup on this thread before TrySetResult returns
        var firstGoes = new TaskCompletionSource();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondGoes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, _) =>
            {
                if (fetches.Increment() == 1)
                {
                    firstStarted.TrySetResult();
                    await firstGoes.Task;
                    lateEnded = true;
                    return "late";
                }
                secondStarted.TrySetResult();
                await secondGoes.Task;
                return "newer";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(1).OrHang("the first join");
        await firstStarted.Task.OrHang("the first fetch started");
        time.AdvanceMono(DeadlineBudget + Margin + TimeSpan.FromMilliseconds(1));
        await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the first caller"));
        var waiting = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(2).OrHang("the second join");
        await secondStarted.Task.OrHang("the second fetch started");
        Assert.Equal(2, fetches.Value);

        firstGoes.TrySetResult();
        Assert.True(lateEnded); // on this thread, and its cleanup with it
        Assert.Equal(1, loader.InFlight); // the late fetch left the newer one in place
        var joining = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(3).OrHang("the third join");
        Assert.Equal(2, fetches.Value); // the third caller joined the newer fetch

        secondGoes.TrySetResult();
        Assert.Equal("newer", await waiting.OrHang("the waiting caller"));
        Assert.Equal("newer", await joining.OrHang("the joining caller"));
    }

    [Fact]
    public async Task AFetchThatOverranDoesNotWriteOverTheNewerFetchsResult()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var status = Field<string>.Shared("status");
        var summary = new Endpoint("summary", [status], [status]);
        var cache = new EntityCache<string>("match", 100, TimeSpan.FromHours(1), DeadlineBudget + Margin, clock);
        var fetches = new Counter();
        var firstGoes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstWrote = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                var stamp = cache.Stamp(key, scope.Abandoned);
                if (fetches.Increment() == 1)
                {
                    firstStarted.TrySetResult();
                    await firstGoes.Task;
                    firstWrote.TrySetResult(cache.WriteAuthoritative(
                        key, Write.From(summary, En).Put(status, "not started"), stamp));
                    return "late";
                }
                cache.WriteAuthoritative(key, Write.From(summary, En).Put(status, "live"), stamp);
                return "newer";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(1).OrHang("the first join");
        await firstStarted.Task.OrHang("the first fetch started");
        time.AdvanceMono(DeadlineBudget + Margin + TimeSpan.FromMilliseconds(1));
        await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the first caller"));
        Assert.Equal("newer", await loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken).OrHang("the newer fetch"));
        firstGoes.TrySetResult();
        Assert.False(await firstWrote.Task.OrHang("the late fetch's write")); // the abandoned fetch's write
        var entry = cache.Get("m1");
        Assert.NotNull(entry);
        Assert.Equal("live", entry.Get(status, null));
    }

    [Fact]
    public async Task AFetchThatFinishesAtOnceIsNotLeftBehind()
    {
        // the fetch can finish before the caller looks at it; it must still leave the map
        var loader = new Loader<int, int>(
            "match",
            (key, _) => Task.FromResult(key * 2),
            DeadlineBudget,
            Margin,
            NewClock());
        for (var i = 0; i < 1_000; i++)
            Assert.Equal((i % 7) * 2, await loader.LoadAsync(i % 7, cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(0, loader.InFlight);
    }

    /// <summary>
    /// Two loads that wait for each other - a match for its competitor, the competitor for the match -
    /// each started by its own caller at the same moment. Neither can finish; both end at their
    /// deadline instead of hanging, and afterwards the keys load again.
    /// </summary>
    [Fact]
    public Task LoadsThatWaitForEachOtherEndAtTheirDeadlineInsteadOfHanging() => LoadsThatWaitForEachOtherEnd(false);

    [Fact]
    public Task LoadsThatWaitForEachOtherEndAtTheDeadlineTheyWereGiven() => LoadsThatWaitForEachOtherEnd(true);

    private static async Task LoadsThatWaitForEachOtherEnd(bool innerLoadsKnowTheDeadline)
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var bothFetching = new Counter();
        var cycle = 1;
        Loader<string, string> matches = null!;
        Loader<string, string> competitors = null!;
        matches = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                if (Volatile.Read(ref cycle) == 1)
                {
                    bothFetching.Increment();
                    await bothFetching.WaitAsync(2);
                    return "match with " + await competitors.LoadAsync("c1", innerLoadsKnowTheDeadline ? scope.Deadline : null, cancellation: TestContext.Current.CancellationToken);
                }
                return "match";
            },
            DeadlineBudget,
            Margin,
            clock);
        competitors = new Loader<string, string>(
            "competitor",
            async (key, scope) =>
            {
                if (Volatile.Read(ref cycle) == 1)
                {
                    bothFetching.Increment();
                    await bothFetching.WaitAsync(2);
                    return "competitor of " + await matches.LoadAsync("m1", innerLoadsKnowTheDeadline ? scope.Deadline : null, cancellation: TestContext.Current.CancellationToken);
                }
                return "competitor";
            },
            DeadlineBudget,
            Margin,
            clock);
        var matchJoins = CountJoins(matches);
        var competitorJoins = CountJoins(competitors);

        var match = Task.Run(() => matches.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        var competitor = Task.Run(() => competitors.LoadAsync("c1", cancellation: TestContext.Current.CancellationToken));
        // the two callers, and the two fetches that wait for each other
        await matchJoins.WaitAsync(2).OrHang("the match joins");
        await competitorJoins.WaitAsync(2).OrHang("the competitor joins");
        // bounded by the deadlines, not a hang: by the margin too where the inner loads were given none
        time.AdvanceMono(DeadlineBudget + (innerLoadsKnowTheDeadline ? TimeSpan.Zero : Margin) + TimeSpan.FromMilliseconds(1));
        await Assert.ThrowsAsync<CommunicationException>(() => match.OrHang("the match caller"));
        await Assert.ThrowsAsync<CommunicationException>(() => competitor.OrHang("the competitor caller"));
        Volatile.Write(ref cycle, 0);
        Assert.Equal("match", await matches.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        Assert.Equal("competitor", await competitors.LoadAsync("c1", cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(0, matches.InFlight);
        Assert.Equal(0, competitors.InFlight);
    }

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public async Task AFetchsDeadlineAndItsAbandonmentAreNotMovedByAStepOfTheWallClock(long minutes)
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var fetch = new HeldFetch(clock);
        var caller = Task.Run(() => fetch.Loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        try
        {
            await fetch.Started.Task.OrHang("the fetch started");
            time.StepWall(TimeSpan.FromMinutes(minutes));
            Assert.Equal(TimeSpan.FromSeconds(5), fetch.Deadline!.Remaining);
            Assert.False(fetch.Deadline.Passed);
            Assert.False(fetch.Abandoned!());
        }
        finally
        {
            fetch.Release.TrySetResult();
        }
        Assert.Equal("value of m1", await caller.OrHang("the caller"));
    }

    [Theory]
    [InlineData(30L)]
    [InlineData(0L)]
    [InlineData(-30L)]
    public async Task AFetchsDeadlinePassesAndItIsAbandonedWithTheMonotonicClockWhateverTheWallClockSays(long minutes)
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var fetch = new HeldFetch(clock);
        var caller = Task.Run(() => fetch.Loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        try
        {
            await fetch.Started.Task.OrHang("the fetch started");
            time.AdvanceMono(TimeSpan.FromSeconds(5));
            time.StepWall(TimeSpan.FromMinutes(minutes));
            Assert.True(fetch.Deadline!.Passed);
            Assert.Equal(TimeSpan.Zero, fetch.Deadline.Remaining);
            Assert.False(fetch.Abandoned!()); // callers wait a margin more
            time.AdvanceMono(Margin + TimeSpan.FromMilliseconds(1));
            Assert.True(fetch.Abandoned!());
        }
        finally
        {
            fetch.Release.TrySetResult();
        }
        await Settled(caller);
    }

    [Fact]
    public async Task ACallersDeadlineOnAnotherClockIsKeptByWhatIsLeftOfIt()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var fetch = new HeldFetch(clock);
        // a deadline another clock counts, with a reading hours away from this loader's
        var elsewhereTime = new HarnessClock(split: true);
        var elsewhere = FeedClock.Of(elsewhereTime);
        elsewhereTime.AdvanceMono(TimeSpan.FromHours(5));
        var within = Deadline.In(TimeSpan.FromMilliseconds(100), elsewhere.MonoNanos);
        var joins = CountJoins(fetch.Loader);
        var first = Task.Run(() => fetch.Loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        try
        {
            await fetch.Started.Task.OrHang("the fetch started");
            var bounded = Task.Run(() => fetch.Loader.LoadAsync("m1", within, cancellation: TestContext.Current.CancellationToken));
            await joins.WaitAsync(2).OrHang("the bounded join");
            time.AdvanceMono(TimeSpan.FromMilliseconds(101));
            var failure = await Assert.ThrowsAsync<CommunicationException>(() => bounded.OrHang("the bounded caller"));
            // a hundred milliseconds left, not the flight's five seconds
            Assert.Contains("its caller's deadline", failure.Message, StringComparison.Ordinal);
        }
        finally
        {
            fetch.Release.TrySetResult();
        }
        await Settled(first);
    }

    [Fact]
    public async Task ACallerJoinsTheRunningFetchUntilItsTimeIsOutOnTheMonotonicClock()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var fetch = new HeldFetch(clock);
        var joins = CountJoins(fetch.Loader);
        var first = Task.Run(() => fetch.Loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        try
        {
            await fetch.Started.Task.OrHang("the fetch started");
            time.StepWall(TimeSpan.FromMinutes(30));
            var second = Task.Run(() => fetch.Loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
            await joins.WaitAsync(2).OrHang("the second join");
            // a step of the wall clock does not end the flight: the caller joined it
            Assert.False(fetch.Abandoned!());
            Assert.Equal(1, fetch.Fetches.Value);

            time.AdvanceMono(TimeSpan.FromSeconds(5) + Margin + TimeSpan.FromMilliseconds(1));
            time.StepWall(TimeSpan.FromMinutes(-30));
            var third = Task.Run(() => fetch.Loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
            await fetch.Fetches.WaitAsync(2).OrHang("the second fetch");
            Assert.True(fetch.Abandoned!()); // past its callers' time, it is abandoned and replaced
            fetch.Release.TrySetResult();
            await Settled(first);
            await Settled(second);
            Assert.Equal("value of m1", await third.OrHang("the third caller"));
        }
        finally
        {
            fetch.Release.TrySetResult();
        }
    }

    private static FeedClock NewClock() => FeedClock.Of(new HarnessClock(split: true));

    /// <summary>A loader whose fetch writes what it returns to <c>written</c>, as a cache's loader does before it leaves.</summary>
    private static Loader<string, string> Writing(
        Counter fetches,
        ConcurrentDictionary<string, string> written,
        FeedClock clock)
    {
        return new Loader<string, string>(
            "match",
            (key, _) =>
            {
                fetches.Increment();
                written[key] = "value of " + key;
                return Task.FromResult("value of " + key);
            },
            TimeSpan.FromSeconds(5),
            Margin,
            clock);
    }

    private static Held<TValue> Nothing<TValue>() => static ([MaybeNullWhen(false)] out TValue value) =>
    {
        value = default!;
        return false;
    };

    private static Held<string> HeldIn(ConcurrentDictionary<string, string> written, string key)
    {
        return ([MaybeNullWhen(false)] out string value) =>
        {
            if (written.TryGetValue(key, out var found))
            {
                value = found;
                return true;
            }
            value = null!;
            return false;
        };
    }

    /// <summary>Loads, expecting the load to fail, and records when it failed.</summary>
    private static async Task FailsAt(
        Loader<string, string> loader,
        string caller,
        ConcurrentDictionary<string, long> failedAt,
        FeedClock clock)
    {
        await Assert.ThrowsAsync<CommunicationException>(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        failedAt[caller] = clock.MonoNanos();
    }

    /// <summary>
    /// Waits for a caller to be done: it got the value, or ran out of time. A caller that has not yet
    /// worked out how long it waits when the clock is moved past its time fails at once, which a test
    /// moving the clock cannot tell from one that failed a moment later.
    /// </summary>
    private static async Task Settled(Task<string> caller)
    {
        try
        {
            Assert.Equal("value of m1", await caller.OrHang("the caller"));
        }
        catch (CommunicationException)
        {
        }
    }

    private sealed class FetchError : Exception
    {
        internal FetchError(string message)
            : base(message)
        {
        }
    }

    /// <summary>A fetch that waits to be released, and says what it was given.</summary>
    private sealed class HeldFetch
    {
        private volatile Deadline? _deadline;
        private volatile Func<bool>? _abandoned;

        internal HeldFetch(FeedClock clock)
        {
            Loader = new Loader<string, string>(
                "match",
                async (key, scope) =>
                {
                    if (Fetches.Increment() == 1)
                    {
                        _deadline = scope.Deadline;
                        _abandoned = scope.Abandoned;
                        Started.TrySetResult();
                    }
                    await Release.Task;
                    return "value of " + key;
                },
                TimeSpan.FromSeconds(5),
                Margin,
                clock);
        }

        internal Loader<string, string> Loader { get; }

        internal Counter Fetches { get; } = new();

        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Deadline? Deadline => _deadline;

        internal Func<bool>? Abandoned => _abandoned;
    }
}
