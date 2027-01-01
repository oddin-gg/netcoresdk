using System.Diagnostics.CodeAnalysis;
using Oddin.OddsFeedSdk.Exceptions;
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
