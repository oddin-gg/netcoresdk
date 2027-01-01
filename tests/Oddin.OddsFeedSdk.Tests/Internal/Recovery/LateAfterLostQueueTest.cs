using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// A session's queue is lost at a checkpoint, and the recovery from there completes while the session is late. The next
/// recovery of that lane must start no later than where the queue was lost, or than where the first recovery asked from
/// when that lay before the window, though a later live message moved the lane's checkpoint past it: the queue's limit
/// may have dropped messages from there already.
///
/// <para>The class also holds the start to repeat of a late lane and when it is used up, kept or dropped: by the recovery
/// the lane's own gap asks for, by a reset, by a disable and an enable, by a discarded recovery, and at the window's
/// edge; the lanes of sessions that take no snapshot_complete; and a session whose first delivery is late.</para>
/// </summary>
public class LateAfterLostQueueTest
{
    private static readonly TimeSpan LateBy = TimeSpan.FromSeconds(25);
    private static readonly int[] One = { 1 };
    private static readonly int[] Both = { 1, 2 };

    private Harness feed = new();
    private long lostAt;
    private IOutbox.Call.Snapshot? lostRecovery;

    private IOutbox.Call.Snapshot LostRecovery() => lostRecovery!;

    private static DateTimeOffset At(long millis) => DateTimeOffset.FromUnixTimeMilliseconds(millis);

    /// <summary>
    /// One session, both producers up, its prematch queue lost at <see cref="lostAt"/> and the recovery from there in
    /// flight; a later live message has moved the checkpoint past it.
    /// </summary>
    private void LostQueue() => LostQueue(true);

