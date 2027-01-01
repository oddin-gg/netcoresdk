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

    /// <summary>
    /// A started feed with session 1, the producer up, ten quiet days, and the ladder to a full snapshot. With
    /// <paramref name="lazySession"/>, session 2 opens later and takes no snapshot completes, so it owes what a recovery sends.
    /// </summary>
    private IOutbox.Call.Snapshot LadderToFullSnapshot(Harness harness, bool lazySession)
    {
        feed = harness;
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        if (lazySession)
        {
            feed.RunWithAlives(TimeSpan.FromSeconds(60));
            feed.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
            int asked = feed.Snapshots(Harness.Pre).Count;
            feed.Alive(Harness.Pre);
            feed.Advance(TimeSpan.FromSeconds(1));
            for (int i = 0; i < 20 && feed.Snapshots(Harness.Pre).Count == asked; i++)
            {
                feed.Advance(TimeSpan.FromSeconds(1));
                feed.Alive(Harness.Pre);
            }

            if (feed.Snapshots(Harness.Pre).Count > asked)
            {
                feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
            }
        }

        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        // a start, ten days back
        Assert.NotNull(first.After);
        feed.Refuse(first, 404);
        var full = ReissuedAfter(first);
        // the first rejection of a producer with no window: a full snapshot
        Assert.Null(full.After);
        return full;
    }

    [Fact]
    public void ALaneGapAskingForAFullSnapshotPublishesAFullSnapshot()
    {
        var full = LadderToFullSnapshot(new Harness(Harness.Settings(), false, 0), true);
        feed.Accept(full);
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, full.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        // session 2's lane gap asks for a full snapshot again
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));
    }

    /// <summary>
    /// A session that takes no snapshot complete still holds the messages of a completed full snapshot: a restart
    /// from the published point must ask for a full snapshot until it has processed them.
    /// </summary>
    [Fact]
    public void ALaneHoldingACompletedFullSnapshotPublishesAFullSnapshotUntilItProcessesThem()
    {
        var full = LadderToFullSnapshot(new Harness(Harness.Settings(), false, 0), true);
        feed.Accept(full);
        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        // session 2's lane may still hold the completed full snapshot's messages
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));

        feed.Clock.Advance(TimeSpan.FromMinutes(3));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        // past the mark of what the full snapshot sent: timed again
        Assert.NotNull(feed.TimestampForRecovery(Harness.Pre));
    }

    /// <summary>
    /// A genuine late start keeps the full snapshot its lane may have lost to the queue's limit: a restart from the
    /// published point must ask for a full snapshot while that late start is kept.
    /// </summary>
    [Fact]
    public void AGenuineLateStartThatKeptAFullSnapshotPublishesAFullSnapshot()
    {
        var full = LadderToFullSnapshot(new Harness(Harness.Settings(), false, 0), true);
        feed.Accept(full);
        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));

        feed.Clock.Advance(TimeSpan.FromSeconds(60));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(30));
        // session 2's lane is late, genuinely
        Assert.NotNull(feed.Machine.LateFrom(2, Harness.Pre));
        // the late start kept the full snapshot
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));
    }

    /// <summary>
    /// A producer disabled while its lane kept a full snapshot: a restart from the published point must ask for a
    /// full snapshot while it is disabled, even once the lane no longer holds the completed snapshot's messages.
    /// </summary>
    [Fact]
    public void ADisabledProducerWhoseLaneKeptAFullSnapshotPublishesAFullSnapshot()
    {
        var full = LadderToFullSnapshot(new Harness(Harness.Settings(), false, 0), true);
        feed.Accept(full);
        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));

        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Clock.Advance(TimeSpan.FromMinutes(3));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        // the disabled lane kept the full snapshot
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));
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

    [Fact]
    public void AProducerNoSessionReceivesKeepsItsPointWhileAFullSnapshotIsOwed()
    {
        long seed = Harness.StartAt.ToUnixTimeMilliseconds() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed = new Harness(Harness.Settings(), false);
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, seed);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        // the client's start
        Assert.NotNull(first.After);
        feed.Refuse(first, 404);
        var second = ReissuedAfter(first);
        feed.Refuse(second, 404);
        var full = ReissuedAfter(second);
        // a full snapshot is owed
        Assert.Null(full.After);
        feed.Close(1);
        // no session receives it: the client's start stands
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(seed), feed.TimestampForRecovery(Harness.Pre));

        feed.Unsubscribed(Harness.Pre);
        feed.Machine.Closing();
        feed.Machine.UnhandledAtClose(new Dictionary<long, long>());
        // never published, with a producer gap and facts unhandled at the close: the client's start stands
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(seed), feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void ClosingWhileAFullSnapshotIsOwedPublishesAFullSnapshot()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        // published before the obligation, without publishing while it is owed
        Assert.NotNull(feed.TimestampForRecovery(Harness.Pre));
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var first = feed.LastSnapshot(Harness.Pre);
        // a timed start
        Assert.NotNull(first.After);
        feed.Refuse(first, 404);
        var second = ReissuedAfter(first);
        feed.Refuse(second, 404);
        var full = ReissuedAfter(second);
        // a full snapshot is owed
        Assert.Null(full.After);
        feed.Close(1);

        feed.Machine.Closing();
        feed.Machine.UnhandledAtClose(new Dictionary<long, long>());
        // the producer owes a full snapshot at the close
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void DiscardingAFullSnapshotAtClosePublishesAFullSnapshot()
    {
        var full = LadderToFullSnapshot(new Harness(Harness.Settings(), false, 0), false);
        feed.Complete(full, 1);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        // the point moved on with the completion
        Assert.NotNull(feed.TimestampForRecovery(Harness.Pre));

        feed.Machine.Closing();
        feed.Machine.RecoveryDiscarded(1, Harness.Pre, full.RequestId);
        // the discarded full snapshot leaves a full snapshot owed
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void DiscardingAnInFlightFullSnapshotAtClosePublishesAFullSnapshot()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        // published before the obligation, without publishing while it is owed
        Assert.NotNull(feed.TimestampForRecovery(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(60));
        feed.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
        int asked = feed.Snapshots(Harness.Pre).Count;
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));
        for (int i = 0; i < 20 && feed.Snapshots(Harness.Pre).Count == asked; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Alive(Harness.Pre);
        }

        if (feed.Snapshots(Harness.Pre).Count > asked)
        {
            feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        }

        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        var second = ReissuedAfter(first);
        feed.Refuse(second, 404);
        var full = ReissuedAfter(second);
        // a full snapshot is owed
        Assert.Null(full.After);
        feed.Accept(full);
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, full.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        var next = feed.LastSnapshot(Harness.Pre);
        for (int i = 0; i < 24 && next.RequestId == full.RequestId; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(Harness.Pre);
            next = feed.LastSnapshot(Harness.Pre);
        }

        // asked for again
        Assert.NotEqual(full.RequestId, next.RequestId);
        // a full snapshot again from session 2's lane gap
        Assert.Null(next.After);

        feed.Machine.Closing();
        feed.Close(1);
        feed.Close(2);
        feed.Machine.RecoveryDiscarded(1, Harness.Pre, next.RequestId);
        // the discarded in-flight full snapshot leaves a full snapshot owed
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void AProducerGapAtCloseWhileAFullSnapshotIsOwedPublishesAFullSnapshot()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        Assert.NotNull(feed.TimestampForRecovery(Harness.Pre));
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        var second = ReissuedAfter(first);
        feed.Refuse(second, 404);
        var full = ReissuedAfter(second);
        // a full snapshot is owed
        Assert.Null(full.After);
        feed.Unsubscribed(Harness.Pre);

        feed.Machine.Closing();
        feed.Close(1);
        // the producer's own gap at the close while a full snapshot is owed
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void DiscardingATimedRecoveryAtClosePublishesItsStartAsBefore()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        // a timed start
        Assert.NotNull(first.After);
        feed.Complete(first, 1);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        // the point moved on with the completion
        Assert.NotNull(feed.TimestampForRecovery(Harness.Pre));

        feed.Machine.Closing();
        feed.Machine.RecoveryDiscarded(1, Harness.Pre, first.RequestId);
        // a timed request keeps its timed start
        Assert.Equal(first.After, feed.TimestampForRecovery(Harness.Pre));
    }

    /// <summary>
    /// Facts left unhandled at the close while a lane still holds a completed full snapshot: the point goes back to a
    /// full snapshot, as it does while the producer's own request rule owes one.
    /// </summary>
    [Fact]
    public void UnhandledAtCloseWhileALaneHoldsACompletedFullSnapshotPublishesAFullSnapshot()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        Assert.NotNull(feed.TimestampForRecovery(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(60));
        feed.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
        int asked = feed.Snapshots(Harness.Pre).Count;
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));
        for (int i = 0; i < 20 && feed.Snapshots(Harness.Pre).Count == asked; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Alive(Harness.Pre);
        }

        if (feed.Snapshots(Harness.Pre).Count > asked)
        {
            feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        }

        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        // a start, ten days back
        Assert.NotNull(first.After);
        feed.Refuse(first, 404);
        var full = ReissuedAfter(first);
        // the first rejection: a full snapshot
        Assert.Null(full.After);
        feed.Accept(full);
        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);

        feed.Machine.Closing();
        feed.Machine.UnhandledAtClose(new Dictionary<long, long>());
        // session 2's lane still holds the completed full snapshot
        Assert.Null(feed.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery());
    }

    /// <summary>
    /// With an initial snapshot interval, 0 is a cold start and not a full snapshot: the close keeps the timed point
    /// while a full snapshot is owed.
    /// </summary>
    [Fact]
    public void WithAnInitialSnapshotIntervalUnhandledAtCloseWhileAFullSnapshotIsOwedKeepsTheTimedPoint()
    {
        feed = new Harness(Harness.WithInitialSnapshotInterval(Interval), false);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        Assert.NotNull(feed.TimestampForRecovery(Harness.Pre));
        feed.Clock.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var first = feed.LastSnapshot(Harness.Pre);
        // a timed start inside the window
        Assert.NotNull(first.After);
        feed.Refuse(first, 404);
        var second = ReissuedAfter(first);
        // the API's range
        Assert.NotNull(second.After);
        feed.Refuse(second, 404);
        var full = ReissuedAfter(second);
        // a full snapshot is owed
        Assert.Null(full.After);
        feed.Close(1);

        feed.Machine.Closing();
        feed.Machine.UnhandledAtClose(new Dictionary<long, long>());
        var point = feed.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery();
        // with an initial snapshot interval the close keeps the timed point, not 0
        Assert.NotNull(point);
        Assert.NotEqual(0, point.Value.ToUnixTimeMilliseconds());
    }

    /// <summary>
    /// With an initial snapshot interval, the closing fallback of a producer's own gap keeps the timed point while a
    /// full snapshot is owed.
    /// </summary>
    [Fact]
    public void WithAnInitialSnapshotIntervalAProducerGapAtCloseWhileAFullSnapshotIsOwedKeepsTheTimedPoint()
    {
        feed = new Harness(Harness.WithInitialSnapshotInterval(Interval), false);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        Assert.NotNull(feed.TimestampForRecovery(Harness.Pre));
        feed.Clock.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var first = feed.LastSnapshot(Harness.Pre);
        // a timed start inside the window
        Assert.NotNull(first.After);
        feed.Refuse(first, 404);
        var second = ReissuedAfter(first);
        // the API's range
        Assert.NotNull(second.After);
        feed.Refuse(second, 404);
        var full = ReissuedAfter(second);
        // a full snapshot is owed
        Assert.Null(full.After);
        feed.Unsubscribed(Harness.Pre);

        feed.Machine.Closing();
        feed.Close(1);
        var point = feed.TimestampForRecovery(Harness.Pre);
        // with an initial snapshot interval the closing fallback keeps the timed point, not 0
        Assert.NotNull(point);
        Assert.NotEqual(0, point.Value.ToUnixTimeMilliseconds());
    }
}
