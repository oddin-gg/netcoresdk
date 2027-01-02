using System.Threading.Tasks.Sources;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>Loads side by side: bounded, in order, and all of them or the first failure.</summary>
public class FanOutTest
{
    private static readonly int[] Pair = [0, 1];
    private static readonly int[] Three = [0, 1, 2];

    [Fact]
    public async Task AtMostTheLimitRunAtOnceAndTheResultsKeepTheirOrder()
    {
        var fanOut = new FanOut(3);
        var running = 0;
        var most = 0;
        var items = Enumerable.Range(0, 20).ToArray();
        var gates = items
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var started = items
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var loading = fanOut.EachAsync(items, async (item, _) =>
        {
            most = Math.Max(most, Interlocked.Increment(ref running));
            started[item].TrySetResult();
            await gates[item].Task.ConfigureAwait(false);
            Interlocked.Decrement(ref running);
            return item * 2;
        }, TestContext.Current.CancellationToken).AsTask();

        Assert.Equal(3, most);
        Assert.Equal(3, Volatile.Read(ref running));
        Assert.False(started[3].Task.IsCompleted);
        for (var item = 0; item < items.Length; item++)
        {
            await started[item].Task.OrHang($"item {item} to start");
            gates[item].TrySetResult();
        }

        var doubled = await loading.OrHang("the fan-out");
        Assert.Equal(items.Select(item => item * 2), doubled);
        Assert.Equal(3, most);
        Assert.Equal(0, Volatile.Read(ref running));
    }

    [Fact]
    public async Task ASingleItemIsLoadedOnTheCallersThread()
    {
        var fanOut = new FanOut(3);
        var caller = Thread.CurrentThread;
        var one = new[] { 1 };
        var single = fanOut.EachAsync(one, (item, _) => new ValueTask<Thread>(Thread.CurrentThread),
            TestContext.Current.CancellationToken);
        Assert.True(single.IsCompletedSuccessfully);
        Assert.Equal(new[] { caller }, await single);
        var empty = fanOut.EachAsync(Array.Empty<int>(), (item, _) => new ValueTask<int>(item),
            TestContext.Current.CancellationToken);
        Assert.True(empty.IsCompletedSuccessfully);
        Assert.Empty(await empty);
    }

    [Fact]
    public async Task TheFirstFailureFailsTheWholeAtOnceAndStartsNoMore()
    {
        var started = 0;
        var fanOut = new FanOut(2);
        var items = new[] { 0, 1, 2, 3, 4 };
        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new SdkException("item 1 failed");
        var task = fanOut.EachAsync(items, async (item, _) =>
        {
            Interlocked.Increment(ref started);
            if (item == 0)
            {
                await slowGate.Task.ConfigureAwait(false);
                slowDone.TrySetResult();
                return item;
            }

            await failGate.Task.ConfigureAwait(false);
            throw failure;
        }, TestContext.Current.CancellationToken).AsTask();

        Assert.Equal(2, started);
        Assert.False(task.IsCompleted);
        failGate.TrySetResult();
        var thrown = await Assert.ThrowsAsync<SdkException>(() => task.OrHang("the fan-out"));
        Assert.Same(failure, thrown);
        Assert.Equal("item 1 failed", thrown.Message);
        Assert.Equal(2, started);
        Assert.False(slowDone.Task.IsCompleted);
        slowGate.TrySetResult();
        await slowDone.Task.OrHang("the slow load to finish");
    }

