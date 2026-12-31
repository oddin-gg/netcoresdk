using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>Mutants of the ladder that the other tests of the steps of a rejected start did not tell apart.</summary>
public class RejectedLadderMutantTest
{
    private Harness feed = new();

    private IOutbox.Call.Snapshot ReissuedAfter(IOutbox.Call.Snapshot previous)
    {
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        for (int i = 0; i < 12 && feed.LastSnapshot(Harness.Pre).RequestId == previous.RequestId; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(Harness.Pre);
        }

        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(previous.RequestId, next.RequestId);
        return next;
    }

    [Fact]
    public void ARejectedFullSnapshotLeavesNoLadderForALaterOldStart()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var full = feed.LastSnapshot(Harness.Pre);
        Assert.Null(full.After);
        feed.Refuse(full, 404);
        feed.Close(1);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Open(2, MessageInterest.AllMessages);
        feed.SessionAlive(2, Harness.Pre);
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(full.RequestId, next.RequestId);
        Assert.NotNull(next.After);
        // its own start, ten days back, as with no rejection
        Assert.True(feed.Now() - next.After!.Value.ToUnixTimeMilliseconds()
                    > (long)TimeSpan.FromDays(9).TotalMilliseconds);
    }

    [Fact]
    public void ARejectedFullSnapshotIsNotTheFirstStepOfALaterGapsLadder()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var full = feed.LastSnapshot(Harness.Pre);
        Assert.Null(full.After);
        feed.Refuse(full, 404);
        feed.Close(1);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        feed.Open(2, MessageInterest.AllMessages);
        feed.SessionAlive(2, Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        var x = feed.LastSnapshot(Harness.Pre);
        for (int i = 0; i < 12 && (x.RequestId == full.RequestId || x.After == null); i++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(Harness.Pre);
            x = feed.LastSnapshot(Harness.Pre);
        }

        Assert.NotEqual(full.RequestId, x.RequestId);
        // from a start
        Assert.NotNull(x.After);
        feed.Refuse(x, 404);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        for (int i = 0; i < 12 && feed.LastSnapshot(Harness.Pre).RequestId == x.RequestId; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(Harness.Pre);
        }

        var y = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(x.RequestId, y.RequestId);
        // the first rejection of a start: a full snapshot
        Assert.Null(y.After);
    }

    /// <summary>
    /// Mutant "netAfter ignoring the count": a full snapshot after the first rejection of a producer with no window is
    /// in flight (asked for a gap of session 1's lane only, which a high priority session awaits); session 2, low
    /// priority, awaited by none, loses its queue: its gap starts where the recovery's messages begin, at the
    /// outstanding gap ten days back, nothing skipped.
    /// </summary>
    [Fact]
    public void ALaneNotAwaitedLosesFromTheStartOfAFullSnapshotOfARejectedStart()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        feed.SessionAlive(1, Harness.Pre);
        for (int i = 0; i < 86_400; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
            feed.Alive(Harness.Live);
        }

        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var first = feed.LastSnapshot(Harness.Pre);
        Assert.NotNull(first.After);
        // the lane's gap is ten days old
        Assert.True(feed.Now() - first.After!.Value.ToUnixTimeMilliseconds()
                    > (long)TimeSpan.FromDays(9).TotalMilliseconds);
        feed.Refuse(first, 404);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);
        // a full snapshot, from no start
        Assert.Null(second.After);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        long from = feed.Machine.GapFrom(2, Harness.Pre);
        // a gap
        Assert.True(from > 0);
        // the outstanding gap's ten days, nothing skipped
        Assert.True(feed.Now() - from > (long)TimeSpan.FromDays(9).TotalMilliseconds);
    }

    /// <summary>
    /// The full snapshot at the end of the steps is discarded by a session while the producer is disabled: the gap that
    /// asks for it again is a full snapshot's, not the initial snapshot interval's start, which would ask for the
    /// five minutes only and leave the older gap behind.
    /// </summary>
    [Fact]
    public void AFullSnapshotOfTheStepsThatASessionDiscardsIsAskedForAgainAsOne()
    {
        feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(5)), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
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

        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Machine.RecoveryDiscarded(1, Harness.Pre, full.RequestId);
        // it ended with the session taken out
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        // 0 is read as a cold start, the interval only; the point of a disabled producer is no later than the start a
        // cold start asks from, which here lies before the gap
        var timestamp = feed.TimestampForRecovery(Harness.Pre);
        // a restart asks from what is outstanding or earlier
        Assert.NotNull(timestamp);
        Assert.True(timestamp.Value <= first.After!.Value);
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);

        var again = feed.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(full.RequestId, again.RequestId);
        // a full snapshot again, not the initial interval
        Assert.Null(again.After);
    }

    /// <summary>
    /// The point a restart finds published after the full snapshot at the end of the steps was discarded while the
    /// producer is disabled, for a producer whose window is <paramref name="windowMinutes"/>: a gap ten days old, the initial
    /// snapshot interval of five minutes.
    /// </summary>
    private DateTimeOffset PublishedAfterADiscardedFullSnapshot(int windowMinutes)
    {
        feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(5)), false, windowMinutes);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var call = feed.LastSnapshot(Harness.Pre);
        var first = call;
        // a start, ten days back
        Assert.NotNull(first.After);
        for (int step = 0; step < 3 && call.After != null; step++)
        {
            feed.Refuse(call, 404);
            call = ReissuedAfter(call);
        }

        // the steps end in a full snapshot
        Assert.Null(call.After);
        feed.Accept(call);
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Machine.RecoveryDiscarded(1, Harness.Pre, call.RequestId);
        var published = feed.TimestampForRecovery(Harness.Pre);
        // the outstanding gap, not a cold start
        Assert.NotNull(published);
        Assert.True(published.Value <= first.After!.Value);
        return published.Value;
    }

    /// <summary>
    /// A restart of a producer with a window sets the saved point through the public setter, which takes it: the
    /// point the machine published is within the window, and is the one the feed then recovers from.
    /// </summary>
    [Fact]
    public void ThePointPublishedAfterADiscardedFullSnapshotIsTakenByTheSetterOfAProducerWithAWindow()
    {
        int window = 20 * 24 * 60;
        var published = PublishedAfterADiscardedFullSnapshot(window);

        var restarted = new ProducersType(Harness.List(window), feed.Clock);
        restarted.SetProducerRecoveryFromTimestamp(Harness.Pre, published.ToUnixTimeMilliseconds());
        // the restart recovers from it
        Assert.Equal(published.ToUnixTimeMilliseconds(), restarted.RecoveryFrom(Harness.Pre));
    }

    /// <summary>
    /// Today's behaviour, named so it is not mistaken for a guarantee: the setter rejects every past timestamp of a
    /// producer whose window is 0 (a check this change leaves as it was), so a restart that follows the documented
    /// fallback passes 0, and the point published here is not restored for such a producer.
    /// </summary>
    [Fact]
    public void ThePointPublishedAfterADiscardedFullSnapshotIsRefusedByTheSetterOfAProducerWithNoWindowAsBefore()
    {
        var published = PublishedAfterADiscardedFullSnapshot(0);

        var restarted = new ProducersType(Harness.List(0), feed.Clock);
        Assert.Throws<ArgumentException>(
            () => restarted.SetProducerRecoveryFromTimestamp(Harness.Pre, published.ToUnixTimeMilliseconds()));
        // nothing was set
        Assert.Equal(0, restarted.RecoveryFrom(Harness.Pre));
    }

    private IOutbox.Call.Snapshot FullSnapshotAfter(IOutbox.Call.Snapshot first)
    {
        // a start, ten days back
        Assert.NotNull(first.After);
        feed.Refuse(first, 404);
        var second = ReissuedAfter(first);
        feed.Refuse(second, 404);
        var full = ReissuedAfter(second);
        // the second rejection: a full snapshot
        Assert.Null(full.After);
        return full;
    }

    [Fact]
    public void AFullSnapshotOfTheStepsThatACompletedSessionDiscardsLaterIsAskedForAgainAsOneFromWhatIsOutstanding()
    {
        feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(5)), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        var full = FullSnapshotAfter(first);
        feed.Complete(full, 1);

        feed.Machine.RecoveryDiscarded(2, Harness.Pre, full.RequestId);
        var again = feed.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(full.RequestId, again.RequestId);
        // a full snapshot again
        Assert.Null(again.After);
        var timestamp = feed.TimestampForRecovery(Harness.Pre);
        // the resume point is what is outstanding or earlier, not a cold start
        Assert.NotNull(timestamp);
        Assert.True(timestamp.Value <= first.After!.Value);
    }

    [Fact]
    public void ARejectedFullSnapshotCountsNoStepWhenAGapOpensBeforeTheTickThatClearsThem()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var full = feed.LastSnapshot(Harness.Pre);
        Assert.Null(full.After);
        feed.Refuse(full, 404);
        feed.Close(1);
        feed.Open(2, MessageInterest.AllMessages);
        var start = ReissuedAfter(full);
        // the new lane's gap asks from a start
        Assert.NotNull(start.After);
        feed.Refuse(start, 404);
        var next = ReissuedAfter(start);
        // the first rejection of a start: a full snapshot
        Assert.Null(next.After);
    }
}
