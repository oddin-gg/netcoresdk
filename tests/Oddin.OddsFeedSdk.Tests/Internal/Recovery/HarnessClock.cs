namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// A clock the test moves. In following mode the monotonic side is the wall's millis; in split mode
/// it is a source of its own that starts at another number. An actor's thread may read it while the test moves it.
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
            return _split ? _monoNanos : _now.ToUnixTimeMilliseconds() * NanosPerMilli;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => throw new NotSupportedException("the harness clock has no timers");

    internal void Advance(TimeSpan by)
    {
        lock (_lock)
        {
            _now = _now.Add(by);
            _monoNanos += by.Ticks * NanosPerTick;
        }
    }

    internal void StepWall(TimeSpan by)
    {
        lock (_lock)
        {
            _now = _now.Add(by);
        }
    }

    internal void AdvanceMono(TimeSpan by)
    {
        lock (_lock)
        {
            _monoNanos += by.Ticks * NanosPerTick;
        }
    }
}
