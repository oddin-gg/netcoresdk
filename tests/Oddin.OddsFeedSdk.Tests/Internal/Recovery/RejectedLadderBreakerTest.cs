using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>Breaker tests for the ladder of a rejected recovery start.</summary>
public class RejectedLadderBreakerTest
{
    private static Harness Quiet(int windowMinutes) => Quiet(windowMinutes, false);

    private static Harness Quiet(int windowMinutes, bool split)
    {
        var feed = new Harness(Harness.Settings(), split, windowMinutes);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        return feed;
    }

    private static IOutbox.Call.Snapshot Reissued(Harness feed, IOutbox.Call.Snapshot previous, int seconds)
        => Reissued(feed, previous, seconds, Harness.Pre);

    private static IOutbox.Call.Snapshot Reissued(
        Harness feed, IOutbox.Call.Snapshot previous, int seconds, long producer)
    {
        feed.Advance(TimeSpan.FromSeconds(seconds));
        feed.Alive(producer);
        for (int i = 0; i < 12 && feed.LastSnapshot(producer).RequestId == previous.RequestId; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(producer);
        }

        var next = feed.LastSnapshot(producer);
        Assert.NotEqual(previous.RequestId, next.RequestId);
        return next;
    }

    private static long Ms(IOutbox.Call.Snapshot call)
        => call.After == null ? 0 : call.After.Value.ToUnixTimeMilliseconds();

