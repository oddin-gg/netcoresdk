using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Loader;

/// <summary>Background loads never hold up the one who offers them.</summary>
public class SideLoadsTest
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);
    private static readonly string[] MainThenIdle = ["first", "second", "idle"];

    [Fact]
    public async Task EachLoadHasTheWholeDeadlineFromWhenItStarts()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remaining = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sideLoads = new SideLoads(10, 1, Budget, clock);
        try
        {
            Assert.True(sideLoads.Offer(async (_, _) =>
            {
                started.TrySetResult();
                await release.Task;
            }));
            Assert.True(sideLoads.Offer((deadline, _) =>
            {
                remaining.TrySetResult(deadline.Remaining);
                return Task.CompletedTask;
            }));
            await started.Task.OrHang("the first load started");
            time.AdvanceMono(TimeSpan.FromMilliseconds(500));
            release.TrySetResult();
            var left = await remaining.Task.OrHang("the second load's deadline");
            // not counted from the offer, half a second earlier
            Assert.True(left > Budget - TimeSpan.FromMilliseconds(300), $"left {left}");
            Assert.True(left <= Budget, $"left {left}");
        }
        finally
        {
            release.TrySetResult();
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task ALoadsDeadlineCountsOnTheFeedsMonotonicClockWhateverTheWallClockSays()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var given = new TaskCompletionSource<Deadline>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sideLoads = new SideLoads(10, 1, Budget, clock);
        try
        {
            time.StepWall(TimeSpan.FromMinutes(30));
            Assert.True(sideLoads.Offer((deadline, _) =>
            {
                given.TrySetResult(deadline);
                return Task.CompletedTask;
            }));
            var deadline = await given.Task.OrHang("the load's deadline");
            Assert.Equal(Budget, deadline.Remaining);
            Assert.False(deadline.Passed);

            time.AdvanceMono(Budget);
            time.StepWall(TimeSpan.FromHours(-1));
            Assert.True(deadline.Passed);
        }
        finally
        {
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task AFullQueueDropsAndCountsInsteadOfWaiting()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var working = new Counter();
        var done = new Counter();
        var sideLoads = new SideLoads(3, 2, Budget, clock);
        try
        {
            for (var i = 0; i < 2; i++)
            {
                Assert.True(sideLoads.Offer(async (_, _) =>
                {
                    working.Increment();
                    await busy.Task;
                    done.Increment();
                }));
            }
            await working.WaitAsync(2).OrHang("both workers busy");

            // the offers return while every worker is blocked, so none of them waits
            var accepted = await Task.Run(() =>
            {
                var count = 0;
                for (var i = 0; i < 10; i++)
                {
                    if (sideLoads.Offer((_, _) =>
                    {
                        done.Increment();
                        return Task.CompletedTask;
                    }))
                    {
                        count++;
                    }
                }

                return count;
            }).OrHang("the offers");
            Assert.Equal(3, accepted); // the queue's capacity
            Assert.Equal(7, sideLoads.Dropped);

            busy.TrySetResult();
            await done.WaitAsync(5).OrHang("the two, then the three queued");
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the workers ended");
            Assert.Equal(5, done.Value);
        }
        finally
        {
            busy.TrySetResult();
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task LoadsForIdleWorkersTakeNeitherTheQueuesRoomNorEveryWorker()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idleRunning = new Counter();
        var mainRan = new Counter();
        SideLoad blocking = async (_, _) =>
        {
            idleRunning.Increment();
            await busy.Task;
        };
        var sideLoads = new SideLoads(3, 4, Budget, clock);
        try
        {
            // first the limit, half the workers, running: no worker takes another while the rest are offered
            for (var i = 0; i < 2; i++)
            {
                Assert.True(sideLoads.OfferWhenIdle(blocking));
            }
            await idleRunning.WaitAsync(2).OrHang("two idle loads running");
            Assert.Equal(2, idleRunning.Value);

            var accepted = 0;
            for (var i = 0; i < 10; i++)
            {
                if (sideLoads.OfferWhenIdle(blocking))
                {
                    accepted++;
                }
            }
            Assert.Equal(3, accepted); // their own queue's capacity
            Assert.Equal(7, sideLoads.Dropped);

            for (var i = 0; i < 3; i++)
            {
                Assert.True(sideLoads.Offer((_, _) =>
                {
                    mainRan.Increment();
                    return Task.CompletedTask;
                }));
            }
            await mainRan.WaitAsync(3).OrHang("run on the workers the idle loads leave free");
            // half the workers at most, with two idle and three waiting
            Assert.Equal(2, idleRunning.Value);
        }
        finally
        {
            busy.TrySetResult();
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task ALoadForIdleWorkersWaitsForTheMainQueueToEmpty()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var order = new ConcurrentQueue<string>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new Counter();
        var sideLoads = new SideLoads(10, 1, Budget, clock);
        try
        {
            Assert.True(sideLoads.Offer(async (_, _) =>
            {
                await gate.Task;
                order.Enqueue("first");
                done.Increment();
            }));
            Assert.True(sideLoads.OfferWhenIdle((_, _) =>
            {
                order.Enqueue("idle");
                done.Increment();
                return Task.CompletedTask;
            }));
            Assert.True(sideLoads.Offer((_, _) =>
            {
                order.Enqueue("second");
                done.Increment();
                return Task.CompletedTask;
            }));
            gate.TrySetResult();
            await done.WaitAsync(3).OrHang("all three loads");
            Assert.Equal(MainThenIdle, order.ToArray());
        }
        finally
        {
            gate.TrySetResult();
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task ALoadThatThrowsIsCountedAndTheWorkerCarriesOn()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sideLoads = new SideLoads(10, 1, Budget, clock);
        try
        {
            Assert.True(sideLoads.Offer((_, _) => throw new InvalidOperationException("the API said no")));
            Assert.True(sideLoads.Offer((_, _) => Task.FromException(
                new TypeInitializationException("type", new InvalidOperationException("a binding did not load")))));
            Assert.True(sideLoads.Offer((_, _) =>
            {
                ran.TrySetResult();
                return Task.CompletedTask;
            }));
            await ran.Task.OrHang("the one worker is still there");
            Assert.Equal(2, sideLoads.Failed);
        }
        finally
        {
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task ALoadForIdleWorkersThatThrowsGivesItsPlaceBack()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // two workers: one idle load at a time
        var sideLoads = new SideLoads(10, 2, Budget, clock);
        try
        {
            Assert.True(sideLoads.OfferWhenIdle((_, _) => throw new InvalidOperationException("the API said no")));
            Assert.True(sideLoads.OfferWhenIdle((_, _) => Task.FromException(
                new TypeInitializationException("type", new InvalidOperationException("a binding did not load")))));
            Assert.True(sideLoads.OfferWhenIdle((_, _) =>
            {
                ran.TrySetResult();
                return Task.CompletedTask;
            }));
            await ran.Task.OrHang("the idle loads after the two that threw ran");
            Assert.Equal(2, sideLoads.Failed);
        }
        finally
        {
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task AClockThatFailsAsALoadStartsCostsNeitherTheWorkerNorTheIdlePlace()
    {
        var time = new TimerlessClock();
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // two workers: one idle load at a time
        var sideLoads = new SideLoads(10, 2, Budget, FeedClock.Of(time));
        var neverRan = new Counter();
        try
        {
            time.TimersToFail = 2;
            for (var i = 0; i < 2; i++)
            {
                Assert.True(sideLoads.OfferWhenIdle((_, _) =>
                {
                    neverRan.Increment();
                    return Task.CompletedTask;
                }));
            }
            Assert.True(sideLoads.OfferWhenIdle((_, _) =>
            {
                ran.TrySetResult();
                return Task.CompletedTask;
            }));
            await ran.Task.OrHang("the load after the two the clock failed");
            Assert.Equal(2, sideLoads.Failed);
            Assert.Equal(0, neverRan.Value);
        }
        finally
        {
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task TheNextLoadDoesNotRunOnTheThreadThatEndsTheOneBefore()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var sideLoads = new SideLoads(10, 1, Budget, clock);
        try
        {
            // many rounds: in some of them the load may not wait yet when its wait is completed
            for (var round = 0; round < 100; round++)
            {
                var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var next = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                // whoever completes it runs what waits for it
                var wait = new TaskCompletionSource();
                Assert.True(sideLoads.Offer(async (_, _) =>
                {
                    running.TrySetResult();
                    await wait.Task;
                }));
                Assert.True(sideLoads.Offer((_, _) =>
                {
                    next.TrySetResult(Environment.CurrentManagedThreadId);
                    return Task.CompletedTask;
                }));
                await running.Task.OrHang("the load runs");
                var ending = 0;
                // a thread of its own, which the pool never gives to a load
                var thread = new Thread(() =>
                {
                    ending = Environment.CurrentManagedThreadId;
                    wait.TrySetResult();
                });
                thread.Start();
                var nextRanOn = await next.Task.OrHang("the next load");
                thread.Join();
                Assert.NotEqual(ending, nextRanOn);
            }
        }
        finally
        {
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task ALoadThatSwallowsTheCloseDoesNotKeepItsWorker()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sideLoads = new SideLoads(10, 1, Budget, clock);
        try
        {
            Assert.True(sideLoads.Offer(async (_, _) =>
            {
                running.TrySetResult();
                await release.Task; // what a careless load does: the token is ignored
                throw new InvalidOperationException("interrupted");
            }));
            await running.Task.OrHang("the load started");
            sideLoads.Close();
            Assert.False(sideLoads.Ended.IsCompleted); // the worker is still held by the load
            release.TrySetResult();
            await sideLoads.Ended.OrHang("the worker ended");
            Assert.Equal(1, sideLoads.Failed);
            Assert.False(sideLoads.Offer((_, _) => Task.CompletedTask)); // nothing is taken after the close
        }
        finally
        {
            release.TrySetResult();
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task TheOfferNeverRunsALoadOnTheCallersThreadAlsoForALoadThatEndsSynchronously()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var sideLoads = new SideLoads(10, 1, Budget, clock);
        try
        {
            var offered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var callerThread = 0;
            var loadThread = 0;
            var accepted = false;
            var thread = new Thread(() =>
            {
                callerThread = Environment.CurrentManagedThreadId;
                accepted = sideLoads.Offer((_, _) =>
                {
                    loadThread = Environment.CurrentManagedThreadId;
                    ran.TrySetResult();
                    return Task.CompletedTask;
                });
                offered.TrySetResult();
            });
            thread.Start();
            await offered.Task.OrHang("the offer returned");
            thread.Join();
            await ran.Task.OrHang("the load ran");
            Assert.True(accepted);
            Assert.NotEqual(0, loadThread);
            Assert.NotEqual(callerThread, loadThread);
        }
        finally
        {
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task AnOfferRacingWithTheLastWorkerLeavingIsNeverLost()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var sideLoads = new SideLoads(10, 1, Budget, clock);
        try
        {
            const int Rounds = 200;

            async Task OfferAndWait()
            {
                for (var i = 0; i < Rounds; i++)
                {
                    var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Assert.True(sideLoads.Offer((_, _) =>
                    {
                        ran.TrySetResult();
                        return Task.CompletedTask;
                    }));
                    await ran.Task.OrHang("the load ran");
                }
            }

            await Task.WhenAll(
                Task.Run(OfferAndWait, TestContext.Current.CancellationToken),
                Task.Run(OfferAndWait, TestContext.Current.CancellationToken)).OrHang("the two offerers");
        }
        finally
        {
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task WhatWaitedAtTheCloseNeverRunsAndARunningLoadsTokenFires()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var sideLoads = new SideLoads(10, 2, Budget, clock);
        var started = new Counter();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queuedRan = new Counter();
        try
        {
            // a load that follows its token and ends with its cancellation
            Assert.True(sideLoads.Offer(async (_, token) =>
            {
                started.Increment();
                var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.Register(() =>
                {
                    cancelled.TrySetResult();
                    stopped.TrySetCanceled(token);
                });
                await stopped.Task;
            }));
            // a load that ignores its token and ends only when the test lets it
            Assert.True(sideLoads.Offer(async (_, _) =>
            {
                started.Increment();
                await release.Task;
                finished.TrySetResult();
            }));
            await started.WaitAsync(2).OrHang("both workers running");

            Assert.True(sideLoads.Offer((_, _) =>
            {
                queuedRan.Increment();
                return Task.CompletedTask;
            }));
            Assert.True(sideLoads.OfferWhenIdle((_, _) =>
            {
                queuedRan.Increment();
                return Task.CompletedTask;
            }));

            sideLoads.Close();
            sideLoads.Close(); // idempotent
            Assert.Equal(0, sideLoads.Dropped); // what waited is not counted as dropped
            Assert.False(sideLoads.Ended.IsCompleted); // the load that ignores its token still runs

            await cancelled.Task.OrHang("the close cancelled the running load's token");
            release.TrySetResult();
            await sideLoads.Ended.OrHang("the last load ended");
            Assert.True(finished.Task.IsCompleted);
            Assert.Equal(0, queuedRan.Value);
            Assert.Equal(0, sideLoads.Failed); // a cancellation after the close began is not a failure
        }
        finally
        {
            release.TrySetResult();
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task EndedCompletesOnlyAfterTheLastLoadEnds()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var sideLoads = new SideLoads(10, 2, Budget, clock);
        var started = new Counter();
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(sideLoads.Offer(async (_, _) =>
            {
                started.Increment();
                await releaseFirst.Task;
                firstEnded.TrySetResult();
            }));
            Assert.True(sideLoads.Offer(async (_, _) =>
            {
                started.Increment();
                await releaseSecond.Task;
            }));
            await started.WaitAsync(2).OrHang("both loads running");

            sideLoads.Close();
            Assert.False(sideLoads.Ended.IsCompleted);
            releaseFirst.TrySetResult();
            await firstEnded.Task.OrHang("the first load ended");
            Assert.False(sideLoads.Ended.IsCompleted); // the second still runs
            releaseSecond.TrySetResult();
            await sideLoads.Ended.OrHang("the last load ended");
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task AnOfferAfterTheCloseIsDroppedAndCounted()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var sideLoads = new SideLoads(10, 1, Budget, clock);
        var ran = new Counter();
        sideLoads.Close();
        Assert.True(sideLoads.Ended.IsCompleted); // no worker runs
        Assert.False(sideLoads.Offer((_, _) =>
        {
            ran.Increment();
            return Task.CompletedTask;
        }));
        Assert.False(sideLoads.OfferWhenIdle((_, _) =>
        {
            ran.Increment();
            return Task.CompletedTask;
        }));
        Assert.Equal(2, sideLoads.Dropped);
        Assert.Equal(0, ran.Value);
        await sideLoads.Ended.OrHang("the close");
    }

    [Fact]
    public async Task ALoadThatCancelsAtItsDeadlineIsCountedAsFailedAndItsWorkerGoesOn()
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var sideLoads = new SideLoads(10, 1, Budget, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(sideLoads.Offer(async (_, token) =>
            {
                var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.Register(() =>
                {
                    cancelled.TrySetResult();
                    stopped.TrySetCanceled(token);
                });
                started.TrySetResult();
                await stopped.Task;
            }));
            await started.Task.OrHang("the load started");
            time.AdvanceMono(Budget);
            await cancelled.Task.OrHang("the token fired at the deadline");

            Assert.True(sideLoads.Offer((_, _) =>
            {
                ran.TrySetResult();
                return Task.CompletedTask;
            }));
            await ran.Task.OrHang("the worker went on");
            Assert.Equal(1, sideLoads.Failed);
        }
        finally
        {
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task NoMoreThanWorkersLoadsRunAtOnce()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var sideLoads = new SideLoads(10, 3, Budget, clock);
        var started = new Counter();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new Lock();
        var running = 0;
        var most = 0;
        try
        {
            for (var i = 0; i < 10; i++)
            {
                Assert.True(sideLoads.Offer(async (_, _) =>
                {
                    lock (gate)
                    {
                        running++;
                        most = Math.Max(most, running);
                    }
                    started.Increment();
                    await release.Task;
                    lock (gate)
                    {
                        running--;
                    }
                }));
            }
            await started.WaitAsync(3).OrHang("three loads running");
            release.TrySetResult();
            await started.WaitAsync(10).OrHang("all ten loads ran");
            Assert.Equal(3, most);
        }
        finally
        {
            release.TrySetResult();
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task AnAsyncLocalOfTheOffererIsNotSeenByTheLoad()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var ambient = new AsyncLocal<string?>();
        var sideLoads = new SideLoads(10, 1, Budget, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<string?>();
        var secondRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            ambient.Value = "the first offerer's";
            Assert.True(sideLoads.Offer(async (_, _) =>
            {
                started.TrySetResult();
                await release.Task;
                seen.Enqueue(ambient.Value);
            }));
            await started.Task.OrHang("the first load started");

            ambient.Value = "the second offerer's";
            Assert.True(sideLoads.Offer((_, _) =>
            {
                seen.Enqueue(ambient.Value);
                secondRan.TrySetResult();
                return Task.CompletedTask;
            }));
            release.TrySetResult();
            await secondRan.Task.OrHang("the second load ran");
            Assert.Equal("the second offerer's", ambient.Value);
            Assert.Equal(2, seen.Count);
            Assert.All(seen, value => Assert.Null(value));
        }
        finally
        {
            release.TrySetResult();
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task TheCloseDoesNotRunARegistrationOnTheCallersStack()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var sideLoads = new SideLoads(10, 1, Budget, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new object();
        var released = false;
        var closeReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(sideLoads.Offer(async (_, token) =>
            {
                var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.Register(() =>
                {
                    entered.TrySetResult();
                    lock (gate)
                    {
                        while (!released)
                        {
                            Monitor.Wait(gate);
                        }
                    }
                    stopped.TrySetCanceled(token);
                });
                started.TrySetResult();
                await stopped.Task;
            }));
            await started.Task.OrHang("the load started");

            var closer = Task.Run(() =>
            {
                sideLoads.Close();
                closeReturned.TrySetResult();
            }, TestContext.Current.CancellationToken);
            await entered.Task.OrHang("the registration ran");
            await closeReturned.Task.OrHang("the close returned while the registration was blocked");
            lock (gate)
            {
                released = true;
                Monitor.PulseAll(gate);
            }
            await closer.OrHang("the close");
            await sideLoads.Ended.OrHang("the worker ended");
            Assert.Equal(0, sideLoads.Failed);
        }
        finally
        {
            lock (gate)
            {
                released = true;
                Monitor.PulseAll(gate);
            }
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task ARegistrationThatThrowsAtTheDeadlineIsObservedAndTheWorkerGoesOn()
    {
        var time = new HarnessClock(split: true);
        var loads = new SideLoads(10, 1, Budget, FeedClock.Of(time));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var threw = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(loads.Offer(async (_, token) =>
            {
                token.Register(() =>
                {
                    threw.TrySetResult();
                    throw new InvalidOperationException("at the deadline");
                });
                started.TrySetResult();
                await new TaskCompletionSource().Task.WaitAsync(token);
            }));
            await started.Task.OrHang("the load started");
            Assert.Null(Record.Exception(() => time.AdvanceMono(Budget)));
            await threw.Task.OrHang("the callback at the deadline");
            Assert.True(loads.Offer((_, _) =>
            {
                next.TrySetResult();
                return Task.CompletedTask;
            }));
            await next.Task.OrHang("the worker took the next load");
            Assert.Equal(1, loads.Failed);
        }
        finally
        {
            loads.Close();
            await loads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task ALoadTakenBeforeTheCloseIsCalledWithACancelledToken()
    {
        var time = new HookClock();
        var loads = new SideLoads(10, 2, Budget, FeedClock.Of(time));
        var load1Called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var load2Registered = new ManualResetEventSlim();
        var load2CallbackRan = new ManualResetEventSlim();
        var closeReturned = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var load2Stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var load1Calls = 0;
        var load1Cancelled = false;
        try
        {
            time.OnTimer = () =>
            {
                Assert.True(loads.Offer(async (_, token) =>
                {
                    token.Register(() =>
                    {
                        load2CallbackRan.Set();
                        release.Wait();
                        load2Stopped.TrySetResult();
                    });
                    load2Registered.Set();
                    await load2Stopped.Task;
                    token.ThrowIfCancellationRequested();
                }));
                load2Registered.Wait();
                var closer = new Thread(() =>
                {
                    loads.Close();
                    closeReturned.Set();
                });
                closer.Start();
                closeReturned.Wait();
                load2CallbackRan.Wait();
            };

            Assert.True(loads.Offer((_, token) =>
            {
                Interlocked.Increment(ref load1Calls);
                load1Cancelled = token.IsCancellationRequested;
                load1Called.TrySetResult();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }));
            await load1Called.Task.OrHang("load 1 called");
            release.Set();
            await loads.Ended.OrHang("the close ended");
            Assert.Equal(1, Volatile.Read(ref load1Calls));
            Assert.True(load1Cancelled);
            Assert.Equal(0, loads.Failed);
        }
        finally
        {
            release.Set();
            loads.Close();
            await loads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task WhatWaitedAtTheCloseIsLetGoAndNotCounted()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var loads = new SideLoads(10, 1, Budget, clock);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queuedRan = new Counter();
        try
        {
            Assert.True(loads.Offer(async (_, _) =>
            {
                running.TrySetResult();
                await release.Task;
            }));
            await running.Task.OrHang("the running load");
            var (main, idle) = OfferCapturing(loads, queuedRan);
            loads.Close();
            Assert.False(loads.Ended.IsCompleted); // the running load still holds the worker
            Collect();
            Assert.False(main.IsAlive);
            Assert.False(idle.IsAlive);
            Assert.Equal(0, loads.Dropped);
            Assert.Equal(0, loads.Failed);
            Assert.Equal(0, queuedRan.Value);
            release.TrySetResult();
            await loads.Ended.OrHang("the close ended");
            Assert.Equal(0, queuedRan.Value);
            Assert.Equal(0, loads.Failed);
        }
        finally
        {
            release.TrySetResult();
            loads.Close();
            await loads.Ended.OrHang("the close");
        }
    }

    [Fact]
    public async Task EveryLoadEndsLeavingNoTimerAndNoRegistration()
    {
        var time = new CountingClock();
        var loads = new SideLoads(10, 1, Budget, FeedClock.Of(time));
        var ran = new Counter();
        try
        {
            for (var kind = 0; kind < 4; kind++)
            {
                var weak = OfferRegistering(loads, kind, ran);
                var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Assert.True(loads.Offer((_, _) =>
                {
                    barrier.TrySetResult();
                    return Task.CompletedTask;
                }));
                await barrier.Task.OrHang("the worker reached the next load");
                await CollectUntilGoneAsync(weak, $"the collection of the object registered by kind {kind}");
            }

            Assert.Equal(4, ran.Value);
            Assert.Equal(3, loads.Failed);
            loads.Close();
            await loads.Ended.OrHang("the last load ended"); // its timer goes after it has signalled
            Assert.Equal(1 + 8, time.Created); // one when the side loads is made, to check the deadline
            Assert.Equal(time.Created, time.Disposed);
        }
        finally
        {
            loads.Close();
            await loads.Ended.OrHang("the close");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Main, WeakReference Idle) OfferCapturing(SideLoads loads, Counter ran)
    {
        var main = new object();
        Assert.True(loads.Offer((_, _) =>
        {
            GC.KeepAlive(main);
            ran.Increment();
            return Task.CompletedTask;
        }));
        var idle = new object();
        Assert.True(loads.OfferWhenIdle((_, _) =>
        {
            GC.KeepAlive(idle);
            ran.Increment();
            return Task.CompletedTask;
        }));
        return (new WeakReference(main), new WeakReference(idle));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OfferRegistering(SideLoads loads, int kind, Counter ran)
    {
        var held = new object();
        if (kind == 3)
        {
            // throws from the call itself, without a task
            Assert.True(loads.Offer((_, token) =>
            {
                token.Register(static state => GC.KeepAlive(state), held);
                ran.Increment();
                throw new InvalidOperationException("from the call");
            }));
            return new WeakReference(held);
        }

        Assert.True(loads.Offer(async (_, token) =>
        {
            token.Register(static state => GC.KeepAlive(state), held);
            ran.Increment();
            switch (kind)
            {
                case 1:
                    throw new InvalidOperationException("at once");
                case 2:
                    await Task.Yield();
                    throw new InvalidOperationException("after an await");
                default:
                    await Task.CompletedTask;
                    break;
            }
        }));
        return new WeakReference(held);
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    // One collection is not enough: the thread on which the load ended can still be unwinding, and
    // its stack holds the registered object.
    private static async Task CollectUntilGoneAsync(WeakReference weak, string what)
    {
        using var stop = new CancellationTokenSource();
        var loop = Task.Run(() =>
        {
            while (weak.IsAlive && !stop.IsCancellationRequested)
            {
                Collect();
                Thread.Yield();
            }
        });
        try
        {
            await loop.OrHang(what);
        }
        finally
        {
            await stop.CancelAsync(); // when the limit ended the wait, the loop ends after its current pass
        }
    }

    private sealed class HookClock : TimeProvider
    {
        private readonly HarnessClock _time = new(split: true);
        private Action? _onTimer;

        internal Action? OnTimer
        {
            set => Volatile.Write(ref _onTimer, value);
        }

        public override DateTimeOffset GetUtcNow() => _time.GetUtcNow();

        public override long GetTimestamp() => _time.GetTimestamp();

        public override long TimestampFrequency => _time.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Exchange(ref _onTimer, null)?.Invoke();
            return _time.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class CountingClock : TimeProvider
    {
        private readonly HarnessClock _time = new(split: true);
        private int _created;
        private int _disposed;

        internal int Created => Volatile.Read(ref _created);

        internal int Disposed => Volatile.Read(ref _disposed);

        public override DateTimeOffset GetUtcNow() => _time.GetUtcNow();

        public override long GetTimestamp() => _time.GetTimestamp();

        public override long TimestampFrequency => _time.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref _created);
            return new CountedTimer(this, callback, state);
        }

        private void TimerDisposed() => Interlocked.Increment(ref _disposed);

        private sealed class CountedTimer : ITimer
        {
            private readonly CountingClock _owner;
            private TimerCallback? _callback;
            private object? _state;
            private int _disposed;

            internal CountedTimer(CountingClock owner, TimerCallback callback, object? state)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    _callback = null;
                    _state = null;
                    _owner.TimerDisposed();
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public void ArgumentsAreCheckedWhenTheSideLoadsIsMade()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SideLoads(0, 1, Budget, clock));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SideLoads(-1, 1, Budget, clock));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SideLoads(1, 0, Budget, clock));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SideLoads(1, -1, Budget, clock));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SideLoads(1, 1, TimeSpan.Zero, clock));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SideLoads(1, 1, TimeSpan.FromSeconds(-1), clock));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SideLoads(1, 1, TimeSpan.FromDays(50), clock)); // no timer is that long
        Assert.Throws<ArgumentNullException>(() => new SideLoads(1, 1, Budget, null!));
    }

    /// <summary>A clock that stands still and refuses the next timers.</summary>
    private sealed class TimerlessClock : TimeProvider
    {
        private readonly HarnessClock _time = new(split: true);
        private int _timersToFail;

        internal int TimersToFail
        {
            set => Volatile.Write(ref _timersToFail, value);
        }

        public override DateTimeOffset GetUtcNow() => _time.GetUtcNow();

        public override long GetTimestamp() => _time.GetTimestamp();

        public override long TimestampFrequency => _time.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (Interlocked.Decrement(ref _timersToFail) >= 0)
            {
                throw new InvalidOperationException("no timer");
            }

            return _time.CreateTimer(callback, state, dueTime, period);
        }
    }
}
