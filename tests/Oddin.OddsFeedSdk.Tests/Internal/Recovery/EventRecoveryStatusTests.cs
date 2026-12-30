using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class EventRecoveryStatusTests
{
    [Fact]
    public void PendingHasNoEnd()
    {
        var startedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_000);
        var status = EventRecoveryStatus.Pending(42, 3, new URN("od:match:7"), startedAt);

        Assert.Equal(42, status.RequestId);
        Assert.Equal(3, status.ProducerId);
        Assert.Equal(new URN("od:match:7"), status.EventId);
        Assert.Equal(EventRecoveryStatus.State.Pending, status.StateValue);
        Assert.Equal(startedAt, status.StartedAt);
        Assert.Null(status.EndedAt);
        Assert.Null(status.Reason);
    }

    [Fact]
    public void EndedKeepsTheStartAndSetsTheEnd()
    {
        var startedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_000);
        var endedAt = DateTimeOffset.FromUnixTimeMilliseconds(2_000);
        var pending = EventRecoveryStatus.Pending(42, 3, new URN("od:match:7"), startedAt);
        var ended = pending.Ended(EventRecoveryStatus.State.TimedOut, endedAt, "no snapshot complete");

        Assert.Equal(42, ended.RequestId);
        Assert.Equal(3, ended.ProducerId);
        Assert.Equal(new URN("od:match:7"), ended.EventId);
        Assert.Equal(EventRecoveryStatus.State.TimedOut, ended.StateValue);
        Assert.Equal(startedAt, ended.StartedAt);
        Assert.Equal(endedAt, ended.EndedAt);
        Assert.Equal("no snapshot complete", ended.Reason);
        Assert.Equal(EventRecoveryStatus.State.Pending, pending.StateValue);
    }

    [Fact]
    public void EqualityComparesEveryField()
    {
        var startedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_000);
        var one = EventRecoveryStatus.Pending(42, 3, new URN("od:match:7"), startedAt);
        var same = EventRecoveryStatus.Pending(42, 3, new URN("od:match:7"), startedAt);
        var other = EventRecoveryStatus.Pending(43, 3, new URN("od:match:7"), startedAt);

        Assert.Equal(one, same);
        Assert.NotEqual(one, other);
    }

    [Fact]
    public void StatesAreTheFour()
    {
        Assert.Equal(
            new List<EventRecoveryStatus.State>
            {
                EventRecoveryStatus.State.Pending,
                EventRecoveryStatus.State.Completed,
                EventRecoveryStatus.State.Failed,
                EventRecoveryStatus.State.TimedOut
            },
            Enum.GetValues<EventRecoveryStatus.State>());
    }
}