    /// <summary>As above; <paramref name="accepted"/> says whether the API has accepted the recovery already.</summary>
    private void LostQueue(bool accepted)
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        lostAt = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        lostRecovery = recovery;
        // the recovery starts where the queue was lost
        Assert.Equal(At(lostAt), recovery.After);
        if (accepted)
        {
            feed.Accept(recovery);
        }

        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        // a later live message moved the checkpoint past where the queue was lost
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > lostAt);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
    }

    /// <summary>A live delivery of producer 1 taken at <paramref name="taken"/>, old enough to make the lane late.</summary>
    private void LateDelivery(Stamp taken) => LateDelivery(1, taken);

    /// <summary>As above, for the session's lane.</summary>
    private void LateDelivery(int session, Stamp taken)
    {
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        feed.Machine.Processed(session, Harness.Pre, generated, generated, taken, 0);
    }

    /// <summary>
    /// The lane takes on-time messages, with an alive every ten seconds, until a new recovery of producer 1 is asked
    /// for, and returns it.
    /// </summary>
    private IOutbox.Call.Snapshot NextRequest(IOutbox.Call.Snapshot previous)
        => NextRequestWithin(previous, TimeSpan.FromMinutes(2));

    private IOutbox.Call.Snapshot NextRequestWithin(IOutbox.Call.Snapshot previous, TimeSpan limit)
    {
        int before = feed.Snapshots(Harness.Pre).Count;
        for (int second = 1;
             second <= (long)limit.TotalSeconds && feed.Snapshots(Harness.Pre).Count == before;
             second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if ((long)(feed.Clock.GetUtcNow() - Harness.StartAt).TotalSeconds % 10 == 0)
            {
                feed.Alive(Harness.Pre);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
        }

        Assert.True(feed.Snapshots(Harness.Pre).Count > before, "a recovery was asked for");
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(previous.RequestId, next.RequestId);
        return next;
    }

    /// <summary>The earlier of where the session is late from and its start to repeat: neither is earlier than this.</summary>
    private long EarliestLateStart(int session)
    {
        long from = feed.Machine.LateFrom(session, Harness.Pre)!.Value;
        long? repeat = feed.Machine.LateRepeat(session, Harness.Pre);
        return repeat == null ? from : Math.Min(from, repeat.Value);
    }

    /// <summary>
    /// Second by second, session <paramref name="session"/> takes a live message of producer 1 aged by <paramref name="age"/>, with both
    /// producers' alives every ten seconds, until a request goes out.
    /// </summary>
    /// <returns>the seconds that took, or -1 when none went out within <paramref name="limit"/></returns>
    private int StaleUntilAsked(int session, TimeSpan age, TimeSpan limit)
    {
        int before = feed.Calls.Count;
        for (int second = 1; second <= (long)limit.TotalSeconds; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if ((long)(feed.Clock.GetUtcNow() - Harness.StartAt).TotalSeconds % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            long now = feed.Now();
            feed.Machine.Processed(session, Harness.Pre, now - (long)age.TotalMilliseconds, feed.FeedClock.Stamp(), 0);
            feed.Machine.Tick();
            if (feed.Calls.Count > before)
            {
                return second;
            }
        }

        return -1;
    }

    /// <summary>The producer unsubscribes its session: its own gap opens, and the recovery from there is in flight.</summary>
    private IOutbox.Call.Snapshot ProducersGap()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        lostAt = recovery.After!.Value.ToUnixTimeMilliseconds();
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > lostAt);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        return recovery;
    }

    /// <summary>The producer's gap, then a queue lost past it: the recovery in flight covers both, the producer's the earlier.</summary>
    private IOutbox.Call.Snapshot BothGaps()
    {
        ProducersGap();
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lostAt), recovery.After);
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        return recovery;
    }

    /// <summary>
    /// The session's queue lost at <see cref="lostAt"/>, then the producer's own gap opened later while the channel is still
    /// lost: the recovery in flight covers both, the session's the earlier.
    /// </summary>
    private IOutbox.Call.Snapshot SessionGapThenProducersGap()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        lostAt = feed.Machine.Checkpoint(1, Harness.Pre);
        int before = feed.Snapshots(Harness.Pre).Count;
        feed.Machine.ChannelLost(1);
        // the channel is still lost, so the session's gap waits for the producer's to open
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        long producersGapAt = feed.Now();
        // the producer's gap opens later than the session's
        Assert.True(producersGapAt > lostAt);
        feed.Unsubscribed(Harness.Pre);
        // no recovery while the channel is lost
        Assert.Equal(before, feed.Snapshots(Harness.Pre).Count);
        feed.Machine.ChannelReopened(1);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        // one recovery covers both gaps
        Assert.Equal(before + 1, feed.Snapshots(Harness.Pre).Count);
        // the recovery starts at the session's earlier gap
        Assert.Equal(At(lostAt), recovery.After);
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        // a later live message moved the checkpoint past the producer's gap
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > producersGapAt);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        return recovery;
    }

    /// <summary>The lane is late, and on time again, while the recovery in flight has not completed.</summary>
    private void LateAndOnTimeAgain() => LateAndOnTimeAgain(30);

    private void LateAndOnTimeAgain(int seconds)
    {
        int before = feed.Snapshots(Harness.Pre).Count;
        feed.Advance(TimeSpan.FromSeconds(1));
        LateDelivery(feed.FeedClock.Stamp());
        // the session is late
        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
        for (int second = 1; second <= seconds; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
        }

        // nothing is asked for while the recovery is in flight
        Assert.Equal(before, feed.Snapshots(Harness.Pre).Count);
    }

    /// <summary>Past what the recoveries the session did not see complete may still owe it: a live message 321 s on.</summary>
    private void PassWhatIsOwed(int session)
    {
        feed.Clock.Advance(TimeSpan.FromSeconds(321));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(session, Harness.Pre, TimeSpan.Zero);
        feed.Machine.Tick();
    }

    /// <summary>Two sessions late as the recovery of the producer's own gap completes: both have its start to repeat.</summary>
    private IOutbox.Call.Snapshot TwoSessionsWithAStartToRepeat()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        lostAt = recovery.After!.Value.ToUnixTimeMilliseconds();
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.LiveMessage(2, Harness.Pre, LateBy);
        feed.Complete(recovery, 1, 2);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(2, Harness.Pre));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        return recovery;
    }

    /// <summary>
    /// Two sessions, session 2 taking no snapshot complete: session 2's queue is lost at <see cref="lostAt"/>, its recovery
    /// completes while the lane is late, and the lane keeps the lost queue's start as its repeat. Its owed replay is
    /// passed, and it is late from <c>late</c>. Returns the recovery of the lost queue.
    /// </summary>
    private IOutbox.Call.Snapshot TwoSessionsWithARepeat()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Open(new SessionInfo(2, MessageInterest.PrematchMessagesOnly, false));
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        lostAt = feed.Machine.Checkpoint(2, Harness.Pre);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lostAt), recovery.After);
        feed.Accept(recovery);
        // session 1's position moves to 35 s while the recovery is in flight
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long middle = feed.Machine.Checkpoint(1, Harness.Pre);
        Assert.True(middle > lostAt);
        // session 2 takes a message at 40 s and is late from there
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        long late = feed.Machine.Checkpoint(2, Harness.Pre);
        Assert.True(late > middle);
        Stamp taken = feed.FeedClock.Stamp();
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        feed.Machine.Processed(2, Harness.Pre, generated, generated, taken, 0);
        feed.Complete(recovery, 1);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(2, Harness.Pre));
        return recovery;
    }

    /// <summary>
    /// Session 2 takes an on-time message past what a completed recovery owes it, without a tick: its queue's loss
    /// starts at its checkpoint, while its late start stays where it was.
    /// </summary>
    private void TakePastWhatIsOwed()
    {
        feed.Clock.Advance(TimeSpan.FromSeconds(21));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
    }

    /// <summary>
    /// The producer was silent for longer than its window of a minute: its gap began before the window, and the
    /// recovery in flight asks from the window's edge.
    /// </summary>
    private IOutbox.Call.Snapshot RecoveryFromTheWindowsEdge() => RecoveryFromTheWindowsEdge(null);

    private IOutbox.Call.Snapshot RecoveryFromTheWindowsEdge(SessionInfo? second)
    {
        feed = new Harness(Harness.Settings(), false, 1);
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre, Harness.StartAt.ToUnixTimeMilliseconds() - 30_000);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        if (second != null)
        {
            feed.Open(second);
        }

        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(
            feed.LastSnapshot(Harness.Pre),
            second == null || !second.TakesSnapshotComplete() ? One : Both);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromSeconds(80));
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var edge = feed.LastSnapshot(Harness.Pre);
        // later than where the gap began
        Assert.True(edge.After > Harness.StartAt.AddSeconds(20));
        feed.Accept(edge);
        return edge;
    }

    // ---- the tests

    [Fact]
    public void ALateDeliveryHandledBeforeTheCompletionLeavesTheNextRecoveryAtTheLostQueuesStart()
    {
        LostQueue();
        Stamp taken = feed.FeedClock.Stamp();
        LateDelivery(taken);
        // late from the checkpoint it had then, past the lost queue's start
        Assert.True(EarliestLateStart(1) > lostAt);

        feed.Complete(LostRecovery(), 1);
        // the completion carries where the lost queue began into the late start
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));

        var next = NextRequest(LostRecovery());
        // the next recovery starts at the lost queue's start
        Assert.Equal(At(lostAt), next.After);
    }

    [Fact]
    public void ALateDeliveryTakenBeforeTheCompletionAndHandledAfterItLeavesTheNextRecoveryAtTheLostQueuesStart()
    {
        LostQueue();
        Stamp taken = feed.FeedClock.Stamp();

        feed.Complete(LostRecovery(), 1);
        LateDelivery(taken);
        // the completion's jump kept where the lost queue began
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));

        var next = NextRequest(LostRecovery());
        // the next recovery starts at the lost queue's start
        Assert.Equal(At(lostAt), next.After);
    }

    [Fact]
    public void ASecondLatenessIsBoundedToTheLostQueuesStart()
    {
        LostQueue();
        Stamp taken = feed.FeedClock.Stamp();
        LateDelivery(taken);
        feed.Complete(LostRecovery(), 1);
        var second = NextRequest(LostRecovery());
        Assert.Equal(At(lostAt), second.After);

        // late again while the recovery that followed is in flight
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        Stamp again = feed.FeedClock.Stamp();
        LateDelivery(again);
        // late from the checkpoint it had then, past the lost queue's start
        Assert.True(EarliestLateStart(1) > lostAt);
        feed.Complete(second, 1);
        // the gap that only lateness opened carries nothing
        Assert.True(EarliestLateStart(1) > lostAt);

        var third = NextRequest(second);
        // the third request starts after the lost queue's start
        Assert.True(third.After > At(lostAt));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFirstFullSnapshotWithALateSessionIsNotRepeated(bool handledAfter)
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var first = feed.LastSnapshot(Harness.Pre);
        // the first recovery is a full snapshot
        Assert.Null(first.After);
        feed.Accept(first);

        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        Stamp taken = feed.FeedClock.Stamp();
        if (!handledAfter)
        {
            LateDelivery(taken);
        }

        feed.Complete(first, 1);
        if (handledAfter)
        {
            LateDelivery(taken);
        }

        long late = EarliestLateStart(1);
        // late from the checkpoint it had then, not a full snapshot's start
        Assert.True(late > 0);

        int full = feed.Snapshots(Harness.Pre).Count(call => call.After == null);
        var recovery = NextRequest(first);
        // the next request lateness causes is timed
        Assert.Equal(At(late), recovery.After);

        // six cycles: late in each recovery, on time between them
        for (int cycle = 0; cycle < 6; cycle++)
        {
            feed.Advance(TimeSpan.FromSeconds(2));
            feed.Alive(Harness.Pre);
            Stamp again = feed.FeedClock.Stamp();
            LateDelivery(again);
            Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
            feed.Complete(recovery, 1);
            recovery = NextRequest(recovery);
            // cycle {cycle} is timed, not a full snapshot
            Assert.NotNull(recovery.After);
        }

        // the full snapshot is not repeated
        Assert.Equal(full, feed.Snapshots(Harness.Pre).Count(call => call.After == null));
    }

    [Fact]
    public void AGapThatOnlyLatenessOpenedCarriesNothing()
    {
        LostQueue();
        Stamp taken = feed.FeedClock.Stamp();
        LateDelivery(taken);
        feed.Complete(LostRecovery(), 1);
        var delay = NextRequest(LostRecovery());
        Assert.Equal(At(lostAt), delay.After);
        // the gap only lateness opened
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));

        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        Stamp again = feed.FeedClock.Stamp();
        LateDelivery(again);
        long late = EarliestLateStart(1);
        Assert.True(late > lostAt);

        feed.Complete(delay, 1);
        // the gap is closed
        Assert.Equal(-1, feed.Machine.GapFrom(1, Harness.Pre));
        // the completion of a gap only lateness opened carries nothing
        Assert.Equal(late, EarliestLateStart(1));
    }

    [Fact]
    public void AnOnTimeSessionGetsNoFurtherRequestAndTheResumePointMovesOn()
    {
        LostQueue();
        Assert.Null(feed.Machine.LateFrom(1, Harness.Pre));
        Assert.Equal<DateTimeOffset?>(At(lostAt), feed.TimestampForRecovery(Harness.Pre));
        int before = feed.Snapshots(Harness.Pre).Count;

        feed.Complete(LostRecovery(), 1);
        Assert.Null(feed.Machine.LateFrom(1, Harness.Pre));
        var point = feed.TimestampForRecovery(Harness.Pre);
        // the resume point moves on past where the queue was lost
        Assert.NotNull(point);
        Assert.True(point.Value > At(lostAt));

        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        // no further request
        Assert.Equal(before, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ALossOfAQueueThatWasLateBeforeCarriesTheJoinedStartOnce()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        long late = EarliestLateStart(1);

        // on time again: the late gap opens and its recovery goes out
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        var delay = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(late), delay.After);

        // the queue is lost: the loss joins the late gap, which is no longer only a late lane's
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.DelayGap(1, Harness.Pre));
        Assert.False(feed.Machine.DelayGapOnly(1, Harness.Pre));
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(late), recovery.After);
        feed.Accept(recovery);

        // the lane is late again, past the joined gap's start
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long own = feed.Machine.Checkpoint(1, Harness.Pre);
        Assert.True(own > late);
        Stamp taken = feed.FeedClock.Stamp();
        LateDelivery(taken);
        feed.Complete(recovery, 1);
        // the loss joined the late gap: its start is carried
        Assert.Equal<long?>(late, feed.Machine.LateRepeat(1, Harness.Pre));

        var second = NextRequest(recovery);
        Assert.Equal(At(late), second.After);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        LateDelivery(feed.FeedClock.Stamp());
        feed.Complete(second, 1);
        // carried once only
        Assert.True(EarliestLateStart(1) > late);
    }

    /// <summary>On time throughout: what the recovery sent was taken, so a further loss starts at the lane's own checkpoint.</summary>
    [Fact]
    public void AConnectionThatFlapsAfterTheCompletionStartsAtTheLanesOwnCheckpoint()
    {
        LostQueue();
        long own = feed.Machine.Checkpoint(1, Harness.Pre);
        var previous = LostRecovery();
        feed.Complete(previous, 1);
        for (int flap = 0; flap < 4; flap++)
        {
            feed.Advance(TimeSpan.FromSeconds(3));
            feed.Alive(Harness.Pre);
            feed.Machine.ChannelLost(1);
            feed.Machine.ChannelReopened(1);
            feed.Alive(Harness.Pre);
            feed.Advance(TimeSpan.FromMilliseconds(10));
            var again = feed.LastSnapshot(Harness.Pre);
            // flap {flap}: a new request
            Assert.NotEqual(previous.RequestId, again.RequestId);
            Assert.Equal(At(own), again.After);
            feed.Complete(again, 1);
            previous = again;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALateSessionOfAStartFromAnIntervalRecoversFromTheIntervalOnceMore(bool handledAfter)
    {
        feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(5)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var first = feed.LastSnapshot(Harness.Pre);
        DateTimeOffset start = first.After!.Value;
        feed.Accept(first);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        Stamp taken = feed.FeedClock.Stamp();
        if (!handledAfter)
        {
            LateDelivery(taken);
        }

        feed.Complete(first, 1);
        if (handledAfter)
        {
            LateDelivery(taken);
        }

        var second = NextRequest(first);
        // the start once more
        Assert.Equal(start, second.After);

        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        LateDelivery(feed.FeedClock.Stamp());
        feed.Complete(second, 1);
        // then it moves on
        Assert.True(NextRequest(second).After > start);
    }

    [Fact]
    public void ALateAliveTakenBeforeTheCompletionAndHandledAfterItKeepsTheLostQueuesStart()
    {
        LostQueue();
        Stamp taken = feed.FeedClock.Stamp();
        feed.Complete(LostRecovery(), 1);

        feed.Machine.SessionAlive(
            1, Harness.Pre, taken.Wall - (long)LateBy.TotalMilliseconds, taken, true);

        // late from the lost queue's start, not only from the checkpoint before the completion
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));
    }

    [Fact]
    public void ALaneSilentSinceBeforeTheCompletionIsLateFromTheLostQueuesStart()
    {
        LostQueue();
        feed.Complete(LostRecovery(), 1);
        feed.Clock.Advance(LateBy);
        feed.Alive(Harness.Pre);

        feed.Machine.Tick();

        // late from the lost queue's start, not only from the checkpoint before the completion
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));
    }

    [Fact]
    public void TheJoinedJumpKeepsTheSmallerLostStartOfALostQueue()
    {
        LostQueue();
        Stamp taken = feed.FeedClock.Stamp();
        feed.Complete(LostRecovery(), 1);

        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);

        for (int i = 0; i < RecoveryMachine.MaxJumps - 1; i++)
        {
            feed.Clock.Advance(TimeSpan.FromMilliseconds(10));
            feed.Unsubscribed(Harness.Pre);
            feed.Alive(Harness.Pre);
            feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        }

        feed.Alive(Harness.Pre);
        LateDelivery(taken);
        // the joined jump keeps the smaller lost start
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));
    }

    [Fact]
    public void ALossAfterTheJoinedJumpStartsAtTheEarlierCheckpointOfTheFirstJump()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long first = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromMilliseconds(10));
        feed.Unsubscribed(Harness.Pre);
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        long second = feed.Machine.Checkpoint(1, Harness.Pre);
        Assert.True(second > first);

        for (int i = 0; i < RecoveryMachine.MaxJumps; i++)
        {
            feed.Clock.Advance(TimeSpan.FromMilliseconds(10));
            feed.Unsubscribed(Harness.Pre);
            feed.Alive(Harness.Pre);
            feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        }

        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        // the loss starts at the earlier checkpoint the joined jump kept
        Assert.Equal(At(first), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void AGapTheCompletionDoesNotCoverCarriesNothing()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);

        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long own = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        Stamp taken = feed.FeedClock.Stamp();
        LateDelivery(taken);
        Assert.Equal(own, EarliestLateStart(1));

        feed.Machine.SnapshotComplete(2, Harness.Pre, recovery.RequestId);
        // a gap this completion does not cover carries nothing
        Assert.Equal(own, EarliestLateStart(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSmallerStartOfALaterCompletionCounts(bool joined)
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        long late = EarliestLateStart(1);

        // a later late delivery moves the checkpoint past the late start
        feed.Advance(TimeSpan.FromSeconds(30));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        Assert.True(checkpoint > late);

        // a completion while late records a jump from the checkpoint, later than the late start
        feed.Unsubscribed(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Stamp between = feed.FeedClock.Stamp();

        // the queue is lost; its gap starts at the late start, earlier than that jump
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(late), recovery.After);
        feed.Complete(recovery, 1);

        // past MAX_JUMPS completions join the two oldest, keeping the smaller start
        for (int i = 0; joined && i < RecoveryMachine.MaxJumps - 1; i++)
        {
            feed.Clock.Advance(TimeSpan.FromMilliseconds(10));
            feed.Unsubscribed(Harness.Pre);
            feed.Alive(Harness.Pre);
            feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        }

        feed.Alive(Harness.Pre);
        LateDelivery(between);
        // the smaller start of the two
        Assert.Equal<long?>(late, feed.Machine.LateRepeat(1, Harness.Pre));
    }

    [Fact]
    public void TheJoinedJumpKeepsTheEarlierStartWhenTheFirstIsSmaller()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long first = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromMilliseconds(10));
        feed.Unsubscribed(Harness.Pre);
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Stamp taken = feed.FeedClock.Stamp();
        long second = feed.Machine.Checkpoint(1, Harness.Pre);
        Assert.True(second > first);

        for (int i = 0; i < RecoveryMachine.MaxJumps; i++)
        {
            feed.Clock.Advance(TimeSpan.FromMilliseconds(10));
            feed.Unsubscribed(Harness.Pre);
            feed.Alive(Harness.Pre);
            feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        }

        feed.Alive(Harness.Pre);
        LateDelivery(taken);
        // the joined jump keeps the earlier start
        Assert.Equal(first, EarliestLateStart(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProducersOwnGapIsCarriedToo(bool handledAfter)
    {
        var recovery = ProducersGap();
        Stamp taken = feed.FeedClock.Stamp();
        if (!handledAfter)
        {
            LateDelivery(taken);
        }

        feed.Complete(recovery, 1);
        if (handledAfter)
        {
            LateDelivery(taken);
        }

        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));
        Assert.Equal(At(lostAt), NextRequest(recovery).After);
    }

    [Fact]
    public void ASessionOnTimeAgainBeforeTheProducersGapClosesAsksFromItsStartOnce()
    {
        var recovery = ProducersGap();
        LateDelivery(feed.FeedClock.Stamp());
        for (int second = 0; second < 60 && feed.Machine.LateFrom(1, Harness.Pre) != null; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Alive(Harness.Pre);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        }

        // on time again, with the gap only lateness opened
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        // the recovery is still in flight
        Assert.Equal(recovery, feed.LastSnapshot(Harness.Pre));

        feed.Complete(recovery, 1);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var next = feed.LastSnapshot(Harness.Pre);
        if (next.RequestId == recovery.RequestId)
        {
            next = NextRequest(recovery);
        }

        // from the producer's gap
        Assert.Equal(At(lostAt), next.After);

        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        LateDelivery(feed.FeedClock.Stamp());
        feed.Complete(next, 1);
        // once
        Assert.True(NextRequest(next).After > At(lostAt));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFullSnapshotThatStoodInForATimedStartCarriesNothing(bool handledAfter)
    {
        LostQueue();
        // lost once more: a request the API has not answered yet, from the same start
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lostAt), recovery.After);
        // the API rejects the starts until the producer is asked for a full snapshot
        for (int refused = 0; refused < 10 && recovery.After != null; refused++)
        {
            feed.Refuse(recovery, 404, true);
            int before = feed.Snapshots(Harness.Pre).Count;
            for (int second = 0; second < 300 && feed.Snapshots(Harness.Pre).Count == before; second++)
            {
                feed.Advance(TimeSpan.FromSeconds(1));
                feed.Alive(Harness.Pre);
                feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
            }

            recovery = feed.LastSnapshot(Harness.Pre);
        }

        // a full snapshot now
        Assert.Null(recovery.After);
        feed.Accept(recovery);
        long own = feed.Machine.Checkpoint(1, Harness.Pre);
        Stamp taken = feed.FeedClock.Stamp();
        if (!handledAfter)
        {
            LateDelivery(taken);
        }

        feed.Complete(recovery, 1);
        if (handledAfter)
        {
            LateDelivery(taken);
        }

        Assert.Equal(own, EarliestLateStart(1));
    }

    [Fact]
    public void ASessionThatTakesNoSnapshotCompleteGoesBackToWhereItsQueueWasLost()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        long lost = feed.Machine.Checkpoint(2, Harness.Pre);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.True(recovery.After <= At(lost));
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        Stamp taken = feed.FeedClock.Stamp();
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        feed.Machine.Processed(2, Harness.Pre, generated, generated, taken, 0);
        Assert.True(EarliestLateStart(2) > lost);

        feed.Complete(recovery, 1);
        long? repeat = feed.Machine.LateRepeat(2, Harness.Pre);
        Assert.NotNull(repeat);
        Assert.True(repeat.Value <= lost);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASessionWhoseFirstDeliveryIsLateRepeatsTheFullSnapshotOnceAtMost(bool handledAfter)
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        Assert.Null(first.After);
        feed.Accept(first);
        for (int i = 0; i < 3; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            // the SDK's own channel alone: the session has taken nothing
            feed.Machine.Alive(Harness.Pre, feed.Now(), feed.FeedClock.Stamp(), true);
        }

        Assert.Equal(0, feed.Machine.Checkpoint(1, Harness.Pre));
        Stamp taken = feed.FeedClock.Stamp();
        if (!handledAfter)
        {
            LateDelivery(taken);
        }

        feed.Complete(first, 1);
        if (handledAfter)
        {
            LateDelivery(taken);
        }

        // it has finished nothing yet, so it has no start of its own to ask from
        var second = NextRequest(first);
        Assert.Null(second.After);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        LateDelivery(feed.FeedClock.Stamp());
        feed.Complete(second, 1);
        // a timed start
        Assert.NotNull(NextRequest(second).After);
    }

    /// <summary>
    /// The client's recovery start is set, so the first recovery is timed from it; a session whose first delivery is
    /// late never repeats the full snapshot: the next recovery is timed from no later than the client's start.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASessionWhoseFirstDeliveryIsLateWithAClientStartAsksTimedFromNoLaterThanIt(bool handledAfter)
    {
        feed = new Harness();
        long clientStart = Harness.StartAt.ToUnixTimeMilliseconds() - 30_000;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, clientStart);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        // timed from the client's start
        Assert.Equal(At(clientStart), first.After);
        feed.Accept(first);
        for (int i = 0; i < 3; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            // the SDK's own channel alone: the session has taken nothing
            feed.Machine.Alive(Harness.Pre, feed.Now(), feed.FeedClock.Stamp(), true);
        }

        Stamp taken = feed.FeedClock.Stamp();
        if (!handledAfter)
        {
            LateDelivery(taken);
        }

        feed.Complete(first, 1);
        if (handledAfter)
        {
            LateDelivery(taken);
        }

        var second = NextRequest(first);
        // timed from no later than the client's start
        Assert.NotNull(second.After);
        Assert.True(second.After <= At(clientStart));
        // never a full snapshot
        Assert.All(feed.Snapshots(Harness.Pre), call => Assert.NotNull(call.After));
    }

    /// <summary>90 s: longer than the interval between two recoveries of what lateness may have dropped.</summary>
    [Theory]
    [InlineData(30)]
    [InlineData(90)]
    public void ASessionLateAndOnTimeAgainWithinEveryRecoveryMovesOn(int seconds)
    {
        LostQueue();
        var recovery = LostRecovery();
        var starts = new List<DateTimeOffset>();
        for (int round = 0; round < 5; round++)
        {
            LateAndOnTimeAgain(seconds);
            feed.Complete(recovery, 1);
            // the completion closes the gap, and the session keeps its late start
            Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
            recovery = NextRequestWithin(recovery, TimeSpan.FromMinutes(10));
            starts.Add(recovery.After!.Value);
            feed.Accept(recovery);
        }

        // the start of the loss, once more
        Assert.Equal(At(lostAt), starts[0]);
        // only once
        Assert.True(starts[1] > At(lostAt));
        // the starts move on
        Assert.Equal(starts.OrderBy(s => s).ToList(), starts);
        Assert.Equal(starts.Count, starts.Distinct().Count());
    }

    [Fact]
    public void ASessionLateAndOnTimeAgainWithinEveryFullSnapshotAsksForOneMoreAtMost()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Null(recovery.After);
        feed.Accept(recovery);
        var timed = new List<DateTimeOffset>();
        for (int round = 0; round < 5; round++)
        {
            LateAndOnTimeAgain();
            feed.Complete(recovery, 1);
            recovery = NextRequestWithin(recovery, TimeSpan.FromMinutes(10));
            if (round > 0)
            {
                // a timed start
                Assert.NotNull(recovery.After);
                timed.Add(recovery.After!.Value);
            }

            feed.Accept(recovery);
        }

        // the starts move on
        Assert.Equal(timed.OrderBy(s => s).ToList(), timed);
        Assert.Equal(timed.Count, timed.Distinct().Count());
    }

    [Fact]
    public void ARefusedRecoveryOfASessionLateAndOnTimeAgainIsAskedForFromTheSameStart()
    {
        LostQueue(false);
        LateAndOnTimeAgain();
        long point = EarliestLateStart(1);
        Assert.True(point > lostAt);
        feed.Refuse(LostRecovery());
        // asked for again well before a snapshot could time out
        Assert.Equal(At(lostAt), NextRequestWithin(LostRecovery(), TimeSpan.FromMinutes(2)).After);
    }

    [Fact]
    public void ATimedOutRecoveryOfASessionLateAndOnTimeAgainIsAskedForFromTheSameStart()
    {
        LostQueue();
        LateAndOnTimeAgain();
        Assert.True(EarliestLateStart(1) > lostAt);
        Assert.Equal(At(lostAt), NextRequestWithin(LostRecovery(), TimeSpan.FromMinutes(10)).After);
    }

    [Fact]
    public void AQueueLostAfterItsSessionSawTheRecoveryCompleteKeepsItsOwnStart()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        long own = feed.Machine.Checkpoint(1, Harness.Pre);
        Assert.True(At(own) > recovery.After);

        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Machine.SnapshotComplete(2, Harness.Pre, recovery.RequestId);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.NotEqual(recovery.RequestId, feed.LastSnapshot(Harness.Pre).RequestId);
        Assert.Equal(At(own), feed.LastSnapshot(Harness.Pre).After);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheProducersEarlierGapWinsOverTheSessionsOwn(bool handledAfter)
    {
        var recovery = BothGaps();
        Stamp taken = feed.FeedClock.Stamp();
        if (!handledAfter)
        {
            LateDelivery(taken);
        }

        feed.Complete(recovery, 1);
        if (handledAfter)
        {
            LateDelivery(taken);
        }

        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));
        Assert.Equal(At(lostAt), NextRequest(recovery).After);
    }

    [Fact]
    public void TheSessionsEarlierGapWinsOverTheProducersOwnWhenALateDeliveryIsHandledBeforeTheCompletion()
    {
        var recovery = SessionGapThenProducersGap();
        Stamp taken = feed.FeedClock.Stamp();
        LateDelivery(taken);
        // late from the checkpoint it had then, past both gaps
        Assert.True(EarliestLateStart(1) > lostAt);

        feed.Complete(recovery, 1);
        // the completion carries the session's earlier gap into the late start
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));
        // the published resume point is the session's earlier gap
        Assert.Equal<DateTimeOffset?>(At(lostAt), feed.TimestampForRecovery(Harness.Pre));
        var next = NextRequest(recovery);
        // the next recovery starts at the session's earlier gap
        Assert.Equal(At(lostAt), next.After);
    }

    [Fact]
    public void TheSessionsEarlierGapWinsOverTheProducersOwnWhenALateDeliveryIsTakenBeforeTheCompletionAndHandledAfterIt()
    {
        var recovery = SessionGapThenProducersGap();
        Stamp taken = feed.FeedClock.Stamp();

        feed.Complete(recovery, 1);
        LateDelivery(taken);
        // the completion's jump kept the session's earlier gap
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));
        // the published resume point is the session's earlier gap
        Assert.Equal<DateTimeOffset?>(At(lostAt), feed.TimestampForRecovery(Harness.Pre));
        var next = NextRequest(recovery);
        // the next recovery starts at the session's earlier gap
        Assert.Equal(At(lostAt), next.After);
    }

    [Fact]
    public void ASessionOnTimeAgainKeepsTheProducersEarlierGapBesideItsOwn()
    {
        var recovery = BothGaps();
        LateDelivery(feed.FeedClock.Stamp());
        for (int second = 0; second < 60 && feed.Machine.LateFrom(1, Harness.Pre) != null; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Alive(Harness.Pre);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        }

        // the recovery is still in flight
        Assert.Equal(recovery, feed.LastSnapshot(Harness.Pre));
        feed.Complete(recovery, 1);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(recovery.RequestId, next.RequestId);
        Assert.Equal(At(lostAt), next.After);
    }

    [Fact]
    public void ALateQueueLostBetweenTwoCompletesKeepsTheProducersGap()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        LateDelivery(feed.FeedClock.Stamp());
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Machine.SnapshotComplete(2, Harness.Pre, recovery.RequestId);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.NotEqual(recovery.RequestId, feed.LastSnapshot(Harness.Pre).RequestId);
        Assert.Equal(recovery.After, feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void ASessionLateBeforeTheProducersGapRecoversFromThatGapToo()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long lastAlive = feed.Now();
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        LateDelivery(feed.FeedClock.Stamp());
        long lateFrom = feed.Machine.LateFrom(1, Harness.Pre)!.Value;
        Assert.True(lateFrom > lastAlive);
        feed.Unsubscribed(Harness.Pre);
        // taken at the request
        Assert.Equal<long?>(lastAlive, feed.Machine.LateRepeat(1, Harness.Pre));
        // the lane's own late start, not the producer gap's
        Assert.Equal<long?>(lateFrom, feed.Machine.LateFrom(1, Harness.Pre));
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lastAlive), recovery.After);
        feed.Accept(recovery);
        for (int second = 0; second < 60 && feed.Machine.LateFrom(1, Harness.Pre) != null; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Alive(Harness.Pre);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        }

        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        // the recovery is still in flight
        Assert.Equal(recovery, feed.LastSnapshot(Harness.Pre));

        feed.Complete(recovery, 1);
        Assert.Equal<DateTimeOffset?>(At(lastAlive), feed.TimestampForRecovery(Harness.Pre));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var next = feed.LastSnapshot(Harness.Pre);
        if (next.RequestId == recovery.RequestId)
        {
            next = NextRequest(recovery);
        }

        Assert.Equal(At(lastAlive), next.After);
    }

    [Fact]
    public void ASessionLateBeforeTheProducersGapThatLosesItsQueueBetweenTwoCompletesKeepsThatGap()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long lastAlive = feed.Now();
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        LateDelivery(feed.FeedClock.Stamp());
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lastAlive), recovery.After);
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);

        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        Assert.Equal(lastAlive, feed.Machine.GapRepeat(1, Harness.Pre));
        feed.Machine.SnapshotComplete(2, Harness.Pre, recovery.RequestId);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(recovery.RequestId, next.RequestId);
        Assert.Equal(At(lastAlive), next.After);
    }

    [Fact]
    public void AGapOnlyLatenessOpenedAndTakenBackKeepsTheRepeat()
    {
        LostQueue();
        Stamp taken = feed.FeedClock.Stamp();
        LateDelivery(taken);
        feed.Complete(LostRecovery(), 1);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));

        // a recovery of the producer's own gap is in flight, so the lane's gap waits
        feed.Unsubscribed(Harness.Pre);
        var ownGap = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(LostRecovery().RequestId, ownGap.RequestId);
        // on time again: the lane opens a gap only its lateness opened
        for (int second = 0; second < 60 && feed.Machine.LateFrom(1, Harness.Pre) != null; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Alive(Harness.Pre);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        }

        // the gap only lateness opened
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        // late again before it is asked for: the gap goes back into the late start, with its repeat
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        LateDelivery(feed.FeedClock.Stamp());
        // the gap was taken back
        Assert.False(feed.Machine.DelayGapOnly(1, Harness.Pre));
        // its repeat went back into the late start
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));

        feed.Complete(ownGap, 1);
        var next = NextRequest(ownGap);
        // the next recovery starts at the lost queue's start
        Assert.Equal(At(lostAt), next.After);
    }

    [Fact]
    public void AGapOnlyLatenessOpenedTakenBackByAQuietLaneKeepsTheRepeat()
    {
        LostQueue();
        Stamp taken = feed.FeedClock.Stamp();
        LateDelivery(taken);
        feed.Complete(LostRecovery(), 1);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));

        feed.Unsubscribed(Harness.Pre);
        var ownGap = feed.LastSnapshot(Harness.Pre);
        for (int second = 0; second < 60 && feed.Machine.LateFrom(1, Harness.Pre) != null; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Alive(Harness.Pre);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        }

        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));

        // the lane takes nothing for longer than the limit: the tick takes the gap back into the late start
        for (int second = 0; second < 30 && feed.Machine.DelayGapOnly(1, Harness.Pre); second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if ((long)(feed.Clock.GetUtcNow() - Harness.StartAt).TotalSeconds % 10 == 0)
            {
                feed.Alive(Harness.Pre);
            }
        }

        Assert.False(feed.Machine.DelayGapOnly(1, Harness.Pre));
        // its repeat went back into the late start
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));

        feed.Complete(ownGap, 1);
        var next = NextRequest(ownGap);
        Assert.Equal(At(lostAt), next.After);
    }

    [Fact]
    public void ARepeatCarriedIntoAGapIsConsumedWhenThatGapCloses()
    {
        LostQueue();
        Stamp taken = feed.FeedClock.Stamp();
        LateDelivery(taken);
        feed.Complete(LostRecovery(), 1);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));

        // the queue is lost while the lane is late: the gap carries the repeat, and the lane forgets it
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lostAt), recovery.After);
        feed.Accept(recovery);
        feed.Complete(recovery, 1);
        Assert.Null(feed.Machine.LateFrom(1, Harness.Pre));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);

        // the queue is lost again, the lane on time: the repeat is gone, so the gap starts at its own checkpoint
        long own = feed.Machine.Checkpoint(1, Harness.Pre);
        Assert.True(own > lostAt);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var next = feed.LastSnapshot(Harness.Pre);
        // the repeat was consumed by the gap that closed
        Assert.Equal(At(own), next.After);
    }

    [Fact]
    public void ARepeatInsideTheWindowIsAStartOfItsOwn()
    {
        feed = new Harness(Harness.Settings(), false, 1);
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre, Harness.StartAt.ToUnixTimeMilliseconds() - 30_000);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        Assert.NotNull(first.After);
        feed.Complete(first, 1);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        Stamp taken = feed.FeedClock.Stamp();
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        feed.Machine.Processed(1, Harness.Pre, generated, generated, taken, 0);
        Assert.Equal(Harness.StartAt.ToUnixTimeMilliseconds(), EarliestLateStart(1));

        // the producer's own gap from its last subscribed alive at 10 s completes while the lane is late
        feed.Unsubscribed(Harness.Pre);
        var own = feed.LastSnapshot(Harness.Pre);
        long middle = Harness.StartAt.ToUnixTimeMilliseconds() + 10_000;
        Assert.Equal(At(middle), own.After);
        feed.Accept(own);
        feed.Complete(own, 1);

        // the window's start at 65 s is at 5 s, and its edge at 20 s
        for (int second = 0; second < 55; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if ((long)(feed.Clock.GetUtcNow() - Harness.StartAt).TotalSeconds % 10 == 0)
            {
                feed.Alive(Harness.Pre);
            }

            feed.Machine.Tick();
        }

        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.Tick();
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(own.RequestId, next.RequestId);
        // the repeat inside the window, not the edge past the window's start
        Assert.Equal(At(middle), next.After);
    }

    [Fact]
    public void ARepeatAtTheWindowsStartIsAskedFor()
    {
        feed = new Harness(Harness.Settings(), false, 1);
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre, Harness.StartAt.ToUnixTimeMilliseconds() - 30_000);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        Assert.NotNull(first.After);
        feed.Complete(first, 1);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        Stamp taken = feed.FeedClock.Stamp();
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        feed.Machine.Processed(1, Harness.Pre, generated, generated, taken, 0);
        Assert.Equal(Harness.StartAt.ToUnixTimeMilliseconds(), EarliestLateStart(1));

        // the producer's own gap from its last subscribed alive at 10 s completes while the lane is late
        feed.Unsubscribed(Harness.Pre);
        var own = feed.LastSnapshot(Harness.Pre);
        long middle = Harness.StartAt.ToUnixTimeMilliseconds() + 10_000;
        Assert.Equal(At(middle), own.After);
        feed.Accept(own);
        feed.Complete(own, 1);

        // 60 s on: the window's start is at 10 s, exactly the repeat
        for (int second = 0; second < 60; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if ((long)(feed.Clock.GetUtcNow() - Harness.StartAt).TotalSeconds % 10 == 0)
            {
                feed.Alive(Harness.Pre);
            }

            feed.Machine.Tick();
        }

        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.Tick();
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(own.RequestId, next.RequestId);
        // the repeat exactly at the window's start is asked for
        Assert.Equal(At(middle), next.After);
    }

    [Fact]
    public void ARepeatOneMillisecondBeforeTheWindowsStartIsNotAskedFor()
    {
        feed = new Harness(Harness.Settings(), false, 1);
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre, Harness.StartAt.ToUnixTimeMilliseconds() - 30_000);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        Assert.NotNull(first.After);
        feed.Complete(first, 1);

        // the producer's own gap starts one millisecond before the window's start at 70 s
        feed.Clock.Advance(TimeSpan.FromMilliseconds(9_999));
        feed.Alive(Harness.Pre);
        feed.Unsubscribed(Harness.Pre);
        var own = feed.LastSnapshot(Harness.Pre);
        long middle = Harness.StartAt.ToUnixTimeMilliseconds() + 9_999;
        Assert.Equal(At(middle), own.After);
        feed.Accept(own);

        // the lane takes an on-time message at 20 s, then a late one from that checkpoint
        feed.Clock.Advance(TimeSpan.FromMilliseconds(10_001));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        Stamp taken = feed.FeedClock.Stamp();
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        feed.Machine.Processed(1, Harness.Pre, generated, generated, taken, 0);
        long ownStart = Harness.StartAt.ToUnixTimeMilliseconds() + 20_000;
        Assert.Equal<long?>(middle, feed.Machine.LateRepeat(1, Harness.Pre));
        feed.Complete(own, 1);

        // 50 s on: the window's start is at 10 s, one millisecond past the repeat; the lane's own start at 20 s is
        // inside
        for (int second = 0; second < 50; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if ((long)(feed.Clock.GetUtcNow() - Harness.StartAt).TotalSeconds % 10 == 0)
            {
                feed.Alive(Harness.Pre);
            }

            feed.Machine.Tick();
        }

        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.Tick();
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(own.RequestId, next.RequestId);
        // the repeat before the window is ignored; the gap's own start inside the window is asked for
        Assert.Equal(At(ownStart), next.After);
    }

    [Fact]
    public void AnEnableGapTakesTheRepeatAndTheLaneForgetsIt() => EnableGapTakesTheRepeatAndTheLaneForgetsIt(true);

    /// <summary>As <see cref="AnEnableGapTakesTheRepeatAndTheLaneForgetsIt"/>, with a session that takes no snapshot complete.</summary>
    [Fact]
    public void AnEnableGapTakesTheRepeatAndTheLaneForgetsItForASessionWithoutSnapshotCompletes()
        => EnableGapTakesTheRepeatAndTheLaneForgetsIt(false);

    /// <summary>
    /// <paramref name="takes"/> whether the session takes a snapshot complete; a session that does not takes one and gets
    /// nothing asked of it before the disable, so its lane keeps the repeat through it all the same.
    /// </summary>
    private void EnableGapTakesTheRepeatAndTheLaneForgetsIt(bool takes)
    {
        int session = takes ? 1 : 2;
        feed = new Harness();
        feed.Open(new SessionInfo(session, MessageInterest.AllMessages, takes));
        feed.Start();
        feed.BothUp(session);
        if (!takes)
        {
            // past what the first full snapshot, which no snapshot complete says is published, may still owe it
            feed.Clock.Advance(TimeSpan.FromSeconds(321));
            feed.Alive(Harness.Pre);
            feed.LiveMessage(session, Harness.Pre, TimeSpan.Zero);
            feed.Machine.Tick();
        }

        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(session, Harness.Pre, TimeSpan.Zero);
        lostAt = feed.Machine.Checkpoint(session, Harness.Pre);
        feed.Machine.ChannelLost(session);
        feed.Machine.ChannelReopened(session);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lostAt), recovery.After);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(session, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        Stamp taken = feed.FeedClock.Stamp();
        LateDelivery(session, taken);
        feed.Complete(recovery, session);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(session, Harness.Pre));

        // the producer is disabled and enabled again: the enable's gap takes the repeat
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var enableRecovery = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(recovery.RequestId, enableRecovery.RequestId);
        // the enable's gap takes the repeat
        Assert.Equal(At(lostAt), enableRecovery.After);
        feed.Accept(enableRecovery);
        feed.Complete(enableRecovery, session);

        // the lane forgot the repeat: the resume point moves on and a later loss asks from its own checkpoint
        if (!takes)
        {
            // past what the recovery the lane did not see complete may still owe it
            feed.Clock.Advance(TimeSpan.FromSeconds(321));
            feed.Alive(Harness.Pre);
            feed.LiveMessage(session, Harness.Pre, TimeSpan.Zero);
            feed.Machine.Tick();
        }

        var point = feed.TimestampForRecovery(Harness.Pre);
        // the resume point moves on once the enable's gap used the repeat
        Assert.NotNull(point);
        Assert.True(point.Value > At(lostAt));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(session, Harness.Pre, TimeSpan.Zero);
        long own = feed.Machine.Checkpoint(session, Harness.Pre);
        Assert.True(own > lostAt);
        feed.Machine.ChannelLost(session);
        feed.Machine.ChannelReopened(session);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(enableRecovery.RequestId, next.RequestId);
        // the lane's own checkpoint, not the repeat it forgot
        Assert.Equal(At(own), next.After);
    }

    [Fact]
    public void ADeliveryTakenBeforeACompletionAndHandledAfterItsRepeatDoesNotAskForItAgain()
    {
        LostQueue();
        // the session takes a late, an on-time and a late delivery before the completion, and handles them after it
        Stamp late = feed.FeedClock.Stamp();
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Stamp onTime = feed.FeedClock.Stamp();
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Stamp lateAgain = feed.FeedClock.Stamp();
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Complete(LostRecovery(), 1);
        LateDelivery(late);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));
        feed.Machine.Processed(1, Harness.Pre, onTime.Wall, onTime.Wall, onTime, 0);
        feed.Machine.Tick();
        var repeat = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(LostRecovery().RequestId, repeat.RequestId);
        Assert.Equal(At(lostAt), repeat.After);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Complete(repeat, 1);

        LateDelivery(lateAgain);
        // the start was repeated for every delivery taken before
        Assert.True(EarliestLateStart(1) > lostAt);
    }

    /// <summary>Handled after: a late delivery taken before the first completion. Otherwise the session is on time again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARecoveryFromTheWindowsEdgeSettlesTheStartsBeforeTheWindow(bool handledAfter)
    {
        feed = new Harness(Harness.Settings(), false, 1);
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre, Harness.StartAt.ToUnixTimeMilliseconds() - 30_000);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        lostAt = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lostAt), recovery.After);
        Stamp taken = feed.FeedClock.Stamp();
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Complete(recovery, 1);
        if (!handledAfter)
        {
            LateDelivery(taken);
            Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));
        }

        feed.Advance(TimeSpan.FromSeconds(80));
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var edge = feed.LastSnapshot(Harness.Pre);
        // the window's edge
        Assert.True(edge.After > At(lostAt + 10_000));
        if (!handledAfter)
        {
            feed.Accept(edge);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
            feed.Machine.Tick();
            // in the session's gap
            Assert.Equal(lostAt, feed.Machine.GapRepeat(1, Harness.Pre));
        }

        feed.Complete(edge, 1);

        if (handledAfter)
        {
            LateDelivery(taken);
        }

        long start = handledAfter ? EarliestLateStart(1) : feed.Machine.GapFrom(1, Harness.Pre);
        // the start before the window is settled
        Assert.True(start > lostAt);
        if (!handledAfter)
        {
            var repeat = feed.LastSnapshot(Harness.Pre);
            Assert.NotEqual(edge.RequestId, repeat.RequestId);
            // the producer's own gap is repeated from where the recovery asked
            Assert.Equal(edge.After, repeat.After);
        }
    }

    [Fact]
    public void ARecoveryThatASessionDidNotSeeCompleteLeavesItsStartToRepeat()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Unsubscribed(Harness.Pre);
        var own = feed.LastSnapshot(Harness.Pre);
        lostAt = own.After!.Value.ToUnixTimeMilliseconds();
        feed.Accept(own);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        Stamp taken = feed.FeedClock.Stamp();
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        LateDelivery(taken);
        feed.Machine.Processed(2, Harness.Pre, generated, generated, taken, 0);
        feed.Complete(own, 1);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(2, Harness.Pre));

        // session 1 loses its queue and asks from there once more; session 2 is late all along
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var repeat = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(own.RequestId, repeat.RequestId);
        Assert.Equal(At(lostAt), repeat.After);
        feed.Complete(repeat, 1);
        // session 2 did not see the repeat complete
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(2, Harness.Pre));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASessionOnTimeWhileItsStartIsRepeatedForAnotherKeepsIt(bool itsQueueLostToo)
    {
        var recovery = TwoSessionsWithAStartToRepeat();
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var repeat = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(recovery.RequestId, repeat.RequestId);
        Assert.Equal(At(lostAt), repeat.After);
        feed.Accept(repeat);

        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Machine.Tick();
        // on time again, with a gap of its own
        Assert.True(feed.Machine.DelayGapOnly(2, Harness.Pre));
        Assert.Equal(lostAt, feed.Machine.GapRepeat(2, Harness.Pre));
        // session 2 has the snapshot_complete before it loses its queue, so the recovery goes on for session 1
        feed.Machine.SnapshotComplete(2, Harness.Pre, repeat.RequestId);
        if (itsQueueLostToo)
        {
            feed.Machine.ChannelLost(2);
            feed.Machine.ChannelReopened(2);
        }

        // the repeat is still in flight
        Assert.Equal(repeat, feed.LastSnapshot(Harness.Pre));
        long completed = feed.Counters.Completed();
        feed.Machine.SnapshotComplete(1, Harness.Pre, repeat.RequestId);
        Assert.Equal(completed + 1, feed.Counters.Completed());
        // it was late while the repeat arrived, which was not asked for its own gap
        Assert.Equal(lostAt, feed.Machine.GapRepeat(2, Harness.Pre));
    }

    [Fact]
    public void ARecoveryFromALaterStartLeavesTheStartToRepeatInTheGapOfASessionOnTimeAgain()
    {
        var recovery = TwoSessionsWithAStartToRepeat();
        feed.Unsubscribed(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var own = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(recovery.RequestId, own.RequestId);
        Assert.True(own.After > At(lostAt));
        feed.Accept(own);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Machine.Tick();
        Assert.True(feed.Machine.DelayGapOnly(2, Harness.Pre));

        feed.Complete(own, 1, 2);
        // not repeated yet
        Assert.Equal(lostAt, feed.Machine.GapRepeat(2, Harness.Pre));
    }

    [Fact]
    public void ARecoveryForAnotherSessionLeavesTheStartToRepeatOfASessionStillLate()
    {
        TwoSessionsWithAStartToRepeat();
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var repeat = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lostAt), repeat.After);
        feed.Accept(repeat);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.LiveMessage(2, Harness.Pre, LateBy);
        feed.Complete(repeat, 1, 2);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(2, Harness.Pre));

        // on time again, session 2 has the start repeated for itself, and only once, late again or not
        var own = feed.LastSnapshot(Harness.Pre);
        for (int second = 0; second < 90 && own.RequestId == repeat.RequestId; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Alive(Harness.Pre);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
            feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
            own = feed.LastSnapshot(Harness.Pre);
        }

        Assert.NotEqual(repeat.RequestId, own.RequestId);
        Assert.Equal(At(lostAt), own.After);
        feed.Accept(own);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(2, Harness.Pre, LateBy);
        feed.Complete(own, 1, 2);
        Assert.NotNull(feed.Machine.LateFrom(2, Harness.Pre));
        Assert.Null(feed.Machine.LateRepeat(2, Harness.Pre));
    }

    [Fact]
    public void AFullSnapshotLeavesAStartToRepeat()
    {
        var recovery = TwoSessionsWithAStartToRepeat();
        feed.Unsubscribed(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var own = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(recovery.RequestId, own.RequestId);
        Assert.True(own.After > At(lostAt));
        // the API rejects the starts until the producer is asked for a full snapshot, both sessions late all along
        var full = own;
        for (int refused = 0; refused < 10 && full.After != null; refused++)
        {
            feed.Refuse(full, 404, true);
            int before = feed.Snapshots(Harness.Pre).Count;
            for (int second = 0; second < 300 && feed.Snapshots(Harness.Pre).Count == before; second++)
            {
                feed.Advance(TimeSpan.FromSeconds(1));
                feed.Alive(Harness.Pre);
                feed.LiveMessage(1, Harness.Pre, LateBy);
                feed.LiveMessage(2, Harness.Pre, LateBy);
            }

            full = feed.LastSnapshot(Harness.Pre);
        }

        // a full snapshot stands in
        Assert.Null(full.After);
        feed.Complete(full, 1, 2);
        // it gives the state, not the messages since the start
        Assert.Equal(lostAt, EarliestLateStart(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARecoveryFromTheWindowsEdgeIsRepeatedFromWhereItAsked(bool handledAfter)
    {
        var edge = RecoveryFromTheWindowsEdge();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        Stamp taken = feed.FeedClock.Stamp();
        if (!handledAfter)
        {
            LateDelivery(taken);
        }

        feed.Complete(edge, 1);
        if (handledAfter)
        {
            LateDelivery(taken);
        }

        var repeat = NextRequestWithin(edge, TimeSpan.FromSeconds(10));
        // still inside the window
        Assert.Equal(edge.After, repeat.After);

        feed.Accept(repeat);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        LateDelivery(feed.FeedClock.Stamp());
        feed.Complete(repeat, 1);
        // once
        Assert.True(NextRequestWithin(repeat, TimeSpan.FromMinutes(3)).After > edge.After);
    }

    [Fact]
    public void AQueueLostBetweenTwoCompletesOfARecoveryFromTheWindowsEdgeAsksFromThatEdge()
    {
        var edge = RecoveryFromTheWindowsEdge(new SessionInfo(2, MessageInterest.PrematchMessagesOnly, true));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        LateDelivery(feed.FeedClock.Stamp());
        feed.Machine.SnapshotComplete(1, Harness.Pre, edge.RequestId);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        // still in flight for session 2
        Assert.Equal(edge, feed.LastSnapshot(Harness.Pre));

        feed.Machine.SnapshotComplete(2, Harness.Pre, edge.RequestId);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(edge.RequestId, next.RequestId);
        // still inside the window
        Assert.Equal(edge.After, next.After);
    }

    [Fact]
    public void ASessionWithoutSnapshotCompletesRepeatsARecoveryFromTheWindowsEdgeFromThatEdge()
    {
        var edge = RecoveryFromTheWindowsEdge(new SessionInfo(2, MessageInterest.PrematchMessagesOnly, false));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.LiveMessage(2, Harness.Pre, LateBy);
        feed.Complete(edge, 1);
        // where the recovery asked from, not where the gap began
        Assert.Equal<long?>(
            edge.After!.Value.ToUnixTimeMilliseconds(), feed.Machine.LateRepeat(2, Harness.Pre));
    }

    [Fact]
    public void ALaneOnTimeAgainForgetsItsRepeatForASessionWithoutSnapshotCompletes()
    {
        feed = new Harness();
        feed.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
        feed.Start();
        feed.BothUp(2);
        PassWhatIsOwed(2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        lostAt = feed.Machine.Checkpoint(2, Harness.Pre);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lostAt), recovery.After);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        LateDelivery(2, feed.FeedClock.Stamp());
        feed.Complete(recovery, 2);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(2, Harness.Pre));

        // on time again: the repeat goes into a gap of lateness alone, which asks for it once
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Machine.Tick();
        var repeat = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(recovery.RequestId, repeat.RequestId);
        Assert.Equal(At(lostAt), repeat.After);
        feed.Complete(repeat, 2);

        // the lane forgot the repeat: the resume point moves on and a later loss asks from its own checkpoint
        PassWhatIsOwed(2);
        var point = feed.TimestampForRecovery(Harness.Pre);
        // the resume point moves on once the gap of lateness alone used the repeat
        Assert.NotNull(point);
        Assert.True(point.Value > At(lostAt));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        long own = feed.Machine.Checkpoint(2, Harness.Pre);
        Assert.True(own > lostAt);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(repeat.RequestId, next.RequestId);
        // the lane's own checkpoint, not the repeat it forgot
        Assert.Equal(At(own), next.After);
    }

    [Fact]
    public void ALossForgetsTheRepeatForASessionWithoutSnapshotCompletes()
    {
        feed = new Harness();
        feed.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
        feed.Start();
        feed.BothUp(2);
        PassWhatIsOwed(2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        lostAt = feed.Machine.Checkpoint(2, Harness.Pre);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lostAt), recovery.After);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        LateDelivery(2, feed.FeedClock.Stamp());
        feed.Complete(recovery, 2);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(2, Harness.Pre));

        // the queue is lost while the lane is late: the gap takes the repeat, and the lane forgets it
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(recovery.RequestId, second.RequestId);
        Assert.Equal(At(lostAt), second.After);
        feed.Complete(second, 2);
        Assert.Null(feed.Machine.LateFrom(2, Harness.Pre));

        // the lane forgot the repeat: a later loss asks from its own checkpoint
        PassWhatIsOwed(2);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        long own = feed.Machine.Checkpoint(2, Harness.Pre);
        Assert.True(own > lostAt);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(second.RequestId, next.RequestId);
        // the lane's own checkpoint, not the repeat forgotten with the loss
        Assert.Equal(At(own), next.After);
    }

    [Fact]
    public void TheResumePointIsTheLostQueuesStartWhileTheRepeatIsOutstanding()
    {
        LostQueue();
        Stamp taken = feed.FeedClock.Stamp();
        LateDelivery(taken);
        feed.Complete(LostRecovery(), 1);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));
        // the resume point goes back to the lost queue's start while the repeat is outstanding
        Assert.Equal<DateTimeOffset?>(At(lostAt), feed.TimestampForRecovery(Harness.Pre));

        var next = NextRequest(LostRecovery());
        Assert.Equal(At(lostAt), next.After);
        // the repeat in the open gap holds the resume point there
        Assert.Equal<DateTimeOffset?>(At(lostAt), feed.TimestampForRecovery(Harness.Pre));

        feed.Complete(next, 1);
        var point = feed.TimestampForRecovery(Harness.Pre);
        // once the repeat is used, the resume point moves on
        Assert.NotNull(point);
        Assert.True(point.Value > At(lostAt));
    }

    [Fact]
    public void ALossMarksAFinishedRecoveryItReachesBackToForASessionThatTakesNoSnapshotComplete()
    {
        var recovery = TwoSessionsWithARepeat();

        // a recovery from session 1's position in between completes: it is the finished one
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var between = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(recovery.RequestId, between.RequestId);
        Assert.Equal(At(feed.Machine.Checkpoint(1, Harness.Pre)), between.After);
        feed.Accept(between);
        feed.Complete(between, 1);

        // session 2 takes an on-time message past what that recovery owes it, then its queue is lost
        TakePastWhatIsOwed();
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lostAt), next.After);
        feed.Accept(next);

        // session 2's dispatcher tells a discard of the finished recovery: it is already discarded by the loss
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, between.RequestId);
        Assert.True(feed.Machine.GapDropped(2, Harness.Pre));
        feed.Complete(next, 1);
        // the gap is closed by the recovery that covered it
        Assert.Equal(-1, feed.Machine.GapRepeat(2, Harness.Pre));
    }

    [Fact]
    public void ALossMarksAnActiveRecoveryItReachesBackToForASessionThatTakesNoSnapshotComplete()
    {
        var recovery = TwoSessionsWithARepeat();

        // a recovery from session 1's position in between is in flight
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var active = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(recovery.RequestId, active.RequestId);
        Assert.Equal(At(feed.Machine.Checkpoint(1, Harness.Pre)), active.After);
        feed.Accept(active);

        // session 2 takes an on-time message past what the first recovery owes it, then its queue is lost
        TakePastWhatIsOwed();
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Complete(active, 1);
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(active.RequestId, next.RequestId);
        Assert.Equal(At(lostAt), next.After);
        feed.Accept(next);

        // session 2's dispatcher tells a discard of the active recovery: it is already discarded by the loss
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, active.RequestId);
        Assert.True(feed.Machine.GapDropped(2, Harness.Pre));
        feed.Complete(next, 1);
        // the gap is closed by the recovery that covered it
        Assert.Equal(-1, feed.Machine.GapFrom(2, Harness.Pre));
    }

    // ---- a slow session: each completed recovery repeats its gap's start once, then the starts move on

    private static readonly TimeSpan RecoveryTime = TimeSpan.FromSeconds(130);
    private static readonly TimeSpan MaxInactivity = TimeSpan.FromSeconds(20);
    private const int Rounds = 9;

    private enum After
    {
        Reset,
        Lost,
        Disabled,
        Alternate
    }

    private sealed record SlowRun(List<long> Starts, List<long> OwnStarts);

    /// <summary>
    /// A session that takes a fifth of what is sent, with every recovery completing 130 s after it was asked for. After
    /// each completion <paramref name="after"/> says what happens: the safety net resets the session, its queue is lost, the
    /// producer is disabled and enabled, or the last two alternate. Returns the start of each recovery request and the
    /// own start of the gap it closed.
    /// </summary>
    private static SlowRun SlowSession(After after)
    {
        var slow = new Slow(after);
        slow.BecomeLate();
        for (int round = 0; round < Rounds; round++)
        {
            slow.AfterCompletion(round);
            slow.CompleteRecovery();
        }

        return new SlowRun(slow.Starts, slow.OwnStarts);
    }

    private sealed class Slow
    {
        internal readonly Harness Feed = new();
        internal readonly List<long> Starts = new();
        internal readonly List<long> OwnStarts = new();
        private readonly After _after;
        private long _position;
        private long _checkpoint;
        private long _lateStart;
        private long _lastProcessedAt;
        private long _askedAt;
        private long _doneAt;
        private int _second;
        private int _seen;
        private bool _lateKnown;
        private IOutbox.Call.Snapshot? _running;

        internal Slow(After after)
        {
            _after = after;
            Feed.Open(1, MessageInterest.PrematchMessagesOnly);
            Feed.Start();
            Feed.Alive(Harness.Pre);
            Feed.Complete(Feed.LastSnapshot(Harness.Pre), 1);
            Feed.RunWithAlives(TimeSpan.FromSeconds(30));
            _position = Feed.Now();
            _checkpoint = _position;
            _seen = Feed.Snapshots(Harness.Pre).Count;
            _lastProcessedAt = Feed.Now();
        }

        internal void BecomeLate()
        {
            for (int step = 0; step < 120 && !_lateKnown; step++)
            {
                Advance();
            }

            // the lane is late
            Assert.True(_lateKnown);
        }

        /// <summary>One second of the slow session: an alive every ten seconds, a message every five, and a tick.</summary>
        private void Advance()
        {
            _second++;
            Feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (_second % 10 == 0)
            {
                Feed.Alive(Harness.Pre);
            }

            if (_second % 5 == 0)
            {
                _position += 1000;
                long now = Feed.Now();
                long age = now - _position;
                Feed.Machine.Processed(1, Harness.Pre, _position, _position, Stamp.Of(now), 0);
                if (!_lateKnown && age > MaxInactivity.TotalMilliseconds)
                {
                    // the checkpoint before the first late delivery is the lane's own late start
                    _lateStart = _checkpoint;
                    _lateKnown = true;
                }

                _checkpoint = Math.Max(_checkpoint, _position);
                _lastProcessedAt = now;
            }

            Feed.Machine.Tick();
        }

        private IOutbox.Call.Snapshot NewRequest()
        {
            // a recovery was asked for
            Assert.True(Feed.Snapshots(Harness.Pre).Count > _seen);
            _seen = Feed.Snapshots(Harness.Pre).Count;
            return Feed.LastSnapshot(Harness.Pre);
        }

        internal void AfterCompletion(int round)
        {
            bool lost = _after == After.Lost || (_after == After.Alternate && round % 2 == 0);
            bool disabled = _after == After.Disabled || (_after == After.Alternate && round % 2 != 0);
            if (_after == After.Reset)
            {
                ResetSession();
            }
            else if (lost)
            {
                OwnStarts.Add(_lateStart);
                Feed.Machine.ChannelLost(1);
                Feed.Machine.ChannelReopened(1);
                _position = Feed.Now();
                _lateKnown = false;
                Feed.Alive(Harness.Pre);
                Ask();
            }
            else
            {
                Assert.True(disabled);
                OwnStarts.Add(_lateStart);
                Feed.Machine.ProducerDisabled(Harness.Pre);
                Feed.Clock.Advance(TimeSpan.FromSeconds(1));
                Feed.Machine.ProducerEnabled(Harness.Pre);
                Feed.Alive(Harness.Pre);
                _lateKnown = false;
                Ask();
            }
        }

        private void ResetSession()
        {
            int resets = Feed.Resets.Count;
            for (int waited = 0; waited < 300 && Feed.Resets.Count == resets; waited++)
            {
                Advance();
                if (Feed.Snapshots(Harness.Pre).Count > _seen)
                {
                    // the recovery the net asks for before it resets, which the API accepts
                    var asked = NewRequest();
                    Feed.Accept(asked);
                }
            }

            // the safety net reset the session
            Assert.Equal(resets + 1, Feed.Resets.Count);
            OwnStarts.Add(_lateStart);
            Feed.ResetDone();
            _position = Feed.Now();
            _lateKnown = false;
            Ask();
        }

        private void Ask()
        {
            _running = NewRequest();
            _askedAt = Feed.Now();
            Starts.Add(_running.After!.Value.ToUnixTimeMilliseconds());
            Feed.Accept(_running);
            _doneAt = Feed.Now() + (long)RecoveryTime.TotalMilliseconds;
        }

        internal void CompleteRecovery()
        {
            while (Feed.Now() < _doneAt)
            {
                Advance();
            }

            Feed.Complete(_running!, 1);
            _checkpoint = Math.Max(_checkpoint, _askedAt);
            long completedAt = Feed.Now();
            // the session takes a message after the completion before the next event
            while (_lastProcessedAt <= completedAt)
            {
                Advance();
            }
        }
    }

    private static void AssertMovesOn(SlowRun run)
    {
        List<long> starts = run.Starts;
        List<long> ownStarts = run.OwnStarts;
        Assert.True(starts.Count >= 8);
        Assert.Equal(starts.Count, ownStarts.Count);
        // the one repeat
        Assert.Equal(starts[0], starts[1]);
        for (int n = 2; n < starts.Count; n++)
        {
            // start {n} is later than the one two before it
            Assert.True(starts[n] > starts[n - 2]);
            // start {n} repeats only once
            Assert.True(starts[n] > starts[n - 1]);
        }

        for (int n = 1; n < starts.Count; n++)
        {
            // start {n} is no later than the own start of the gap before it
            Assert.True(starts[n] <= ownStarts[n - 1]);
        }
    }

    [Fact]
    public void ASlowSessionWhoseQueueIsLostAfterEachCompletionMovesOn()
        => AssertMovesOn(SlowSession(After.Lost));

    [Fact]
    public void ASlowSessionWhoseProducerIsDisabledAndEnabledAfterEachCompletionMovesOn()
        => AssertMovesOn(SlowSession(After.Disabled));

    [Fact]
    public void ASlowSessionWhoseQueueLossAndDisableAlternateAfterEachCompletionMovesOn()
        => AssertMovesOn(SlowSession(After.Alternate));

    [Fact]
    public void ASlowSessionResetByTheSafetyNetAfterEachCompletionMovesOn()
        => AssertMovesOn(SlowSession(After.Reset));

    /// <summary>
    /// A session that stays slow is reset by the safety net again and again, and each recovery after a reset
    /// completes while it is late. The recovery the net asks for before a reset is given up by it, which is no reason
    /// to repeat its start once more: the starts move on. The first one is asked from three times, as the session
    /// handled nothing on time between the first two and is late from there both times.
    /// </summary>
    [Fact]
    public void ASessionResetByTheSafetyNetAfterEachCompletionMovesOnFromTheFourthRound()
    {
        feed = new Harness(Harness.Settings(), false, 600);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var starts = new List<DateTimeOffset>();
        for (int round = 0; round < 6; round++)
        {
            int resets = feed.Resets.Count;
            Assert.True(
                StaleUntilAsked(1, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(30)) > 0,
                "the net asked for a recovery");
            feed.Accept(feed.LastSnapshot(Harness.Pre));
            feed.Accept(feed.LastSnapshot(Harness.Live));
            Assert.True(feed.Resets.Count == resets + 1, "the reset is made");
            feed.ResetDone();
            var follow = feed.LastSnapshot(Harness.Pre);
            starts.Add(follow.After!.Value);
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.LiveMessage(1, Harness.Pre, LateBy);
            feed.Complete(follow, 1);
            feed.Complete(feed.LastSnapshot(Harness.Live), 1);
            Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
        }

        Assert.All(starts.GetRange(0, 3), start => Assert.Equal(starts[0], start));
        for (int i = 3; i < starts.Count; i++)
        {
            Assert.True(starts[i] > starts[i - 1], "starts after the round before");
        }
    }

    [Fact]
    public void TheRecoveryThatRepeatsALostQueuesStartSettlesItThoughItCancelsTheReset()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        lostAt = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lostAt), recovery.After);
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        Stamp taken = feed.FeedClock.Stamp();
        LateDelivery(taken);
        feed.Complete(recovery, 1);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));

        // the safety net asks for recoveries before it resets: the pending gap carries the repeat
        int before = feed.Snapshots(Harness.Pre).Count;
        for (int second = 0; second < 180 && feed.Snapshots(Harness.Pre).Count == before; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if ((long)(feed.Clock.GetUtcNow() - Harness.StartAt).TotalSeconds % 10 == 0)
            {
                feed.Alive(Harness.Pre);
            }

            long now = feed.Now();
            feed.Machine.Processed(
                1, Harness.Pre, now - (long)TimeSpan.FromMinutes(3).TotalMilliseconds, now, Stamp.Of(now), 0);
            feed.Machine.Tick();
        }

        Assert.True(feed.Snapshots(Harness.Pre).Count > before, "a recovery was asked for");
        var asked = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lostAt), asked.After);
        Assert.Equal(lostAt, feed.Machine.GapRepeat(1, Harness.Pre));

        // the recovery the net asked for completes before the reset: the reset is cancelled
        feed.Machine.SnapshotComplete(1, Harness.Pre, asked.RequestId);
        Assert.Empty(feed.Resets);
        long own = EarliestLateStart(1);
        Assert.True(own > lostAt, "the start was asked for once more");

        // on time again: the lane asks from its own late start
        Assert.Equal(At(own), NextRequestWithin(asked, TimeSpan.FromMinutes(10)).After);
    }

    [Fact]
    public void ARepeatFoundAfterTheSafetyNetOpenedItsPendingGapGoesIntoTheResetGap()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        lostAt = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var preRecovery = feed.LastSnapshot(Harness.Pre);
        var liveRecovery = feed.LastSnapshot(Harness.Live);
        Assert.Equal(At(lostAt), preRecovery.After);
        feed.Accept(preRecovery);
        feed.Accept(liveRecovery);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > lostAt);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        Stamp taken = feed.FeedClock.Stamp();
        feed.Complete(preRecovery, 1);
        feed.Complete(liveRecovery, 1);
        Assert.Null(feed.Machine.LateFrom(1, Harness.Pre));

        // live's stale samples open the net's pending gaps while prematch's lane has no repeat
        int before = feed.Snapshots(Harness.Pre).Count;
        for (int second = 0; second < 180 && feed.Snapshots(Harness.Pre).Count == before; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if ((long)(feed.Clock.GetUtcNow() - Harness.StartAt).TotalSeconds % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            long now = feed.Now();
            feed.Machine.Processed(
                1, Harness.Live, now - (long)TimeSpan.FromMinutes(3).TotalMilliseconds, now, Stamp.Of(now), 0);
        }

        Assert.True(feed.Snapshots(Harness.Pre).Count > before, "the net asked for a recovery");
        var netPre = feed.LastSnapshot(Harness.Pre);
        var netLive = feed.LastSnapshot(Harness.Live);
        Assert.Equal(At(feed.Machine.Checkpoint(1, Harness.Pre)), netPre.After);

        // a late delivery taken before the earlier completion is handled: the lane gets its repeat
        LateDelivery(taken);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));

        // the reset is made: its gap takes the repeat the lane got after the pending gap opened
        feed.Accept(netPre);
        feed.Accept(netLive);
        Assert.Single(feed.Resets);
        feed.ResetDone();
        var afterReset = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(netPre.RequestId, afterReset.RequestId);
        Assert.Equal(At(lostAt), afterReset.After);
    }

    [Fact]
    public void AResetGivesTheRepeatsOfADisabledProducersLaneToItsGap()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        lostAt = feed.Machine.Checkpoint(1, Harness.Live);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var liveRecovery = feed.LastSnapshot(Harness.Live);
        var preRecovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lostAt), liveRecovery.After);
        Assert.Equal(At(lostAt), preRecovery.After);
        feed.Accept(liveRecovery);
        feed.Accept(preRecovery);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        Stamp taken = feed.FeedClock.Stamp();
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        feed.Machine.Processed(1, Harness.Live, generated, generated, taken, 0);
        feed.Complete(liveRecovery, 1);
        feed.Complete(preRecovery, 1);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Live));

        // live is disabled with the repeat still outstanding, and prematch's staleness resets the session
        feed.Producers.SetProducerState(Harness.Live, false);
        int resets = feed.Resets.Count;
        int before = feed.Snapshots(Harness.Pre).Count;
        for (int second = 0; second < 180 && feed.Resets.Count == resets; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if ((long)(feed.Clock.GetUtcNow() - Harness.StartAt).TotalSeconds % 10 == 0)
            {
                feed.Alive(Harness.Pre);
            }

            long now = feed.Now();
            feed.Machine.Processed(
                1, Harness.Pre, now - (long)TimeSpan.FromMinutes(3).TotalMilliseconds, now, Stamp.Of(now), 0);
            feed.Machine.Tick();
            if (feed.Snapshots(Harness.Pre).Count > before)
            {
                before = feed.Snapshots(Harness.Pre).Count;
                feed.Accept(feed.LastSnapshot(Harness.Pre));
            }
        }

        Assert.True(feed.Resets.Count == resets + 1, "the safety net reset the session");
        feed.ResetDone();

        // live is enabled again: its gap starts at the lost queue's start, the repeat the reset kept
        int liveBefore = feed.Snapshots(Harness.Live).Count;
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Alive(Harness.Live);
        Assert.True(feed.Snapshots(Harness.Live).Count > liveBefore, "enabling the producer asked for a new recovery");
        Assert.NotEqual(liveRecovery.RequestId, feed.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(At(lostAt), feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void TheRecoveryThatRepeatsAStartSettlesItAfterTheLaneWentOnTimeAgain()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        lostAt = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        Stamp taken = feed.FeedClock.Stamp();
        LateDelivery(taken);
        feed.Complete(recovery, 1);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));

        // the safety net opens a pending gap and asks for a recovery, which is not accepted yet
        int before = feed.Snapshots(Harness.Pre).Count;
        for (int second = 0; second < 180 && feed.Snapshots(Harness.Pre).Count == before; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if ((long)(feed.Clock.GetUtcNow() - Harness.StartAt).TotalSeconds % 10 == 0)
            {
                feed.Alive(Harness.Pre);
            }

            long now = feed.Now();
            feed.Machine.Processed(
                1, Harness.Pre, now - (long)TimeSpan.FromMinutes(3).TotalMilliseconds, now, Stamp.Of(now), 0);
            feed.Machine.Tick();
        }

        Assert.True(feed.Snapshots(Harness.Pre).Count > before, "a recovery was asked for");
        var asked = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(lostAt), asked.After);

        // on time again: the recovery in flight covers the net's pending gap, so the lane keeps its late start
        for (int second = 0; second < 5; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Alive(Harness.Pre);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        }

        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));
        Assert.False(feed.Machine.DelayGap(1, Harness.Pre));

        // the recovery the net asked for completes before the reset: the reset is cancelled
        feed.Machine.SnapshotComplete(1, Harness.Pre, asked.RequestId);
        Assert.Empty(feed.Resets);
        Assert.True(NextRequestWithin(asked, TimeSpan.FromMinutes(10)).After > At(lostAt));
    }

    [Fact]
    public void ALateDeliveryWhileAProducersOwnGapRecoveryIsInFlightKeepsItsStartAsARepeat()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long own = feed.Machine.Checkpoint(1, Harness.Pre);
        Stamp taken = feed.FeedClock.Stamp();
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        feed.Machine.Processed(1, Harness.Pre, generated, generated, taken, 0);
        Assert.Equal(own, EarliestLateStart(1));

        // the producer's own gap from its last subscribed alive at 30 s is in flight
        feed.Unsubscribed(Harness.Pre);
        var producerGap = feed.LastSnapshot(Harness.Pre);
        long middle = Harness.StartAt.AddSeconds(30).ToUnixTimeMilliseconds();
        Assert.Equal(At(middle), producerGap.After);
        feed.Accept(producerGap);
        // a late delivery while it is in flight: its start is a repeat, not the lane's own late start
        feed.Machine.Processed(1, Harness.Pre, generated, generated, taken, 0);
        Assert.Equal<long?>(middle, feed.Machine.LateRepeat(1, Harness.Pre));
        feed.Complete(producerGap, 1);
        Assert.Equal<long?>(middle, feed.Machine.LateRepeat(1, Harness.Pre));

        // the safety net opens a pending gap and resets the session
        int before = feed.Snapshots(Harness.Pre).Count;
        for (int second = 0; second < 180 && feed.Snapshots(Harness.Pre).Count == before; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if ((long)(feed.Clock.GetUtcNow() - Harness.StartAt).TotalSeconds % 10 == 0)
            {
                feed.Alive(Harness.Pre);
            }

            long now = feed.Now();
            feed.Machine.Processed(
                1, Harness.Pre, now - (long)TimeSpan.FromMinutes(3).TotalMilliseconds, now, Stamp.Of(now), 0);
            feed.Machine.Tick();
        }

        Assert.True(feed.Snapshots(Harness.Pre).Count > before, "a recovery was asked for");
        var asked = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(middle), asked.After);
        feed.Accept(asked);
        Assert.Single(feed.Resets);
        feed.ResetDone();
        var afterReset = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(asked.RequestId, afterReset.RequestId);
        Assert.Equal(At(middle), afterReset.After);
        feed.Accept(afterReset);

        // the lane is late when the reset's recovery completes: its gap's own start is carried
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        Stamp again = feed.FeedClock.Stamp();
        long late = again.Wall - (long)LateBy.TotalMilliseconds;
        feed.Machine.Processed(1, Harness.Pre, late, late, again, 0);
        feed.Complete(afterReset, 1);

        // on time again: the next recovery starts at the own start of the gap the reset closed, not at the repeat again
        int beforeNext = feed.Snapshots(Harness.Pre).Count;
        for (int second = 0; second < 60 && feed.Snapshots(Harness.Pre).Count == beforeNext; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Alive(Harness.Pre);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        }

        Assert.True(feed.Snapshots(Harness.Pre).Count > beforeNext, "a recovery was asked for");
        Assert.Equal(At(own), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void ASampleTakenBeforeTheCompletionAndUnhandledAtTheCloseKeepsTheLostQueuesStart()
    {
        LostQueue();
        Stamp taken = feed.FeedClock.Stamp();
        feed.Complete(LostRecovery(), 1);
        feed.Machine.Closing();

        feed.Machine.SampleAtClose(
            1, Harness.Pre, taken.Wall - (long)LateBy.TotalMilliseconds, taken, RecoveryMachine.NewestQueue, 0);

        // late from the lost queue's start, not only from the checkpoint before the completion
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));
        // the published resume point goes back to the lost queue's start
        Assert.Equal(At(lostAt), feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void AnAliveLeftAtTheCloseTakesThePointBackToTheLostQueuesStartForALaneSilentSinceBeforeTheCompletion()
    {
        LostQueue();
        feed.Complete(LostRecovery(), 1);
        feed.Clock.Advance(LateBy);
        feed.Alive(Harness.Pre);
        var backTo = new Dictionary<long, long>();

        feed.Machine.QuietStartsWithAlive(Harness.Pre, feed.FeedClock.MonoMillis(), backTo);

        // the lane silent since before the completion starts at the lost queue's start
        Assert.Single(backTo);
        Assert.Equal(lostAt, backTo[Harness.Pre]);
    }

    [Fact]
    public void ASampleTakenAfterTheCompletionAndUnhandledAtTheCloseStartsAtTheSessionsOwnPosition()
    {
        LostQueue();
        feed.Complete(LostRecovery(), 1);
        long own = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Stamp taken = feed.FeedClock.Stamp();
        feed.Machine.Closing();

        feed.Machine.SampleAtClose(
            1, Harness.Pre, taken.Wall - (long)LateBy.TotalMilliseconds, taken, RecoveryMachine.NewestQueue, 0);

        Assert.Equal(own, EarliestLateStart(1));
    }

    [Fact]
    public void ACloseWithAStaleClockOffsetKeepsTheRepeat()
    {
        LostQueue();
        Stamp taken = feed.FeedClock.Stamp();
        feed.Complete(LostRecovery(), 1);
        // no alive for longer than two intervals: the producer's clock offset is stale
        feed.Clock.Advance(TimeSpan.FromSeconds(25));
        feed.Machine.Closing();

        feed.Machine.SampleAtClose(
            1, Harness.Pre, taken.Wall - (long)LateBy.TotalMilliseconds, taken, RecoveryMachine.NewestQueue, 0);

        // the close sample keeps the repeat the completion left
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));
        // the published resume point goes back to the lost queue's start
        Assert.Equal(At(lostAt), feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void DroppingANonGenuineLateStartClearsItsRepeat()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Clock.Advance(TimeSpan.FromSeconds(45));
        Stamp taken = feed.FeedClock.Stamp();
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        // with the producer's clock offset stale, the sample makes the lane late but not genuinely
        feed.Machine.SampleAtClose(1, Harness.Pre, generated, taken, RecoveryMachine.NewestQueue, 0);
        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));

        // a recovery completes while the lane is late: its gap's start becomes the lane's repeat
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(Harness.StartAt.ToUnixTimeMilliseconds() + 30_000), recovery.After);
        feed.Accept(recovery);
        feed.Complete(recovery, 1);

        // on time again: the late start is not genuine, so it is dropped, and its repeat with it
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.Tick();
        Assert.Null(feed.Machine.LateFrom(1, Harness.Pre));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long own = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        // the repeat was dropped with the late start
        Assert.Equal(At(own), feed.LastSnapshot(Harness.Pre).After);
    }

    /// <summary>
    /// A session that takes no snapshot complete has a late start that is not genuine, with a start to repeat: on time
    /// again the late start is dropped, and the repeat with it, so the resume point moves on and a later loss asks
    /// from the lane's own checkpoint.
    /// </summary>
    [Fact]
    public void DroppingANonGenuineLateStartClearsItsRepeatForASessionWithoutSnapshotCompletes()
    {
        feed = new Harness();
        feed.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
        feed.Start();
        feed.BothUp(2);
        PassWhatIsOwed(2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long checkpoint = feed.Machine.Checkpoint(2, Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(45));
        Stamp taken = feed.FeedClock.Stamp();
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        // with the producer's clock offset stale, the sample makes the lane late but not genuinely
        feed.Machine.SampleAtClose(2, Harness.Pre, generated, taken, RecoveryMachine.NewestQueue, 0);
        Assert.NotNull(feed.Machine.LateFrom(2, Harness.Pre));

        // a recovery completes while the lane is late: its gap's start becomes the lane's repeat
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(checkpoint), recovery.After);
        feed.Complete(recovery, 2);

        // on time again: the late start is not genuine, so it is dropped, and its repeat with it
        feed.Alive(Harness.Pre);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Machine.Tick();
        Assert.Null(feed.Machine.LateFrom(2, Harness.Pre));
        PassWhatIsOwed(2);
        var moved = feed.TimestampForRecovery(Harness.Pre);
        // the resume point moves on once the late start and its repeat are dropped
        Assert.NotNull(moved);
        Assert.True(moved > At(checkpoint));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        long own = feed.Machine.Checkpoint(2, Harness.Pre);
        Assert.True(own > checkpoint);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        // the repeat was dropped with the late start
        Assert.Equal(At(own), feed.LastSnapshot(Harness.Pre).After);
    }
}
