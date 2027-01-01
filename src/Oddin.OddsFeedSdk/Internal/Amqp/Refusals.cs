namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>
/// The refused logins since the last successful connection. Only refusals that have gone on for a
/// whole window, and at least a few of them, mean the refusal is for real: an auth backend being
/// deployed, a virtual host or its permissions being written, refuse for a while and then let the
/// same token in. Counted by the time, not by attempts, which the backoff spaces closer at first:
/// by the monotonic clock, so a wall clock set forward makes no refusal fatal early, nor one set
/// back postpones it. Used by the transport's loop only, so without a lock.
/// </summary>
internal sealed class Refusals
{
    private const long NanosPerTick = 100;

    private readonly int _enough;
    private readonly long _windowNanos;
    private readonly Func<long> _nanos;
    private long _first;
    private int _count;

    internal Refusals(int enough, TimeSpan window, Func<long> nanos)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(enough);
        _enough = enough;
        _windowNanos = window.Ticks * NanosPerTick;
        _nanos = nanos;
    }

    /// <summary>How many were counted since the last successful connection.</summary>
    internal int Count => _count;

    /// <summary>How long they have gone on.</summary>
    internal TimeSpan Span =>
        _count == 0 ? TimeSpan.Zero : TimeSpan.FromTicks(unchecked(_nanos() - _first) / NanosPerTick);

    /// <summary>Counts one; true once there are enough and they have gone on for the window.</summary>
    internal bool RefusedTooOften()
    {
        long now = _nanos();
        if (_count == 0)
            _first = now;
        _count++;
        // by difference only, as the monotonic clock is read
        return _count >= _enough && unchecked(now - _first) >= _windowNanos;
    }

    /// <summary>A connection succeeded: the count starts again.</summary>
    internal void Clear() => _count = 0;
}
