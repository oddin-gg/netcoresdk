using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Loader;

public class DeadlineCancellationTest
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);

    [Fact]
    public void ACallbackThatRunsAfterDisposeThrowsNothing()
    {
        var time = new RecordingClock { Keep = true };
        var source = new DeadlineCancellation();
        source.CancelAfter(Budget, time);
        source.Dispose();
        Assert.Equal(1, time.Created);
        Assert.Equal(1, time.Disposed);
        Assert.Null(Record.Exception(() => time.FireKept()));
        Assert.True(source.Token.IsCancellationRequested);
    }

    [Fact]
    public void TheTimerIsMadeWithTheFlowSuppressedEvenWhenItAlreadyIs()
    {
        var time = new RecordingClock();
        using (var source = new DeadlineCancellation())
        {
            source.CancelAfter(Budget, time);
        }
        Assert.True(time.FlowSuppressed);

        var again = new RecordingClock();
        using (ExecutionContext.SuppressFlow())
        {
            using var source = new DeadlineCancellation();
            source.CancelAfter(Budget, again);
        }
        Assert.True(again.FlowSuppressed);
    }

    [Fact]
    public void DisposeDisposesTheTimerAndTakesTheRegistrationOffTheParent()
    {
        using var parent = new CancellationTokenSource();
        var time = new RecordingClock();
        var weak = CreateAndDispose(time, parent.Token);
        Collect();
        Assert.False(weak.IsAlive);
        Assert.Equal(1, time.Created);
        Assert.Equal(1, time.Disposed);
    }

    [Fact]
    public void AParentCancelledBeforeGivesACancelledToken()
    {
        using var parent = new CancellationTokenSource();
        parent.Cancel();
        using var source = new DeadlineCancellation(parent.Token);
        Assert.True(source.Token.IsCancellationRequested);
    }

    [Fact]
    public void ATimerThatCannotBeMadeLeavesNoRegistrationAfterDispose()
    {
        using var parent = new CancellationTokenSource();
        var time = new RecordingClock { FailCreate = true };
        var source = new DeadlineCancellation(parent.Token);
        Assert.Throws<InvalidOperationException>(() => source.CancelAfter(Budget, time));
        source.Dispose();
        parent.Cancel();
        Assert.False(source.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task AThrowingCallbackAtTheDeadlineOrTheCloseLeavesNoUnobservedException()
    {
        var unobserved = new ConcurrentQueue<Exception>();
        void Seen(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.ToString().Contains("deadline-cancellation", StringComparison.Ordinal))
                unobserved.Enqueue(e.Exception);
        }

        TaskScheduler.UnobservedTaskException += Seen;
        try
        {
            for (var round = 0; round < 50; round++)
            {
                var time = new HarnessClock(split: true);
                var deadline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var source = new DeadlineCancellation();
                source.CancelAfter(Budget, time);
                source.Token.Register(() =>
                {
                    deadline.TrySetResult();
                    throw new InvalidOperationException("deadline-cancellation-at-deadline");
                });
                time.AdvanceMono(Budget);
                await deadline.Task.OrHang("the callback at the deadline");
                source.Dispose();

                var closeTime = new HarnessClock(split: true);
                var loads = new SideLoads(10, 1, Budget, FeedClock.Of(closeTime));
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var atClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                loads.Offer(async (_, token) =>
                {
                    token.Register(() =>
                    {
                        atClose.TrySetResult();
                        throw new InvalidOperationException("deadline-cancellation-at-close");
                    });
                    started.TrySetResult();
                    await new TaskCompletionSource().Task.WaitAsync(token);
                });
                await started.Task.OrHang("the load started");
                loads.Close();
                await atClose.Task.OrHang("the callback at the close");
                await loads.Ended.OrHang("the load ended");
            }

            Collect();
            Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Seen;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateAndDispose(RecordingClock time, CancellationToken parent)
    {
        var source = new DeadlineCancellation(parent);
        source.CancelAfter(Budget, time);
        source.Dispose();
        return time.StateRef!;
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private sealed class RecordingClock : TimeProvider
    {
        private readonly Lock _lock = new();
        private int _created;
        private int _disposed;
        private TimerCallback? _keptCallback;
        private object? _keptState;

        internal bool Keep;
        internal bool FailCreate;
        internal bool FlowSuppressed;
        internal WeakReference? StateRef;

        internal int Created => Volatile.Read(ref _created);

        internal int Disposed => Volatile.Read(ref _disposed);

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;

        public override long GetTimestamp() => 0;

        public override long TimestampFrequency => 1_000_000_000L;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            FlowSuppressed = ExecutionContext.IsFlowSuppressed();
            if (FailCreate)
                throw new InvalidOperationException("no timer");
            lock (_lock)
            {
                StateRef = new WeakReference(state);
                if (Keep)
                {
                    _keptCallback = callback;
                    _keptState = state;
                }
            }

            Interlocked.Increment(ref _created);
            return new RecordingTimer(this, callback, state);
        }

        internal void FireKept()
        {
            TimerCallback callback;
            object? state;
            lock (_lock)
            {
                callback = _keptCallback!;
                state = _keptState;
            }

            callback(state);
        }

        internal void TimerDisposed() => Interlocked.Increment(ref _disposed);

        private sealed class RecordingTimer : ITimer
        {
            private readonly RecordingClock _owner;
            private TimerCallback? _callback;
            private object? _state;
            private int _disposed;

            internal RecordingTimer(RecordingClock owner, TimerCallback callback, object? state)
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
}
