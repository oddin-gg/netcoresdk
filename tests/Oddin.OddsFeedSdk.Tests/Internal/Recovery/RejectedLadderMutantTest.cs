using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>Mutants of the ladder that the other tests of the steps of a rejected start did not tell apart.</summary>
public class RejectedLadderMutantTest
{
    private static readonly TimeSpan LateBy = TimeSpan.FromSeconds(25);

    private Harness feed = new();

    private bool Tenth() => (feed.Clock.GetUtcNow() - Harness.StartAt).Ticks / TimeSpan.TicksPerSecond % 10 == 0;

    private void LateFor(TimeSpan d)
    {
        for (long second = 0; second < d.TotalSeconds; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.LiveMessage(1, Harness.Pre, LateBy);
            feed.Machine.Tick();
        }
    }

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

    /// <summary>
    /// Mutant "no clear in the nothing-missing branch": a delay recovery of a producer that is down for the processing
    /// delay is rejected, and nothing is missing when the answer comes (the session closed): the producer stays down for
    /// that cause, so no re-arm clears the count. The next gap, ten days old, must ask from its own start.
    /// </summary>
    private IOutbox.Call.Snapshot NextGapAfterADelayRecovery(bool rejected)
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        LateFor(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var delay = feed.LastSnapshot(Harness.Pre);
        if (rejected)
        {
            feed.Close(1);
            feed.Refuse(delay, 404);
        }
        else
        {
            feed.Close(1);
            feed.Complete(delay);
        }

        feed.Open(2, MessageInterest.AllMessages);
        feed.Alive(Harness.Pre);
        feed.SessionAlive(2, Harness.Pre);
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        return feed.LastSnapshot(Harness.Pre);
    }

    [Fact]
    public void NothingMissingBranchWhileDownForTheProcessingDelay()
    {
        var rejected = NextGapAfterADelayRecovery(true);
        long rejectedAge = rejected.After == null
            ? -1
            : feed.Now() - rejected.After.Value.ToUnixTimeMilliseconds();
        var control = NextGapAfterADelayRecovery(false);
        long controlAge = control.After == null
            ? -1
            : feed.Now() - control.After.Value.ToUnixTimeMilliseconds();
        Assert.NotNull(rejected.After);
        Assert.NotNull(control.After);
        // the same start as when nothing was rejected
        Assert.Equal(controlAge, rejectedAge);
    }

    /// <summary>
    /// The count must also be gone when the gaps go away while the producer waits out a backoff (no request in flight):
    /// a session closes after a rejection, the producer is down for the processing delay, so no re-arm follows.
    /// </summary>
    private IOutbox.Call.Snapshot NextGapAfterAClosingInTheBackoff(bool rejected)
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        LateFor(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var delay = feed.LastSnapshot(Harness.Pre);
        if (rejected)
        {
            feed.Refuse(delay, 404);
        }
        else
        {
            feed.Complete(delay, 1);
        }

        feed.Close(1);
        feed.Advance(TimeSpan.FromSeconds(30));
        feed.Open(2, MessageInterest.AllMessages);
        feed.Alive(Harness.Pre);
        feed.SessionAlive(2, Harness.Pre);
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        return feed.LastSnapshot(Harness.Pre);
    }

    [Fact]
    public void ASessionClosingInTheBackoffAfterARejectionLeavesNoSteps()
    {
        var rejected = NextGapAfterAClosingInTheBackoff(true);
        long rejectedAge =
            rejected.After == null ? -1 : feed.Now() - rejected.After.Value.ToUnixTimeMilliseconds();
        var control = NextGapAfterAClosingInTheBackoff(false);
        long controlAge =
            control.After == null ? -1 : feed.Now() - control.After.Value.ToUnixTimeMilliseconds();
        Assert.NotNull(rejected.After);
        Assert.NotNull(control.After);
        // the same start as when nothing was rejected
        Assert.Equal(controlAge, rejectedAge);
    }

    /// <summary>
    /// Mutant "no clear in the nothing-missing branch", without a silence (which re-arms): the delay recovery is
    /// rejected after the only session closed, the producer is down for the processing delay (no re-arm by coming
    /// up), then a new session's lane loses its queue: its request is rejected once, the next is a full snapshot.
    /// </summary>
    [Fact]
    public void ARejectionThatEndsTheStreakWithNothingMissingLeavesNoStepsToTheNextGap()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        LateFor(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var delay = feed.LastSnapshot(Harness.Pre);
        feed.Close(1);
        feed.Refuse(delay, 404);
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
        if (x.RequestId == delay.RequestId)
        {
            x = ReissuedAfter(delay);
        }

        Assert.NotEqual(delay.RequestId, x.RequestId);
        // from a start
        Assert.NotNull(x.After);
        feed.Refuse(x, 404);
        var y = ReissuedAfter(x);
        Assert.NotEqual(x.RequestId, y.RequestId);
        // the first rejection of this gap: a full snapshot
        Assert.Null(y.After);
    }

