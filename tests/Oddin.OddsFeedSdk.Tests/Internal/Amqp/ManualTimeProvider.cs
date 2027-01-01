namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>
/// A clock whose wall time and monotonic time move separately, with timers that fire when the
/// monotonic time passes their due time.
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<ManualTimer> _timers = [];
    private readonly List<TimeSpan> _dueTimes = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> _waiters = [];
    private readonly List<(TimeSpan Due, TaskCompletionSource Signal)> _dueWaiters = [];
    private readonly List<TaskCompletionSource> _noTimersWaiters = [];
    private DateTimeOffset _wall;
    private TimeSpan _elapsed;

    internal ManualTimeProvider(DateTimeOffset start) => _wall = start;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>Applied on each read of the wall clock, as a correction of the computer's time does.</summary>
    internal TimeSpan WallJumpOnRead { get; set; }

    /// <summary>The due time of the timer with this 0-based index.</summary>
    internal TimeSpan DueTime(int index)
    {
        lock (_lock)
            return _dueTimes[index];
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

    /// <summary>
    /// Completes once no timer is pending: <c>Task.WaitAsync</c> ends the wait before it disposes its timer.
    /// </summary>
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

    /// <summary>Completes once this many timers have been created.</summary>
    internal Task WhenTimersAsync(int count)
    {
        lock (_lock)
        {
            if (_dueTimes.Count >= count)
                return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((count, signal));
            return signal.Task;
        }
    }

    /// <summary>Completes once a timer with exactly this due time has been created.</summary>
    internal Task WhenTimerDueAsync(TimeSpan due)
    {
        lock (_lock)
        {
            if (_dueTimes.Contains(due))
                return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _dueWaiters.Add((due, signal));
            return signal.Task;
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            if (WallJumpOnRead != TimeSpan.Zero)
                _wall += WallJumpOnRead;
            return _wall;
        }
    }

    public override long GetTimestamp()
    {
        lock (_lock)
            return _elapsed.Ticks;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        lock (_lock)
        {
            _timers.Add(timer);
            _dueTimes.Add(dueTime);
            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Count <= _dueTimes.Count)
                {
                    _waiters[i].Signal.TrySetResult();
                    _waiters.RemoveAt(i);
                }
            }

            for (int i = _dueWaiters.Count - 1; i >= 0; i--)
            {
                if (_dueWaiters[i].Due == dueTime)
                {
                    _dueWaiters[i].Signal.TrySetResult();
                    _dueWaiters.RemoveAt(i);
                }
            }
        }

        return timer;
    }

    internal void Advance(TimeSpan by)
    {
        List<(TimerCallback Callback, object? State)> due = [];
        lock (_lock)
        {
            _elapsed += by;
            _wall += by;
            foreach (ManualTimer timer in _timers)
            {
                if (timer.TryFire(_elapsed, out TimerCallback? callback, out object? state))
                    due.Add((callback!, state));
            }
        }

        foreach ((TimerCallback callback, object? state) in due)
            callback(state);
    }

    internal void StepWall(TimeSpan by)
    {
        lock (_lock)
            _wall += by;
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private TimeSpan _due = Timeout.InfiniteTimeSpan;
        private TimeSpan _period = Timeout.InfiniteTimeSpan;
        private bool _disposed;

        internal ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._lock)
            {
                if (_disposed)
                    return false;
                _period = period;
                _due = dueTime == Timeout.InfiniteTimeSpan ? Timeout.InfiniteTimeSpan : _owner._elapsed + dueTime;
                return true;
            }
        }

        internal bool TryFire(TimeSpan now, out TimerCallback? callback, out object? state)
        {
            callback = null;
            state = null;
            if (_disposed || _due == Timeout.InfiniteTimeSpan || now < _due)
                return false;
            callback = _callback;
            state = _state;
            _due = _period > TimeSpan.Zero && _period != Timeout.InfiniteTimeSpan ? now + _period : Timeout.InfiniteTimeSpan;
            return true;
        }

        public void Dispose()
        {
            lock (_owner._lock)
            {
                _disposed = true;
                _owner._timers.Remove(this);
                if (_owner._timers.Count > 0)
                    return;
                foreach (TaskCompletionSource signal in _owner._noTimersWaiters)
                    signal.TrySetResult();
                _owner._noTimersWaiters.Clear();
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
