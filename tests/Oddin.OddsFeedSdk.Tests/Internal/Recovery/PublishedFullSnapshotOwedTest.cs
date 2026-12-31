using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The published resume point while the producer owes a full snapshot: a restart from it asks for the full snapshot,
/// not a timed recovery that would miss what the full snapshot owes.
/// </summary>
public class PublishedFullSnapshotOwedTest
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private Harness feed = new();

    private IOutbox.Call.Snapshot ReissuedAfter(IOutbox.Call.Snapshot previous)
    {
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        for (int i = 0; i < 24 && feed.LastSnapshot(Harness.Pre).RequestId == previous.RequestId; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(Harness.Pre);
        }

        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(previous.RequestId, next.RequestId);
        return next;
    }

    [Fact]
    public void AFullSnapshotOwedAfterRejectionsPublishesAFullSnapshotAndTimesAgainOnceItCompletes()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        // a start, ten days back
        Assert.NotNull(first.After);
        // a timed point before the rejections
        Assert.NotNull(feed.TimestampForRecovery(Harness.Pre));
        feed.Refuse(first, 404);
        // right after the first rejection, before the clock moves: a full snapshot is owed
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));
        var full = ReissuedAfter(first);
        // the first rejection: a full snapshot
        Assert.Null(full.After);
        // a full snapshot is owed: a restart asks for one
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));

        feed.Refuse(full, 404);
        // still a full snapshot after a failed full snapshot
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));
        var retry = ReissuedAfter(full);
        // a failed full snapshot is asked again as one
        Assert.Null(retry.After);
        // still a full snapshot while the retry is in flight
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));

        feed.Complete(retry, 1);
        // timed again once the full snapshot completed while open
        Assert.NotNull(feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void AFullSnapshotOwedWithAnInitialSnapshotIntervalKeepsTheTimedPoint()
    {
        feed = new Harness(Harness.WithInitialSnapshotInterval(Interval), false);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        // uptime longer than the producer's window, with the producer alive up to now
        feed.Clock.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var first = feed.LastSnapshot(Harness.Pre);
        // a timed start inside the window
        Assert.NotNull(first.After);
        var coldStart = Harness.StartAt.Subtract(Interval);
        var timed = feed.TimestampForRecovery(Harness.Pre);
        // the timed outstanding point, after a cold start at the feed's start
        Assert.NotNull(timed);
        Assert.True(timed.Value > coldStart);
        feed.Refuse(first, 404);
        var second = ReissuedAfter(first);
        // the API's range
        Assert.NotNull(second.After);
        feed.Refuse(second, 404);
        var full = ReissuedAfter(second);
        // the second rejection: a full snapshot
        Assert.Null(full.After);
        var point = feed.TimestampForRecovery(Harness.Pre);
        // with an initial snapshot interval the point stays the timed one it is without the rule
        Assert.NotNull(point);
        Assert.True(point.Value > coldStart);
        Assert.Equal(timed, point);
    }
}
