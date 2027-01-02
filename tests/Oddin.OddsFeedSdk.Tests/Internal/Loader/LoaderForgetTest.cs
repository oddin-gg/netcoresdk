using System.Collections.Concurrent;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;
using static Oddin.OddsFeedSdk.Tests.Internal.Loader.LoaderTestSupport;

namespace Oddin.OddsFeedSdk.Tests.Internal.Loader;

/// <summary>What the loader does after it abandons the flights of a forget.</summary>
public class LoaderForgetTest
{
    private static readonly TimeSpan DeadlineBudget = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task ThenOfForgetRunsOnceUnderTheGateAfterTheFlightsWereAbandoned()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new Counter();
        var abandoned = new ConcurrentDictionary<string, Func<bool>>();
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                abandoned[key] = scope.Abandoned;
                started.Increment();
                await release.Task;
                return "value of " + key;
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        var second = Task.Run(() => loader.LoadAsync("m2", cancellation: TestContext.Current.CancellationToken));
        try
        {
            await joins.WaitAsync(2).OrHang("both joins");
            await started.WaitAsync(2).OrHang("both fetches started");
            var calls = new Counter();
            var gateHeld = false;
            var wereAbandoned = false;
            loader.Forget(
                _ => true,
                () =>
                {
                    calls.Increment();
                    gateHeld = loader.Gate.IsHeldByCurrentThread;
                    wereAbandoned = abandoned.Values.All(scope => scope());
                });
            Assert.Equal(1, calls.Value);
            Assert.True(gateHeld);
            Assert.True(wereAbandoned);
        }
        finally
        {
            release.TrySetResult();
            Assert.Equal("value of m1", await first.OrHang("the first caller"));
            Assert.Equal("value of m2", await second.OrHang("the second caller"));
        }
    }

    [Fact]
    public async Task ThenOfForgetRunsUnderTheGateWhenNoFlightMatched()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<bool>? abandoned = null;
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                abandoned = scope.Abandoned;
                started.TrySetResult();
                await release.Task;
                return "value";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var caller = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        try
        {
            await joins.WaitAsync(1).OrHang("the join");
            await started.Task.OrHang("the fetch started");
            var calls = new Counter();
            var gateHeld = false;
            loader.Forget(
                key => key == "other",
                () =>
                {
                    calls.Increment();
                    gateHeld = loader.Gate.IsHeldByCurrentThread;
                });
            Assert.Equal(1, calls.Value);
            Assert.True(gateHeld);
            Assert.False(abandoned!());
        }
        finally
        {
            release.TrySetResult();
            Assert.Equal("value", await caller.OrHang("the caller"));
        }
    }
}
