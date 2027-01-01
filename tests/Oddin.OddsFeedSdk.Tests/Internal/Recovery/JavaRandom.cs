namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The generator of <c>java.util.Random</c>: a 48-bit linear congruential generator whose seed is
/// scrambled by an XOR with the multiplier, so that the same seed gives the same sequence as in Java.
/// </summary>
internal sealed class JavaRandom
{
    private const long Multiplier = 0x5DEECE66DL;
    private const long Addend = 0xBL;
    private const long Mask = (1L << 48) - 1;
    private const double DoubleUnit = 1.0 / (1L << 53);

    private long _seed;

    internal JavaRandom(long seed) => _seed = (seed ^ Multiplier) & Mask;

    private int Next(int bits)
    {
        _seed = unchecked((_seed * Multiplier + Addend) & Mask);
        return (int)((ulong)_seed >> (48 - bits));
    }

    internal int NextInt() => Next(32);

    internal int NextInt(int bound)
    {
        if (bound <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bound), "bound must be positive");
        }

        int r = Next(31);
        int m = bound - 1;
        if ((bound & m) == 0)
        {
            // bound is a power of two
            r = (int)(((long)bound * r) >> 31);
        }
        else
        {
            for (int u = r; unchecked(u - (r = u % bound) + m) < 0; u = Next(31))
            {
            }
        }

        return r;
    }

    internal bool NextBoolean() => Next(1) != 0;

    internal double NextDouble()
        => (((long)Next(26) << 27) + Next(27)) * DoubleUnit;
}
