namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// A clock whose wall and monotonic readings move separately, as a test needs them: the wall side in
/// millis, the monotonic side in nanos.
/// </summary>
internal sealed class SplitClock : TimeProvider
{
    private long _wall;
    private long _nanos;

    internal SplitClock(long wall = 0, long nanos = 0)
    {
        _wall = wall;
        _nanos = nanos;
    }

    public override long TimestampFrequency => 1_000_000_000L;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(_wall);

    public override long GetTimestamp() => _nanos;

    internal long Wall
    {
        get => _wall;
        set => _wall = value;
    }

    internal long Nanos
    {
        get => _nanos;
        set => _nanos = value;
    }

    internal void AdvanceMono(TimeSpan by) => _nanos += by.Ticks * 100L;

    internal void StepWall(TimeSpan by) => _wall += by.Ticks / TimeSpan.TicksPerMillisecond;

    internal void Advance(TimeSpan by)
    {
        _wall += by.Ticks / TimeSpan.TicksPerMillisecond;
        _nanos += by.Ticks * 100L;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => new NeverTimer();

    private sealed class NeverTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