    /// <summary>
    /// The only session closes while the producer waits out the backoff of a rejection (no request in flight, so no
    /// answer comes to clear the count) and the producer is down for the processing delay (no re-arm by coming up): the
    /// next gap's first rejection is followed by a full snapshot, as the steps were cleared.
    /// </summary>
    [Fact]
    public void ASessionClosingInTheBackoffOfARejectionLeavesNoStepsToTheNextGap()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        LateFor(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var delay = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(delay, 404);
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
        if (x.RequestId == delay.RequestId)
        {
            x = ReissuedAfter(delay);
        }

        Assert.NotEqual(delay.RequestId, x.RequestId);
        // from a start
        Assert.NotNull(x.After);
        feed.Refuse(x, 404);
        var y = ReissuedAfter(x);
        Assert.NotEqual(x.RequestId, y.RequestId);
        // the first rejection of this gap: a full snapshot
        Assert.Null(y.After);
    }

    /// <summary>
    /// A delay recovery is rejected, and the lane is found late again while the producer waits out the backoff: the
    /// gap goes back into the lane's late start, so no gap is open at the tick that follows, though the work is still
    /// to do. The count must stay: the lane on time again reopens the gap, whose request is a full snapshot after the
    /// first rejection.
    /// </summary>
    [Fact]
    public void ALateStartHoldingTheMissingWorkKeepsTheStepsOfARejectedStart()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        LateFor(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        // late again: the open gap goes into the late start; a tick follows, with nothing in flight and no gap open
        LateFor(TimeSpan.FromSeconds(10));
        // the gap is held in the late start
        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
        var second = OnTimeUntilAsked(first);
        // the first rejection: a full snapshot
        Assert.Null(second.After);
        feed.Refuse(second, 404);
        var third = OnTimeUntilAsked(second);
        // a full snapshot again: a rejected full snapshot counts no step
        Assert.Null(third.After);
    }

    /// <summary>
    /// Mutant "the safety net's check of the window ignores the full snapshot step": a producer with no window whose
    /// starts the API rejected twice, with a late start holding the missing work (no gap is open, the count stays),
    /// asks for a full snapshot next, which covers any checkpoint: its session is reset, not left lagging, and the
    /// recovery of the reset is the full snapshot.
    /// </summary>
    [Fact]
    public void TheSafetyNetResetsASessionWhoseNextRecoveryIsAFullSnapshot()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        LateFor(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        LateFor(TimeSpan.FromSeconds(10));
        var second = OnTimeUntilAsked(first);
        Assert.True(second.After == null, "the first rejection: a full snapshot");
        feed.Refuse(second, 404);
        // late again: the gap is held in the late start with the rejection kept, and stays so while the lane takes
        // nothing
        LateFor(TimeSpan.FromSeconds(10));
        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
        for (int i = 0; i < 30_240; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
            feed.Alive(Harness.Live);
        }

        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
        int before = feed.Snapshots(Harness.Pre).Count;
        int callsBefore = feed.Calls.Count;
        for (int tick = 1; tick <= 180 && feed.Resets.Count == 0 && !feed.Machine.Lagging(1); tick++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (tick % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromHours(77));
        }

        Assert.True(!feed.Machine.Lagging(1), "a full snapshot covers any checkpoint");
        Assert.True(feed.Snapshots(Harness.Pre).Count > before, "the net asked for the recovery");
        var preflight = feed.LastSnapshot(Harness.Pre);
        Assert.True(preflight.After == null, "a full snapshot");
        // the API accepts what the net asked for, and the second check of the window, at the acceptance, holds too
        foreach (var call in feed.Calls.Skip(callsBefore).ToList())
        {
            if (call is IOutbox.Call.Snapshot)
            {
                feed.Accept(call);
            }
        }

        Assert.Equal(new List<int> { 1 }, feed.Resets);
        Assert.False(feed.Machine.Lagging(1));
        feed.ResetDone();
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.True(again.RequestId != preflight.RequestId, "asked for again after the reset");
        Assert.True(again.After == null, "a full snapshot again");
    }

    /// <summary>The lane is on time, alives come, until the producer asks again.</summary>
    private IOutbox.Call.Snapshot OnTimeUntilAsked(IOutbox.Call.Snapshot previous)
    {
        for (int i = 0; i < 60 && feed.LastSnapshot(Harness.Pre).RequestId == previous.RequestId; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(Harness.Pre);
            feed.Alive(Harness.Live);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        }

        var next = feed.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(previous.RequestId, next.RequestId);
        return next;
    }

