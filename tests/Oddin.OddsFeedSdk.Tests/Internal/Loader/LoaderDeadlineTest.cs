using System.Diagnostics.CodeAnalysis;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;
using static Oddin.OddsFeedSdk.Tests.Internal.Loader.LoaderTestSupport;

namespace Oddin.OddsFeedSdk.Tests.Internal.Loader;

/// <summary>The edges of a wait: the exact moment a flight expires, the least of the two deadlines, a wait already over.</summary>
public class LoaderDeadlineTest
{
    private static readonly TimeSpan DeadlineBudget = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task AFlightIsAbandonedOnlyOnceItsCallersTimeHasPassed()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var fetches = new Counter();
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<bool>? abandoned = null;
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                if (fetches.Increment() == 1)
                {
                    abandoned = scope.Abandoned;
                    started.TrySetResult();
                    await never.Task;
                    return "late";
                }
                return "fresh";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        try
        {
            var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
            await joins.WaitAsync(1).OrHang("the first join");
            await started.Task.OrHang("the first fetch started");
            time.AdvanceMono(DeadlineBudget + Margin);
            Assert.False(abandoned!()); // the callers' time is over only once it has passed
            var second = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
            await joins.WaitAsync(2).OrHang("the second join");
            Assert.Equal(1, fetches.Value); // joined the flight, not replaced it
            await Assert.ThrowsAsync<CommunicationException>(() => second.OrHang("the second caller"));
            time.AdvanceMono(TimeSpan.FromTicks(1));
            Assert.True(abandoned!());
            var third = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
            await joins.WaitAsync(3).OrHang("the third join");
            Assert.Equal("fresh", await third.OrHang("the third caller"));
            Assert.Equal(2, fetches.Value); // replaced the expired flight
            await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the first caller"));
        }
        finally
        {
            never.TrySetResult();
        }
    }

    [Fact]
    public async Task ACallerWithLongerWithinStillWaitsOnlyUntilTheFlightsTime()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, _) =>
            {
                await never.Task;
                return "late";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var within = Deadline.In(TimeSpan.FromSeconds(10), clock.MonoNanos);
        try
        {
            var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
            await joins.WaitAsync(1).OrHang("the first join");
            var second = Task.Run(() => loader.LoadAsync("m1", within, cancellation: TestContext.Current.CancellationToken));
            await joins.WaitAsync(2).OrHang("the second join");
            time.AdvanceMono(DeadlineBudget + Margin + TimeSpan.FromMilliseconds(1));
            var failure = await Assert.ThrowsAsync<CommunicationException>(() => second.OrHang("the second caller"));
            Assert.Equal("match m1 not loaded within 700 ms of its fetch starting", failure.Message);
        }
        finally
        {
            never.TrySetResult();
        }
    }

    [Fact]
    public async Task ACallersWaitIsZeroWhenTheClockMovedPastTheFlightWhileItJoined()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, _) =>
            {
                await never.Task;
                return "late";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var advanceOnRead = false;
        var within = Deadline.In(TimeSpan.FromSeconds(10), () =>
        {
            if (advanceOnRead)
                time.AdvanceMono(DeadlineBudget + Margin + TimeSpan.FromMilliseconds(100));
            return clock.MonoNanos();
        });
        advanceOnRead = true;
        try
        {
            var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
            await joins.WaitAsync(1).OrHang("the first join");
            var second = Task.Run(() => loader.LoadAsync("m1", within, cancellation: TestContext.Current.CancellationToken));
            var failure = await Assert.ThrowsAsync<CommunicationException>(() => second.OrHang("the second caller"));
            Assert.Equal("match m1 not loaded within 700 ms of its fetch starting", failure.Message);
            await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the first caller"));
        }
        finally
        {
            never.TrySetResult();
        }
    }

    [Fact]
    public async Task ACallerWhoseWithinHasPassedStartsNoFetch()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var fetches = new Counter();
        var loader = new Loader<string, string>(
            "match",
            (key, _) =>
            {
                fetches.Increment();
                return Task.FromResult("value");
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var within = Deadline.In(TimeSpan.FromMilliseconds(100), clock.MonoNanos);
        time.AdvanceMono(TimeSpan.FromMilliseconds(101));
        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => loader.LoadAsync("m1", within, cancellation: TestContext.Current.CancellationToken));
        Assert.Equal("match m1 not loaded within its caller's deadline", failure.Message);
        Assert.Equal(0, fetches.Value);
        Assert.Equal(0, joins.Value);
        Assert.Equal(0, loader.InFlight);
    }

    [Fact]
    public async Task ACallerWhoseWithinHasPassedOrWhoseNeedIsMetDoesNotReplaceAnExpiredFlight()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var fetches = new Counter();
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long secondEnds = 0;
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                if (fetches.Increment() == 1)
                {
                    await never.Task;
                    return "late";
                }
                secondEnds = scope.Deadline.EndNanos;
                return "fresh";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        try
        {
            var within = Deadline.In(TimeSpan.FromMilliseconds(100), clock.MonoNanos);
            var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
            await joins.WaitAsync(1).OrHang("the first join");
            time.AdvanceMono(DeadlineBudget + Margin + TimeSpan.FromTicks(1));
            await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the first caller"));

            var failure = await Assert.ThrowsAsync<CommunicationException>(
                () => loader.LoadAsync("m1", within, cancellation: TestContext.Current.CancellationToken));
            Assert.Equal("match m1 not loaded within its caller's deadline", failure.Message);
            Assert.Equal(
                "cached",
                await loader.LoadAsync("m1", null, ([MaybeNullWhen(false)] out string value) =>
                {
                    value = "cached";
                    return true;
                }, TestContext.Current.CancellationToken));

            // a fetch that either of them had started would have an earlier deadline than one that starts now
            time.AdvanceMono(TimeSpan.FromMilliseconds(1));
            var next = loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken);
            Assert.Equal("fresh", await next.OrHang("the next caller"));
            Assert.Equal(clock.MonoNanos() + (DeadlineBudget.Ticks * 100L), secondEnds);
            Assert.Equal(2, fetches.Value);
        }
        finally
        {
            never.TrySetResult();
        }
    }

    [Fact]
    public async Task ACallersDeadlineThatIsPartlyUsedUpGivesOnlyWhatIsLeftOfIt()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>("match", (_, _) => release.Task, DeadlineBudget, Margin, clock);
        var joins = CountJoins(loader);
        var elsewhereTime = new HarnessClock(split: true);
        var elsewhere = FeedClock.Of(elsewhereTime);
        var within = Deadline.In(TimeSpan.FromMilliseconds(400), elsewhere.MonoNanos);
        elsewhereTime.AdvanceMono(TimeSpan.FromMilliseconds(300));
        var first = loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken);
        var bounded = loader.LoadAsync("m1", within, cancellation: TestContext.Current.CancellationToken);
        await joins.WaitAsync(2).OrHang("both joins");

        time.AdvanceMono(TimeSpan.FromMilliseconds(100));
        var failure = await Assert.ThrowsAsync<CommunicationException>(() => bounded.OrHang("the bounded caller"));
        Assert.Equal("match m1 not loaded within its caller's deadline", failure.Message);

        release.SetResult("value");
        Assert.Equal("value", await first.OrHang("the first caller"));
    }

    [Fact]
    public async Task TimeThatPassesWhileACallersDeadlineIsReadDoesNotExtendItsWait()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>("match", (_, _) => release.Task, DeadlineBudget, Margin, clock);
        var joins = CountJoins(loader);
        var first = loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken);
        await joins.WaitAsync(1).OrHang("the first join");
        var slow = false;
        var elsewhere = FeedClock.Of(new HarnessClock(split: true));
        var within = Deadline.In(TimeSpan.FromMilliseconds(100), () =>
        {
            var reading = elsewhere.MonoNanos();
            if (slow)
                time.AdvanceMono(TimeSpan.FromMilliseconds(80)); // the thread pauses right after the reading
            return reading;
        });
        slow = true;
        var bounded = loader.LoadAsync("m1", within, cancellation: TestContext.Current.CancellationToken);
        slow = false;
        await joins.WaitAsync(2).OrHang("the bounded join");

        time.AdvanceMono(TimeSpan.FromMilliseconds(20));
        var failure = await Assert.ThrowsAsync<CommunicationException>(() => bounded.OrHang("the bounded caller"));
        Assert.Equal("match m1 not loaded within its caller's deadline", failure.Message);

        release.SetResult("value");
        Assert.Equal("value", await first.OrHang("the first caller"));
    }

    [Fact]
    public async Task AFetchThatEndsWithinTheMarginStillGivesItsCallersTheValue()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        LoadScope? given = null;
        var loader = new Loader<string, string>(
            "match",
            (_, scope) =>
            {
                given = scope;
                return release.Task; // the token is ignored
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var first = loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken);
        await joins.WaitAsync(1).OrHang("the first join");

        time.AdvanceMono(DeadlineBudget + (Margin / 2));
        Assert.True(given!.Token.IsCancellationRequested);
        Assert.False(given.Abandoned());
        var late = loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken);
        await joins.WaitAsync(2).OrHang("the late join");

        release.SetResult("value");
        Assert.Equal("value", await first.OrHang("the first caller"));
        Assert.Equal("value", await late.OrHang("the late caller"));
    }

    [Fact]
    public async Task ARegistrationThatThrowsAtTheDeadlineIsObservedAndTheFetchEnds()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var threw = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetches = new Counter();
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                if (fetches.Increment() == 1)
                {
                    scope.Token.Register(() =>
                    {
                        threw.TrySetResult();
                        throw new InvalidOperationException("at the deadline");
                    });
                    started.TrySetResult();
                    await new TaskCompletionSource().Task.WaitAsync(scope.Token);
                    return "never";
                }

                return "fresh";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(1).OrHang("the join");
        await started.Task.OrHang("the fetch started");
        Assert.Null(Record.Exception(() => time.AdvanceMono(DeadlineBudget)));
        await threw.Task.OrHang("the callback at the deadline");
        var failure = await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the first caller"));
        Assert.IsType<TimeoutException>(failure.InnerException);
        Assert.Equal("fresh", await loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(2, fetches.Value);
    }

    [Fact]
    public async Task AFetchThatEndsWithACancellationAtItsDeadlineWithoutATimerGivesATimeout()
    {
        var time = new SilentClock();
        var clock = FeedClock.Of(time);
        var loader = new Loader<string, string>(
            "match",
            (key, scope) =>
            {
                time.Advance(DeadlineBudget); // exactly at the deadline
                throw new OperationCanceledException();
            },
            DeadlineBudget,
            Margin,
            clock);
        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        Assert.IsType<TimeoutException>(failure.InnerException);
    }

    [Fact]
    public async Task AFetchCancelledByATimerThatIsAheadOfTheClockGivesATimeout()
    {
        var time = new SilentClock();
        var clock = FeedClock.Of(time);
        var thrown = new OperationCanceledException("the fetch's own cancellation");
        var cancelled = false;
        var passed = true;
        var loader = new Loader<string, string>(
            "match",
            (key, scope) =>
            {
                // a system timer can fire slightly before the monotonic clock reaches the deadline;
                // the due time picks the fetch's timer, not the caller's wait (deadline plus margin)
                time.Fire(DeadlineBudget);
                cancelled = scope.Token.IsCancellationRequested;
                passed = scope.Deadline.Passed;
                throw thrown;
            },
            DeadlineBudget,
            Margin,
            clock);
        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        var timeout = Assert.IsType<TimeoutException>(failure.InnerException);
        Assert.Same(thrown, timeout.InnerException);
        Assert.True(cancelled);
        Assert.False(passed);
    }

    [Fact]
    public async Task AFetchThatEndsWithACancellationBeforeItsDeadlineKeepsItBare()
    {
        var time = new SilentClock();
        var clock = FeedClock.Of(time);
        var thrown = new OperationCanceledException("the fetch's own cancellation");
        var loader = new Loader<string, string>(
            "match",
            (key, scope) =>
            {
                time.Advance(DeadlineBudget - TimeSpan.FromTicks(1)); // one tick before the deadline
                throw thrown;
            },
            DeadlineBudget,
            Margin,
            clock);
        var failure = await Assert.ThrowsAsync<OperationCanceledException>(
            () => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        Assert.Same(thrown, failure);
    }

    [Theory]
    [InlineData("control")]
    [InlineData("long")]
    public async Task ACallerWhoseWithinHasPassedQuotesAndCutsItsKey(string kind)
    {
        string key = kind == "control" ? "m\n1" : new string('k', 150);
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var fetches = new Counter();
        var loader = new Loader<string, string>(
            "match",
            (_, _) =>
            {
                fetches.Increment();
                return Task.FromResult("value");
            },
            DeadlineBudget,
            Margin,
            clock);
        var within = Deadline.In(TimeSpan.FromMilliseconds(100), clock.MonoNanos);
        time.AdvanceMono(TimeSpan.FromMilliseconds(101));
        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => loader.LoadAsync(key, within, cancellation: TestContext.Current.CancellationToken));
        Assert.Equal("match " + Quoted.Short(key) + " not loaded within its caller's deadline", failure.Message);
        Assert.Equal(0, fetches.Value);
    }

    [Theory]
    [InlineData("control", true)]
    [InlineData("control", false)]
    [InlineData("long", true)]
    [InlineData("long", false)]
    public async Task ACallerWhoseWaitRunsOutQuotesAndCutsItsKey(string kind, bool startingLimit)
    {
        string key = kind == "control" ? "m\n1" : new string('k', 150);
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>("match", (_, _) => release.Task, DeadlineBudget, Margin, clock);
        var joins = CountJoins(loader);
        try
        {
            if (startingLimit)
            {
                var caller = Task.Run(() => loader.LoadAsync(key, cancellation: TestContext.Current.CancellationToken));
                await joins.WaitAsync(1).OrHang("the join");
                time.AdvanceMono(DeadlineBudget + Margin + TimeSpan.FromMilliseconds(1));
                var failure = await Assert.ThrowsAsync<CommunicationException>(() => caller.OrHang("the caller"));
                Assert.Equal(
                    "match " + Quoted.Short(key) + " not loaded within 700 ms of its fetch starting",
                    failure.Message);
            }
            else
            {
                var elsewhereTime = new HarnessClock(split: true);
                var elsewhere = FeedClock.Of(elsewhereTime);
                var within = Deadline.In(TimeSpan.FromMilliseconds(400), elsewhere.MonoNanos);
                elsewhereTime.AdvanceMono(TimeSpan.FromMilliseconds(300));
                var first = loader.LoadAsync(key, cancellation: TestContext.Current.CancellationToken);
                var bounded = loader.LoadAsync(key, within, cancellation: TestContext.Current.CancellationToken);
                await joins.WaitAsync(2).OrHang("both joins");
                time.AdvanceMono(TimeSpan.FromMilliseconds(100));
                var failure = await Assert.ThrowsAsync<CommunicationException>(
                    () => bounded.OrHang("the bounded caller"));
                Assert.Equal(
                    "match " + Quoted.Short(key) + " not loaded within its caller's deadline",
                    failure.Message);
                release.SetResult("value");
                Assert.Equal("value", await first.OrHang("the first caller"));
            }
        }
        finally
        {
            release.TrySetResult("value");
        }
    }

    [Theory]
    [InlineData("control")]
    [InlineData("long")]
    public async Task AFetchThatEndsAtItsDeadlineQuotesAndCutsItsKey(string kind)
    {
        string key = kind == "control" ? "m\n1" : new string('k', 150);
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (_, scope) =>
            {
                started.TrySetResult();
                await new TaskCompletionSource().Task.WaitAsync(scope.Token);
                return "never";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var caller = Task.Run(() => loader.LoadAsync(key, cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(1).OrHang("the join");
        await started.Task.OrHang("the fetch started");
        time.AdvanceMono(DeadlineBudget);
        var failure = await Assert.ThrowsAsync<CommunicationException>(() => caller.OrHang("the caller"));
        Assert.Equal(
            "match " + Quoted.Short(key) + " not loaded within 700 ms of its fetch starting",
            failure.Message);
    }

    [Fact]
    public async Task AKeyWithNoTextIsShownAsEmpty()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var loader = new Loader<NullTextKey, string>(
            "match", (_, _) => Task.FromResult("value"), DeadlineBudget, Margin, clock);
        var within = Deadline.In(TimeSpan.FromMilliseconds(100), clock.MonoNanos);
        time.AdvanceMono(TimeSpan.FromMilliseconds(101));
        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => loader.LoadAsync(new NullTextKey(), within, cancellation: TestContext.Current.CancellationToken));
        Assert.Equal("match  not loaded within its caller's deadline", failure.Message);
    }

    private sealed class NullTextKey
    {
        public override string? ToString() => null;
    }

    [Fact]
    public void ADeadlineOrAMarginTooLongToCountIsRefusedWhenTheLoaderIsMade()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var tooLong = TimeSpan.FromDays(200_000); // 292 years of nanoseconds fit a long
        Assert.Throws<OverflowException>(() => Of(tooLong, Margin));
        Assert.Throws<OverflowException>(() => Of(DeadlineBudget, tooLong));

        Loader<string, string> Of(TimeSpan deadline, TimeSpan margin) =>
            new("match", (_, _) => Task.FromResult("value"), deadline, margin, clock);
    }
}
