using System.Globalization;
using System.Text;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Xunit;

namespace Oddin.OddsFeedSdk.TimingTests.Internal.Dispatch;

/// <summary>
/// What goes on while client code holds every thread of the pool. The pool's limit is the process's, so
/// this runs here, where no other test runs beside it.
/// </summary>
public class StarvedThreadPoolTest
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task TheAlivesReachTheActorWhileNoThreadOfThePoolIsFree()
    {
        var ended = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        // on a thread of its own: a test on a thread of the pool would itself wait for a free one
        var body = new Thread(() =>
        {
            try
            {
                ended.SetResult(AlivesWithAStarvedPool());
            }
            catch (Exception failure)
            {
                ended.SetException(failure);
            }
        });
        body.Start();
        Task left = await ended.Task;
        await left.WaitAsync(Limit, TestContext.Current.CancellationToken);
    }

    /// <returns>The end of every thread the test held.</returns>
    private static Task AlivesWithAStarvedPool()
    {
        ThreadPool.GetMaxThreads(out int maxWorkers, out int maxIo);
        ThreadPool.GetMinThreads(out int workers, out _);
        workers = Math.Max(workers, Environment.ProcessorCount);
        var queue = new SessionQueue(1_000, 1L << 20, breaks: false);
        var told = new AliveCounter(expected: 3);
        var clock = FeedClock.Of(TimeProvider.System);
        var dispatcher = new AliveDispatcher(queue, 1 << 20, new ClockOffsets(id => id == 1), told, clock);
        var release = new ManualResetEventSlim(false);
        var held = new CountdownEvent(workers);
        var blocked = new Task[workers];
        Assert.True(ThreadPool.SetMaxThreads(workers, maxIo));
        try
        {
            for (int i = 0; i < workers; i++)
            {
                blocked[i] = Task.Run(() =>
                {
                    held.Signal();
                    release.Wait();
                });
            }

            Assert.True(held.Wait(Limit), "every thread of the pool is held");
            Task waitsForAThread = Task.Run(() => { });

            dispatcher.Start();
            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(Offer.Queued, queue.Offer(Alive(clock.Stamp())));
            }

            Assert.True(told.AllTold.Wait(Limit), "the alives reached the actor");
            Assert.False(waitsForAThread.IsCompleted);
        }
        finally
        {
            release.Set();
            ThreadPool.SetMaxThreads(maxWorkers, maxIo);
            dispatcher.Stop();
        }

        return Task.WhenAll([.. blocked, dispatcher.Ended]);
    }

    private static RawDelivery Alive(Stamp received)
    {
        byte[] body = Encoding.UTF8.GetBytes(string.Create(
            CultureInfo.InvariantCulture,
            $"<alive product=\"1\" timestamp=\"{received.Wall}\" subscribed=\"1\"/>"));
        return new RawDelivery(body, body.Length, "-.-.-.alive.-.-.-.-", null, 0, 0, received, null);
    }

    private sealed class AliveCounter(int expected) : IAliveFacts
    {
        private int _told;

        internal ManualResetEventSlim AllTold { get; } = new(false);

        public void Alive(long producerId, long generatedAt, long markAt, Stamp received, bool subscribed, long stateChanges)
        {
            if (Interlocked.Increment(ref _told) == expected)
            {
                AllTold.Set();
            }
        }
    }
}
