namespace Oddin.OddsFeedSdk.Internal.Loader;

/// <summary>
/// The moment a piece of work must be done by. An API call has one, the HTTP client timeout from
/// when it is made, and waiting for a permit, every attempt and every pause between them all come
/// out of it.
/// </summary>
internal sealed class Deadline
{
    private readonly Func<long> _nanos;

    /// <param name="endNanos">the moment, on the clock <paramref name="nanos"/> reads</param>
    /// <param name="budget">how long it was when it was set, for messages</param>
    /// <param name="nanos">
    /// the monotonic clock in nanos it counts by: the system's monotonic clock, or the feed's clock for
    /// what the feed's loaders start, so every duration of a feed runs on one clock
    /// </param>
    internal Deadline(long endNanos, TimeSpan budget, Func<long> nanos)
    {
        ArgumentNullException.ThrowIfNull(nanos);
        EndNanos = endNanos;
        Budget = budget;
        _nanos = nanos;
    }

    /// <summary>A deadline <paramref name="budget"/> from now, on the monotonic clock <paramref name="nanos"/> reads.</summary>
    internal static Deadline In(TimeSpan budget, Func<long> nanos)
    {
        ArgumentNullException.ThrowIfNull(nanos);
        return new Deadline(nanos() + ToNanos(budget), budget, nanos);
    }

    /// <summary>The moment, on the clock the deadline counts by.</summary>
    internal long EndNanos { get; }

    /// <summary>How long the deadline was when it was set, for messages.</summary>
    internal TimeSpan Budget { get; }

    /// <summary>What is left; zero once it has passed.</summary>
    internal TimeSpan Remaining
    {
        get
        {
            var left = EndNanos - _nanos();
            return left > 0 ? TimeSpan.FromTicks(left / 100) : TimeSpan.Zero;
        }
    }

    /// <summary>Whether the moment has come or gone.</summary>
    internal bool Passed => EndNanos - _nanos() <= 0;

    /// <summary>The monotonic clock in nanos the deadline counts by.</summary>
    internal Func<long> Nanos => _nanos;

    private static long ToNanos(TimeSpan time) => time.Ticks * 100L;
}
