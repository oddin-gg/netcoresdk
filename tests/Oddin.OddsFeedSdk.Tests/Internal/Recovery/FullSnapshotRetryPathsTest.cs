using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// A full snapshot that the steps of a rejected start ended in, and what every path that asks for a recovery's messages
/// again does with it: it stays a full snapshot until it completes.
/// </summary>
public class FullSnapshotRetryPathsTest
{
    private static readonly TimeSpan LateBy = TimeSpan.FromSeconds(25);

    private Harness feed = new();

    /// <summary>Session 1 takes snapshot completes, session 2 does not; ten quiet days; the ladder up to the full snapshot.</summary>
    private IOutbox.Call.Snapshot LadderToFullSnapshot()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(60));
        // session 2 opens later, takes nothing, so it is never quiet, and owes what the recoveries after it send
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
        // the first rejection of a producer with no window: a full snapshot
        Assert.Null(full.After);
        return full;
    }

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

    private IOutbox.Call.Snapshot AskedNext(IOutbox.Call.Snapshot previous) => ReissuedAfter(previous);

    private bool Tenth() => (feed.Clock.GetUtcNow() - Harness.StartAt).Ticks / TimeSpan.TicksPerSecond % 10 == 0;

    /// <summary>
    /// As <see cref="LadderToFullSnapshot"/>, for the prematch producer alone, whose window is <paramref name="windowMinutes"/>: no
    /// other producer has a recovery to wait for, so the safety net's conditions hold for it.
    /// </summary>
    private IOutbox.Call.Snapshot PrematchLadderToFullSnapshot(int windowMinutes, bool lateWhenStale)
    {
        // a session's messages three minutes old are stale for the net (two minutes) and, with the usual maximum
        // inactivity of twenty seconds, late: its lane keeps a late start that takes the held starts with it. With ten
        // minutes they are not late, and what the reset asks for again is what the lane holds alone
        var settings = lateWhenStale ? Harness.Settings() : Harness.Settings(TimeSpan.FromMinutes(10));
        feed = new Harness(settings, false, windowMinutes);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        for (int second = 1; second <= 60; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.SessionAlive(1, Harness.Pre);
            }

            feed.Machine.Tick();
        }

        // session 2 opens later and takes no snapshot completes: it owes what the recoveries after it send
        feed.Open(new SessionInfo(2, MessageInterest.PrematchMessagesOnly, false));
        int asked = feed.Snapshots(Harness.Pre).Count;
        feed.Alive(Harness.Pre);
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
        var full = ReissuedAfter(first);
        if (windowMinutes > 0)
        {
            Assert.NotNull(full.After);
            feed.Refuse(full, 404);
            full = ReissuedAfter(full);
        }

        Assert.Null(full.After);
        return full;
    }

    /// <summary>
    /// Session 1, silent for the ten days, takes messages on time again: what it may have missed meanwhile is asked
    /// for, and the recovery completes for it, so that no gap of the producer is open.
    /// </summary>
    private void SessionOneOnTime()
    {
        int asked = feed.Snapshots(Harness.Pre).Count;
        for (int second = 1; second <= 300 && feed.Snapshots(Harness.Pre).Count == asked; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.SessionAlive(1, Harness.Pre);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
            feed.Machine.Tick();
        }

        Assert.True(feed.Snapshots(Harness.Pre).Count > asked, "asked for what session 1 missed");
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
    }

    /// <summary>
    /// Session 2 takes messages three minutes old, second by second, with the producer's alives, until the safety net
    /// asks for a recovery or the session lags: the first of them, in seconds, or -1 for neither.
    /// </summary>
    private int StaleUntilTheNetActs()
    {
        int before = feed.Snapshots(Harness.Pre).Count;
        for (int second = 1; second <= 300; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.SessionAlive(1, Harness.Pre);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
            feed.LiveMessage(2, Harness.Pre, TimeSpan.FromMinutes(3));
            feed.Machine.Tick();
            if (feed.Snapshots(Harness.Pre).Count > before || feed.Machine.Lagging(2))
            {
                return second;
            }
        }

        return -1;
    }

    // ---- invariant 3: a retry that must be a full snapshot stays one

    /// <summary>
    /// The full snapshot completed for session 1; session 2, which takes no snapshot completes, may still hold what it
    /// sent, and loses its queue. What it lost is what a full snapshot sent: asked from a start of the API's range it
    /// would not be recovered, as a full snapshot carries what no timed start reaches.
    /// </summary>
    [Fact]
    public void ALostQueueOfASessionThatMayHoldACompletedFullSnapshotAsksForAFullSnapshot()
    {
        var full = LadderToFullSnapshot();
        feed.Complete(full, 1);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        var next = feed.LastSnapshot(Harness.Pre);
        if (next.RequestId == full.RequestId)
        {
            next = AskedNext(full);
        }

        Assert.NotEqual(full.RequestId, next.RequestId);
        // what session 2's queue held of the full snapshot is asked for as a full snapshot
        Assert.Null(next.After);
    }

    /// <summary>The same, with the full snapshot still in flight when the queue is lost: session 2 is not awaited by it.</summary>
    [Fact]
    public void ALostQueueOfASessionNotAwaitedByAFullSnapshotInFlightAsksForAFullSnapshot()
    {
        var full = LadderToFullSnapshot();
        feed.Accept(full);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        var next = feed.LastSnapshot(Harness.Pre);
        if (next.RequestId == full.RequestId)
        {
            next = AskedNext(full);
        }

        Assert.NotEqual(full.RequestId, next.RequestId);
        // what session 2 lost of the full snapshot is asked for as a full snapshot
        Assert.Null(next.After);
    }

    /// <summary>The producer is disabled and enabled again while session 2 may hold what the full snapshot sent.</summary>
    [Fact]
    public void ADisableAndEnableOfAProducerWhoseSessionMayHoldAFullSnapshotAsksForAFullSnapshot()
    {
        var full = LadderToFullSnapshot();
        feed.Complete(full, 1);
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        var next = feed.LastSnapshot(Harness.Pre);
        if (next.RequestId == full.RequestId)
        {
            next = AskedNext(full);
        }

        Assert.NotEqual(full.RequestId, next.RequestId);
        // what session 2 dropped of the full snapshot is asked for as a full snapshot
        Assert.Null(next.After);
    }

    /// <summary>
    /// Nine completed recoveries after the full snapshot, none taken by session 2: its owed starts hold more than the
    /// eight they keep, and the 0 of the full snapshot, the earliest, is the one that would go. It is kept, and
    /// session 2's dispatcher tells its discard now: the gap that asks for it again is still a full snapshot's.
    /// </summary>
    [Fact]
    public void ADiscardOfAForgottenFullSnapshotIsStillAskedForAsOneAfterNineMoreStartsAreOwed()
    {
        var full = LadderToFullSnapshot();
        feed.Complete(full, 1);
        var previous = full;
        for (int i = 0; i < 9; i++)
        {
            // session 1 takes what the producer sends, session 2 nothing: its checkpoint moves on, and it owes the rest
            for (int second = 1; second <= 30; second++)
            {
                feed.Advance(TimeSpan.FromSeconds(1));
                if (Tenth())
                {
                    feed.Alive(Harness.Pre);
                    feed.Alive(Harness.Live);
                    feed.SessionAlive(1, Harness.Pre);
                    feed.SessionAlive(1, Harness.Live);
                }
            }

            feed.Machine.ChannelLost(1);
            feed.Machine.ChannelReopened(1);
            var one = feed.LastSnapshot(Harness.Pre);
            for (int j = 0; j < 40 && one.RequestId == previous.RequestId; j++)
            {
                feed.Advance(TimeSpan.FromSeconds(5));
                feed.Alive(Harness.Pre);
                one = feed.LastSnapshot(Harness.Pre);
            }

            Assert.NotEqual(previous.RequestId, one.RequestId);
            // a start the API takes
            Assert.NotNull(one.After);
            feed.Complete(one, 1);
            previous = one;
        }

        long before = feed.Snapshots(Harness.Pre).Count;
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, full.RequestId);
        for (int j = 0; j < 40 && feed.Snapshots(Harness.Pre).Count == before; j++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(Harness.Pre);
        }

        // asked for again
        Assert.True(feed.Snapshots(Harness.Pre).Count > before);
        // a full snapshot again: session 2 may have lost what it sent
        Assert.Null(feed.LastSnapshot(Harness.Pre).After);
    }

    /// <summary>
    /// An unsubscribed alive before the API accepts the full snapshot renumbers the producer's own gap, past what the
    /// full snapshot covers, and keeps its 0. The recovery completes and clears the steps of the rejected starts; the
    /// gap stays open, and what it asks for again is a full snapshot still, not a start the API may reject again.
    /// </summary>
    [Fact]
    public void AProducerGapRenumberedByAnUnsubscribedAliveBeforeTheAcceptanceStillAsksForAFullSnapshot()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(60));
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        // a start, ten days back
        Assert.NotNull(first.After);
        feed.Refuse(first, 404);
        var second = ReissuedAfter(first);
        feed.Refuse(second, 404);
        var full = ReissuedAfter(second);
        // the second rejection: a full snapshot
        Assert.Null(full.After);
        // the producer says unsubscribed before the API took the full snapshot
        feed.Unsubscribed(Harness.Pre);
        feed.Complete(full, 1);
        var next = feed.LastSnapshot(Harness.Pre);
        for (int i = 0; i < 24 && next.RequestId == full.RequestId; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(Harness.Pre);
            next = feed.LastSnapshot(Harness.Pre);
        }

        // asked for again
        Assert.NotEqual(full.RequestId, next.RequestId);
        // the producer's gap carries the full snapshot's 0: asked for as one
        Assert.Null(next.After);
    }

    /// <summary>
    /// A discard of a full snapshot in flight gives session 2 a gap that asks for a full snapshot again. The lane is
    /// late meanwhile, then on time again: the flag must stay with the gap the lane's late start is joined into.
    /// </summary>
    [Fact]
    public void AFullGapSurvivesALaneThatTurnsLateAndOnTimeAgain()
    {
        var full = LadderToFullSnapshot();
        feed.Accept(full);
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, full.RequestId);
        Assert.True(feed.Machine.GapDropped(2, Harness.Pre));
        for (int second = 1; second <= 60; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
                feed.SessionAlive(1, Harness.Pre);
                feed.SessionAlive(2, Harness.Pre);
            }

            feed.LiveMessage(2, Harness.Pre, second <= 40 ? LateBy : TimeSpan.FromSeconds(1));
        }

        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        var next = feed.LastSnapshot(Harness.Pre);
        if (next.RequestId == full.RequestId)
        {
            next = AskedNext(full);
        }

        Assert.NotEqual(full.RequestId, next.RequestId);
        // still a full snapshot
        Assert.Null(next.After);
    }

    /// <summary>
    /// The full snapshot completed for session 1; session 2, which may still hold what it sent, is late and on time
    /// again: the recovery for what its queue may have dropped meanwhile asks from what it held, a full snapshot.
    /// </summary>
    [Fact]
    public void ALaneThatMayHoldACompletedFullSnapshotAndTurnsLateAndOnTimeAgainAsksForAFullSnapshot()
    {
        var full = LadderToFullSnapshot();
        feed.Complete(full, 1);
        int asked = feed.Snapshots(Harness.Pre).Count;
        for (int second = 1; second <= 120 && feed.Snapshots(Harness.Pre).Count == asked; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
                feed.SessionAlive(1, Harness.Pre);
                feed.SessionAlive(2, Harness.Pre);
            }

            feed.LiveMessage(2, Harness.Pre, second <= 40 ? LateBy : TimeSpan.FromSeconds(1));
        }

        // asked for what the late lane may have lost
        Assert.True(feed.Snapshots(Harness.Pre).Count > asked);
        // what session 2 held of the full snapshot is asked for as a full snapshot
        Assert.Null(feed.LastSnapshot(Harness.Pre).After);
    }

    /// <summary>The same through a safety-net-free route: the lane is late before the discard, and found late again after.</summary>
    [Fact]
    public void AFullGapSurvivesALateSpellThatBeganBeforeTheDiscard()
    {
        var full = LadderToFullSnapshot();
        feed.Accept(full);
        for (int second = 1; second <= 40; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
                feed.SessionAlive(1, Harness.Pre);
            }

            feed.LiveMessage(2, Harness.Pre, LateBy);
        }

        // a late start
        Assert.NotNull(feed.Machine.LateFrom(2, Harness.Pre));
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, full.RequestId);
        for (int second = 1; second <= 30; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
                feed.SessionAlive(1, Harness.Pre);
            }

            feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(1));
        }

        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        var next = feed.LastSnapshot(Harness.Pre);
        if (next.RequestId == full.RequestId)
        {
            next = AskedNext(full);
        }

        Assert.NotEqual(full.RequestId, next.RequestId);
        // still a full snapshot
        Assert.Null(next.After);
    }

    // ---- invariant 2: the resume point

    [Fact]
    public void TheResumePointStaysAtWhatIsOutstandingWhenAnAwaitedFullSnapshotIsDiscardedByAnotherSessionAndCompletes()
    {
        var full = LadderToFullSnapshot();
        feed.Accept(full);
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, full.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        // a full snapshot is owed: a restart asks for one
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));
        var again = feed.LastSnapshot(Harness.Pre);
        if (again.RequestId == full.RequestId)
        {
            again = AskedNext(full);
        }

        // a full snapshot
        Assert.Null(again.After);
        // still a full snapshot while it is in flight
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));
    }

    // ---- invariant 3: cooldown and rearm

    /// <summary>The full snapshot a discard's gap asks for again fails with 503s to the cap and its cool-down.</summary>
    [Fact]
    public void AFullGapStaysAFullSnapshotThroughTheCapAndTheCoolDown()
    {
        var full = LadderToFullSnapshot();
        feed.Accept(full);
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, full.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        var request = feed.LastSnapshot(Harness.Pre);
        if (request.RequestId == full.RequestId)
        {
            request = AskedNext(full);
        }

        for (int i = 0; i < 4; i++)
        {
            // a full snapshot, request i
            Assert.Null(request.After);
            feed.Refuse(request, 503);
            if (i < 3)
            {
                request = ReissuedAfter(request);
            }
        }

        var spent = feed.Snapshots(Harness.Pre).Count;
        for (int i = 0; i < 100 && feed.Snapshots(Harness.Pre).Count == spent; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
        }

        // asked again after the cool-down
        Assert.True(feed.Snapshots(Harness.Pre).Count > spent);
        // still a full snapshot
        Assert.Null(feed.LastSnapshot(Harness.Pre).After);
    }

    // ---- invariant 4: no trace

    [Fact]
    public void AClosedSessionsFullGapLeavesNoTraceOnTheNextUnrelatedGap()
    {
        var full = LadderToFullSnapshot();
        feed.Accept(full);
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, full.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        feed.Close(2);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        // session 1 takes what the producer sends past what the full snapshot's messages owe: it holds none of them
        for (int second = 1; second <= 900; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
                feed.SessionAlive(1, Harness.Pre);
                feed.SessionAlive(1, Harness.Live);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
            feed.Machine.Tick();
        }

        var before = feed.Snapshots(Harness.Pre).Count;
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        for (int i = 0; i < 40 && feed.Snapshots(Harness.Pre).Count == before; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(Harness.Pre);
        }

        Assert.True(feed.Snapshots(Harness.Pre).Count > before);
        // a start, as for a producer that never had a rejection
        Assert.NotNull(feed.LastSnapshot(Harness.Pre).After);
    }

    // ---- the same retry paths with sessions built by the public planner

    /// <summary>
    /// The sessions of a supported configuration the public planner builds, in the order given: a high and a low
    /// priority session take snapshot completes, and a single all-messages session too.
    /// </summary>
    private static List<SessionInfo> Planned(params MessageInterest[] interests)
    {
        var sessions = new List<SessionInfo>();
        int id = 1;
        foreach (var interest in interests)
        {
            sessions.Add(new SessionInfo(id++, interest, true));
        }

        return sessions;
    }

    private static void Open(Harness feed, List<SessionInfo> sessions)
    {
        foreach (var session in sessions)
        {
            feed.Open(session);
        }
    }

    private IOutbox.Call.Snapshot NextAfter(IOutbox.Call.Snapshot previous)
    {
        var next = feed.LastSnapshot(Harness.Pre);
        return next.RequestId == previous.RequestId ? AskedNext(previous) : next;
    }

    /// <summary>
    /// Two planned sessions of a supported configuration - a high and a low priority one, both taking snapshot
    /// completes and receiving both producers - the ladder of a rejected start to its full snapshot, the snapshot
    /// accepted, and session 2 discarding it: its gap asks for a full snapshot again while session 1 still waits for
    /// the snapshot complete.
    /// </summary>
    private IOutbox.Call.Snapshot PlannedFullSnapshotDiscardedBySecondSession()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        Open(feed, Planned(MessageInterest.HighPriorityMessages, MessageInterest.LowPriorityMessages));
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(60));
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        // a start, ten days back
        Assert.NotNull(first.After);
        feed.Refuse(first, 404);
        var full = ReissuedAfter(first);
        // the first rejection of a producer with no window: a full snapshot
        Assert.Null(full.After);
        feed.Accept(full);
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, full.RequestId);
        return full;
    }

    /// <summary>
    /// A full snapshot discarded by a second planned session is asked for again as one once the first session's
    /// snapshot complete completes it: the rejection steps are cleared, and the gap asks for a full snapshot.
    /// </summary>
    [Fact]
    public void AFullSnapshotDiscardedByASecondPlannedSessionIsAskedForAgainAfterTheFirstCompletes()
    {
        var full = PlannedFullSnapshotDiscardedBySecondSession();
        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        // a full snapshot is owed: a restart asks for one
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));
        var again = NextAfter(full);
        // a full snapshot
        Assert.Null(again.After);
        // still a full snapshot while it is in flight
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));
    }

    /// <summary>A planned session owing a full snapshot loses its queue: the gap asks for a full snapshot again.</summary>
    [Fact]
    public void ALostQueueOfASecondPlannedSessionOwingAFullSnapshotAsksForAFullSnapshot()
    {
        var full = PlannedFullSnapshotDiscardedBySecondSession();
        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        var before = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        var next = NextAfter(before);
        // a full snapshot again
        Assert.Null(next.After);
    }

    /// <summary>The producer is disabled and enabled while a planned session owes a full snapshot: the gap still asks for one.</summary>
    [Fact]
    public void ADisableAndEnableOfAProducerWhosePlannedSessionDiscardsAFullSnapshotAsksForAFullSnapshot()
    {
        var full = PlannedFullSnapshotDiscardedBySecondSession();
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        var next = NextAfter(full);
        // a full snapshot again
        Assert.Null(next.After);
    }

    /// <summary>The planned session's full gap stays a full snapshot through the cap and the cool-down.</summary>
    [Fact]
    public void AFullGapOfAPlannedSessionStaysAFullSnapshotThroughTheCapAndTheCoolDown()
    {
        var full = PlannedFullSnapshotDiscardedBySecondSession();
        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        var request = NextAfter(full);
        for (int i = 0; i < 4; i++)
        {
            // a full snapshot, request i
            Assert.Null(request.After);
            feed.Refuse(request, 503);
            if (i < 3)
            {
                request = ReissuedAfter(request);
            }
        }

        var spent = feed.Snapshots(Harness.Pre).Count;
        for (int i = 0; i < 100 && feed.Snapshots(Harness.Pre).Count == spent; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
        }

        // asked again after the cool-down
        Assert.True(feed.Snapshots(Harness.Pre).Count > spent);
        // still a full snapshot
        Assert.Null(feed.LastSnapshot(Harness.Pre).After);
    }

    /// <summary>The planned session's full gap survives its lane turning late and on time again.</summary>
    [Fact]
    public void AFullGapOfAPlannedSessionSurvivesALaneThatTurnsLateAndOnTimeAgain()
    {
        var full = PlannedFullSnapshotDiscardedBySecondSession();
        for (int second = 1; second <= 60; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
                feed.SessionAlive(1, Harness.Pre);
                feed.SessionAlive(2, Harness.Pre);
            }

            feed.LiveMessage(2, Harness.Pre, second <= 40 ? LateBy : TimeSpan.FromSeconds(1));
        }

        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        var next = NextAfter(full);
        // still a full snapshot
        Assert.Null(next.After);
    }

    /// <summary>The planned session's full gap survives a late spell that began before the discard.</summary>
    [Fact]
    public void AFullGapOfAPlannedSessionSurvivesALateSpellThatBeganBeforeTheDiscard()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        Open(feed, Planned(MessageInterest.HighPriorityMessages, MessageInterest.LowPriorityMessages));
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(60));
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        var full = ReissuedAfter(first);
        // a full snapshot
        Assert.Null(full.After);
        feed.Accept(full);
        for (int second = 1; second <= 40; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
                feed.SessionAlive(1, Harness.Pre);
                feed.SessionAlive(2, Harness.Pre);
            }

            feed.LiveMessage(2, Harness.Pre, LateBy);
        }

        // a late start
        Assert.NotNull(feed.Machine.LateFrom(2, Harness.Pre));
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, full.RequestId);
        for (int second = 1; second <= 30; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
                feed.SessionAlive(1, Harness.Pre);
                feed.SessionAlive(2, Harness.Pre);
            }

            feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(1));
        }

        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        var next = NextAfter(full);
        // still a full snapshot
        Assert.Null(next.After);
    }

    /// <summary>A closed planned session's full gap leaves no trace on the next unrelated gap.</summary>
    [Fact]
    public void AClosedPlannedSessionsFullGapLeavesNoTraceOnTheNextUnrelatedGap()
    {
        var full = PlannedFullSnapshotDiscardedBySecondSession();
        feed.Machine.SnapshotComplete(1, Harness.Pre, full.RequestId);
        feed.Close(2);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        for (int second = 1; second <= 900; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
                feed.SessionAlive(1, Harness.Pre);
                feed.SessionAlive(1, Harness.Live);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
            feed.Machine.Tick();
        }

        var before = feed.Snapshots(Harness.Pre).Count;
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        for (int i = 0; i < 40 && feed.Snapshots(Harness.Pre).Count == before; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(Harness.Pre);
        }

        Assert.True(feed.Snapshots(Harness.Pre).Count > before);
        // a start, as for a producer that never had a rejection
        Assert.NotNull(feed.LastSnapshot(Harness.Pre).After);
    }

    /// <summary>The producer gap renumbered by an unsubscribed alive before the acceptance still asks for a full snapshot.</summary>
    [Fact]
    public void AProducerGapRenumberedByAnUnsubscribedAliveBeforeTheAcceptanceStillAsksForAFullSnapshotWithPlannedSessions()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        Open(feed, Planned(MessageInterest.AllMessages));
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(60));
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        // a start, ten days back
        Assert.NotNull(first.After);
        feed.Refuse(first, 404);
        var second = ReissuedAfter(first);
        feed.Refuse(second, 404);
        var full = ReissuedAfter(second);
        // a full snapshot
        Assert.Null(full.After);
        feed.Unsubscribed(Harness.Pre);
        feed.Complete(full, 1);
        var next = feed.LastSnapshot(Harness.Pre);
        for (int i = 0; i < 24 && next.RequestId == full.RequestId; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(Harness.Pre);
            next = feed.LastSnapshot(Harness.Pre);
        }

        // asked for again
        Assert.NotEqual(full.RequestId, next.RequestId);
        // the producer's gap carries the full snapshot's 0: asked for as one
        Assert.Null(next.After);
    }

    /// <summary>
    /// The full snapshot completed for session 1; session 2, which takes no snapshot completes, may still hold what it
    /// sent, and is stale: the safety net resets it, and what the recovery after the reset asks for is the full
    /// snapshot, not a start from the session's checkpoint, which the API may reject: the steps of a rejected start
    /// were cleared by the completion, so nothing but what the reset carries over says it was one.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AResetOfASessionThatMayHoldACompletedFullSnapshotAsksForAFullSnapshot(bool lateWhenStale)
    {
        var full = PrematchLadderToFullSnapshot(0, lateWhenStale);
        feed.Complete(full, 1);
        SessionOneOnTime();
        Assert.True(StaleUntilTheNetActs() > 0, "the net acts");
        var preflight = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(full.RequestId, preflight.RequestId);
        Assert.True(preflight.After == null, "the net's recovery before the reset asks for what the reset will: the full snapshot");
        feed.Accept(preflight);
        Assert.True(feed.Resets.SequenceEqual(new List<int> { 2 }), "the reset is made");
        feed.ResetDone();
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.True(again.RequestId != preflight.RequestId, "asked for again after the reset");
        Assert.True(again.After == null, "what session 2 held of the full snapshot is asked for as a full snapshot");
    }

    /// <summary>
    /// As above, for a producer with a window that the session's checkpoint lies beyond: the recovery after the reset is
    /// a full snapshot, which covers any checkpoint, so the session is reset, not left lagging with a reset that
    /// would drop what no recovery repeats.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASessionThatMayHoldACompletedFullSnapshotIsResetNotLaggingBeyondTheWindow(bool lateWhenStale)
    {
        var full = PrematchLadderToFullSnapshot(60, lateWhenStale);
        feed.Complete(full, 1);
        SessionOneOnTime();
        Assert.True(StaleUntilTheNetActs() > 0, "the net acts");
        Assert.True(!feed.Machine.Lagging(2), "a full snapshot covers the checkpoint");
        var preflight = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(full.RequestId, preflight.RequestId);
        feed.Accept(preflight);
        Assert.True(feed.Resets.SequenceEqual(new List<int> { 2 }), "the reset is made");
        feed.ResetDone();
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.True(again.RequestId != preflight.RequestId, "asked for again after the reset");
        Assert.True(again.After == null, "a full snapshot");
    }

    /// <summary>
    /// As above, for a lane whose late start alone keeps the full snapshot: the lane turned late while it was owed it
    /// (messages 100 s old, late for the net's limit of 20 s, not stale for its two minutes), and went on taking such
    /// messages until their stamps passed what the recovery sent, so that nothing it holds is owed any more. It is
    /// stale then, its checkpoint beyond a window of a minute: the late start's full snapshot is what makes the reset
    /// safe, and the lane is reset, not left lagging.
    /// </summary>
    [Fact]
    public void ASessionWhoseLateStartAloneKeepsTheFullSnapshotIsResetNotLaggingBeyondTheWindow()
    {
        var full = PrematchLadderToFullSnapshot(1, true);
        feed.Complete(full, 1);
        SessionOneOnTime();
        for (int second = 1; second <= 1_500; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.SessionAlive(1, Harness.Pre);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
            feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(100));
            feed.Machine.Tick();
        }

        Assert.NotNull(feed.Machine.LateFrom(2, Harness.Pre));
        Assert.False(feed.Machine.Lagging(2), "not stale yet");
        Assert.Empty(feed.Resets);
        Assert.True(StaleUntilTheNetActs() > 0, "the net acts");
        Assert.False(feed.Machine.Lagging(2), "the late start's full snapshot covers the checkpoint");
        var preflight = feed.LastSnapshot(Harness.Pre);
        Assert.Null(preflight.After);
        feed.Accept(preflight);
        Assert.Equal(new List<int> { 2 }, feed.Resets);
    }

    // ---- an event recovery on the same producer during the ladder

    [Fact]
    public void AnEventRecoveryAnsweredWithA404DuringTheLadderCountsNoStep()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        var eventReply = feed.RecoverEvent(Harness.Pre);
        var call = feed.Calls[^1];
        Assert.IsType<IOutbox.Call.Event>(call);
        feed.Refuse(call, 404);
        Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(eventReply));
        var second = ReissuedAfter(first);
        Assert.Null(second.After);
        feed.Refuse(second, 404);
        var again = feed.RecoverEvent(Harness.Pre);
        var secondEvent = feed.Calls[^1];
        feed.Accept(secondEvent);
        feed.Machine.SnapshotComplete(1, Harness.Pre, secondEvent.RequestId);
        Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(again));
        var third = ReissuedAfter(second);
        Assert.Null(third.After);
        feed.Complete(third, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    /// <summary>An event recovery answered with a 404 during the ladder counts no step, for a producer with a window.</summary>
    [Fact]
    public void AnEventRecoveryAnsweredWithA404DuringTheLadderCountsNoStepWithPlannedSessions()
    {
        feed = new Harness(Harness.Settings(), false, 1);
        Open(feed, Planned(MessageInterest.AllMessages));
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        Assert.NotNull(first.After);
        feed.Refuse(first, 404);
        var eventReply = feed.RecoverEvent(Harness.Pre);
        var call = feed.Calls[^1];
        Assert.IsType<IOutbox.Call.Event>(call);
        feed.Refuse(call, 404);
        Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(eventReply));
        var second = ReissuedAfter(first);
        Assert.NotNull(second.After);
        feed.Refuse(second, 404);
        var third = ReissuedAfter(second);
        Assert.Null(third.After);
        feed.Complete(third, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }
}
