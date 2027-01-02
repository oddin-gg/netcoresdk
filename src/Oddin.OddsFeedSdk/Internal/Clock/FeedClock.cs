using System.Globalization;

namespace Oddin.OddsFeedSdk.Internal.Clock;

/// <summary>
/// The feed's clock: the wall side is what the SDK publishes and compares with a producer's
/// timestamps, the monotonic side measures durations between local events.
/// </summary>
internal sealed class FeedClock
{
    private const long MillisInNanos = 1_000_000L;
    private const long NanosInSecond = 1_000_000_000L;

    private readonly TimeProvider _wall;
    private readonly Func<long> _monoNanos;

    private FeedClock(TimeProvider wall, Func<long> monoNanos)
    {
        _wall = wall;
        _monoNanos = monoNanos;
    }

    /// <summary>
    /// A clock over a time provider: the wall side is <see cref="TimeProvider.GetUtcNow"/> and the
    /// monotonic side is <see cref="TimeProvider.GetTimestamp"/> rebased to start at 1 millisecond.
    /// </summary>
    internal static FeedClock Of(TimeProvider wall)
    {
        var origin = wall.GetTimestamp();
        var frequency = wall.TimestampFrequency;
        return new FeedClock(wall, () =>
        {
            var delta = unchecked(wall.GetTimestamp() - origin);
            var nanos = (Int128)delta * NanosInSecond / frequency;
            return unchecked((long)nanos) + MillisInNanos;
        });
    }

    /// <summary>
    /// For a test: a clock whose monotonic side is the millis of the given one, not rebased, so the
    /// two sides move together and read the same number.
    /// </summary>
    internal static FeedClock Following(TimeProvider clock)
    {
        return new FeedClock(clock, () => clock.GetUtcNow().ToUnixTimeMilliseconds() * MillisInNanos);
    }

    /// <summary>The wall clock.</summary>
    internal TimeProvider Wall() => _wall;

    /// <summary>Epoch millis by the wall clock.</summary>
    internal long WallMillis() => _wall.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Millis on the monotonic clock, at least 1; only a difference of two means anything.</summary>
    internal long MonoMillis() => FloorDiv(_monoNanos(), MillisInNanos);

    /// <summary>Nanos on the monotonic clock, at least 1 millisecond.</summary>
    internal long MonoNanos() => _monoNanos();

    /// <summary>Both readings, one right after the other.</summary>
    internal Stamp Stamp() => new(WallMillis(), MonoMillis());

    /// <summary>A reading of <see cref="WallMillis"/> as text for a message, in UTC.</summary>
    internal static string WallText(long wallMillis)
        => DateTimeOffset.FromUnixTimeMilliseconds(wallMillis)
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static long FloorDiv(long a, long b)
    {
        var q = a / b;
        if (a % b != 0 && (a < 0) != (b < 0))
        {
            q--;
        }

        return q;
    }
}
