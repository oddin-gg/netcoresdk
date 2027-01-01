namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// A clock the test moves. In following mode the monotonic side is the wall's millis; in split mode
/// it is a source of its own that starts at another number. An actor's thread may read it while the test moves it.
/// One-shot timers fire on the thread that advances the clock, once the monotonic side passes their due time.
/// </summary>
internal sealed class HarnessClock : TimeProvider
{
    private const long NanosPerTick = 100L;
    private const long NanosPerMilli = 1_000_000L;

    private readonly bool _split;
    private readonly Lock _lock = new();
    private DateTimeOffset _now = Harness.StartAt;
    private long _monoNanos = 5_000_000_000L;
    private bool _throwOnce;
    private readonly List<HarnessTimer> _timers = new();
    private int _armedTimers;
    private TaskCompletionSource? _timerArmed;

    internal HarnessClock(bool split) => _split = split;

    public override long TimestampFrequency => 1_000_000_000L;

    /// <summary>The next reading of the wall clock fails once, as a clock that throws while a fact is handled.</summary>
    internal void ThrowOnceOnGetUtcNow()
    {
        lock (_lock)
        {
            _throwOnce = true;
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            if (_throwOnce)
            {
                _throwOnce = false;
                throw new InvalidOperationException("the clock failed once");
            }

            return _now;
        }
    }

    public override long GetTimestamp()
    {
        lock (_lock)
        {
            return NowMonoLocked();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (period != Timeout.InfiniteTimeSpan)
        {
            throw new NotSupportedException("the harness clock has no periodic timers");
        }

        var timer = new HarnessTimer(this, callback, state);
        lock (_lock)
        {
            ArmLocked(timer, dueTime);
            _timers.Add(timer);
        }

        return timer;
    }

    internal void Advance(TimeSpan by) => Move(by, true, true);

    internal void StepWall(TimeSpan by) => Move(by, true, false);

    internal void AdvanceMono(TimeSpan by) => Move(by, false, true);

    /// <summary>How many one-shot timers are armed and have not fired or been disposed.</summary>
    internal int ArmedTimers()
    {
        lock (_lock)
        {
            return _armedTimers;
        }
    }

    /// <summary>Completes once a timer is armed, for a test that advances the clock to fire it.</summary>
    internal Task WaitForArmedTimerAsync()
    {
        lock (_lock)
        {
            if (_armedTimers > 0)
            {
                return Task.CompletedTask;
            }

            _timerArmed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _timerArmed.Task;
        }
    }

    internal bool ChangeTimer(HarnessTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        if (period != Timeout.InfiniteTimeSpan)
        {
            throw new NotSupportedException("the harness clock has no periodic timers");
        }

        lock (_lock)
        {
            if (timer.Disposed)
            {
                return false;
            }

            ArmLocked(timer, dueTime);
            return true;
        }
    }

    internal void DisposeTimer(HarnessTimer timer)
    {
        lock (_lock)
        {
            if (timer.Disposed)
            {
                return;
            }

            timer.Disposed = true;
            if (timer.Armed)
            {
                timer.Armed = false;
                _armedTimers--;
            }

            _timers.Remove(timer);
        }
    }

    private void ArmLocked(HarnessTimer timer, TimeSpan dueTime)
    {
        // as the system's timers
        ArgumentOutOfRangeException.ThrowIfGreaterThan(dueTime, TimeSpan.FromMilliseconds(uint.MaxValue - 1));
        if (timer.Armed)
        {
            timer.Armed = false;
            _armedTimers--;
        }

        if (dueTime == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        long nanos = dueTime.Ticks * NanosPerTick;
        timer.DueNanos = NowMonoLocked() + Math.Max(0, nanos);
        timer.Armed = true;
        _armedTimers++;
        _timerArmed?.TrySetResult();
        _timerArmed = null;
    }

    private long NowMonoLocked()
        => _split ? _monoNanos : _now.ToUnixTimeMilliseconds() * NanosPerMilli;

    private void Move(TimeSpan by, bool wall, bool mono)
    {
        List<HarnessTimer>? due = null;
        lock (_lock)
        {
            if (wall)
            {
                _now = _now.Add(by);
            }

            if (mono)
            {
                _monoNanos += by.Ticks * NanosPerTick;
            }

            long now = NowMonoLocked();
            foreach (HarnessTimer timer in _timers)
            {
                if (timer.Armed && timer.DueNanos - now <= 0)
                {
                    timer.Armed = false;
                    _armedTimers--;
                    (due ??= new List<HarnessTimer>()).Add(timer);
                }
            }
        }

        if (due != null)
        {
            foreach (HarnessTimer timer in due)
            {
                timer.Callback(timer.State);
            }
        }
    }

    internal sealed class HarnessTimer : ITimer
    {
        private readonly HarnessClock _clock;

        internal HarnessTimer(HarnessClock clock, TimerCallback callback, object? state)
        {
            _clock = clock;
            Callback = callback;
            State = state;
        }

        internal TimerCallback Callback { get; }

        internal object? State { get; }

        internal long DueNanos { get; set; }

        internal bool Armed { get; set; }

        internal bool Disposed { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period) => _clock.ChangeTimer(this, dueTime, period);

        public void Dispose() => _clock.DisposeTimer(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
