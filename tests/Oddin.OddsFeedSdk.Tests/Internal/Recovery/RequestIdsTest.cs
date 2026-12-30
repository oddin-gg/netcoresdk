using Oddin.OddsFeedSdk.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class RequestIdsTest
{
    [Fact]
    public void IdsStartAfterARandomSeedAndGoUpByOne()
    {
        var ids = new RequestIds(Seeds(41));
        Assert.Equal(new List<long> { 42L, 43L, 44L }, new List<long>
        {
            ids.Next(id => false),
            ids.Next(id => false),
            ids.Next(id => false)
        });
    }

    [Fact]
    public void TheEndOfTheRangeTakesANewRandomStart()
    {
        var ids = new RequestIds(Seeds(RequestIds.Max - 2, 6));
        Assert.Equal(RequestIds.Max - 1, ids.Next(id => false));
        Assert.Equal(RequestIds.Max, ids.Next(id => false));
        Assert.Equal(7, ids.Next(id => false));
    }

    [Fact]
    public void TheFirstIdOfASeedOfZeroIsOne()
    {
        Assert.Equal(1, new RequestIds(Seeds(0)).Next(id => false));
    }

    [Fact]
    public void AnIdInFlightIsSkipped()
    {
        var ids = new RequestIds(Seeds(9));
        var inFlight = new HashSet<long> { 10, 11 };
        Assert.Equal(12, ids.Next(inFlight.Contains));
    }

    [Fact]
    public void AnIdInFlightIsSkippedOnBothSidesOfTheEndOfTheRange()
    {
        var ids = new RequestIds(Seeds(RequestIds.Max - 1, 0));

        Assert.Equal(2, ids.Next(id => id is RequestIds.Max or 1));
    }

    [Fact]
    public void TheSeedIsDrawnFromThePositive31BitRange()
    {
        var bounds = new List<long>();
        var random = new FixedBoundsRandom(bounds);
        Assert.Equal(int.MaxValue, new RequestIds(random).Next(id => false));
        Assert.Equal(new List<long> { (long)int.MaxValue }, bounds);
    }

    private static QueueRandom Seeds(params long[] seeds) => new(seeds);

    private sealed class QueueRandom : Random
    {
        private readonly Queue<long> _seeds;

        internal QueueRandom(IEnumerable<long> seeds) => _seeds = new Queue<long>(seeds);

        public override long NextInt64() => throw new InvalidOperationException("an unbounded draw");

        public override long NextInt64(long maxValue)
        {
            var seed = _seeds.Dequeue();
            Assert.InRange(seed, 0L, maxValue - 1);
            return seed;
        }
    }

    private sealed class FixedBoundsRandom : Random
    {
        private readonly List<long> _bounds;

        internal FixedBoundsRandom(List<long> bounds) => _bounds = bounds;

        public override long NextInt64() => throw new InvalidOperationException("an unbounded draw");

        public override long NextInt64(long maxValue)
        {
            _bounds.Add(maxValue);
            return maxValue - 1;
        }
    }
}