    /// <summary>Session <paramref name="session"/> takes one replayed message of <paramref name="requestId"/> now, and is done with it a second later.</summary>
    private void Replayed(int session, long requestId)
    {
        Stamp taken = feed.FeedClock.Stamp();
        long generated = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Machine.Processed(
            session,
            Harness.Pre,
            generated,
            generated,
            taken,
            RecoveryMachine.NewestQueue,
            requestId,
            taken.Mono + 1_000);
    }

    /// <summary>
    /// Mutant "the check of a late start leaves out whether it is genuine": session 2's lane keeps a late start that the
    /// replay of the rejected request explains, which asks for nothing once the lane is on time, so it holds no steps.
    /// Session 1, whose lane's gap the request asked for, closes; the tick that follows ends the steps, and the next
    /// gap's first rejection is followed by a full snapshot.
    /// </summary>
    [Fact]
    public void ALateStartThatReplayExplainsHoldsNoStepsOfARejectedStart()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var first = feed.LastSnapshot(Harness.Pre);
        long queued = feed.Now();
        for (int second = 0; second < 60; second++)
        {
            Replayed(2, first.RequestId);
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
                feed.SessionAlive(1, Harness.Pre);
            }

            feed.Machine.Tick();
        }

        feed.Refuse(first, 404);
        for (int i = 0; i < 3; i++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            feed.Machine.Processed(2, Harness.Pre, queued + (feed.Now() - queued) / 4, feed.FeedClock.Stamp(), 0);
        }

        feed.Advance(TimeSpan.FromMilliseconds(10));
        // a late start
        Assert.NotNull(feed.Machine.LateFrom(2, Harness.Pre));
        // the replay explains the wait
        Assert.False(feed.Machine.GenuinelyLate(2, Harness.Pre));
        feed.Close(1);
        feed.Advance(TimeSpan.FromMilliseconds(10));

        // the producer's own gap, asked for once the backoff is over
        feed.Unsubscribed(Harness.Pre);
        var x = ReissuedAfter(first);
        // a start
        Assert.NotNull(x.After);
        feed.Refuse(x, 404);
        var y = ReissuedAfter(x);
        // the first rejection of this gap: a full snapshot
        Assert.Null(y.After);
    }

    /// <summary>
    /// A producer with no window whose first start the API rejected owes a full snapshot, and a late start holds the
    /// missing work (no gap is open, the count of rejections stays): the safety net sees the full snapshot covers any
    /// checkpoint, so it resets the session rather than leaving it lagging, and the recovery it asks for is a full
    /// snapshot.
    /// </summary>
    [Fact]
    public void TheSafetyNetResetsWhileALateStartHoldsTheStepsOfARejectedStart()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        LateFor(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        // late again: the gap is held in the late start, and stays so while the lane takes nothing
        LateFor(TimeSpan.FromSeconds(10));
        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
        for (int i = 0; i < 30_240; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
            feed.Alive(Harness.Live);
        }

        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
        int before = feed.Snapshots(Harness.Pre).Count;
        int callsBefore = feed.Calls.Count;
        for (int second = 1; second <= 180 && feed.Resets.Count == 0 && !feed.Machine.Lagging(1); second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromHours(77));
        }

        Assert.False(feed.Machine.Lagging(1), "a full snapshot covers any checkpoint");
        Assert.True(feed.Snapshots(Harness.Pre).Count > before, "the net asked for the recovery");
        var preflight = feed.LastSnapshot(Harness.Pre);
        Assert.Null(preflight.After);
        foreach (var call in feed.Calls.Skip(callsBefore).ToList())
        {
            if (call is IOutbox.Call.Snapshot)
            {
                feed.Accept(call);
            }
        }

        Assert.Equal(new List<int> { 1 }, feed.Resets);
        feed.ResetDone();
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(preflight.RequestId, again.RequestId);
        Assert.Null(again.After);
    }

    /// <summary>
    /// Mutant "a full snapshot is counted from 0 by what is outstanding": the full snapshot of the steps completed, then
    /// the feed closes, and its session's discard is told: the resume point goes back to what is outstanding, not to 0,
    /// which a restart with an initial snapshot interval reads as a cold start.
    /// </summary>
    [Fact]
    public void AFullSnapshotOfTheStepsDiscardedAtCloseTakesTheResumePointBackToWhatIsOutstanding()
    {
        feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(5)), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        var full = FullSnapshotAfter(first);
        feed.Complete(full, 1);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        var moved = feed.TimestampForRecovery(Harness.Pre);
        // the point has moved on with the completion
        Assert.NotNull(moved);
        Assert.True(moved > first.After);

        feed.Machine.Closing();
        feed.Machine.RecoveryDiscarded(1, Harness.Pre, full.RequestId);
        // back to what the full snapshot was to recover
        Assert.Equal(first.After, feed.TimestampForRecovery(Harness.Pre));
    }
}