    /// <summary>404, 503, 404: the reissues of a producer with no window are full snapshots after the first rejection.</summary>
    [Fact]
    public void RejectionFiveHundredRejection()
    {
        var feed = Quiet(0);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        var second = Reissued(feed, first, 5);
        // a full snapshot after the first rejection
        Assert.Null(second.After);
        feed.Refuse(second, 503);
        var third = Reissued(feed, second, 10);
        // a full snapshot again: the 503 says nothing of the start
        Assert.Null(third.After);
        feed.Refuse(third, 404);
        var fourth = Reissued(feed, third, 20);
        // a full snapshot again: a rejected full snapshot counts no step
        Assert.Null(fourth.After);
        feed.Complete(fourth, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void FiveHundredsAroundRejections()
    {
        var feed = Quiet(0);
        var r1 = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(r1, 503);
        var r2 = Reissued(feed, r1, 5);
        Assert.Equal(r1.After, r2.After);
        feed.Refuse(r2, 404);
        var r3 = Reissued(feed, r2, 10);
        // the first rejection: a full snapshot
        Assert.Null(r3.After);
        feed.Refuse(r3, 404);
        var r4 = Reissued(feed, r3, 20);
        // a full snapshot again: a rejected full snapshot counts no step
        Assert.Null(r4.After);
        feed.Complete(r4, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void ARejectedFullSnapshotKeepsBeingAFullSnapshotAndLeavesNoLadder()
    {
        var feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        // full snapshot
        Assert.Null(first.After);
        feed.Refuse(first, 404);
        var second = Reissued(feed, first, 5);
        Assert.Null(second.After);
        feed.Refuse(second, 404);
        var third = Reissued(feed, second, 10);
        Assert.Null(third.After);
        feed.Complete(third, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        // a later gap of ten days starts from its own start, as for a producer that never had a rejection
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(third.RequestId, next.RequestId);
        Assert.NotNull(next.After);
        var control = new Harness(Harness.Settings(), false, 0);
        control.Open(1, MessageInterest.AllMessages);
        control.Start();
        control.Alive(Harness.Pre);
        control.Complete(control.LastSnapshot(Harness.Pre), 1);
        control.Advance(TimeSpan.FromDays(10));
        control.Alive(Harness.Pre);
        // the same start as the control
        Assert.Equal(
            feed.Now() - Ms(next),
            control.Now() - Ms(control.LastSnapshot(Harness.Pre)));
    }

    [Fact]
    public void AnAcceptedRequestWithNoSnapshotCompleteBetweenTwoRejections()
    {
        var feed = Quiet(0);
        var r1 = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(r1, 404);
        var r2 = Reissued(feed, r1, 5);
        // the first rejection: a full snapshot
        Assert.Null(r2.After);
        feed.Accept(r2);
        long acceptedAt = feed.Now();
        // no snapshot complete: the deadline passes
        for (int i = 0; i < 400 && feed.LastSnapshot(Harness.Pre).RequestId == r2.RequestId; i++)
        {
            feed.RunWithAlives(TimeSpan.FromSeconds(1));
        }

        var r3 = feed.LastSnapshot(Harness.Pre);
        // asked again after the deadline
        Assert.NotEqual(r2.RequestId, r3.RequestId);
        // asked again by the missed snapshot complete's deadline, not by a rejection
        Assert.True(feed.Now() - acceptedAt >= (long)TimeSpan.FromMinutes(5).TotalMilliseconds);
        // the missed snapshot complete is no rejection: still a full snapshot, the first rejection still stands
        Assert.Null(r3.After);
        feed.Refuse(r3, 404);
        var r4 = Reissued(feed, r3, 10);
        // a full snapshot again: a rejected full snapshot counts no step
        Assert.Null(r4.After);
    }

    [Fact]
    public void TheCoolDownBoundaryMidLadder()
    {
        var feed = Quiet(0);
        var r1 = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(r1, 404);
        var r2 = Reissued(feed, r1, 5);
        // the first rejection: a full snapshot
        Assert.Null(r2.After);
        feed.Refuse(r2, 503);
        var r3 = Reissued(feed, r2, 10);
        feed.Refuse(r3, 503);
        var r4 = Reissued(feed, r3, 20);
        feed.Refuse(r4, 503);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        int before = feed.Snapshots(Harness.Pre).Count;
        long spent = feed.Now();
        while (feed.Now() - spent < (long)TimeSpan.FromMinutes(11).TotalMilliseconds
               && feed.Snapshots(Harness.Pre).Count == before)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
        }

        var r5 = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(r4.RequestId, r5.RequestId);
        // a full snapshot again
        Assert.Null(r5.After);
        feed.Complete(r5, 1);
        // up by the first request after the cap
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    /// <summary>The producer is disabled and enabled in the middle of the ladder.</summary>
    [Fact]
    public void AProducerDisabledAndEnabledMidLadder()
    {
        var feed = Quiet(0);
        var r1 = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(r1, 404);
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(30));
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        var r2 = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(r1.RequestId, r2.RequestId);
        // the enable's gap has no start of its own (the session took nothing of the producer): a full snapshot, which
        // asks from no start, so none the API rejected
        Assert.Null(r2.After);
        // a full snapshot the API rejects counts as no rejection of a start: it is asked for again as one
        feed.Refuse(r2, 404);
        var r3 = Reissued(feed, r2, 10);
        // a full snapshot again
        Assert.Null(r3.After);
        feed.Complete(r3, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    /// <summary>
    /// A step back of the wall clock only (the monotonic clock keeps going) after the first rejection: the reissue is
    /// a full snapshot, from no start, so it asks nothing of the producer's clock.
    /// </summary>
    [Fact]
    public void AWallClockStepBackAfterTheFirstRejection()
    {
        var feed = Quiet(0, true);
        var r1 = feed.LastSnapshot(Harness.Pre);
        Assert.NotNull(r1.After);
        feed.Refuse(r1, 404);
        feed.StepWall(TimeSpan.FromHours(-5));
        feed.Alive(Harness.Pre);
        for (int i = 0; i < 40 && feed.LastSnapshot(Harness.Pre).RequestId == r1.RequestId; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(Harness.Pre);
        }

        var r2 = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(r1.RequestId, r2.RequestId);
        Assert.Null(r2.After);
        feed.Refuse(r2, 404);
        var r3 = Reissued(feed, r2, 10);
        Assert.Null(r3.After);
    }

    /// <summary>A rejected start does not push a legitimate start of a later, unrelated gap of a window producer.</summary>
    [Fact]
    public void AnOldRejectionDoesNotMoveALaterStartOfAWindowProducer()
    {
        var refused = LostAfter(5, 1, true);
        var first = refused.LastSnapshot(Harness.Pre);
        refused.Refuse(first, 404);
        var second = Reissued(refused, first, 5);
        refused.Complete(second, 1);
        var plain = LostAfter(5, 1, true);
        plain.Advance(TimeSpan.FromSeconds(5));
        plain.Alive(Harness.Pre);
        var plainFirst = plain.LastSnapshot(Harness.Pre);
        plain.Complete(plainFirst, 1);
        // the wall clock steps back 30 minutes, the monotonic clock goes on: the next gap starts before the rejected
        // start's time
        foreach (var f in new[] { refused, plain })
        {
            f.StepWall(TimeSpan.FromMinutes(-30));
            f.Alive(Harness.Pre);
            f.Advance(TimeSpan.FromSeconds(10));
            f.Alive(Harness.Pre);
            f.Machine.SessionAlive(1, Harness.Pre, f.Now(), f.FeedClock.Stamp(), true);
            f.Advance(TimeSpan.FromSeconds(10));
            f.Machine.ChannelLost(1);
            f.Machine.ChannelReopened(1);
        }

        var a = refused.LastSnapshot(Harness.Pre);
        var b = plain.LastSnapshot(Harness.Pre);
        Assert.NotEqual(second.RequestId, a.RequestId);
        Assert.NotEqual(plainFirst.RequestId, b.RequestId);
        Assert.NotNull(a.After);
        Assert.NotNull(b.After);
        Assert.Equal(refused.Now() - Ms(a), plain.Now() - Ms(b));
    }

    private static Harness LostAfter(int tens, int minutes) => LostAfter(tens, minutes, false);

    private static Harness LostAfter(int tens, int minutes, bool split)
    {
        var feed = new Harness(Harness.Settings(), split, minutes);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        for (int i = 1; i <= tens; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
            feed.Alive(Harness.Live);
        }

        feed.Machine.SessionAlive(1, Harness.Pre, feed.Now(), feed.FeedClock.Stamp(), true);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        return feed;
    }

    [Fact]
    public void AWindowProducerAfterRefuseAndAcceptBehavesAsBefore()
    {
        var refused = LostAfter(5, 1);
        var first = refused.LastSnapshot(Harness.Pre);
        refused.Refuse(first, 404);
        var second = Reissued(refused, first, 5);
        refused.Complete(second, 1);

        var plain = LostAfter(5, 1);
        var p1 = plain.LastSnapshot(Harness.Pre);
        plain.Advance(TimeSpan.FromSeconds(5));
        plain.Alive(Harness.Pre);
        plain.Complete(p1, 1);

        for (int i = 0; i < 6; i++)
        {
            foreach (var f in new[] { refused, plain })
            {
                f.Advance(TimeSpan.FromSeconds(10));
                f.Alive(Harness.Pre);
                f.Alive(Harness.Live);
            }
        }

        foreach (var f in new[] { refused, plain })
        {
            f.Machine.SessionAlive(1, Harness.Pre, f.Now(), Stamp.Of(f.Now()), true);
            f.Machine.ChannelLost(1);
            f.Machine.ChannelReopened(1);
        }

        var a = refused.LastSnapshot(Harness.Pre);
        var b = plain.LastSnapshot(Harness.Pre);
        // the same distance back
        Assert.Equal(refused.Now() - Ms(a), plain.Now() - Ms(b));
    }

    [Fact]
    public void AWindowProducerSingleRejectionStaysOnStarts()
    {
        var feed = LostAfter(5, 1);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        var second = Reissued(feed, first, 5);
        Assert.NotNull(second.After);
        Assert.True(second.After!.Value > first.After!.Value);
        feed.Complete(second, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void AWindowZeroProducerAfterTheLadderBehavesAsBefore()
    {
        var ladder = Quiet(0);
        var l1 = ladder.LastSnapshot(Harness.Pre);
        ladder.Refuse(l1, 404);
        var l2 = Reissued(ladder, l1, 5);
        // the first rejection: a full snapshot
        Assert.Null(l2.After);
        ladder.Complete(l2, 1);
        var plain = Quiet(0);
        plain.Complete(plain.LastSnapshot(Harness.Pre), 1);
        foreach (var f in new[] { ladder, plain })
        {
            f.Advance(TimeSpan.FromDays(10));
            f.Alive(Harness.Pre);
        }

        var a = ladder.LastSnapshot(Harness.Pre);
        var b = plain.LastSnapshot(Harness.Pre);
        Assert.NotNull(a.After);
        // same distance back as one that never saw a rejection
        Assert.Equal(ladder.Now() - Ms(a), plain.Now() - Ms(b));
        // and the first rejection of this gap asks for a full snapshot again
        ladder.Refuse(a, 404);
        var a2 = Reissued(ladder, a, 5);
        // a full snapshot after the first rejection
        Assert.Null(a2.After);
    }

    [Fact]
    public void AnInactivityRearmMidLadder()
    {
        var feed = Quiet(0);
        var r1 = feed.LastSnapshot(Harness.Pre);
        int before = feed.Snapshots(Harness.Pre).Count;
        feed.Refuse(r1, 404);
        var r2 = AfterASilence(feed, r1);
        // a full snapshot after the first rejection
        Assert.Null(r2.After);
        // one request after the first, whatever the silence between
        Assert.Equal(before + 1, feed.Snapshots(Harness.Pre).Count);
        feed.Refuse(r2, 404);
        var r3 = AfterASilence(feed, r2);
        // a full snapshot again
        Assert.Null(r3.After);
        // two requests after the first, whatever the silences between
        Assert.Equal(before + 2, feed.Snapshots(Harness.Pre).Count);
    }

    /// <summary>Silent for longer than the maximum inactivity, then an alive: the producer asks again at once or at the next.</summary>
    private static IOutbox.Call.Snapshot AfterASilence(Harness feed, IOutbox.Call.Snapshot previous)
    {
        feed.Advance(TimeSpan.FromSeconds(30));
        feed.Alive(Harness.Pre);
        var next = feed.LastSnapshot(Harness.Pre);
        if (next.RequestId == previous.RequestId)
        {
            feed.Advance(TimeSpan.FromSeconds(30));
            feed.Alive(Harness.Pre);
            next = feed.LastSnapshot(Harness.Pre);
        }

        Assert.NotEqual(previous.RequestId, next.RequestId);
        return next;
    }

    /// <summary>An event recovery of the producer during its ladder asks no start and counts no rejection.</summary>
    [Fact]
    public void EventRecoveriesDuringTheLadderAreNotPartOfIt()
    {
        var feed = Quiet(0);
        var r1 = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(r1, 503);
        // an event recovery is refused by a 404 range answer: it is no rejection of the producer's start
        var reply = feed.RecoverEvent(Harness.Pre);
        var eventCall = feed.Calls.OfType<IOutbox.Call.Event>().Last();
        feed.Refuse(eventCall, 404);
        Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(reply));
        var r2 = Reissued(feed, r1, 5);
        Assert.Equal(r1.After, r2.After);
    }

    [Fact]
    public void TwoProducersHaveIndependentLadders()
    {
        var feed = Quiet(0);
        feed.Alive(Harness.Live);
        var pre1 = feed.LastSnapshot(Harness.Pre);
        var live1 = feed.LastSnapshot(Harness.Live);
        Assert.NotNull(live1.After);
        feed.Refuse(pre1, 404);
        var pre2 = Reissued(feed, pre1, 5);
        // PRE's first rejection: a full snapshot
        Assert.Null(pre2.After);
        feed.Refuse(live1, 503);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Live);
        var live2 = feed.LastSnapshot(Harness.Live);
        Assert.NotEqual(live1.RequestId, live2.RequestId);
        // LIVE's start is kept: PRE's ladder is its own
        Assert.Equal(live1.After, live2.After);
        feed.Refuse(live2, 404);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Live);
        var live3 = feed.LastSnapshot(Harness.Live);
        // LIVE's first rejection: a full snapshot
        Assert.Null(live3.After);
        feed.Refuse(pre2, 404);
        var pre3 = Reissued(feed, pre2, 10);
        // PRE's rejected full snapshot: a full snapshot again
        Assert.Null(pre3.After);
        feed.Complete(pre3, 1);
    }
}
