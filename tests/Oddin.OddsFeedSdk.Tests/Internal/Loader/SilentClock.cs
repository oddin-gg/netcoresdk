namespace Oddin.OddsFeedSdk.Tests.Internal.Loader;

/// <summary>A clock whose timers fire only when the test says so; only the test moves it.</summary>
internal sealed class SilentClock : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<SilentTimer> _timers = [];
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public override DateTimeOffset GetUtcNow() => new(DateTimeOffset.UnixEpoch.Ticks + GetTimestamp(), TimeSpan.Zero);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new SilentTimer(this, callback, state, dueTime);
        lock (_lock)
            _timers.Add(timer);
        return timer;
    }

    internal void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);

    /// <summary>Fires the one armed timer made with <paramref name="dueTime"/>, on this thread and without moving the clock.</summary>
    internal void Fire(TimeSpan dueTime)
    {
        SilentTimer? found = null;
        lock (_lock)
        {
            foreach (var timer in _timers)
            {
                if (timer.DueTime != dueTime)
                    continue;
                if (found is not null)
                    throw new InvalidOperationException("more than one timer has the due time " + dueTime);
                found = timer;
            }

            if (found is null)
                throw new InvalidOperationException("no timer has the due time " + dueTime);
            _timers.Remove(found);
        }

        found.Callback(found.State);
    }

    private void Remove(SilentTimer timer)
    {
        lock (_lock)
            _timers.Remove(timer);
    }

    private sealed class SilentTimer : ITimer
    {
        private readonly SilentClock _clock;

        internal SilentTimer(SilentClock clock, TimerCallback callback, object? state, TimeSpan dueTime)
        {
            _clock = clock;
            Callback = callback;
            State = state;
            DueTime = dueTime;
        }

        internal TimerCallback Callback { get; }

        internal object? State { get; }

        internal TimeSpan DueTime { get; }

        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose() => _clock.Remove(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
