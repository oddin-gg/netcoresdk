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
    public void PendingAndEndedRecordTheStatus()
    {
        var statuses = new EventRecoveryStatuses(FeedClock.Following(new FixedTimeProvider()), new RecoveryCounters());
        var at = DateTimeOffset.UnixEpoch;

        statuses.Pending(1, 2, new URN("od:match:1"), at);
        EventRecoveryStatus pending = statuses.Get(1)!;
        Assert.Equal(EventRecoveryStatus.State.Pending, pending.StateValue);
        Assert.Null(pending.EndedAt);

        statuses.Ended(1, EventRecoveryStatus.State.Completed, at, null, 0);
        EventRecoveryStatus ended = statuses.Get(1)!;
        Assert.Equal(EventRecoveryStatus.State.Completed, ended.StateValue);
        Assert.Equal(at, ended.EndedAt);
    }

    [Fact]
    public void ExpireForgetsAnEndedStatusPastRetention()
    {
        var statuses = new EventRecoveryStatuses(FeedClock.Following(new FixedTimeProvider()), new RecoveryCounters());
        var at = DateTimeOffset.UnixEpoch;
        statuses.Pending(1, 2, new URN("od:match:1"), at);
        statuses.Ended(1, EventRecoveryStatus.State.Failed, at, "refused", 0);

        statuses.Expire(EventRecoveryStatuses.Retention.Ticks / TimeSpan.TicksPerMillisecond);
        Assert.Equal(1, statuses.Size());

        statuses.Expire(EventRecoveryStatuses.Retention.Ticks / TimeSpan.TicksPerMillisecond + 1);
        Assert.Equal(0, statuses.Size());
        Assert.Null(statuses.Get(1));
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
