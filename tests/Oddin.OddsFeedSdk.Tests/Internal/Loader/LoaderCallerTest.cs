using System.Diagnostics.CodeAnalysis;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;
using static Oddin.OddsFeedSdk.Tests.Internal.Loader.LoaderTestSupport;

namespace Oddin.OddsFeedSdk.Tests.Internal.Loader;

/// <summary>What one caller's cancellation, timeout or blocked continuation does to the others and to the fetch.</summary>
public class LoaderCallerTest
{
    private static readonly TimeSpan DeadlineBudget = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task ACancelledCallerGetsItsOwnTokenAndTheOtherCallerTheAnswer()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var fetches = new Counter();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken fetchToken = default;
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                fetchToken = scope.Token;
                fetches.Increment();
                started.TrySetResult();
                await release.Task;
                return "value";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var cancelled = Task.Run(() => loader.LoadAsync("m1", cancellation: cancellation.Token));
            var other = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
            await joins.WaitAsync(2).OrHang("both joins");
            await started.Task.OrHang("the fetch started");
            await cancellation.CancelAsync();

            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => cancelled.OrHang("the cancelled caller"));
            Assert.Equal(cancellation.Token, failure.CancellationToken);
            Assert.False(fetchToken.IsCancellationRequested);
            Assert.False(other.IsCompleted);

            release.TrySetResult();
            Assert.Equal("value", await other.OrHang("the other caller"));
            Assert.Equal(1, fetches.Value);
            Assert.Equal(0, loader.InFlight);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ATokenCancelledAlreadyStartsNoFetch()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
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
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => loader.LoadAsync("m1", cancellation: cancellation.Token));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(0, fetches.Value);
        Assert.Equal(0, joins.Value);
        Assert.Equal(0, loader.InFlight);
        Assert.Empty(loader.Keys());
    }

    [Fact]
    public async Task TheLastCallerCancelsAndTheFetchStillFinishesAndLeavesTheMap()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var fetches = new Counter();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetchCompleted = false;
        CancellationToken fetchToken = default;
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                fetchToken = scope.Token;
                fetches.Increment();
                started.TrySetResult();
                await release.Task;
                fetchCompleted = true;
                return "value";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        using var cancellation = new CancellationTokenSource();
        var caller = Task.Run(() => loader.LoadAsync("m1", cancellation: cancellation.Token));
        await joins.WaitAsync(1).OrHang("the join");
        await started.Task.OrHang("the fetch started");
        await cancellation.CancelAsync();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => caller.OrHang("the cancelled caller"));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.False(fetchToken.IsCancellationRequested);
        Assert.Equal(1, loader.InFlight);
        Assert.Equal("m1", Assert.Single(loader.Keys()));

        var left = CountLeft(loader);
        release.TrySetResult();
        await left.WaitAsync(1).OrHang("the fetch left the map");
        Assert.True(fetchCompleted);
        Assert.Equal(0, loader.InFlight);
        Assert.Empty(loader.Keys());
    }

    [Fact]
    public async Task TheFirstCallersBlockingContinuationAfterCompletionDoesNotHoldTheCompletingThread()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        // completed without RunContinuationsAsynchronously: releasing it runs the fetch and its wrapper
        // on the completing thread
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, _) =>
            {
                started.TrySetResult();
                await release.Task;
                return "value of " + key;
            },
            TimeSpan.FromSeconds(5),
            Margin,
            clock);
        var joins = CountJoins(loader);
        var first = loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken);
        await joins.WaitAsync(1).OrHang("the first join");
        var second = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(2).OrHang("the second join");
        await started.Task.OrHang("the fetch started");
        var blocking = new BlockingContinuation();
        var continuation = blocking.Attach(first);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completer = new Thread(() =>
        {
            release.TrySetResult();
            completed.TrySetResult();
        })
        { IsBackground = true };
        completer.Start();
        try
        {
            await blocking.Started.Task.OrHang("the blocked continuation");
            await completed.Task.OrHang("the completing thread to return");
            Assert.NotEqual(completer.ManagedThreadId, await blocking.ThreadId.Task);
        }
        finally
        {
            blocking.Release.TrySetResult();
        }
        await continuation.OrHang("the continuation");
        Assert.Equal("value of m1", await first.OrHang("the first caller"));
        Assert.Equal("value of m1", await second.OrHang("the second caller"));
        Assert.Equal(0, loader.InFlight);
    }

    [Fact]
    public async Task TheFirstCallersBlockingContinuationAfterCancelDoesNotHoldTheCancellingThread()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, _) =>
            {
                started.TrySetResult();
                await release.Task;
                return "value of " + key;
            },
            TimeSpan.FromSeconds(5),
            Margin,
            clock);
        var joins = CountJoins(loader);
        using var cancellation = new CancellationTokenSource();
        var first = loader.LoadAsync("m1", cancellation: cancellation.Token);
        await joins.WaitAsync(1).OrHang("the first join");
        var second = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(2).OrHang("the second join");
        await started.Task.OrHang("the fetch started");
        var blocking = new BlockingContinuation();
        var continuation = blocking.Attach(first);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceller = new Thread(() =>
        {
            cancellation.Cancel();
            cancelled.TrySetResult();
        })
        { IsBackground = true };
        canceller.Start();
        try
        {
            await blocking.Started.Task.OrHang("the blocked continuation");
            await cancelled.Task.OrHang("the cancelling thread to return");
            Assert.NotEqual(canceller.ManagedThreadId, await blocking.ThreadId.Task);
        }
        finally
        {
            blocking.Release.TrySetResult();
        }
        await continuation.OrHang("the continuation");
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.OrHang("the cancelled caller"));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        release.TrySetResult();
        Assert.Equal("value of m1", await second.OrHang("the second caller"));
    }

    [Fact]
    public async Task TheFirstCallersBlockingContinuationAfterTheTimerDoesNotHoldTheThreadThatMovedTheClock()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        var clock = FeedClock.Of(time);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, _) =>
            {
                started.TrySetResult();
                await release.Task;
                return "value of " + key;
            },
            TimeSpan.FromSeconds(5),
            Margin,
            clock);
        var joins = CountJoins(loader);
        var within = Deadline.In(TimeSpan.FromMilliseconds(100), clock.MonoNanos);
        var first = loader.LoadAsync("m1", within, cancellation: TestContext.Current.CancellationToken);
        await joins.WaitAsync(1).OrHang("the first join");
        await started.Task.OrHang("the fetch started");
        // the fetch's own timer and the first caller's wait timer are armed
        await time.WhenTimersAsync(2).OrHang("the timers to be armed");
        var second = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(2).OrHang("the second join");
        var blocking = new BlockingContinuation();
        var continuation = blocking.Attach(first);
        var moved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mover = new Thread(() =>
        {
            time.Advance(TimeSpan.FromMilliseconds(101));
            moved.TrySetResult();
        })
        { IsBackground = true };
        mover.Start();
        try
        {
            await blocking.Started.Task.OrHang("the blocked continuation");
            await moved.Task.OrHang("the thread that moved the clock to return");
            Assert.NotEqual(mover.ManagedThreadId, await blocking.ThreadId.Task);
        }
        finally
        {
            blocking.Release.TrySetResult();
        }
        await continuation.OrHang("the continuation");
        var failure = await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the timed out caller"));
        Assert.Contains("its caller's deadline", failure.Message, StringComparison.Ordinal);
        release.TrySetResult();
        Assert.Equal("value of m1", await second.OrHang("the second caller"));
    }

    [Fact]
    public async Task LoadAsyncUnderABlockingSynchronizationContextReturns()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var loader = new Loader<string, string>(
            "match",
            (key, _) => key == "m1"
                ? Task.FromResult("value")
                : Task.FromException<string>(new CommunicationException("the fetch failed")),
            DeadlineBudget,
            Margin,
            clock);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? failure = null;
