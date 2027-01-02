namespace Oddin.OddsFeedSdk.Tests.Internal.Composition;

/// <summary>
/// A clock for the startup tests: wall time and monotonic time move together, timers fire when the test
/// moves the clock to their due time, and every timer created is numbered so a test can wait for it and
/// move the clock to its due time.
/// </summary>
internal sealed class StartupClock : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<TestTimer> _timers = [];
    private readonly List<TimeSpan> _created = [];
    private readonly List<(int Index, TaskCompletionSource<TimeSpan> Signal)> _createdWaiters = [];
    private readonly List<TaskCompletionSource> _noTimersWaiters = [];
    private DateTimeOffset _wall;
    private TimeSpan _elapsed;

    internal StartupClock(DateTimeOffset start) => _wall = start;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>How many timers were created, disposed or not.</summary>
    internal int CreatedTimers
    {
        get
        {
            lock (_lock)
                return _created.Count;
        }
    }

    /// <summary>How many timers are still pending, not disposed.</summary>
    internal int PendingTimers
    {
        get
        {
            lock (_lock)
                return _timers.Count;
        }
    }

    /// <summary>Completes when no timer is pending.</summary>
    internal Task WhenNoTimersAsync()
    {
        lock (_lock)
        {
            if (_timers.Count == 0)
                return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _noTimersWaiters.Add(signal);
            return signal.Task;
        }
    }

    /// <summary>The absolute time the timer with this 0-based creation index is due, once it was created.</summary>
    internal Task<TimeSpan> WaitForTimerAsync(int index)
    {
        lock (_lock)
        {
            if (_created.Count > index)
                return Task.FromResult(_created[index]);
            var signal = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
            _createdWaiters.Add((index, signal));
            return signal.Task;
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
            return _wall;
    }

    public override long GetTimestamp()
    {
        lock (_lock)
            return _elapsed.Ticks;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new TestTimer(this, callback, state);
        timer.Change(dueTime, period);
        lock (_lock)
        {
            _timers.Add(timer);
            var dueAt = dueTime == Timeout.InfiniteTimeSpan ? TimeSpan.MaxValue : _elapsed + dueTime;
            _created.Add(dueAt);
            var index = _created.Count - 1;
            for (var i = _createdWaiters.Count - 1; i >= 0; i--)
            {
                if (_createdWaiters[i].Index <= index)
                {
                    _createdWaiters[i].Signal.TrySetResult(_created[_createdWaiters[i].Index]);
                    _createdWaiters.RemoveAt(i);
                }
            }
        }

        return timer;
    }

    /// <summary>Moves the clock forward by <paramref name="by"/>, firing the timers that fall due.</summary>
    internal void Advance(TimeSpan by)
    {
        TimeSpan target;
        lock (_lock)
            target = _elapsed + by;
        AdvanceTo(target);
    }

    /// <summary>Moves the clock to <paramref name="target"/> on the monotonic side, firing the timers in due order.</summary>
    internal void AdvanceTo(TimeSpan target)
    {
        while (true)
        {
            List<(TimerCallback Callback, object? State)> due = [];
            lock (_lock)
            {
                TimeSpan? next = null;
                foreach (TestTimer timer in _timers)
                {
                    if (timer.DueAt is { } dueAt && dueAt <= target && (next is null || dueAt < next))
                        next = dueAt;
                }

                if (next is null)
                {
                    if (target > _elapsed)
                    {
                        _wall += target - _elapsed;
                        _elapsed = target;
                    }

                    return;
                }

                if (next.Value > _elapsed)
                {
                    _wall += next.Value - _elapsed;
                    _elapsed = next.Value;
                }

                foreach (TestTimer timer in _timers.ToArray())
                {
                    if (timer.DueAt is { } dueAt && dueAt <= _elapsed)
                    {
                        timer.DueAt = timer.Period > TimeSpan.Zero && timer.Period != Timeout.InfiniteTimeSpan
                            ? _elapsed + timer.Period
                            : null;
                        due.Add((timer.Callback, timer.State));
                    }
                }
            }

            foreach ((TimerCallback callback, object? state) in due)
                callback(state);
        }
    }

    private void Removed(TestTimer timer)
    {
        List<TaskCompletionSource>? none = null;
        lock (_lock)
        {
            _timers.Remove(timer);
            if (_timers.Count == 0)
            {
                none = [.. _noTimersWaiters];
                _noTimersWaiters.Clear();
            }
        }

        if (none is not null)
        {
            foreach (TaskCompletionSource signal in none)
                signal.TrySetResult();
        }
    }

    private sealed class TestTimer : ITimer
    {
        private readonly StartupClock _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private bool _disposed;

        internal TestTimer(StartupClock owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
        }

        internal TimerCallback Callback => _callback;

        internal object? State => _state;

        internal TimeSpan? DueAt { get; set; }

        internal TimeSpan Period { get; private set; } = Timeout.InfiniteTimeSpan;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._lock)
            {
                if (_disposed)
                    return false;
                Period = period;
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : _owner._elapsed + dueTime;
                return true;
            }
        }

        public void Dispose()
        {
            lock (_owner._lock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                DueAt = null;
            }

            _owner.Removed(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
