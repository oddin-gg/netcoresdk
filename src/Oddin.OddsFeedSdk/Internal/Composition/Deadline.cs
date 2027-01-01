using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Composition;

/// <summary>
/// One instant of the feed's monotonic clock, kept in nanoseconds: the dispatchers take their deadline in
/// milliseconds and the recovery actor in nanoseconds, and this gives both, so the two units are not mixed
/// up on the way.
/// </summary>
internal readonly record struct Deadline(long Nanos)
{
    private const long NanosInMillis = 1_000_000L;

    /// <summary>The deadline in milliseconds of the feed's monotonic clock.</summary>
    internal long Millis => Nanos / NanosInMillis;

    /// <summary>The instant <paramref name="within"/> from now, on <paramref name="clock"/>'s monotonic side.</summary>
    internal static Deadline After(FeedClock clock, TimeSpan within)
    {
        ArgumentNullException.ThrowIfNull(clock);
        return new Deadline(clock.MonoNanos() + within.Ticks * 100);
    }

    /// <summary>A deadline written in milliseconds of the feed's monotonic clock.</summary>
    internal static Deadline FromMillis(long millis) => new(millis * NanosInMillis);

    /// <summary>A deadline written in nanoseconds of the feed's monotonic clock.</summary>
    internal static Deadline FromNanos(long nanos) => new(nanos);
}