#pragma warning disable VSTHRD002 // The test calls the loader synchronously on a thread of its own, as client code does.
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new BlockingSynchronizationContext());
            try
            {
                Assert.Equal("value", loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken).GetAwaiter().GetResult());
                var thrown = Assert.Throws<CommunicationException>(
                    () => loader.LoadAsync("m2", cancellation: TestContext.Current.CancellationToken).GetAwaiter().GetResult());
                Assert.Equal("the fetch failed", thrown.Message);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                done.TrySetResult();
            }
        })
        { IsBackground = true };
#pragma warning restore VSTHRD002
        thread.Start();
        await done.Task.OrHang("the synchronous call on a blocking context");
        thread.Join();
        Assert.Null(failure);
    }

    [Fact]
    public async Task AFetchLeavesTheMapBeforeItsCallerIsTold()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, _) =>
            {
                started.TrySetResult();
                await release.Task;
                return "value of " + key;
            },
            TimeSpan.FromSeconds(5),
            Margin,
            clock);
        var caller = loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken);
        await started.Task.OrHang("the fetch started");
        var toldTooEarly = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            // while the map is locked the fetch cannot leave it, so its caller must not hear of it:
            // the round trips through the thread pool give a caller told too early the time to show it
            lock (loader.Gate)
            {
                _ = Task.Run(() => release.TrySetResult());
                using var back = new SemaphoreSlim(0);
                for (var i = 0; i < 500; i++)
                {
                    ThreadPool.QueueUserWorkItem(_ => back.Release());
                    back.Wait();
                }
                toldTooEarly.TrySetResult(caller.IsCompleted);
            }
        })
        { IsBackground = true }.Start();
        Assert.False(await toldTooEarly.Task.OrHang("the look while the map is locked"));
        Assert.Equal("value of m1", await caller.OrHang("the caller"));
        Assert.Equal(0, loader.InFlight);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the fetch waits on a token of its own, linked to the one it was given
    public async Task AFetchThatEndsByItsTokenAtTheDeadlineGivesTheFirstText(bool linkedToken)
    {
        var time = new HarnessClock(split: true);
        var clock = FeedClock.Of(time);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, scope) =>
            {
                using var own = new CancellationTokenSource();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(scope.Token, own.Token);
                started.TrySetResult();
                await new TaskCompletionSource().Task.WaitAsync(linkedToken ? linked.Token : scope.Token);
                return "never";
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var caller = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(1).OrHang("the join");
        await started.Task.OrHang("the fetch started");
        time.AdvanceMono(DeadlineBudget);
        var failure = await Assert.ThrowsAsync<CommunicationException>(() => caller.OrHang("the caller"));
        Assert.Equal("match m1 not loaded within 700 ms of its fetch starting", failure.Message);
        // the same cause as every other load that ran out of time
        var cause = Assert.IsType<TimeoutException>(failure.InnerException);
        Assert.IsAssignableFrom<OperationCanceledException>(cause.InnerException);
        Assert.Equal(0, loader.InFlight);
    }

    [Fact]
    public async Task ACallerCancelledWhileItWaitsForTheLockStartsNoFetch()
    {
        var time = new HarnessClock(split: true);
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
            FeedClock.Of(time));
        using var cancellation = new CancellationTokenSource();
        var context = new BlockedNotice();
        var asked = false;
        Task<string>? caller = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);
            caller = loader.LoadAsync("m1", null, ([MaybeNullWhen(false)] out string value) =>
            {
                asked = true;
                value = null;
                return false;
            }, cancellation.Token);
        });
        CancelOnceBlocked(loader.Gate, thread, context, cancellation);
        thread.Join();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => caller!.OrHang("the caller"));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.False(asked);
        Assert.Equal(0, fetches.Value);
        Assert.Equal(0, loader.InFlight);
        Assert.Equal(0, time.ArmedTimers());
    }

    [Fact]
    public async Task ALoadLeavesNoTimerBehindHoweverItEnds()
    {
        var time = new HarnessClock(split: true);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match", (_, _) => release.Task, DeadlineBudget, Margin, FeedClock.Of(time));
        var joins = CountJoins(loader);
        using var cancellation = new CancellationTokenSource();
        var first = loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken);
        var second = loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken);
        var cancelled = loader.LoadAsync("m1", cancellation: cancellation.Token);
        await joins.WaitAsync(3).OrHang("the three joins");
        Assert.Equal(4, time.ArmedTimers()); // one of the fetch, one of each caller

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.OrHang("the cancelled caller"));
        Assert.Equal(3, time.ArmedTimers());

        release.SetResult("value");
        Assert.Equal("value", await first.OrHang("the first caller"));
        Assert.Equal("value", await second.OrHang("the second caller"));
        Assert.Equal(0, time.ArmedTimers());

        release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        release.SetException(new InvalidOperationException("the API said no"));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken).OrHang("the failed load"));
        Assert.Equal(0, time.ArmedTimers());
    }

    [Fact]
    public async Task ACancellationExceptionOfTheFetchThatIsNotItsTokensReachesTheCallerAsItWas()
    {
        using var other = new CancellationTokenSource();
        var thrown = new OperationCanceledException("the fetch's own cancellation", other.Token);
        var loader = new Loader<string, string>(
            "match",
            (key, scope) => throw thrown,
            DeadlineBudget,
            Margin,
            FeedClock.Of(new HarnessClock(split: true)));
        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        Assert.Same(thrown, failure);
        Assert.Equal(other.Token, failure.CancellationToken);
        Assert.Equal("the fetch's own cancellation", failure.Message);
    }

    [Fact]
    public async Task HeldThatThrowsLeavesNoFlight()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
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
        var thrown = new HeldFailure("the held check failed");
        var failure = await Assert.ThrowsAsync<HeldFailure>(() => loader.LoadAsync("m1", null, ([MaybeNullWhen(false)] out string value) =>
        {
            value = null!;
            throw thrown;
        }, TestContext.Current.CancellationToken));
        Assert.Same(thrown, failure);
        Assert.Equal(0, fetches.Value);
        Assert.Equal(0, loader.InFlight);
        Assert.Empty(loader.Keys());
        Assert.Equal("value", await loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(1, fetches.Value);
    }

    [Fact]
    public async Task KeysAndInFlightShowTheFlightDuringAndAfterAFetch()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var m1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var m2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, _) =>
            {
                if (key == "m1")
                    m1Started.TrySetResult();
                else
                    m2Started.TrySetResult();
                await release.Task;
                return "value of " + key;
            },
            DeadlineBudget,
            Margin,
            clock);
        var joins = CountJoins(loader);
        var first = Task.Run(() => loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken));
        var second = Task.Run(() => loader.LoadAsync("m2", cancellation: TestContext.Current.CancellationToken));
        await joins.WaitAsync(2).OrHang("both joins");
        await m1Started.Task.OrHang("the m1 fetch started");
        await m2Started.Task.OrHang("the m2 fetch started");
        Assert.Equal(2, loader.InFlight);
        var keys = loader.Keys();
        Assert.Equal(["m1", "m2"], keys.OrderBy(key => key, StringComparer.Ordinal));

        release.TrySetResult();
        Assert.Equal("value of m1", await first.OrHang("the m1 caller"));
        Assert.Equal("value of m2", await second.OrHang("the m2 caller"));
        Assert.Equal(0, loader.InFlight);
        Assert.Empty(loader.Keys());
        Assert.Equal(["m1", "m2"], keys.OrderBy(key => key, StringComparer.Ordinal)); // a copy, not the map
    }

    private sealed class BlockingContinuation
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource<int> ThreadId { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Attach(Task task)
        {
#pragma warning disable VSTHRD002 // The continuation blocks on purpose to hold the completing thread if the caller runs on it.
            return task.ContinueWith(
                completed =>
                {
                    ThreadId.TrySetResult(Environment.CurrentManagedThreadId);
                    Started.TrySetResult();
                    Release.Task.GetAwaiter().GetResult();
                    _ = completed.Exception;
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
#pragma warning restore VSTHRD002
        }
    }

    private sealed class BlockingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
        }

        public override SynchronizationContext CreateCopy() => this;
    }

    private sealed class HeldFailure : Exception
    {
        internal HeldFailure(string message)
            : base(message)
        {
        }
    }

    /// <summary>Starts the thread while the gate is held, and cancels once the thread waits for the gate.</summary>
    private static void CancelOnceBlocked(
        Lock gate, Thread thread, BlockedNotice notice, CancellationTokenSource cancellation)
    {
        lock (gate)
        {
            thread.Start();
#pragma warning disable VSTHRD002 // An await cannot hold the lock.
            notice.Blocked.Task.OrHang("the caller to block on the lock").GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
            cancellation.Cancel();
        }
    }

    /// <summary>Tells when the thread that has it blocks on a lock.</summary>
    private sealed class BlockedNotice : SynchronizationContext
    {
        internal BlockedNotice() => SetWaitNotificationRequired();

        internal TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override int Wait(IntPtr[] waitHandles, bool waitAll, int millisecondsTimeout)
        {
            Blocked.TrySetResult();
            return WaitHelper(waitHandles, waitAll, millisecondsTimeout);
        }
    }
}
