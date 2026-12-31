namespace Oddin.OddsFeedSdk.Internal.Logging;

/// <summary>
/// Lets a repeated failure reach the log at a small, steady rate, so a failure that recurs per message,
/// per call or per tick does not flood it. The count-based form logs the first failure, then one in a
/// thousand, and the caller says how many have failed so far; the time-based form logs the first, then
/// at most once per interval. Thread-safe.
/// </summary>
internal sealed class Throttle
{
    /// <summary>The count-based form logs one in this many failures after the first.</summary>
    internal const long Every = 1_000;

    private readonly object _gate = new();
    private long _failures;
    private bool _logged;
    private long _loggedAtMillis;

    /// <summary>Counts one more failure, and returns the count; pass it to <see cref="Due"/>.</summary>
    internal long Count() => Interlocked.Increment(ref _failures);

    /// <summary>Whether the failure with this count is logged: the first, then every thousandth.</summary>
    internal static bool Due(long count) => count == 1 || count % Every == 0;

    /// <summary>Whether a failure at <paramref name="nowMillis"/> is logged: the first, then at most once per <paramref name="interval"/>.</summary>
    internal bool DueEvery(long nowMillis, TimeSpan interval)
    {
        lock (_gate)
        {
            if (_logged && nowMillis - _loggedAtMillis < interval.TotalMilliseconds)
                return false;
            _logged = true;
            _loggedAtMillis = nowMillis;
            return true;
        }
    }
}