    [Fact]
    public async Task AnErrorStaysAnError()
    {
        var fanOut = new FanOut(2);
        var items = new[] { 1, 2 };
        var broken = new InvalidOperationException("broken");
        var task = fanOut.EachAsync<int, int>(items, (item, _) => throw broken,
            TestContext.Current.CancellationToken).AsTask();
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => task.OrHang("the fan-out"));
        Assert.Same(broken, thrown);
    }

    [Fact]
    public void ALimitUnderOneIsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FanOut(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FanOut(-1));
    }

    [Fact]
    public async Task AllLoadsCompleteWhenStartedCompletesSynchronously()
    {
        var fanOut = new FanOut(1);
        var caller = Thread.CurrentThread;
        var items = new[] { 1, 2, 3 };
        var expected = new[] { 2, 4, 6 };
        var threads = new List<Thread>();
        var loading = fanOut.EachAsync(items, (item, _) =>
        {
            threads.Add(Thread.CurrentThread);
            return new ValueTask<int>(item * 2);
        }, TestContext.Current.CancellationToken);
        Assert.True(loading.IsCompletedSuccessfully);
        Assert.Equal(expected, await loading);
        Assert.All(threads, thread => Assert.Same(caller, thread));
    }

    [Fact]
    public async Task ResultsKeepTheirOrderAlthoughTheLoadsFinishInReverse()
    {
        var fanOut = new FanOut(3);
        var items = new[] { 0, 1, 2 };
        var expected = new[] { 0, 10, 20 };
        var gates = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var finished = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var task = fanOut.EachAsync(items, async (item, _) =>
        {
            await gates[item].Task.ConfigureAwait(false);
            finished[item].TrySetResult();
            return item * 10;
        }, TestContext.Current.CancellationToken).AsTask();

        gates[2].TrySetResult();
        await finished[2].Task.OrHang("item 2 to finish");
        gates[1].TrySetResult();
        await finished[1].Task.OrHang("item 1 to finish");
        gates[0].TrySetResult();
        await finished[0].Task.OrHang("item 0 to finish");
        Assert.Equal(expected, await task.OrHang("the fan-out"));
    }

    [Fact]
    public async Task AWaitingItemStartsAsSoonAsAnyRunningOneEnds()
    {
        var fanOut = new FanOut(2);
        var items = new[] { 0, 1, 2 };
        var gates = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var started = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var finished = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var task = fanOut.EachAsync(items, async (item, _) =>
        {
            started[item].TrySetResult();
            await gates[item].Task.ConfigureAwait(false);
            finished[item].TrySetResult();
            return item;
        }, TestContext.Current.CancellationToken).AsTask();

        Assert.True(started[0].Task.IsCompleted);
        Assert.True(started[1].Task.IsCompleted);
        Assert.False(started[2].Task.IsCompleted);
        gates[1].TrySetResult();
        await started[2].Task.OrHang("item 2 to start");
        Assert.False(finished[0].Task.IsCompleted);
        gates[2].TrySetResult();
        gates[0].TrySetResult();
        Assert.Equal(items, await task.OrHang("the fan-out"));
    }

    [Fact]
    public async Task TheFirstFailureCancelsTheTokensGivenToLoadsAndIsWhatTheCallerSees()
    {
        var fanOut = new FanOut(2);
        var items = new[] { 0, 1, 2 };
        var started = 0;
        var tokens = new CancellationToken[3];
        var failure = new SdkException("item 1 failed");
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = fanOut.EachAsync(items, async (item, token) =>
        {
            Interlocked.Increment(ref started);
            tokens[item] = token;
            if (item == 0)
            {
                var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.Register(
                    static state => ((TaskCompletionSource)state!).TrySetCanceled(),
                    canceled);
                await canceled.Task.ConfigureAwait(false);
                return item;
            }

            await waiting.Task.ConfigureAwait(false);
            throw failure;
        }, TestContext.Current.CancellationToken).AsTask();

        Assert.Equal(2, started);
        Assert.False(task.IsCompleted);
        waiting.TrySetResult();
        var thrown = await Assert.ThrowsAsync<SdkException>(() => task.OrHang("the fan-out"));
        Assert.Same(failure, thrown);
        Assert.Equal(2, started);
        await CancelledAsync(tokens[0]);
        await CancelledAsync(tokens[1]);
    }

    [Fact]
    public async Task TheCallersCancellationEndsTheFanOutAtOnceWithItsToken()
    {
        var fanOut = new FanOut(2);
        var items = new[] { 0, 1, 2 };
        var gates = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var started = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var tokens = new CancellationToken[3];
        using var cancellation = new CancellationTokenSource();
        var task = fanOut.EachAsync(items, async (item, token) =>
        {
            tokens[item] = token;
            started[item].TrySetResult();
            await gates[item].Task.ConfigureAwait(false);
            return item;
        }, cancellation.Token).AsTask();

        Assert.True(started[0].Task.IsCompleted);
        Assert.True(started[1].Task.IsCompleted);
        Assert.False(started[2].Task.IsCompleted);
#pragma warning disable VSTHRD103 // The test cancels synchronously to check the fan-out ends at once.
        cancellation.Cancel();
#pragma warning restore VSTHRD103
        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(
            () => task.OrHang("the fan-out to end"));
        Assert.Equal(cancellation.Token, thrown.CancellationToken);
        Assert.False(started[2].Task.IsCompleted);
        await CancelledAsync(tokens[0]);
        await CancelledAsync(tokens[1]);
        gates[0].TrySetResult();
        gates[1].TrySetResult();
    }

    [Fact]
    public async Task TheCallersCancellationRunsNoContinuationOfTheFanOutOnItsThread()
    {
        var fanOut = new FanOut(2);
        var items = new[] { 0, 1 };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var task = fanOut.EachAsync(items, async (item, _) =>
        {
            started.TrySetResult();
            await gate.Task.ConfigureAwait(false);
            return item;
        }, cancellation.Token).AsTask();
        await started.Task.OrHang("the loads to start");

        using var blocking = new ManualResetEventSlim(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continuation = task.ContinueWith(
            _ =>
            {
                entered.TrySetResult();
                blocking.Wait();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        try
        {
            var cancel = Task.Run(cancellation.Cancel, TestContext.Current.CancellationToken);
            await cancel.OrHang("the Cancel to return while the continuation blocks");
            await entered.Task.OrHang("the continuation to start");
            Assert.False(continuation.IsCompleted);
        }
        finally
        {
            blocking.Set();
            gate.TrySetResult();
        }

        await continuation.OrHang("the continuation");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.OrHang("the fan-out"));
    }

    [Fact]
    public async Task ACallerThatCancelledSeesItsCancellationAlthoughALoadFailedMeanwhile()
    {
        var fanOut = new FanOut(2);
        var items = new[] { 0, 1 };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new SdkException("item 1 failed");
        using var cancellation = new CancellationTokenSource();
        var task = fanOut.EachAsync(items, async (item, _) =>
        {
            if (item == 0)
            {
                started.TrySetResult();
                return item;
            }

            await fail.Task.ConfigureAwait(false);
            throw failure;
        }, cancellation.Token).AsTask();
        await started.Task.OrHang("the first load to start");

        // Registered after the fan-out's own registration, so it runs before it: the token is
        // cancelled while this callback holds, before the fan-out's callback has run.
        using var holding = new ManualResetEventSlim(false);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellation.Token.Register(() =>
        {
            held.TrySetResult();
            holding.Wait();
        });
        try
        {
            var cancel = Task.Run(cancellation.Cancel, TestContext.Current.CancellationToken);
            await held.Task.OrHang("the holding callback to run");
            fail.TrySetResult();
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => task.OrHang("the fan-out"));
            Assert.Equal(cancellation.Token, thrown.CancellationToken);
            Assert.False(cancel.IsCompleted); // the Cancel is still held
            holding.Set();
            await cancel.OrHang("the Cancel");
        }
        finally
        {
            holding.Set();
        }
    }

    [Fact]
    public async Task ASingleItemGetsTheCallersToken()
    {
        var fanOut = new FanOut(2);
        var items = new[] { 7 };
        var expected = new[] { 7 };
        using var cancellation = new CancellationTokenSource();
        CancellationToken received = default;
        var results = await fanOut.EachAsync(items, (item, token) =>
        {
            received = token;
            return new ValueTask<int>(item);
        }, cancellation.Token);
        Assert.Equal(expected, results);
        Assert.Equal(cancellation.Token, received);
    }

    [Fact]
    public async Task EveryTaskIsObserved()
    {
        var siblingFailure = new InvalidOperationException("the abandoned load failed");
        var seen = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            foreach (var inner in args.Exception.Flatten().InnerExceptions)
            {
                if (ReferenceEquals(inner, siblingFailure))
                {
                    Interlocked.Exchange(ref seen, 1);
                }
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await FaultAbandonedLoadAsync(siblingFailure);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.Equal(0, Volatile.Read(ref seen));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [Fact]
    public async Task TheLinkedSourceIsDisposedWhenNoLoadRunsAnyMore()
    {
        var fanOut = new FanOut(2);
        var items = new[] { 0, 1 };
        var abandoned = new HeldLoad();
        CancellationToken token = default;
        var task = fanOut.EachAsync(items, (item, loadToken) =>
        {
            if (item == 0)
            {
                token = loadToken;
                return abandoned.Value;
            }

            return ValueTask.FromException<int>(new SdkException("failed"));
        }, TestContext.Current.CancellationToken).AsTask();

        await Assert.ThrowsAsync<SdkException>(() => task.OrHang("the fan-out"));
        await CancelledAsync(token);
        // A load may still wait on the token it was given: its source is there until the load ends.
        Assert.NotNull(token.WaitHandle);

        // The signal comes after the lane's continuation and its finally have returned.
        await abandoned.SetResultAsync(0);
        Assert.Throws<ObjectDisposedException>(() => token.WaitHandle);
    }

    [Fact]
    public async Task NoContinuationRunsOnTheCallersContextOrScheduler()
    {
        var testToken = TestContext.Current.CancellationToken;
        var context = new CountingSynchronizationContext();
        var scheduler = new CountingTaskScheduler();
        var items = new[] { 1, 2 };
        var expected = new[] { 1, 2 };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fanOut = new FanOut(2);
        var outer = Task.Factory.StartNew(
            () =>
            {
                var previous = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(context);
                try
                {
                    return fanOut.EachAsync(items, async (item, _) =>
                    {
                        started.TrySetResult();
                        await gate.Task.ConfigureAwait(false);
                        return item;
                    }, testToken).AsTask();
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(previous);
                }
            },
            testToken,
            TaskCreationOptions.None,
            scheduler);
        var task = await outer;
        await started.Task.OrHang("the loads to start");
        gate.TrySetResult();
        Assert.Equal(expected, await task.OrHang("the fan-out"));
        Assert.Equal(0, context.Posts);
        Assert.Equal(1, scheduler.Queued);
    }

    [Fact]
    public async Task ALoadThatThrowsInsteadOfReturningAFailedTaskFailsTheWhole()
    {
        var fanOut = new FanOut(2);
        var items = new[] { 0, 1, 2 };
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var tokens = new CancellationToken[3];
        var failure = new SdkException("thrown");
        var task = fanOut.EachAsync(items, (item, token) =>
        {
            Interlocked.Increment(ref started);
            tokens[item] = token;
            if (item == 0)
            {
                return new ValueTask<int>(gate.Task);
            }

            throw failure;
        }, TestContext.Current.CancellationToken).AsTask();

        var thrown = await Assert.ThrowsAsync<SdkException>(() => task.OrHang("the fan-out"));
        Assert.Same(failure, thrown);
        Assert.Equal(2, started);
        await CancelledAsync(tokens[0]);
        gate.SetResult(0);
    }

    [Fact]
    public async Task AnOperationCanceledExceptionOfALoadIsAFailureWhenNeitherTokenWasCancelled()
    {
        var fanOut = new FanOut(2);
        var items = new[] { 1, 2 };
        using var own = new CancellationTokenSource();
        var failure = new OperationCanceledException("the load gave up", own.Token);
        var task = fanOut.EachAsync<int, int>(items, (item, _) => throw failure,
            TestContext.Current.CancellationToken).AsTask();
        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() => task.OrHang("the fan-out"));
        Assert.Same(failure, thrown);
        Assert.Equal(own.Token, thrown.CancellationToken);
    }

    /// <summary>The waiting load ends inside the cancellation the failure causes, before anything else runs.</summary>
    [Fact]
    public async Task TheCancellationAFailureCausesDoesNotHideIt()
    {
        var fanOut = new FanOut(2);
        var failure = new SdkException("item 1 failed");
        var waiting = new TaskCompletionSource<int>();
        var task = fanOut.EachAsync(Pair, (item, token) =>
        {
            if (item == 1)
            {
                throw failure;
            }

            token.Register(() => waiting.TrySetCanceled(token));
            return new ValueTask<int>(waiting.Task);
        }, TestContext.Current.CancellationToken).AsTask();

        Assert.Same(failure, await Assert.ThrowsAsync<SdkException>(() => task.OrHang("the fan-out")));
    }

    [Fact]
    public async Task ALoadThatEndsAfterTheFailureIsFollowedByNoOther()
    {
        var fanOut = new FanOut(2);
        var started = 0;
        var slow = new HeldLoad();
        var task = fanOut.EachAsync(Three, (item, _) =>
        {
            started++;
            return item == 0 ? slow.Value : throw new SdkException("item 1 failed");
        }, TestContext.Current.CancellationToken).AsTask();
        await Assert.ThrowsAsync<SdkException>(() => task.OrHang("the fan-out"));

        // the signal comes after the lane's continuation and its finally have returned
        await slow.SetResultAsync(0);
        Assert.Equal(2, started);
    }

    [Fact]
    public async Task ALoadThatEndsInsideTheCallersCancellationIsFollowedByNoOther()
    {
        var fanOut = new FanOut(1);
        var first = new TaskCompletionSource<int>();
        var started = 0;
        using var caller = new CancellationTokenSource();
        var task = fanOut.EachAsync(Three, (item, _) =>
        {
            started++;
            return item == 0 ? new ValueTask<int>(first.Task) : new ValueTask<int>(item);
        }, caller.Token).AsTask();

        // Registered after the fan-out's own link to the token, so it runs before that link does. On a
        // pool thread there is no synchronization context: what follows the load runs in SetResult.
        using var registration = caller.Token.Register(() => first.SetResult(0));
        await Task.Run(caller.Cancel, TestContext.Current.CancellationToken).OrHang("the cancellation");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.OrHang("the fan-out"));
        Assert.Equal(1, started);
    }

    [Fact]
    public async Task AFailureAfterTheCallerLeftIsObserved()
    {
        var late = new InvalidOperationException("failed after the caller left");
        var seen = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            if (args.Exception.Flatten().InnerExceptions.Contains(late))
            {
                Interlocked.Exchange(ref seen, 1);
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await FailAfterTheCallerLeftAsync(late);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.Equal(0, Volatile.Read(ref seen));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    private static async Task FailAfterTheCallerLeftAsync(Exception late)
    {
        var abandoned = new TaskCompletionSource<int>();
        using var cancellation = new CancellationTokenSource();
        var task = new FanOut(2).EachAsync(Pair, (_, _) => new ValueTask<int>(abandoned.Task), cancellation.Token).AsTask();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.OrHang("the fan-out to end"));
        abandoned.SetException(late);
    }

    /// <summary>The failure is told first and the token cancelled then, so a test waits for it.</summary>
    private static async Task CancelledAsync(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = token.Register(() => cancelled.TrySetResult());
        await cancelled.Task.OrHang("the token to be cancelled");
    }

    private static async Task FaultAbandonedLoadAsync(Exception siblingFailure)
    {
        var abandoned = new TaskCompletionSource<int>();
        var fanOut = new FanOut(2);
        var items = new[] { 0, 1 };
        var task = fanOut.EachAsync(items, (item, _) =>
            item == 0
                ? new ValueTask<int>(abandoned.Task)
                : ValueTask.FromException<int>(new SdkException("first failed")),
            TestContext.Current.CancellationToken).AsTask();
        await Assert.ThrowsAsync<SdkException>(() => task.OrHang("the fan-out"));
        abandoned.SetException(siblingFailure);
    }

    /// <summary>
    /// A load the test ends itself: the signal completes after the awaiting lane's continuation has
    /// returned, so what follows the load is done when the signal is seen.
    /// </summary>
    private sealed class HeldLoad : IValueTaskSource<int>
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Action? _continuation;
        private bool _done;
        private int _result;

        internal ValueTask<int> Value => new(this, 0);

        internal async Task SetResultAsync(int result)
        {
            _result = result;
            _done = true;
            Action? continuation = Interlocked.Exchange(ref _continuation, null);
            continuation?.Invoke();
            await _ended.Task.OrHang("the lane to end");
        }

        public int GetResult(short token) => _result;

        public ValueTaskSourceStatus GetStatus(short token) =>
            _done ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Pending;

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) =>
            _continuation = () =>
            {
                continuation(state);
                _ended.TrySetResult();
            };
    }

    private sealed class CountingSynchronizationContext : SynchronizationContext
    {
        private int _posts;

        internal int Posts => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _posts);
            ThreadPool.QueueUserWorkItem(_ => d(state));
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _posts);
            d(state);
        }

        public override SynchronizationContext CreateCopy() => this;
    }

    private sealed class CountingTaskScheduler : TaskScheduler
    {
        private int _queued;

        internal int Queued => Volatile.Read(ref _queued);

        protected override void QueueTask(Task task)
        {
            Interlocked.Increment(ref _queued);
            ThreadPool.QueueUserWorkItem(_ => TryExecuteTask(task));
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task>? GetScheduledTasks() => null;

        protected override bool TryDequeue(Task task) => false;
    }
}
