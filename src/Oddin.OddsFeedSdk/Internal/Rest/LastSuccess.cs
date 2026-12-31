namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>
/// When the API last answered any call of the feed with success, on the monotonic clock in
/// milliseconds; 0 for never. Only grows, and safe from any thread without a lock.
/// </summary>
internal sealed class LastSuccess
{
    private long _atMono;

    /// <summary>Millis on the monotonic clock of the last success; 0 for never.</summary>
    internal long AtMono => Interlocked.Read(ref _atMono);

    /// <summary>Records a success at <paramref name="atMono"/>; the value only grows.</summary>
    internal void Record(long atMono)
    {
        while (true)
        {
            var current = Interlocked.Read(ref _atMono);
            if (atMono <= current)
                return;
            if (Interlocked.CompareExchange(ref _atMono, atMono, current) == current)
                return;
        }
    }
}
