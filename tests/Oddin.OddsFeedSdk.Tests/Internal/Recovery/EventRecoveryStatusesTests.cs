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
    public void WithNothingKeptATickHasNothingToForget()
    {
        var statuses = new EventRecoveryStatuses(FeedClock.Following(new FixedTimeProvider()), new RecoveryCounters());

        statuses.Expire(long.MaxValue);

        Assert.Equal(0, statuses.Size());
    }

    [Fact]
    public void WithAStatusKeptForgettingIsNotWrittenYet()
    {
        var status = EventRecoveryStatus.Pending(1, 2, new URN("od:match:1"), DateTimeOffset.UnixEpoch);
        var kept = new Dictionary<long, EventRecoveryStatuses.Kept> { [1] = new(status, 0) };
        var statuses = new EventRecoveryStatuses(
            FeedClock.Following(new FixedTimeProvider()), new RecoveryCounters(), 10, kept);

        Assert.Equal(1, statuses.Size());
        Assert.Throws<NotImplementedException>(() => statuses.Expire(0));
    }

    [Fact]
    public void WhatTheEventRecoveriesNeedIsNotWrittenYet()
    {
        var statuses = new EventRecoveryStatuses(
            FeedClock.Following(new FixedTimeProvider()), new RecoveryCounters(), 10);

        Assert.Throws<NotImplementedException>(() => statuses.Get(1));
        Assert.Throws<NotImplementedException>(statuses.Abandon);
        Assert.Throws<NotImplementedException>(
            () => statuses.Pending(1, 2, new URN("od:match:1"), DateTimeOffset.UnixEpoch));
        Assert.Throws<NotImplementedException>(
            () => statuses.Ended(1, EventRecoveryStatus.State.Failed, DateTimeOffset.UnixEpoch, null, 0));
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
