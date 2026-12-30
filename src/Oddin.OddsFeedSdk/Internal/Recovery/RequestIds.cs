namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>
/// Recovery request ids: from a random start in the positive 31-bit range, one up each time, and a
/// new random start on reaching the end of the range.
/// </summary>
internal sealed class RequestIds
{
    /// <summary>The largest id; the API reads request ids as 32-bit numbers.</summary>
    internal const long Max = int.MaxValue;

    private readonly Random _random;
    private long _last;

    internal RequestIds(Random random)
    {
        _random = random;
        _last = Seed();
    }

    /// <summary>The next id that <paramref name="inFlight"/> does not hold.</summary>
    internal long Next(Func<long, bool> inFlight)
    {
        do
        {
            _last = (_last >= Max ? Seed() : _last) + 1;
        } while (inFlight(_last));

        return _last;
    }

    /// <summary>One before the first id, so the first is in 1 to <see cref="Max"/>.</summary>
    private long Seed() => _random.NextInt64(Max);
}
