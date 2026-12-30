using Oddin.OddsFeedSdk.Internal.Clock;
using Xunit;

namespace Oddin.OddsFeedSdk.TimingTests.Internal.Clock;

public class FeedClockTest
{
    [Fact]
    public void TheSystemClockReadsBothSidesAndTheMonotonicOneNeverGoesBack()
    {
        var clock = FeedClock.Of(TimeProvider.System);

        var first = clock.Stamp();
        var second = clock.Stamp();

        Assert.True(first.Mono > 0);
        Assert.True(second.Mono >= first.Mono);
        Assert.InRange(first.Wall - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), -5_000L, 5_000L);
    }
}
