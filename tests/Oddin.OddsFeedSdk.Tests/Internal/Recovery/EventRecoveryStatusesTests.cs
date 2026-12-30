using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class EventRecoveryStatusesTests
{
    [Fact]
    public void ConstantsHaveTheirValues()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), EventRecoveryStatuses.Retention);
        Assert.Equal(10_000, EventRecoveryStatuses.EndedKept);
        Assert.Equal("the feed closed", EventRecoveryStatuses.FeedClosed);
        Assert.Equal(
            "no session awaits its snapshot complete, so nothing says it arrived",
            EventRecoveryStatuses.NotAwaited);
        Assert.Equal(
            "every session that could receive the event closed before it was done",
            EventRecoveryStatuses.ReceiversGone);
    }

    [Fact]
    public void ConstructorsThrowNotImplemented()
    {
        var clock = FeedClock.Following(new FixedTimeProvider());
        var counters = new RecoveryCounters();

        Assert.Throws<NotImplementedException>(() => new EventRecoveryStatuses(clock, counters));
        Assert.Throws<NotImplementedException>(() => new EventRecoveryStatuses(clock, counters, 10));
        Assert.Throws<NotImplementedException>(
            () => new EventRecoveryStatuses(clock, counters, 10, new Dictionary<long, EventRecoveryStatuses.Kept>()));
    }

    [Fact]
    public void KeptKeepsItsFields()
    {
        var status = EventRecoveryStatus.Pending(1, 2, new URN("od:match:1"), DateTimeOffset.UnixEpoch);
        var kept = new EventRecoveryStatuses.Kept(status, 99);

        Assert.Equal(status, kept.Status);
        Assert.Equal(99, kept.EndedMono);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }
}
