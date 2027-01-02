using Oddin.OddsFeedSdk.Internal.Logging;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Logging;

public class ThrottleTest
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    [Fact]
    public void TheFirstFailureIsLoggedAndThenOneInAThousand()
    {
        var throttle = new Throttle();
        List<long> logged = Enumerable.Range(1, 2_500)
            .Select(_ => throttle.Count())
            .Where(Throttle.Due)
            .ToList();
        Assert.Equal(new List<long> { 1L, 1_000L, 2_000L }, logged);
    }

    [Fact]
    public void TheCountIsOfThisThrottleOnly()
    {
        var first = new Throttle();
        var second = new Throttle();
        first.Count();
        first.Count();
        Assert.Equal(1, second.Count());
        Assert.Equal(3, first.Count());
    }

    [Fact]
    public async Task CountsDoNotLoseAnyFailureAcrossThreads()
    {
        var throttle = new Throttle();
        int threads = 8;
        int each = 1_000;
        Task<List<long>>[] work = Enumerable.Range(0, threads)
            .Select(_ => Task.Run(() => Enumerable.Range(0, each)
                .Select(_ => throttle.Count())
                .Where(Throttle.Due)
                .ToList()))
            .ToArray();
        List<long>[] results = await Task.WhenAll(work);
        List<long> logged = results.SelectMany(logged => logged).ToList();
        // 8000 failures counted once each: 1, then 1000, 2000, ... 8000
        Assert.Equal(9, logged.Count);
        Assert.Equal(threads * each + 1, throttle.Count());
    }

    [Fact]
    public async Task CountsDoNotLoseAnyFailureAcrossManyThreadsAtOnce()
    {
        var throttle = new Throttle();
        int threads = 32;
        int each = 100_000;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task[] work = Enumerable.Range(0, threads)
            .Select(_ => Task.Run(async () =>
            {
                await start.Task;
                for (int i = 0; i < each; i++)
                    throttle.Count();
            }))
            .ToArray();
        start.SetResult();
        await Task.WhenAll(work);
        Assert.Equal((long)threads * each + 1, throttle.Count());
    }

    [Fact]
    public void ATimeBasedThrottleLogsTheFirstThenAtMostOncePerInterval()
    {
        var throttle = new Throttle();
        long start = 5_000_000L;
        Assert.True(throttle.DueEvery(start, Minute));
        Assert.False(throttle.DueEvery(start + 5_000, Minute), "5 s later, within the minute");
        Assert.False(throttle.DueEvery(start + 59_000, Minute), "59 s later");
        Assert.True(throttle.DueEvery(start + 60_000, Minute), "a minute later");
        Assert.False(throttle.DueEvery(start + 60_000 + 1, Minute));
    }

    [Fact]
    public void TheTimeBasedFormKeepsItsOwnClock()
    {
        var first = new Throttle();
        var second = new Throttle();
        Assert.True(first.DueEvery(0, Minute));
        Assert.True(second.DueEvery(0, Minute));
        Assert.False(first.DueEvery(1, Minute));
    }

    [Fact]
    public async Task OfManyThreadsAtTheSameMomentExactlyOneLogs()
    {
        const int threads = 8;
        const int rounds = 3_000;
        const long start = 5_000_000L;
        var cancellation = TestContext.Current.CancellationToken;
        using var barrier = new Barrier(threads);
        var firsts = new int[rounds];
        var seconds = new int[rounds];
        Throttle[] throttles = Enumerable.Range(0, rounds).Select(_ => new Throttle()).ToArray();
        Task[] work = Enumerable.Range(0, threads)
            .Select(_ => Task.Factory.StartNew(
                () =>
                {
                    for (int round = 0; round < rounds; round++)
                    {
                        Throttle throttle = throttles[round];
                        barrier.SignalAndWait(cancellation);
                        if (throttle.DueEvery(start, Minute))
                            Interlocked.Increment(ref firsts[round]);
                        barrier.SignalAndWait(cancellation);
                        if (throttle.DueEvery(start + 60_000, Minute))
                            Interlocked.Increment(ref seconds[round]);
                    }
                },
                cancellation,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default))
            .ToArray();

        await Task.WhenAll(work);
        for (int round = 0; round < rounds; round++)
        {
            Assert.Equal(1, firsts[round]);
            Assert.Equal(1, seconds[round]);
        }
    }
}
