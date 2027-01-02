using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Managers.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The delay gap. A session that processes a producer late may lose messages to the broker's queue length limit,
/// which drops the oldest of a queue's ready messages, and nothing refills them. The machine keeps where the lane was
/// first found late - its late start - and, once it is on time again, asks for a recovery from there. While it is
/// late it asks for nothing: the snapshot would land behind the backlog and could be dropped from the queue with it.
/// A late delivery is excused for the time its session spent on replayed messages in its wait: a lateness that was
/// only replay is forgotten without a recovery. One delay recovery at most goes out per producer in three maximum
/// inactivities.
/// </summary>
public class DelayGapTest
{
    private static readonly TimeSpan LateBy = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan MaxInactivity = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(20 * RecoveryMachine.DelayRecoveryEvery);

    private Harness feed = new();

    // ---- the helpers

    /// <summary>One session receiving both producers, both up, and the session's lane of producer 1 found late.</summary>
    private long LateLane() => LateLane(Harness.UpWith(MessageInterest.AllMessages));

    /// <summary>As above, on a feed with one session open and both producers up.</summary>
    private long LateLane(Harness up)
    {
        feed = up;
        // the messages are generated after the first recoveries ended
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.Delayed(Harness.Pre), "the lane is late");
        return LateFrom(1);
    }

    private long LateFrom(int session)
    {
        long? from = feed.Machine.LateFrom(session, Harness.Pre);
        Assert.NotNull(from);
        return from.Value;
    }

    private bool KeepsLateStart(int session) => feed.Machine.LateFrom(session, Harness.Pre) != null;

    /// <summary>Keeps session 1's lane of producer 1 late for <paramref name="d"/>, a message a second, the alives every ten.</summary>
    private void LateFor(TimeSpan d)
    {
        for (long second = 0; second < d.TotalSeconds; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            AlivesOnTheTenth();
            feed.LiveMessage(1, Harness.Pre, LateBy);
            feed.Machine.Tick();
        }
    }

    /// <summary>
    /// Moves the clock second by second with an alive of both producers every ten seconds on the alive channel, and
    /// in the queues of these sessions only: the others take nothing.
    /// </summary>
    private void QuietFor(TimeSpan d, params int[] sessions)
    {
        for (long second = 0; second < d.TotalSeconds; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                foreach (long producer in new[] { Harness.Pre, Harness.Live })
                {
                    feed.Alive(producer);
                    foreach (int session in sessions)
                    {
                        feed.SessionAlive(session, producer);
                    }
                }
            }

            feed.Machine.Tick();
        }
    }

    /// <summary>
    /// Session <paramref name="session"/> takes messages of the replay of <paramref name="requestId"/> of <paramref name="producer"/> for <paramref name="d"/>,
    /// one a second, each handled for that second, with the producers' alives on the alive channel: what waited
    /// behind them is excused for that much of its wait.
    /// </summary>
    private void TakeReplay(int session, long producer, long requestId, TimeSpan d)
    {
        for (long second = 0; second < d.TotalSeconds; second++)
        {
            Replayed(session, producer, requestId, TimeSpan.FromSeconds(1));
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            AlivesOnTheTenth();
            feed.Machine.Tick();
        }
    }

    /// <summary>Session <paramref name="session"/> takes one replayed message now, and is done with it <paramref name="spent"/> later.</summary>
    private void Replayed(int session, long producer, long requestId, TimeSpan spent)
    {
        Stamp taken = feed.FeedClock.Stamp();
        long generated = feed.Now() - TimeSpan.FromHours(1).Ticks / TimeSpan.TicksPerMillisecond;
        feed.Machine.Processed(
            session,
            producer,
            generated,
            generated,
            taken,
            RecoveryMachine.NewestQueue,
            requestId,
            taken.Mono + spent.Ticks / TimeSpan.TicksPerMillisecond);
    }

    /// <summary>A live message of producer 1 generated <paramref name="generatedAt"/>, taken by session 1 at <paramref name="taken"/>.</summary>
    private void TakenAt(Stamp taken, long generatedAt)
    {
        feed.Machine.Processed(1, Harness.Pre, generatedAt, generatedAt, taken, 0);
    }

    private void AlivesOnTheTenth()
    {
        if (Tenth())
        {
            feed.Alive(Harness.Pre);
            feed.Alive(Harness.Live);
        }
    }

    private bool Tenth()
        => (long)(feed.Clock.GetUtcNow() - Harness.StartAt).TotalSeconds % 10 == 0;

    /// <summary>Moves the clock with no tick, and has both producers send an alive at its end: nothing is judged meanwhile.</summary>
    private void WaitUnticked(TimeSpan d)
    {
        feed.Clock.Advance(d);
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
    }

    private long Mono() => feed.FeedClock.MonoMillis();

    private int Snapshots() => feed.Snapshots(Harness.Pre).Count;

    private IOutbox.Call.Snapshot Last() => feed.LastSnapshot(Harness.Pre);

    private bool Down() => feed.Producers.IsProducerDown(Harness.Pre);

    private StatusCause Cause()
    {
        var status = feed.LastStatus(Harness.Pre);
        Assert.NotNull(status);
        return status.Cause;
    }

    private static DateTimeOffset At(long millis) => DateTimeOffset.FromUnixTimeMilliseconds(millis);

    /// <summary>The request id of the last event recovery asked for.</summary>
    private long LastEventRequest()
        => feed.Calls.OfType<IOutbox.Call.Event>().Last().RequestId;

    private IOutbox.Call.Event EventCall(long requestId)
        => feed.Calls.OfType<IOutbox.Call.Event>().Last(call => call.RequestId == requestId);

    private long EventAccepted(long producer)
    {
        long id = AskEvent(producer);
        feed.Accept(EventCall(id));
        return id;
    }

    /// <summary>An event recovery of the producer asked for, not answered yet: its request id.</summary>
    private long AskEvent(long producer)
    {
        Assert.False(feed.RecoverEvent(producer).Task.IsCompleted, "not answered yet");
        return LastEventRequest();
    }

    /// <summary>
    /// A session that spent <paramref name="replayed"/> of the last 25 s on an event recovery's replay of producer 2 takes a
    /// producer 1 message 25 s old; no tick meanwhile, so the delivery is all that is judged.
    /// </summary>
    private void LateAfterReplay(TimeSpan replayed)
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long id = EventAccepted(Harness.Live);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        WaitUnticked(LateBy - replayed);
        for (long second = 0; second < replayed.TotalSeconds; second++)
        {
            Replayed(1, Harness.Live, id, TimeSpan.FromSeconds(1));
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.LiveMessage(1, Harness.Pre, LateBy);
    }

    // ---- the acceptance

    /// <summary>
    /// A lane late for longer than the maximum inactivity and then on time again gets a recovery from where it was
    /// first found late, and the producer stays down until that recovery completes.
    /// </summary>
    [Fact]
    public void ALaneLateLongerThanTheLimitAndOnTimeAgainIsRecoveredFromItsLateStart()
    {
        long from = LateLane();
        LateFor(TimeSpan.FromSeconds(30));
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > from, "the checkpoint moved on");
        int before = Snapshots();
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));

        Assert.True(Snapshots() == before + 1, "one recovery once on time");
        var recovery = Last();
        Assert.Equal(At(from), recovery.After);
        Assert.False(KeepsLateStart(1), "the start is used");
        var still = feed.LastStatus(Harness.Pre)!;
        Assert.True(still.Down);
        Assert.Equal(StatusCause.ProcessingDelay, still.Cause);
        Assert.False(still.Delayed, "no session is late any more");
        // later ticks, the lane on time and the snapshot outstanding: still down, nothing told
        int told = feed.StatusesOf(Harness.Pre).Count;
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        Assert.True(Down());
        Assert.Equal(told, feed.StatusesOf(Harness.Pre).Count);

        feed.Complete(recovery, 1);
        var up = feed.LastStatus(Harness.Pre)!;
        Assert.False(up.Down);
        Assert.Equal(StatusCause.RecoveryCompleted, up.Cause);
        Assert.Equal(ProducerStatusReason.UpReturnedFromInactivity, up.Reason());
        Assert.Equal(-1, feed.Machine.GapFrom(1, Harness.Pre));
    }

    /// <summary>
    /// A long replay delays the live messages queued behind it: the lane is late for the status, as it always was,
    /// until it has worked through them, but the time the session spent on the replay excuses their wait, so the start
    /// they set is not genuine and is dropped once the lane is on time. No delay recovery goes out.
    /// </summary>
    [Fact]
    public void ASlowReplayAloneOpensNoDelayGap()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var recovery = Last();
        feed.Accept(recovery);
        // the replay takes a minute: what is generated meanwhile queues behind it
        long queued = feed.Now();
        TakeReplay(1, Harness.Pre, recovery.RequestId, TimeSpan.FromMinutes(1));
        feed.Complete(recovery, 1);
        int before = Snapshots();
        for (int i = 0; i < 5; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            // generated before the recovery completed
            feed.Machine.Processed(1, Harness.Pre, queued + (feed.Now() - queued) / 4, feed.FeedClock.Stamp(), 0);
        }

        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.Delayed(Harness.Pre), "late for the status while it works through the queue");
        Assert.True(Down());
        Assert.Equal(StatusCause.ProcessingDelay, Cause());
        Assert.True(KeepsLateStart(1), "a possible start");
        Assert.False(feed.Machine.GenuinelyLate(1, Harness.Pre), "the replay explains the wait");

        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(KeepsLateStart(1), "dropped once on time");
        Assert.False(Down(), "up once on time, with no recovery");
        Assert.Equal(StatusCause.DelayStabilized, Cause());
        Assert.True(Snapshots() == before, "no delay recovery");

        // a late message with no replay in its wait sets a genuine start, there
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
        Assert.True(LateFrom(1) == checkpoint, "the checkpoint before it");
    }

    // ---- while late

    [Fact]
    public void ALateLaneAsksNothingAndKeepsWhereItBegan()
    {
        long checkpoint = Harness.StartAt.AddSeconds(30).ToUnixTimeMilliseconds();
        long from = LateLane();
        Assert.True(from == checkpoint, "its checkpoint then: the session alive of the 30th second");
        int before = feed.Calls.Count;
        LateFor(TimeSpan.FromMinutes(10));
        Assert.True(LateFrom(1) == from, "the start stays while the lane is late");
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > from, "the checkpoint moved on");
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) == -1, "no gap while it is late");
        Assert.True(feed.Calls.Count == before, "no recovery for a permanently slow consumer");
        Assert.True(Down());
        Assert.Equal(StatusCause.ProcessingDelay, Cause());
    }

    /// <summary>A regular gap on a late lane is asked for as it is, and leaves the late start: a second recovery follows.</summary>
    [Fact]
    public void ARegularGapAskedWhileLateLeavesTheLateStartAndASecondRecoveryFollows()
    {
        long from = LateLane();
        LateFor(TimeSpan.FromSeconds(40));
        feed.Unsubscribed(Harness.Pre);
        var recovery = Last();
        Assert.True(recovery.After > At(from), "its own gap's start, later");
        feed.Complete(recovery, 1);
        Assert.True(KeepsLateStart(1), "the late start stays");
        Assert.True(Down(), "still late");
        Assert.Equal(StatusCause.ProcessingDelay, Cause());
        int before = Snapshots();
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Snapshots() == before + 1, "a second recovery once on time");
        Assert.Equal(At(from), Last().After);
    }

    /// <summary>A recovery in flight excuses nothing by itself: with no replayed message in its wait, a late one is genuine.</summary>
    [Fact]
    public void ARecoveryInFlightExcusesNothingByItself()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.Delayed(Harness.Pre));
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
    }

    /// <summary>What waited behind the replay of a recovery that then failed is excused for that replay, as behind any.</summary>
    [Fact]
    public void MessagesQueuedBehindARecoveryThatFailedAreExcusedForItsReplay()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var recovery = Last();
        long queued = feed.Now();
        TakeReplay(1, Harness.Pre, recovery.RequestId, TimeSpan.FromMinutes(1));
        feed.Refuse(recovery);
        for (int i = 0; i < 5; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Machine.Processed(1, Harness.Pre, queued + 10_000, feed.FeedClock.Stamp(), 0);
        }

        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.Delayed(Harness.Pre));
        Assert.True(KeepsLateStart(1));
        Assert.False(feed.Machine.GenuinelyLate(1, Harness.Pre));
    }

    // ---- quiet lanes

    /// <summary>
    /// A lane that takes nothing for longer than the limit while alives flow sets the start at the checkpoint it had at
    /// its last take, a recovery in flight or not: a request excuses no silence. One the session spent on another
    /// producer's replay is not genuine, and is dropped once the lane is on time, with nothing asked.
    /// </summary>
    [Fact]
    public void AQuietLaneSetsTheStartAlsoWhileARecoveryIsInFlight()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Unsubscribed(Harness.Pre);
        QuietFor(TimeSpan.FromSeconds(30));
        Assert.True(feed.Machine.Delayed(Harness.Pre), "late for the status in flight");
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
        Assert.True(LateFrom(1) == checkpoint);

        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Unsubscribed(Harness.Live);
        var other = feed.LastSnapshot(Harness.Live);
        feed.Accept(other);
        // the session is on the other producer's replay
        TakeReplay(1, Harness.Live, other.RequestId, TimeSpan.FromSeconds(30));
        Assert.True(KeepsLateStart(1), "a start of the quiet lane");
        Assert.False(feed.Machine.GenuinelyLate(1, Harness.Pre), "the silence was the replay's");
        feed.Complete(other, 1);
        int before = Snapshots();
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(KeepsLateStart(1), "dropped once on time");
        Assert.True(Snapshots() == before, "nothing asked");
        Assert.False(Down());
    }

    /// <summary>A session past its own snapshot complete that takes nothing is quiet, while another session replays.</summary>
    [Fact]
    public void AQuietSessionPastItsOwnCompletionKeepsTheStartWhileAnotherReplays()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Unsubscribed(Harness.Pre);
        var recovery = Last();
        feed.Accept(recovery);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        TakeReplay(2, Harness.Pre, recovery.RequestId, TimeSpan.FromSeconds(25));
        Assert.True(feed.Machine.InFlightRecovery(Harness.Pre) == recovery.RequestId, "still in flight");
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre), "the session past its completion is quiet");
        Assert.Null(feed.Machine.LateFrom(2, Harness.Pre));
    }

    /// <summary>
    /// Go's TestReplay_QuietLaneStartsAtTheCheckpointOfItsLastTake: a completion of its producer since its last take,
    /// with nothing of the replay taken, moved the checkpoint past what the queue may have dropped.
    /// </summary>
    [Fact]
    public void AQuietLaneStartsAtTheCheckpointOfItsLastTake()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long start = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        feed.Unsubscribed(Harness.Pre);
        var recovery = Last();
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        // empty: its snapshot complete only
        feed.Complete(recovery, 1);
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > start, "the completion moved the checkpoint");
        QuietFor(TimeSpan.FromSeconds(17));
        Assert.True(LateFrom(1) == start, "the checkpoint at its last take");
    }

    /// <summary>
    /// Go's TestDelay_DeliveryOfAnotherProducerLeavesAQuietLaneItsStart: a delivery of another producer that the session
    /// takes after the completion does not take away the checkpoint the quiet lane had at its last take.
    /// </summary>
    [Fact]
    public void ADeliveryOfAnotherProducerLeavesAQuietLaneItsStart()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long start = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        feed.Unsubscribed(Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(3));
        feed.Complete(Last(), 1);
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > start);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        // the live producer's: the session settles past the completion
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        QuietFor(TimeSpan.FromSeconds(16));
        Assert.True(LateFrom(1) == start);
    }

    /// <summary>A message of an event recovery moves the last take but is no sample: no evidence a quiet lane is on time.</summary>
    [Fact]
    public void ASnapshotMessageIsNoEvidenceThatAQuietLaneIsOnTime()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        QuietFor(TimeSpan.FromSeconds(25));
        Assert.True(KeepsLateStart(1), "quiet");
        int before = Snapshots();
        feed.Machine.Processed(1, Harness.Pre, feed.Now(), feed.FeedClock.Stamp(), 77);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(-1, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.True(KeepsLateStart(1));
        Assert.True(Snapshots() == before);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Snapshots() == before + 1, "asked once a delivery is on time");
    }

    /// <summary>What the session took of the queue being replaced by a reset is no quiet spell of the new one.</summary>
    [Fact]
    public void AQuietLaneWhileAResetIsUnderWayKeepsNoStart()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        // messages three minutes old until the net asks for both producers, and resets
        StaleUntilAsked();
        feed.Accept(Last());
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        QuietFor(TimeSpan.FromSeconds(25));
        Assert.False(KeepsLateStart(1), "no start for a queue being replaced");
    }

    // ---- where the late start is taken

    /// <summary>
    /// A session that finished producer 1 up to the checkpoint returned, then had a quiet spell with only the alive
    /// channel's alives, with no tick: its next delivery, taken just over the limit after it, is late.
    /// </summary>
    private long QuietThenLate()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long finished = feed.Machine.Checkpoint(1, Harness.Pre);
        // no tick: nothing judged yet
        feed.Clock.Advance(TimeSpan.FromMilliseconds(20_500));
        // the offset is fresh
        feed.Alive(Harness.Pre);
        return finished;
    }

    /// <summary>The late start is what the session had finished before the delivery that proved the lateness.</summary>
    [Fact]
    public void TheLateStartIsTheCheckpointBeforeTheFirstLateDelivery()
    {
        long finished = QuietThenLate();
        TakenAt(feed.FeedClock.Stamp(), finished + 100);
        Assert.True(LateFrom(1) == finished);
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > finished, "the delivery moved the checkpoint");
    }

    /// <summary>A late alive is evidence too: the start is the checkpoint before it, and the lane recovers from there.</summary>
    [Fact]
    public void ALateAliveKeepsTheStartBeforeItAndTheLaneRecoversFromThere()
    {
        long finished = QuietThenLate();
        feed.Machine.SessionAlive(1, Harness.Pre, finished + 100, feed.FeedClock.Stamp(), true);
        Assert.True(LateFrom(1) == finished);
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > finished);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.Delayed(Harness.Pre));
        int before = Snapshots();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Snapshots() == before + 1);
        Assert.Equal(At(finished), Last().After);
    }

    /// <summary>A delivery taken before a request went out and handled after it was ahead of the snapshot: it counts.</summary>
    [Fact]
    public void ADeliveryTakenBeforeARequestCountsWhenHandledAfterIt()
    {
        long finished = QuietThenLate();
        Stamp taken = feed.FeedClock.Stamp();
        feed.Clock.Advance(TimeSpan.FromMilliseconds(10));
        feed.Unsubscribed(Harness.Pre);
        Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Pre));
        TakenAt(taken, finished + 100);
        Assert.True(LateFrom(1) == finished);
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre), "a request is no replay");
    }

    /// <summary>
    /// A late delivery taken before a recovery of the producer was asked for, handled after it completed (which moved
    /// the checkpoint), starts where the session had finished before: the completion's jump is kept until the
    /// session has handled what it took before it.
    /// </summary>
    [Fact]
    public void ADeliveryTakenBeforeARequestStartsBeforeTheCheckpointItsCompletionMoved()
    {
        long finished = QuietThenLate();
        Stamp taken = feed.FeedClock.Stamp();
        feed.Clock.Advance(TimeSpan.FromMilliseconds(10));
        feed.Unsubscribed(Harness.Pre);
        feed.Complete(Last(), 1);
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > finished);
        TakenAt(taken, finished + 100);
        Assert.True(LateFrom(1) == finished);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Last().After == At(finished), "the follow-up starts there");
    }

    /// <summary>
    /// As above, with the late delivery taken in the millisecond its recovery is asked for and completes, by the
    /// monotonic clock the machine reads: the clock cannot tell which came first, so the delivery counts as taken
    /// before the completion, and its own handling does not settle the completion's jump away.
    /// </summary>
    [Fact]
    public void ALateDeliveryTakenInTheMillisecondOfACompletionStartsBeforeIt()
    {
        long finished = QuietThenLate();
        Stamp taken = feed.FeedClock.Stamp();
        feed.Unsubscribed(Harness.Pre);
        feed.Complete(Last(), 1);
        Assert.True(feed.FeedClock.Stamp().Mono == taken.Mono, "the same millisecond");
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > finished);
        TakenAt(taken, finished + 100);
        Assert.True(LateFrom(1) == finished);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Last().After == At(finished), "the follow-up starts there");
    }

    /// <summary>The same after several completions, also past the jumps a lane keeps apart.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(RecoveryMachine.MaxJumps + 2)]
    public void ALateDeliveryHandledAfterSeveralCompletionsStartsBeforeThem(int completions)
    {
        long finished = QuietThenLate();
        Stamp taken = feed.FeedClock.Stamp();
        for (int i = 0; i < completions; i++)
        {
            feed.Clock.Advance(TimeSpan.FromMilliseconds(10));
            feed.Unsubscribed(Harness.Pre);
            feed.Alive(Harness.Pre);
            feed.Complete(Last(), 1);
        }

        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > finished);
        TakenAt(taken, finished + 100);
        Assert.True(LateFrom(1) == finished);
    }

    /// <summary>Each session is judged by what it took: one past its own completion is late while the other replays.</summary>
    [Fact]
    public void ASessionPastItsOwnCompletionIsLateWhileAnotherIsExcusedForItsReplay()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var recovery = Last();
        feed.Accept(recovery);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        for (int second = 0; second < 30; second++)
        {
            Replayed(2, Harness.Pre, recovery.RequestId, TimeSpan.FromSeconds(1));
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                foreach (long producer in new[] { Harness.Pre, Harness.Live })
                {
                    feed.Alive(producer);
                    feed.SessionAlive(1, producer);
                }
            }

            feed.Machine.Tick();
        }

        feed.LiveMessage(1, Harness.Pre, LateBy);
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
        feed.LiveMessage(2, Harness.Pre, LateBy);
        Assert.NotNull(feed.Machine.LateFrom(2, Harness.Pre));
        Assert.False(feed.Machine.GenuinelyLate(2, Harness.Pre));
    }

    /// <summary>An alive generated before the producer's last recovery ended is judged as any delivery.</summary>
    [Fact]
    public void AnAliveGeneratedBeforeTheLastRecoveryEndedIsJudgedAsAnyDelivery()
    {
        long finished = QuietThenLate();
        feed.Unsubscribed(Harness.Pre);
        feed.Complete(Last(), 1);
        feed.Machine.SessionAlive(1, Harness.Pre, finished + 100, feed.FeedClock.Stamp(), true);
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
    }

    /// <summary>
    /// A delivery taken before the lane's last take and handled after it does not move the last take back: the lane
    /// is not quiet for a take that is older than another it has handled.
    /// </summary>
    [Fact]
    public void ADeliveryTakenBeforeTheLanesLastTakeDoesNotMoveItBack()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        Stamp earlier = feed.FeedClock.Stamp();
        feed.Advance(TimeSpan.FromSeconds(25));
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        Stamp later = feed.FeedClock.Stamp();

        feed.Machine.Processed(1, Harness.Pre, later.Wall, later, 0);
        feed.Machine.Processed(1, Harness.Pre, earlier.Wall, earlier, 0);
        feed.Advance(TimeSpan.FromMilliseconds(10));

        Assert.False(feed.Machine.Delayed(Harness.Pre), "not quiet");
        Assert.False(KeepsLateStart(1));
    }

    /// <summary>
    /// A late start kept from where the sessions' starts lay ahead of the producer's clock: an alive that shows the
    /// clock earlier than the first did takes the late start back to it with the starts, so what lies between is not
    /// skipped. The client's start is an hour ahead, the first alive is stamped ahead and the session's queue lost, so
    /// that nothing is asked while the late delivery is judged and the second alive corrects the clock.
    /// </summary>
    [Fact]
    public void AnAliveThatShowsTheProducersClockEarlierTakesALateStartBackToIt()
    {
        long behind = TimeSpan.FromSeconds(10).Ticks / TimeSpan.TicksPerMillisecond;
        feed = new Harness();
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre, feed.Now() + TimeSpan.FromHours(1).Ticks / TimeSpan.TicksPerMillisecond);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelLost(1);
        long firstAt = feed.Now();
        feed.Machine.Alive(
            Harness.Pre,
            firstAt + TimeSpan.FromHours(1).Ticks / TimeSpan.TicksPerMillisecond,
            firstAt,
            feed.FeedClock.Stamp(),
            true);
        feed.Machine.Processed(1, Harness.Pre, firstAt - LateBy.Ticks / TimeSpan.TicksPerMillisecond, feed.FeedClock.Stamp(), 0);
        Assert.True(LateFrom(1) == firstAt, "late from the start capped at the first alive");

        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.Alive(Harness.Pre, feed.Now() - behind, feed.Now() - behind, feed.FeedClock.Stamp(), true);

        Assert.True(LateFrom(1) == firstAt - behind, "taken back to the clock the second alive shows");
    }

    /// <summary>A late delivery sets the start between two ticks: a recovery that completes then does not bring it up.</summary>
    [Fact]
    public void ACompletionBetweenTicksKeepsTheProducerDownForALateStart()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        // no tick since: the delay flag is still false
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Unsubscribed(Harness.Pre);
        var recovery = Last();
        feed.Accept(recovery);
        Assert.True(KeepsLateStart(1));
        Assert.False(feed.Machine.Delayed(Harness.Pre));
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        Assert.True(Down(), "a completion does not bring it up");
        Assert.Equal(StatusCause.ProcessingDelay, Cause());
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Down());
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Last().RequestId != recovery.RequestId, "asked for what the lateness may have dropped");
        Assert.True(Down());
        feed.Complete(Last(), 1);
        Assert.False(Down());
    }

    /// <summary>A lane late and on time again between two ticks takes an up producer down until the recovery completes.</summary>
    [Fact]
    public void OnTimeAgainTakesAnUpProducerDown()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        Assert.False(Down());
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Machine.Tick();
        Assert.True(Down());
        Assert.Equal(StatusCause.ProcessingDelay, Cause());
        feed.Complete(Last(), 1);
        Assert.False(Down());
    }

    /// <summary>
    /// The delayed flag changes at the cause level only: the producer stays down for the processing delay while its
    /// delay recovery is outstanding, the client's 0.0.x callback hears nothing of the flag, and the status the client
    /// reads says delayed until the producer is up.
    /// </summary>
    [Fact]
    public void TheDelayedFlagFlipsAtTheCauseLevelOnly()
    {
        LateLane();
        int causes = feed.StatusesOf(Harness.Pre).Count;
        int told = feed.PublicStatuses.Count;
        Assert.True(feed.Producers.GetProducerStatus(Harness.Pre)!.Delayed);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.StatusesOf(Harness.Pre).Count == causes + 1);
        Assert.False(feed.LastStatus(Harness.Pre)!.Delayed);
        Assert.True(feed.PublicStatuses.Count == told, "0.0.x's callback");
        Assert.True(feed.Producers.GetProducerStatus(Harness.Pre)!.Delayed);
        feed.Complete(Last(), 1);
        Assert.False(feed.Producers.GetProducerStatus(Harness.Pre)!.Delayed);
    }

    // ---- a waiting delay gap

    /// <summary>
    /// A delay recovery refused leaves a gap of the lane's lateness waiting for the interval. Once the lane is late
    /// again it goes back into the late start, and nothing is sent into the backlog.
    /// </summary>
    [Fact]
    public void AWaitingDelayGapGoesBackIntoTheLateStartWhenTheLaneIsLateAgain()
    {
        long from = LateLane();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Refuse(Last());
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre), "an unasked gap of the lane's lateness");
        int before = Snapshots();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) == -1, "the gap is taken back");
        Assert.True(LateFrom(1) == from, "into the earliest start");
        LateFor(Interval);
        Assert.True(Snapshots() == before, "no recovery into the backlog");
        Assert.True(Down());
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Snapshots() == before + 1, "asked once on time");
        Assert.Equal(At(from), Last().After);
    }

    /// <summary>A gap another cause joined is asked for as it is: a lane late again does not take it back.</summary>
    [Fact]
    public void AGapJoinedByAnotherCauseIsNotTakenBack()
    {
        LateLane();
        feed.Open(2, MessageInterest.AllMessages);
        // the new session's gap holds nothing back here: the recovery it asked for is in flight
        long sessionRecovery = feed.Machine.InFlightRecovery(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre), "waits behind the recovery in flight");
        // session 1's queue is lost: its loss joins the delay gap
        feed.Machine.ChannelLost(1);
        Assert.False(feed.Machine.DelayGapOnly(1, Harness.Pre));
        Assert.NotEqual(0, sessionRecovery);
        feed.Machine.ChannelReopened(1);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) != -1, "the joined gap stays");
    }

    /// <summary>
    /// A lane on time while another recovery of the producer is in flight opens its gap at once with a new number:
    /// the recovery in flight does not cover it, and a second one follows it.
    /// </summary>
    [Fact]
    public void ALaneOnTimeWhileAnotherRecoveryIsInFlightKeepsItsGapAndAsksAgain()
    {
        long from = LateLane();
        LateFor(TimeSpan.FromSeconds(5));
        feed.Unsubscribed(Harness.Pre);
        var recovery = Last();
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(1));
        // on time while it is in flight
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        int before = Snapshots();
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) != -1, "the gap survives the completion");
        Assert.True(Down());
        Assert.True(Snapshots() == before + 1, "a second recovery");
        Assert.Equal(At(from), Last().After);
        feed.Complete(Last(), 1);
        Assert.False(Down());
    }

    /// <summary>Two sessions of these interests, both producers up, and both sessions' lanes of producer 1 found late.</summary>
    private void BothLate(MessageInterest first, MessageInterest second)
    {
        feed.Open(1, first);
        feed.Open(2, second);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.LiveMessage(2, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(KeepsLateStart(1), "session 1 late");
        Assert.True(KeepsLateStart(2), "session 2 late");
    }

    /// <summary>
    /// Session <paramref name="onTime"/> on time and session <paramref name="late"/> still late, a message each a second for half a
    /// minute, the alives every ten: nothing is asked meanwhile.
    /// </summary>
    private void OneCaughtUpWhileTheOtherIsLate(int onTime, int late)
    {
        int before = Snapshots();
        for (int second = 0; second < 30; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            AlivesOnTheTenth();
            feed.LiveMessage(onTime, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.LiveMessage(late, Harness.Pre, LateBy);
            feed.Machine.Tick();
            Assert.True(Snapshots() == before, "nothing asked while a session is late");
        }

        Assert.True(feed.Machine.DelayGapOnly(onTime, Harness.Pre), "the gap of the session on time waits");
        Assert.True(KeepsLateStart(late), "the late session keeps its start");
        Assert.True(Down());
        Assert.Equal(StatusCause.ProcessingDelay, Cause());
    }

    /// <summary>Both sessions on time: one recovery from the earlier late start, which both await.</summary>
    private void BothOnTimeAndRecovered(long from)
    {
        int before = Snapshots();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Snapshots() == before + 1, "one recovery once both are on time");
        var recovery = Last();
        Assert.True(recovery.After == At(from), "from the earlier late start");
        Assert.False(KeepsLateStart(1) || KeepsLateStart(2), "both starts covered");
        feed.Complete(recovery, 2);
        Assert.True(feed.Machine.InFlightRecovery(Harness.Pre) == recovery.RequestId, "awaits session 1 too");
        feed.Complete(recovery, 1);
        Assert.False(Down());
        Assert.True(Snapshots() == before + 1, "nothing more asked");
    }

    /// <summary>
    /// Two sessions late; session 1 catches up while session 2 is still late. The delay recovery goes to both, and
    /// would land behind session 2's backlog, whose snapshot complete the queue's limit could drop with it: it waits
    /// until session 2 is on time too, and then one recovery covers both late starts.
    /// </summary>
    [Fact]
    public void ASessionOnTimeWaitsWhileAnotherIsStillLateAndOneRecoveryCoversBoth()
    {
        BothLate(MessageInterest.AllMessages, MessageInterest.AllMessages);
        long from = Math.Min(LateFrom(1), LateFrom(2));
        OneCaughtUpWhileTheOtherIsLate(1, 2);
        BothOnTimeAndRecovered(from);
    }

    /// <summary>
    /// The same for a prematch session paired with a session of specified matches, which receive the prematch producer
    /// both and both await its recovery: the session of specified matches catches up first, and nothing goes out while
    /// the prematch one is still late.
    /// </summary>
    [Fact]
    public void ASpecifiedMatchesSessionOnTimeWaitsForThePrematchSessionStillLate()
    {
        BothLate(
            MessageInterest.PrematchMessagesOnly,
            MessageInterest.SpecificEventsOnly(new[] { Harness.Match }));
        long from = Math.Min(LateFrom(1), LateFrom(2));
        OneCaughtUpWhileTheOtherIsLate(2, 1);
        BothOnTimeAndRecovered(from);
    }

    /// <summary>
    /// A gap that only a lane's lateness opened, and nothing has asked for, goes back into the late start whenever the
    /// lane is seen late, though the message that shows it was queued behind a replay: the recovery in flight
    /// completes and sends nothing for it into the backlog.
    /// </summary>
    [Fact]
    public void AWaitingDelayGapGoesBackWhenTheLaneIsSeenLateBehindAReplay()
    {
        long from = LateLane();
        LateFor(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var recovery = Last();
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.Delayed(Harness.Pre));
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) == -1);
        Assert.True(LateFrom(1) == from);
        int before = Snapshots();
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        Assert.True(Snapshots() == before, "nothing is sent into the backlog");
        Assert.True(Down());
        feed.RunWithAlives(LateBy + TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Snapshots() == before + 1);
        Assert.Equal(At(from), Last().After);
    }

    /// <summary>A lane that takes nothing while a replay is on its way gives a waiting delay gap back too.</summary>
    [Fact]
    public void AWaitingDelayGapGoesBackWhenTheLaneIsQuiet()
    {
        LateLane();
        LateFor(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        feed.Accept(Last());
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        QuietFor(TimeSpan.FromSeconds(25));
        Assert.True(feed.Machine.Delayed(Harness.Pre));
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) == -1);
        Assert.True(KeepsLateStart(1));
    }

    /// <summary>
    /// A delay gap that waits for the interval does not go out between two looks at the clock once its lane has taken
    /// nothing for longer than the limit: the next look takes it back into the start.
    /// </summary>
    [Fact]
    public void AWaitingDelayGapIsNotAskedForOnceItsLaneTurnedQuietBetweenTwoTicks()
    {
        long from = LateLane();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Refuse(Last());
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        // on time until the interval is over, the gap waiting
        long intervalEnd = feed.Machine.DelayNotBefore(Harness.Pre);
        while (Mono() < intervalEnd - 2_000)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            AlivesOnTheTenth();
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
        }

        int before = Snapshots();
        // the session takes nothing; just past the limit, the interval over, an alive asks before the tick
        feed.Clock.Advance(MaxInactivity + TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        Assert.True(Mono() >= feed.Machine.DelayNotBefore(Harness.Pre));
        Assert.True(Snapshots() == before, "no recovery into a lane that turned quiet");
        feed.Machine.Tick();
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) == -1);
        Assert.True(LateFrom(1) == from);
    }

    /// <summary>
    /// As above, for a session that has no gap: session 1's delay gap waits for the interval, and session 2, on time
    /// until now, takes nothing for longer than the limit between two looks at the clock. The recovery goes to both
    /// sessions, so it waits for session 2's on-time sample too, though no gap of its own holds it.
    /// </summary>
    [Fact]
    public void AWaitingDelayGapIsNotAskedForOnceAnotherSessionWithNoGapTurnedQuietBetweenTwoTicks()
    {
        var up = new Harness();
        up.Open(1, MessageInterest.AllMessages);
        up.Open(2, MessageInterest.AllMessages);
        up.Start();
        up.BothUp(1, 2);
        LateLane(up);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Refuse(Last());
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        Assert.True(feed.Machine.GapFrom(2, Harness.Pre) == -1, "session 2 has no gap");
        long intervalEnd = feed.Machine.DelayNotBefore(Harness.Pre);
        while (Mono() < intervalEnd - 2_000)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            AlivesOnTheTenth();
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
        }

        int before = Snapshots();
        // session 1 takes a message just now, session 2 nothing for more than the limit; the interval is over, and an
        // alive asks before the tick
        feed.Clock.Advance(MaxInactivity + TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        Assert.True(Mono() >= feed.Machine.DelayNotBefore(Harness.Pre));
        Assert.True(Snapshots() == before, "no recovery into a lane that turned quiet");
        feed.Machine.Tick();
        Assert.True(KeepsLateStart(2), "session 2 keeps where it was late from");
        Assert.True(Snapshots() == before, "nor at the tick");
    }

    /// <summary>The recovery in flight keeps its claim on a delay gap that a lane late again cannot take back.</summary>
    [Fact]
    public void ARecoveryInFlightKeepsItsClaimOnADelayGap()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = Last();
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        feed.Accept(recovery);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        feed.RunWithAlives(TimeSpan.FromSeconds(25));
        // late again, session 2 still on the replay
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(22));
        Assert.True(KeepsLateStart(1));
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) != -1, "the gap stays covered");
        feed.Machine.SnapshotComplete(2, Harness.Pre, recovery.RequestId);
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) == -1, "closed by the completion");
        Assert.True(feed.Machine.DelayNotBefore(Harness.Pre) > Mono());
    }

    // ---- at most one delay recovery in the interval

    /// <summary>A lane late, on time and recovered, then late again after that recovery's replay: it keeps a late start.</summary>
    private void DelayCycle()
    {
        LateLane();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Complete(Last(), 1);
        QuietFor(LateBy + TimeSpan.FromSeconds(1), 1);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(KeepsLateStart(1), "late again");
    }

    /// <summary>On time again inside the interval of the last delay recovery: nothing asked, the start kept, down for it.</summary>
    [Fact]
    public void OnTimeAgainInsideTheIntervalWaitsForTheInterval()
    {
        DelayCycle();
        long from = LateFrom(1);
        int before = Snapshots();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Snapshots() == before, "nothing asked inside the interval");
        Assert.True(KeepsLateStart(1));
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) == -1, "no gap held open");
        Assert.True(Down());
        Assert.Equal(StatusCause.ProcessingDelay, Cause());
        long until = feed.Machine.DelayNotBefore(Harness.Pre);
        while (Mono() < until)
        {
            QuietFor(TimeSpan.FromSeconds(1), 1);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            if (Mono() < until)
            {
                Assert.True(Snapshots() == before);
            }
        }

        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(Snapshots() == before + 1, "asked once the interval is over");
        Assert.Equal(At(from), Last().After);
    }

    /// <summary>A recovery for another reason inside the interval goes out, and covers the start of a lane on time.</summary>
    [Fact]
    public void ARecoveryForAnotherReasonInsideTheIntervalCoversTheLateStart()
    {
        DelayCycle();
        long from = LateFrom(1);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        int before = Snapshots();
        feed.Unsubscribed(Harness.Pre);
        Assert.True(Snapshots() == before + 1);
        var recovery = Last();
        Assert.Equal(At(from), recovery.After);
        feed.Complete(recovery, 1);
        Assert.False(KeepsLateStart(1));
        Assert.False(Down());
        Assert.True(Snapshots() == before + 1, "no second recovery");
    }

    [Fact]
    public void TheFirstDelayRecoveryAfterAQuietPeriodGoesOutAtOnce()
    {
        LateLane();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Complete(Last(), 1);
        // on time throughout
        feed.RunWithAlives(TimeSpan.FromSeconds(90));
        int before = Snapshots();
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Snapshots() == before + 1);
    }

    /// <summary>
    /// A consumer that flaps for ten minutes gets at most one delay recovery in the interval, is never down as failed
    /// for it, and is down for the processing delay as long as a lane keeps a late start.
    /// </summary>
    [Fact]
    public void AFlappingConsumerGetsOneDelayRecoveryAnInterval()
    {
        LateLane();
        long started = Mono();
        int first = Snapshots();
        var sentAt = new List<long>();
        for (int step = 0; step < 600; step++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (step % 10 == 9)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.LiveMessage(1, Harness.Pre, step % 12 < 6 ? LateBy : TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
            if (feed.Machine.InFlightRecovery(Harness.Pre) != 0)
            {
                sentAt.Add(Mono());
                feed.Complete(Last(), 1);
            }

            if (KeepsLateStart(1))
            {
                Assert.True(Down(), "down while a lane keeps a late start");
            }
        }

        for (int i = 1; i < sentAt.Count; i++)
        {
            Assert.True(
                sentAt[i] - sentAt[i - 1] >= Interval.Ticks / TimeSpan.TicksPerMillisecond,
                "no two delay recoveries closer than the interval");
        }

        int asked = Snapshots() - first;
        long minutes = (Mono() - started) / 60_000;
        Assert.True(asked >= 4, "recovered now and then");
        Assert.True(asked <= (int)minutes + 3, "at most one an interval");
        Assert.DoesNotContain(feed.StatusesOf(Harness.Pre), change => change.Cause == StatusCause.RecoveryFailed);
    }

    /// <summary>
    /// A delay recovery the API refuses is not asked for again before the interval is over, and the gap waits; a gap
    /// of the producer's own beside it is asked for at once, and takes the delay gap with it.
    /// </summary>
    [Fact]
    public void ARefusedDelayRecoveryIsNotAskedAgainBeforeTheIntervalButAProducerGapIs()
    {
        long from = LateLane();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = Last();
        long sentAt = Mono();
        Assert.Equal(sentAt + Interval.Ticks / TimeSpan.TicksPerMillisecond, feed.Machine.DelayNotBefore(Harness.Pre));
        feed.Refuse(recovery);
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre), "the gap is kept");
        Assert.Equal(from, feed.Machine.GapFrom(1, Harness.Pre));
        int before = Snapshots();
        long intervalEnd = feed.Machine.DelayNotBefore(Harness.Pre);
        while (Mono() < intervalEnd - 20_000)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
                feed.SessionAlive(1, Harness.Pre);
                feed.SessionAlive(1, Harness.Live);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
            Assert.True(Snapshots() == before, "no request inside the interval");
        }

        Assert.True(Down());
        feed.Unsubscribed(Harness.Pre);
        Assert.True(Snapshots() == before + 1, "the producer's gap is asked for at once");
        Assert.Equal(At(from), Last().After);
    }

    /// <summary>A refused delay recovery is asked for again once the interval is over, not sooner.</summary>
    [Fact]
    public void ARefusedDelayRecoveryIsAskedAgainOnceTheIntervalIsOver()
    {
        LateLane();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        long notBefore = feed.Machine.DelayNotBefore(Harness.Pre);
        feed.Refuse(Last());
        int before = Snapshots();
        while (Snapshots() == before && Mono() < notBefore + 10_000)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
                feed.SessionAlive(1, Harness.Pre);
                feed.SessionAlive(1, Harness.Live);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
        }

        Assert.True(Snapshots() == before + 1, "asked again");
        Assert.True(Mono() >= notBefore, "not sooner");
        Assert.True(Mono() < notBefore + 2_000, "but then");
    }

    /// <summary>
    /// A late sample still queued when the tick sent the lane's delay recovery: when it is handled the late start is
    /// kept, the producer stays down when that recovery completes, and the next one follows the interval.
    /// </summary>
    [Fact]
    public void ALateSampleHandledAfterTheRecoveryWentOutEndsInANormalState()
    {
        LateLane();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        Stamp taken = feed.FeedClock.Stamp();
        long generated = feed.Now() - LateBy.Ticks / TimeSpan.TicksPerMillisecond;
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = Last();
        Assert.Equal(recovery.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        TakenAt(taken, generated);
        Assert.True(KeepsLateStart(1));
        feed.Complete(recovery, 1);
        Assert.True(Down());
        long intervalEnd = feed.Machine.DelayNotBefore(Harness.Pre);
        while (Mono() < intervalEnd)
        {
            QuietFor(TimeSpan.FromSeconds(1), 1);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        }

        feed.Advance(TimeSpan.FromSeconds(1));
        var second = Last();
        Assert.NotEqual(recovery.RequestId, second.RequestId);
        feed.Complete(second, 1);
        Assert.False(Down());
        Assert.False(KeepsLateStart(1));
        Assert.Equal(-1, feed.Machine.GapFrom(1, Harness.Pre));
    }

    /// <summary>The same sample handled before the tick: the lane is late when the tick looks, and nothing goes out.</summary>
    [Fact]
    public void ALateSampleHandledBeforeTheTickSendsNoRecovery()
    {
        LateLane();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        TakenAt(feed.FeedClock.Stamp(), feed.Now() - LateBy.Ticks / TimeSpan.TicksPerMillisecond);
        int before = Snapshots();
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Snapshots() == before);
        Assert.True(KeepsLateStart(1));
        Assert.True(Down());
    }

    // ---- the replay time

    /// <summary>Another client's replay, of a request the machine never asked for, excuses as any replay.</summary>
    [Fact]
    public void AReplayOfARequestTheMachineNeverAskedForExcusesAsAnyReplay()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        TakeReplay(1, Harness.Live, 9999, LateBy);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        Assert.True(KeepsLateStart(1));
        Assert.False(feed.Machine.GenuinelyLate(1, Harness.Pre));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(3)]
    [InlineData(1)]
    public void ALateDeliveryIsExcusedOnlyForTheReplayTimeInItsWait(int seconds)
    {
        bool genuine = seconds < 5; // 25 s less 10 s is within the limit, less 3 s or 1 s is not
        LateAfterReplay(TimeSpan.FromSeconds(seconds));
        Assert.True(KeepsLateStart(1));
        Assert.Equal(genuine, feed.Machine.GenuinelyLate(1, Harness.Pre));
        int before = Snapshots();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Snapshots() == (genuine ? before + 1 : before));
    }

    /// <summary>A replayed message counts until its handling ended, not until the next take.</summary>
    [Fact]
    public void AReplayedMessageCountsUntilItsHandlingEnded()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long id = EventAccepted(Harness.Live);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        WaitUnticked(TimeSpan.FromSeconds(15));
        // ten replayed messages, a second apart, each handled in 300 ms
        for (int i = 0; i < 10; i++)
        {
            Replayed(1, Harness.Live, id, TimeSpan.FromMilliseconds(300));
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        feed.Alive(Harness.Pre);
        // 25 s wait, 3 s of it replay
        feed.LiveMessage(1, Harness.Pre, LateBy);
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
    }

    /// <summary>One replayed message counts a second at most: a stall after it is not replay.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneReplayedMessageCountsNoMoreThanItsBound(bool quiet)
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long id = EventAccepted(Harness.Live);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        // its callback takes half a minute
        Replayed(1, Harness.Live, id, TimeSpan.FromSeconds(30));
        if (quiet)
        {
            QuietFor(TimeSpan.FromSeconds(30));
        }
        else
        {
            WaitUnticked(TimeSpan.FromSeconds(30));
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(30));
        }

        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
    }

    /// <summary>A replayed message taken last counts toward a quiet lane's silence: just past the limit, it is excused.</summary>
    [Fact]
    public void AReplayedMessageTakenLastCountsTowardAQuietLanesSilence()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long id = EventAccepted(Harness.Live);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Clock.Advance(TimeSpan.FromMilliseconds(10));
        Replayed(1, Harness.Live, id, TimeSpan.FromSeconds(1));
        QuietFor(MaxInactivity);
        Assert.True(KeepsLateStart(1));
        Assert.False(feed.Machine.GenuinelyLate(1, Harness.Pre));
        int before = Snapshots();
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(before, Snapshots());
    }

    /// <summary>A replay of another producer on the session's one queue, a recovery's or an event recovery's, sets no start.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReplayOfAnotherProducerOnTheQueueSetsNoGenuineStart(bool eventRecovery)
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long id;
        if (eventRecovery)
        {
            id = EventAccepted(Harness.Live);
        }
        else
        {
            feed.Unsubscribed(Harness.Live);
            id = feed.LastSnapshot(Harness.Live).RequestId;
            feed.Accept(feed.LastSnapshot(Harness.Live));
        }

        TakeReplay(1, Harness.Live, id, LateBy);
        // queued behind the replay of the other producer
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        // the status is judged as before
        Assert.True(feed.Machine.Delayed(Harness.Pre));
        Assert.True(KeepsLateStart(1));
        Assert.False(feed.Machine.GenuinelyLate(1, Harness.Pre));
        feed.Machine.SnapshotComplete(1, Harness.Live, id);
        int before = Snapshots();
        feed.RunWithAlives(LateBy + TimeSpan.FromSeconds(1));
        // dropped once on time
        Assert.False(KeepsLateStart(1));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        // nothing replayed in its wait
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
        Assert.Equal(before, Snapshots());
    }

    /// <summary>A genuine start stays genuine: a later delivery of the spell that the replay excuses takes nothing back.</summary>
    [Fact]
    public void GenuineIsNotTakenBackByAnExcusedDelivery()
    {
        long from = LateLane();
        long id = EventAccepted(Harness.Live);
        TakeReplay(1, Harness.Live, id, LateBy);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(At(from), Last().After);
    }

    /// <summary>The earliest start is kept, whichever delivery proved the spell genuine.</summary>
    [Fact]
    public void TheEarliestStartIsKeptWhicheverDeliveryWasGenuine()
    {
        LateAfterReplay(TimeSpan.FromSeconds(10));
        long first = LateFrom(1);
        Assert.False(feed.Machine.GenuinelyLate(1, Harness.Pre));
        QuietFor(TimeSpan.FromSeconds(15));
        feed.Alive(Harness.Pre);
        // 10 s of its wait were replay, 30 s were not
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(40));
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
        Assert.Equal(first, LateFrom(1));
    }

    /// <summary>A start that is not genuine is dropped when a recovery goes out for another reason with the lane on time.</summary>
    [Fact]
    public void AStartThatIsNotGenuineIsDroppedWhenARecoveryGoesOutForAnotherReason()
    {
        LateAfterReplay(TimeSpan.FromSeconds(10));
        long from = LateFrom(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Unsubscribed(Harness.Pre);
        Assert.False(KeepsLateStart(1));
        Assert.False(feed.Machine.DelayGap(1, Harness.Pre));
        Assert.True(Last().After!.Value > At(from));
    }

    /// <summary>A delay gap taken back stays genuine, even when the renewed lateness is the replay's.</summary>
    [Fact]
    public void ADelayGapTakenBackStaysGenuine()
    {
        long from = LateLane();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Refuse(Last());
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        long id = EventAccepted(Harness.Live);
        TakeReplay(1, Harness.Live, id, LateBy);
        // late behind a replay
        feed.LiveMessage(1, Harness.Pre, LateBy);
        Assert.Equal(-1, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
        int before = Snapshots();
        long intervalEnd = feed.Machine.DelayNotBefore(Harness.Pre);
        while (Mono() < intervalEnd)
        {
            QuietFor(TimeSpan.FromSeconds(1), 1);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        }

        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(before + 1, Snapshots());
        Assert.Equal(At(from), Last().After);
    }

    /// <summary>The genuine flag goes with the start into the gap: a later spell the replay explains asks for nothing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GenuineGoesWithTheStartIntoTheGap(bool lost)
    {
        LateLane();
        if (lost)
        {
            feed.Machine.ChannelLost(1);
            feed.Machine.ChannelReopened(1);
            feed.Alive(Harness.Pre);
        }
        else
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.Advance(TimeSpan.FromMilliseconds(10));
        }

        Assert.False(KeepsLateStart(1));
        feed.Complete(Last(), 1);
        feed.RunWithAlives(TimeSpan.FromMinutes(2));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long id = EventAccepted(Harness.Live);
        TakeReplay(1, Harness.Live, id, LateBy);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        Assert.True(KeepsLateStart(1));
        Assert.False(feed.Machine.GenuinelyLate(1, Harness.Pre));
        int before = Snapshots();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.RunWithAlives(TimeSpan.FromMinutes(2));
        Assert.Equal(before, Snapshots());
    }

    /// <summary>A request that delivers nothing hides no quiet spell: awaited, refused, or completed empty.</summary>
    [Theory]
    [InlineData("awaited")]
    [InlineData("refused")]
    [InlineData("completed empty")]
    public void ARequestThatDeliversNothingHidesNoQuietSpell(string how)
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long start = feed.Machine.Checkpoint(1, Harness.Pre);
        long id = AskEvent(Harness.Live);
        QuietFor(TimeSpan.FromSeconds(10));
        switch (how)
        {
            case "refused":
                feed.Refuse(EventCall(id));
                break;
            case "completed empty":
                feed.Accept(EventCall(id));
                feed.Machine.SnapshotComplete(1, Harness.Live, id);
                break;
        }

        QuietFor(TimeSpan.FromSeconds(12));
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
        Assert.Equal(start, LateFrom(1));
    }

    /// <summary>A replay still delivered after its request ended is replay all the same: what waited behind it is excused.</summary>
    [Fact]
    public void AReplayDeliveredAfterItsRequestEndedExcusesWhatWaitedBehindIt()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long id = AskEvent(Harness.Live);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Refuse(EventCall(id));
        Replayed(1, Harness.Live, id, TimeSpan.FromSeconds(1));
        long first = feed.Now();
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        Replayed(1, Harness.Live, id, TimeSpan.FromSeconds(1));
        feed.Clock.Advance(TimeSpan.FromSeconds(12));
        feed.Alive(Harness.Pre);
        // generated between the two, so queued behind the second
        TakenAt(feed.FeedClock.Stamp(), first + 1_000);
        Assert.True(KeepsLateStart(1));
        Assert.False(feed.Machine.GenuinelyLate(1, Harness.Pre));
    }

    /// <summary>A late delivery while a request is awaited is a start at once; one delay recovery covers it, nothing more.</summary>
    [Fact]
    public void ALateDeliveryWhileARequestIsAwaitedIsAskedForOnce()
    {
        LateLane();
        LateFor(TimeSpan.FromSeconds(30));
        long id = AskEvent(Harness.Live);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Complete(Last(), 1);
        feed.Refuse(EventCall(id));
        feed.RunWithAlives(TimeSpan.FromMinutes(3));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.RunWithAlives(TimeSpan.FromMinutes(3));
        // the first recovery and the delay recovery, nothing more
        Assert.Equal(2, Snapshots());
    }

    // ---- the resume point

    [Fact]
    public void TheResumePointIsLoweredByTheLateStart()
    {
        long from = LateLane();
        LateFor(TimeSpan.FromSeconds(30));
        Assert.Equal(At(from), feed.TimestampForRecovery(Harness.Pre));
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > from);
    }

    /// <summary>A session that closes takes its lane, and its late start, with it.</summary>
    [Fact]
    public void AClosedSessionTakesItsLateStartWithIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        long from = LateFrom(1);
        Assert.Equal(At(from), feed.TimestampForRecovery(Harness.Pre));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Close(1);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.TimestampForRecovery(Harness.Pre) > At(from));
        Assert.False(Down());
    }

    // ---- a session that takes no snapshot completes

    /// <summary>
    /// A low priority session, which takes no snapshot completes, may still hold the replay of a recovery that
    /// completed on another session's snapshot complete: what the queue limit drops of it while the session is late
    /// may be that replay. Its late start goes back to where that recovery began, as a loss of its queue does.
    /// </summary>
    [Fact]
    public void ALowPrioritySessionIsLateFromWhereItMayStillHoldACompletedRecoverysReplay()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long recoveredFrom = feed.Machine.Checkpoint(1, Harness.Pre);
        for (int second = 2; second <= 25; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
                feed.SessionAlive(2, Harness.Pre);
                // session 1 takes producer 1's alives too, unsubscribed: they move no checkpoint
                feed.Machine.SessionAlive(1, Harness.Pre, feed.Now(), feed.FeedClock.Stamp(), false);
            }

            feed.Machine.Tick();
        }

        // session 2 has passed what the first recovery sent: a live message stamped after it
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        long checkpoint = feed.Machine.Checkpoint(2, Harness.Pre);
        Assert.True(checkpoint > recoveredFrom);
        // session 1's queue is lost: its recovery completes on its own snapshot complete
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var recovery = Last();
        Assert.Equal(At(recoveredFrom), recovery.After);
        feed.Complete(recovery, 1);
        // session 2 takes a late message, while what the recovery sent may still be in its queue
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(2, Harness.Pre, LateBy);
        Assert.True(LateFrom(2) == recoveredFrom, "where the recovery it may still hold began");
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.NotEqual(recovery.RequestId, Last().RequestId);
        Assert.Equal(At(recoveredFrom), Last().After);
    }

    // ---- a disabled producer

    /// <summary>A disabled producer keeps the late start and asks for it once enabled and on time again.</summary>
    [Fact]
    public void ADisabledProducerKeepsTheStartAndAsksWhenEnabledAndOnTime()
    {
        long from = LateLane();
        int before = Snapshots();
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) == -1, "no gap while disabled");
        Assert.True(LateFrom(1) == from);
        Assert.True(Snapshots() == before);
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Alive(Harness.Pre);
        Assert.True(Snapshots() == before + 1, "asked once enabled");
        Assert.True(Last().After == At(from), "from where the lane was late");
    }

    /// <summary>
    /// The late start kept through the disable joins the enable's gap, the earlier start winning, and the one recovery
    /// the enable asks for covers both: once it completes and the lane is on time, the producer is up and nothing more
    /// is asked.
    /// </summary>
    [Fact]
    public void TheEnablesRecoveryCoversTheLateStartKeptThroughTheDisable()
    {
        long from = LateLane();
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Pre, true);
        Assert.False(KeepsLateStart(1), "joined with the enable's gap");
        Assert.True(feed.Machine.DelayGap(1, Harness.Pre));
        feed.Alive(Harness.Pre);
        var recovery = Last();
        Assert.True(recovery.After == At(from), "from the earlier start");
        int asked = Snapshots();
        feed.Complete(recovery, 1);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Snapshots() == asked, "nothing more asked");
        Assert.False(Down());
    }

    /// <summary>
    /// A late start that replay traffic explains does not join the enable's gap: the enable's recovery is no delay
    /// recovery, so the interval does not count from it, and the start is dropped once the lane is on time.
    /// </summary>
    [Fact]
    public void TheEnablesGapTakesNoLateStartThatReplayExplains()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        TakeReplay(1, Harness.Live, 9999, LateBy);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        Assert.False(feed.Machine.GenuinelyLate(1, Harness.Pre));
        int before = Snapshots();
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Pre, true);
        Assert.True(KeepsLateStart(1));
        Assert.False(feed.Machine.DelayGap(1, Harness.Pre));

        feed.Alive(Harness.Pre);
        Assert.Equal(before + 1, Snapshots());
        Assert.Equal(0, feed.Machine.DelayNotBefore(Harness.Pre));
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(KeepsLateStart(1));
    }

    /// <summary>
    /// A lane still late after the enable's recovery went out keeps a new late start, asked for once it is on time. The
    /// enable's recovery counted as the interval's delay recovery: on time inside the interval, the lane waits, down,
    /// and its one recovery goes out from the new start once the interval is over.
    /// </summary>
    [Fact]
    public void ALaneStillLateAfterTheEnableKeepsANewLateStart()
    {
        LateLane();
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Alive(Harness.Pre);
        var recovery = Last();
        long until = feed.Machine.DelayNotBefore(Harness.Pre);
        Assert.True(until > Mono(), "the enable's recovery counts toward the interval");
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
        long from = LateFrom(1);
        feed.Complete(recovery, 1);
        Assert.True(Down(), "down for the new late start");

        int before = Snapshots();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Mono() < until, "on time inside the interval");
        while (Mono() < until)
        {
            Assert.True(Snapshots() == before, "nothing asked inside the interval");
            Assert.True(KeepsLateStart(1));
            Assert.True(Down());
            QuietFor(TimeSpan.FromSeconds(1), 1);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        }

        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(Snapshots() == before + 1, "asked once the interval is over");
        Assert.True(Last().After == At(from), "from the new late start");
    }

    /// <summary>
    /// A quiet lane's silence since the enable is excused for the replay its session took since then: a silence that
    /// was only replay is no genuine lateness, however long the lane was silent before the disable.
    /// </summary>
    [Fact]
    public void AQuietLaneAfterAnEnableIsExcusedForTheReplayTakenSinceTheEnable()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long id = EventAccepted(Harness.Live);
        feed.Producers.SetProducerState(Harness.Pre, false);
        QuietFor(TimeSpan.FromSeconds(60));
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Alive(Harness.Pre);
        feed.Complete(Last(), 1);
        TakeReplay(1, Harness.Live, id, LateBy);
        // quiet since the enable
        Assert.True(KeepsLateStart(1));
        // the silence was replay
        Assert.False(feed.Machine.GenuinelyLate(1, Harness.Pre));
        int before = Snapshots();
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        // nothing asked
        Assert.Equal(before, Snapshots());
        Assert.False(Down());
    }

    // ---- a lost queue

    [Fact]
    public void AChannelLossTakesTheLateStartIntoTheGap()
    {
        long from = LateLane();
        LateFor(TimeSpan.FromSeconds(40));
        feed.Machine.ChannelLost(1);
        Assert.False(KeepsLateStart(1), "the queue with the backlog is gone");
        Assert.Equal(from, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > from);
        feed.Machine.ChannelReopened(1);
        Assert.Equal(At(from), Last().After);
    }

    /// <summary>A lost connection takes the late start into the gap too, and leaves no quiet lane to be found late.</summary>
    [Fact]
    public void ALostConnectionTakesTheLateStartIntoTheGapAndLeavesNoQuietLane()
    {
        long from = LateLane();
        feed.Machine.ConnectionDown();
        Assert.Equal(from, feed.Machine.GapFrom(1, Harness.Pre));
        for (int second = 1; second <= 25; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.Machine.Tick();
        }

        feed.Machine.ConnectionUp();
        feed.Alive(Harness.Pre);
        var recovery = Last();
        Assert.Equal(At(from), recovery.After);
        feed.Complete(recovery, 1);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(KeepsLateStart(1));
        Assert.True(Last().RequestId == recovery.RequestId, "no second recovery");
    }

    /// <summary>A lost channel leaves no quiet lane to be found late on a queue that is not bound.</summary>
    [Fact]
    public void ALostChannelLeavesNoQuietLaneToBeFoundLate()
    {
        LateOnTheFirstQueue();
        feed.Machine.ChannelLost(1, 1);
        // a straggler of the old queue, handled after the loss
        Live(1, TimeSpan.Zero);
        for (int second = 1; second <= 40; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.Machine.Tick();
        }

        feed.Machine.ChannelReopened(1, 2);
        var recovery = Last();
        feed.Complete(recovery, 1);
        feed.Advance(TimeSpan.FromSeconds(1));
        Live(2, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(KeepsLateStart(1));
        Assert.True(Last().RequestId == recovery.RequestId);
    }

    /// <summary>
    /// Two sessions: session 1 takes nothing, session 2's loss asks a recovery, which completes after session 1 took a
    /// late message not handled yet. Session 1's queue is lost before that message is handled: the loss's gap starts
    /// at the checkpoint the message was taken at, before the completion moved it.
    /// </summary>
    [Fact]
    public void ALossHandledBeforeALateDeliveryOfItsQueueStartsBeforeTheCompletion()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long finished = feed.Machine.Checkpoint(1, Harness.Pre);
        QuietFor(TimeSpan.FromSeconds(15), 2);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        feed.Alive(Harness.Pre);
        var recovery = Last();
        Assert.True(recovery.After > At(finished));
        feed.Clock.Advance(TimeSpan.FromMilliseconds(10));
        feed.Complete(recovery, 1, 2);
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > finished);
        feed.Machine.ChannelLost(1);
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) <= finished);
    }

    /// <summary>
    /// A queue lost between two ticks, its lane quiet since a completion moved the checkpoint past its last take, with
    /// deliveries of another producer since: the loss starts at the checkpoint of the lane's last take.
    /// </summary>
    [Fact]
    public void AQueueLostBetweenTicksStartsAtTheQuietLanesLastTake()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long start = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        feed.Unsubscribed(Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(3));
        feed.Complete(Last(), 1);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        WaitUnticked(TimeSpan.FromSeconds(16));
        Assert.False(KeepsLateStart(1), "no tick found the lane quiet");
        feed.Machine.ChannelLost(1);
        Assert.Equal(start, feed.Machine.GapFrom(1, Harness.Pre));
    }

    // ---- the queue epochs

    /// <summary>Session 1 open on the queue of epoch 1, both producers up, and its lane of producer 1 found late.</summary>
    private long LateOnTheFirstQueue()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelReopened(1, 1);
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        Live(1, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        return LateFrom(1);
    }

    private void Live(long epoch, TimeSpan agedBy)
    {
        long generated = feed.Now() - agedBy.Ticks / TimeSpan.TicksPerMillisecond;
        feed.Machine.Processed(1, Harness.Pre, generated, generated, feed.FeedClock.Stamp(), epoch, 0);
    }

    /// <summary>A late delivery of a lost queue, handled while the channel is lost or after it was bound again, is nothing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALateDeliveryOfALostQueueKeepsNoStart(bool afterRebind)
    {
        long from = LateOnTheFirstQueue();
        LateFor(TimeSpan.FromSeconds(40));
        Stamp taken = feed.FeedClock.Stamp();
        long generated = feed.Now() - (long)LateBy.TotalMilliseconds;
        feed.Clock.Advance(TimeSpan.FromMilliseconds(10));
        feed.Machine.ChannelLost(1, 1);
        if (!afterRebind)
        {
            feed.Machine.Processed(1, Harness.Pre, generated, generated, taken, 1, 0);
            Assert.False(KeepsLateStart(1));
        }

        feed.Machine.ChannelReopened(1, 2);
        var recovery = Last();
        Assert.Equal(At(from), recovery.After); // "the loss recovery starts at the late start"
        if (afterRebind)
        {
            feed.Machine.Processed(1, Harness.Pre, generated, generated, taken, 1, 0);
        }

        Assert.False(KeepsLateStart(1));
        feed.Complete(recovery, 1);
        feed.RunWithAlives(TimeSpan.FromSeconds(2));
        Live(2, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(recovery.RequestId, Last().RequestId); // "no second recovery"
        Assert.False(Down());
    }

    /// <summary>A late delivery of the replacement queue handled before its bind is told is evidence, which the bind keeps.</summary>
    [Fact]
    public void ADeliveryOfTheNewQueueHandledBeforeItsBindIsEvidence()
    {
        LateOnTheFirstQueue();
        feed.Machine.ChannelLost(1, 1);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Live(2, LateBy);
        Assert.True(KeepsLateStart(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Machine.ChannelReopened(1, 2);
        Assert.True(KeepsLateStart(1));
        var recovery = Last();
        feed.Complete(recovery, 1);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.True(Down(), "the late start is not recovered");
        feed.Advance(TimeSpan.FromSeconds(1));
        Live(2, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var second = Last();
        Assert.NotEqual(recovery.RequestId, second.RequestId);
        feed.Complete(second, 1);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(Down());
    }

    /// <summary>One handled before the loss of the old queue is kept by that loss too.</summary>
    [Fact]
    public void ADeliveryOfTheNewQueueHandledBeforeTheLossOfTheOldIsKept()
    {
        LateOnTheFirstQueue();
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Live(2, LateBy);
        feed.Machine.ChannelLost(1, 1);
        Assert.True(KeepsLateStart(1));
    }

    /// <summary>The queue a reconnect lost: a delivery of it handled after the loss is no evidence.</summary>
    [Fact]
    public void ADeliveryOfTheQueueASecondReconnectLostIsNoEvidence()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelReopened(1, 1);
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        for (long epoch = 2; epoch <= 3; epoch++)
        {
            feed.Machine.ConnectionDown();
            feed.Machine.ConnectionUp();
            feed.Machine.ChannelReopened(1, epoch);
            feed.Alive(Harness.Pre);
            feed.Complete(Last(), 1);
            feed.Complete(feed.LastSnapshot(Harness.Live), 1);
            feed.RunWithAlives(TimeSpan.FromSeconds(10));
        }

        Stamp taken = feed.FeedClock.Stamp();
        feed.Machine.ConnectionDown();
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        feed.Machine.Processed(1, Harness.Pre, generated, generated, taken, 3, 0);
        Assert.False(KeepsLateStart(1));
    }

    // ---- what counts as on time again

    /// <summary>With the offset lapsed there is no age: no evidence the lane is on time. The start is kept.</summary>
    [Fact]
    public void ALapsedOffsetIsNotOnTimeAgain()
    {
        long from = LateLane();
        // no alive: the offset lapses
        feed.Advance(TimeSpan.FromSeconds(25));
        Assert.Equal(-1, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.Equal(from, LateFrom(1));
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) == -1, "still none, the lane is late");
    }

    /// <summary>
    /// A sample taken with the offset lapsed has no age. The offset fresh again by the next look says nothing of it:
    /// the lane is not on time again for a sample that has no age.
    /// </summary>
    [Fact]
    public void ASampleTakenWithTheOffsetLapsedIsNoEvidenceOnceTheOffsetIsFreshAgain()
    {
        long from = LateLane();
        // no alive: the offset lapses
        feed.Advance(TimeSpan.FromSeconds(25));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) == -1, "no gap");
        Assert.True(LateFrom(1) == from, "the late start is kept");
    }

    /// <summary>An on-time sample with the offset lapsed before the tick is no evidence either.</summary>
    [Fact]
    public void AnOnTimeSampleWithTheOffsetLapsedBeforeTheTickIsNoEvidence()
    {
        long from = LateLane();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Clock.Advance(TimeSpan.FromSeconds(25));
        feed.Machine.Tick();
        Assert.Equal(-1, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.Equal(from, LateFrom(1));
    }

    /// <summary>No age is recorded with the offset lapsed: a late message or alive keeps no start.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoStartIsKeptWithTheOffsetLapsed(bool alive)
    {
        feed = new Harness(Harness.Settings(TimeSpan.FromSeconds(40)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(60));
        // no alive: the offset lapses
        feed.Clock.Advance(TimeSpan.FromSeconds(25));
        long generated = feed.Now() - (long)TimeSpan.FromSeconds(45).TotalMilliseconds;
        if (alive)
        {
            feed.Machine.SessionAlive(1, Harness.Pre, generated, feed.FeedClock.Stamp(), true);
        }
        else
        {
            TakenAt(feed.FeedClock.Stamp(), generated);
        }

        Assert.False(KeepsLateStart(1));
    }

    /// <summary>
    /// A clock offset that lapsed while the producer is still alive: the producer stays down for the delay and nothing
    /// is asked, as the delay recovery would land in the backlog.
    /// </summary>
    [Fact]
    public void ALapsedOffsetKeepsTheProducerDownAndAsksNothing()
    {
        feed = new Harness(Harness.Settings(TimeSpan.FromSeconds(40)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(60));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(45));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        long from = LateFrom(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        // on time; no tick yet
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        int before = Snapshots();
        // no alive for 25 s: the offset has lapsed, the producer is not silent
        feed.Advance(TimeSpan.FromSeconds(25));
        Assert.Equal(before, Snapshots());
        Assert.True(Down());
        Assert.Equal(StatusCause.ProcessingDelay, Cause());
        Assert.Equal(from, LateFrom(1));
    }

    /// <summary>The same with the offset lapsed: no age is judged, and the late start is still there at a completion.</summary>
    [Fact]
    public void ACompletionWithALapsedOffsetKeepsTheProducerDownForALateStart()
    {
        LateLane();
        // no alive: the offset lapses and the producer goes silent
        feed.Advance(TimeSpan.FromSeconds(45));
        Assert.False(feed.Machine.Delayed(Harness.Pre));
        Assert.True(KeepsLateStart(1));
        feed.Alive(Harness.Pre);
        feed.Complete(Last(), 1);
        Assert.True(KeepsLateStart(1), "the lane has given no evidence since");
        Assert.True(Down());
        Assert.Equal(StatusCause.ProcessingDelay, Cause());
    }

    /// <summary>
    /// A late start older than a producer's short stateful recovery window is asked from the window edge's margin past
    /// the window's start, as any gap: a quarter of a two-minute window, not a minute, which would leave half of it.
    /// </summary>
    [Fact]
    public void ALateStartBeforeAShortWindowIsAskedFromAQuarterOfTheWindowPastItsStart()
    {
        var up = new Harness(Harness.Settings(), false, 2);
        up.Open(1, MessageInterest.AllMessages);
        up.Start();
        up.BothUp(1);
        long from = LateLane(up);
        LateFor(TimeSpan.FromMinutes(3));
        int before = Snapshots();
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));

        Assert.True(Snapshots() == before + 1, "one recovery once on time");
        long window = (long)TimeSpan.FromMinutes(2).TotalMilliseconds;
        Assert.True(feed.Now() - window > from, "the late start lies before the window");
        Assert.Equal(30_000, RecoveryMachine.Edge(window));
        Assert.True(
            Last().After == At(feed.Now() - window + RecoveryMachine.Edge(window)),
            "clamped to the window, the edge's margin past its start");
    }

    // ---- the lines whose Java tests are in later parts

    [Fact]
    public void ALapsedOffsetIsNoLatenessAtTheTick()
    {
        LateLane();
        // no alive: the offset lapses
        feed.Advance(TimeSpan.FromSeconds(25));
        Assert.False(feed.Machine.Delayed(Harness.Pre));
    }

    [Fact]
    public void AQuietLaneKeepsItsLateStartWhenARecoveryGoesOutForAnotherReason()
    {
        LateLane();
        // an on-time sample, then nothing taken for longer than the limit, no tick meanwhile
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Clock.Advance(MaxInactivity + TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        feed.Unsubscribed(Harness.Pre);
        Assert.True(KeepsLateStart(1));
        Assert.False(feed.Machine.DelayGapOnly(1, Harness.Pre));
    }

    [Fact]
    public void AQuietLaneDoesNotTakeBackADelayGapARecoveryInFlightCovers()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = Last();
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        feed.Accept(recovery);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        // the lane turns quiet while the recovery is in flight: the gap is covered, so it stays
        QuietFor(TimeSpan.FromSeconds(25));
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) != -1);
    }

    [Fact]
    public void GenuineStaysAfterAReplayExcusedDelivery()
    {
        LateLane();
        feed.Unsubscribed(Harness.Live);
        var replay = feed.LastSnapshot(Harness.Live);
        feed.Accept(replay);
        TakeReplay(1, Harness.Live, replay.RequestId, LateBy);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
    }

    [Fact]
    public void ARecoveryForAnotherReasonCoversAGenuineLateStartFromBeforeTheProducersGap()
    {
        long from = LateLane();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        feed.Unsubscribed(Harness.Pre);
        Assert.False(KeepsLateStart(1));
        Assert.True(feed.Machine.DelayGap(1, Harness.Pre));
        Assert.Equal(At(from), Last().After);
    }

    [Fact]
    public void ALostQueueLeavesNoLateAgeBehind()
    {
        LateLane();
        feed.Machine.ChannelLost(1);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(feed.Machine.Delayed(Harness.Pre));
    }

    [Fact]
    public void ALostQueueForgetsAGenuineLateStart()
    {
        LateLane();
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Complete(Last(), 1);
        feed.RunWithAlives(TimeSpan.FromMinutes(2));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        // replay traffic explains the next lateness: the start is not genuine
        feed.Unsubscribed(Harness.Live);
        var replay = feed.LastSnapshot(Harness.Live);
        feed.Accept(replay);
        TakeReplay(1, Harness.Live, replay.RequestId, LateBy);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        Assert.True(KeepsLateStart(1));
        Assert.False(feed.Machine.GenuinelyLate(1, Harness.Pre));
    }

    [Fact]
    public void ADisabledProducerForgetsALateLanesAge()
    {
        LateLane();
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(feed.Machine.Delayed(Harness.Pre));
    }

    // ---- the safety net

    /// <summary>The design's numbers, with a safety net that resets a session 40 s behind for 20 s.</summary>
    private static RecoverySettings EagerNet()
        => Harness.Settings() with
        {
            StaleLimit = TimeSpan.FromSeconds(40),
            StaleWindow = TimeSpan.FromSeconds(20)
        };

    /// <summary>The net's recovery that is refused leaves what the lane kept.</summary>
    [Fact]
    public void TheNetsRecoveryRefusedKeepsTheLateStart()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        long from = LateFrom(1);
        StaleUntilAsked();
        feed.Refuse(Last());
        Assert.Equal(from, LateFrom(1));
    }

    /// <summary>Messages three minutes old, second by second, with the alives, until the net asks for both producers.</summary>
    private void StaleUntilAsked()
    {
        int before = feed.Calls.Count;
        for (int second = 1; second <= 300 && feed.Calls.Count == before; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            AlivesOnTheTenth();
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromMinutes(3));
            feed.Machine.Tick();
        }

        Assert.True(feed.Calls.Count == before + 2, "the net asked");
    }

    /// <summary>A late lane does not stop the net; the net's recoveries start where the lane was late from.</summary>
    [Fact]
    public void ALateLaneDoesNotStopTheNetAndTheNetStartsAtTheLateStart()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        long from = LateFrom(1);
        LateFor(TimeSpan.FromSeconds(40));
        StaleUntilAsked();
        var preflight = Last();
        Assert.Equal(At(from), preflight.After);
        Assert.True(from < feed.Machine.Checkpoint(1, Harness.Pre));
        feed.Accept(preflight);
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        Assert.False(KeepsLateStart(1), "the reset used the start up");
        Assert.Equal(from, feed.Machine.GapFrom(1, Harness.Pre));
        feed.ResetDone();
        var follow = Last();
        Assert.Equal(At(from), follow.After);
        Assert.NotEqual(preflight.RequestId, follow.RequestId);
    }

    /// <summary>
    /// A session on time again with a genuine late start, waiting for the interval, when the net, stale on producer 2,
    /// asks for both producers before its reset: the late start goes into the net's gap, which stays the net's.
    /// </summary>
    private long NetTakesInTheLateStart()
    {
        var eager = new Harness(EagerNet());
        eager.Open(1, MessageInterest.AllMessages);
        eager.Start();
        eager.BothUp(1);
        LateLane(eager);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Complete(Last(), 1);
        // late again, and on time again inside the interval: the start is kept, genuine
        feed.RunWithAlives(TimeSpan.FromSeconds(25));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        long from = LateFrom(1);
        int before = feed.Calls.Count;
        for (int second = 1; second <= 300 && feed.Calls.Count == before; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            AlivesOnTheTenth();
            feed.LiveMessage(1, Harness.Live, TimeSpan.FromMinutes(3));
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
        }

        Assert.True(feed.Calls.Count == before + 2, "the net asked");
        Assert.True(feed.Machine.DelayNotBefore(Harness.Pre) > Mono(), "inside the interval");
        Assert.False(KeepsLateStart(1), "the late start went into the net's gap");
        Assert.True(feed.Machine.DelayGap(1, Harness.Pre));
        return from;
    }

    /// <summary>
    /// The net checks its reset against where the reset's own drop starts, the session's checkpoint, not against a late
    /// start before it: what the queue's limit may have dropped from there is gone, or was delivered, whether the reset
    /// is made or not. A lane late since inside the margin of a 60-minute window's edge, or since before the edge, its
    /// checkpoint well inside, falls behind: the net resets it, and the recovery after the reset starts at the late
    /// start, clamped to the window and then the window edge's margin past its start, a minute in a window this long
    /// (<see cref="RecoveryMachine.Edge"/>).
    /// </summary>
    [Theory]
    [InlineData(52)]
    [InlineData(63)]
    public void ALateStartNearTheWindowsEdgeDoesNotStopTheReset(int lateMinutes)
    {
        feed = new Harness(Harness.Settings(), false, 60);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        // on time for ten minutes, then late, by less than the net's limit, for lateMinutes
        for (int second = 1; second <= 600; second++)
        {
            Second(TimeSpan.FromSeconds(1));
        }

        long from = feed.Machine.Checkpoint(1, Harness.Pre);
        for (int second = 1; second <= lateMinutes * 60; second++)
        {
            Second(LateBy);
        }

        Assert.Equal(from, LateFrom(1));
        Assert.True(
            feed.Now() - from > (long)TimeSpan.FromMinutes(50).TotalMilliseconds,
            "the late start inside the margin, or before the edge");
        // then three minutes behind, until the net asks
        int before = feed.Calls.Count;
        for (int second = 1; second <= 300 && feed.Calls.Count == before; second++)
        {
            Second(TimeSpan.FromMinutes(3));
        }

        Assert.True(feed.Calls.Count == before + 2, "the net asked");
        Assert.False(feed.Machine.Lagging(1));
        feed.Accept(Last());
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        feed.ResetDone();
        long windowStart = feed.Now() - (long)TimeSpan.FromMinutes(60).TotalMilliseconds;
        long clamped = windowStart + RecoveryMachine.Edge((long)TimeSpan.FromMinutes(60).TotalMilliseconds);
        Assert.Equal(At(Math.Max(from, clamped)), Last().After);
    }

    [Theory]
    [InlineData(52)]
    [InlineData(63)]
    public void ALateStartNearTheWindowsEdgeAsksAgainAfterTheResetIsReportedDone(int lateMinutes)
    {
        feed = new Harness(Harness.Settings(), false, 60);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        // on time for ten minutes, then late, by less than the net's limit, for lateMinutes
        for (int second = 1; second <= 600; second++)
        {
            Second(TimeSpan.FromSeconds(1));
        }

        long from = feed.Machine.Checkpoint(1, Harness.Pre);
        for (int second = 1; second <= lateMinutes * 60; second++)
        {
            Second(LateBy);
        }

        Assert.Equal(from, LateFrom(1));
        int before = feed.Calls.Count;
        for (int second = 1; second <= 300 && feed.Calls.Count == before; second++)
        {
            Second(TimeSpan.FromMinutes(3));
        }

        Assert.True(feed.Calls.Count == before + 2, "the net asked");
        var preflight = Last();
        feed.Accept(preflight);
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        int asked = Snapshots();
        feed.ResetDone();
        var again = Last();
        Assert.True(Snapshots() == asked + 1, "asked for again once the reset is done");
        Assert.NotEqual(preflight.RequestId, again.RequestId);
        long windowStart = feed.Now() - (long)TimeSpan.FromMinutes(60).TotalMilliseconds;
        long clamped = windowStart + RecoveryMachine.Edge((long)TimeSpan.FromMinutes(60).TotalMilliseconds);
        Assert.Equal(At(Math.Max(from, clamped)), again.After);
    }

    /// <summary>One second: producer 1's message <paramref name="agedBy"/> old, producer 2's on time, and the alives every ten.</summary>
    private void Second(TimeSpan agedBy)
    {
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        AlivesOnTheTenth();
        feed.LiveMessage(1, Harness.Pre, agedBy);
        feed.LiveMessage(1, Harness.Live, TimeSpan.FromSeconds(1));
        feed.Machine.Tick();
    }

    /// <summary>
    /// A reset handed to the transport is a loss of the session's queue: every lane's gap starts where that lane was
    /// late from, also the lane of a producer the client has disabled, which the net asked nothing for.
    /// </summary>
    [Fact]
    public void AResetTakesTheLateStartOfADisabledProducersLaneIntoItsGap()
    {
        long from = LateLane();
        LateFor(TimeSpan.FromSeconds(30));
        feed.Producers.SetProducerState(Harness.Pre, false);
        int before = feed.Calls.Count;
        for (int second = 1; second <= 300 && feed.Calls.Count == before; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            AlivesOnTheTenth();
            feed.LiveMessage(1, Harness.Live, TimeSpan.FromMinutes(3));
            feed.Machine.Tick();
        }

        Assert.True(feed.Calls.Count == before + 1, "the net asked for producer 2 only");
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        Assert.Equal(from, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.False(KeepsLateStart(1));
    }

    /// <summary>The late start folded into the net's gap leaves the gap the net's: the reset is made.</summary>
    [Fact]
    public void ALateStartFoldedIntoTheNetsGapLeavesTheResetToBeMade()
    {
        long from = NetTakesInTheLateStart();
        var preflight = Last();
        Assert.Equal(At(from), preflight.After);
        feed.Accept(preflight);
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
    }

    [Fact]
    public void ALateStartFoldedIntoTheNetsGapIsAskedForAgainAfterTheResetIsReportedDone()
    {
        long from = NetTakesInTheLateStart();
        var preflight = Last();
        Assert.Equal(At(from), preflight.After);
        feed.Accept(preflight);
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        int asked = Snapshots();
        feed.ResetDone();
        var again = Last();
        Assert.True(Snapshots() == asked + 1, "asked for again once the reset is done");
        Assert.NotEqual(preflight.RequestId, again.RequestId);
        Assert.Equal(At(from), again.After);
        Assert.True(Down(), "down until the recovery after the reset completes");
        feed.Complete(again, 1);
        Assert.False(Down());
    }

    /// <summary>A reset not made gives the genuine late start it took in back to the lane, which asks for it once on time.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AResetNotMadeGivesBackTheGenuineLateStartItTookIn(bool byALostChannel)
    {
        long from = NetTakesInTheLateStart();
        var preflight = Last();
        if (byALostChannel)
        {
            feed.Open(2, MessageInterest.AllMessages);
            feed.Machine.ChannelLost(2);
        }

        int before = Snapshots();
        feed.Refuse(preflight);
        Assert.Empty(feed.Resets);
        bool kept = (feed.Machine.GenuinelyLate(1, Harness.Pre) && LateFrom(1) <= from)
                    || (feed.Machine.DelayGap(1, Harness.Pre) && feed.Machine.GapFrom(1, Harness.Pre) <= from);
        Assert.True(kept, "the genuine late start is the lane's again");
        Assert.True(Down());
        if (byALostChannel)
        {
            feed.Machine.ChannelReopened(2);
        }

        for (int second = 0; second < 120; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            AlivesOnTheTenth();
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.LiveMessage(1, Harness.Live, TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
        }

        Assert.Contains(
            feed.Snapshots(Harness.Pre).Skip(before),
            call => call.After != null
                    && call.After.Value <= At(from));
    }

    /// <summary>
    /// As above, with a start to ask from once more beside the late start: the queue was lost, and the recovery from
    /// there completed while the session was late. The net's gap takes it in and gives it back.
    /// </summary>
    [Fact]
    public void AResetNotMadeGivesBackTheStartToRepeatItTookIn()
    {
        var eager = new Harness(EagerNet());
        eager.Open(1, MessageInterest.AllMessages);
        eager.Start();
        eager.BothUp(1);
        LateLane(eager);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Complete(Last(), 1);
        // inside the interval the late start waits: the queue is lost, and the session late as its recovery completes
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long lostAt = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(At(lostAt), Last().After);
        feed.RunWithAlives(TimeSpan.FromSeconds(2));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        feed.Complete(Last(), 1);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));

        int before = feed.Calls.Count;
        for (int second = 1; second <= 300 && feed.Calls.Count == before; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            AlivesOnTheTenth();
            feed.LiveMessage(1, Harness.Live, TimeSpan.FromMinutes(3));
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
        }

        Assert.True(feed.Calls.Count == before + 2, "the net asked");
        Assert.False(KeepsLateStart(1), "the late start went into the net's gap");
        Assert.True(feed.Machine.DelayGap(1, Harness.Pre));
        Assert.Equal(At(lostAt), Last().After);

        var preflight = Last();
        feed.Refuse(preflight);
        Assert.Empty(feed.Resets);
        Assert.Equal<long?>(lostAt, feed.Machine.LateRepeat(1, Harness.Pre));
    }

    /// <summary>A reset not made while the lane is late again: the start goes back into the late start, nothing is asked.</summary>
    [Fact]
    public void AResetNotMadeWhileTheLaneIsLateAgainAsksNothing()
    {
        long from = NetTakesInTheLateStart();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Refuse(Last());
        int before = Snapshots();
        // past the backoff, an alive may ask before the next tick
        feed.Clock.Advance(TimeSpan.FromSeconds(6));
        feed.Alive(Harness.Pre);
        Assert.True(Snapshots() == before, "nothing asked into the backlog");
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
        Assert.True(LateFrom(1) <= from);
    }

    /// <summary>
    /// A reset not made for a refused start of the net's recovery, the lane late again: the genuine late start goes back
    /// into the lane and holds the missing work, so the first rejection is not forgotten with the reset. The lane's
    /// recovery once it is on time is the second request, and when the API rejects that too, the third is a full
    /// snapshot: a count cleared with the reset would ask from a start once more.
    /// </summary>
    [Fact]
    public void ARejectedStartOfTheNetsRecoveryKeepsItsStepWhenTheResetIsNotMadeAndTheLateStartGoesBack()
    {
        long from = NetTakesInTheLateStart();
        var preflight = Last();
        Assert.True(preflight.After!.Value <= At(from));
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Refuse(preflight, 404);
        Assert.Empty(feed.Resets);
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre), "the late start is the lane's again");
        // on time again: the lane asks for what it may have missed, from a start
        var second = OnTimeUntilAsked(preflight);
        Assert.NotNull(second.After);
        feed.Refuse(second, 404);
        var third = OnTimeUntilAsked(second);
        Assert.Null(third.After);
    }

    /// <summary>The lane takes messages on time and the producer sends alives, until a recovery after <paramref name="previous"/> is asked.</summary>
    private IOutbox.Call.Snapshot OnTimeUntilAsked(IOutbox.Call.Snapshot previous)
    {
        for (int second = 0; second < 300 && Last().RequestId == previous.RequestId; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            AlivesOnTheTenth();
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.LiveMessage(1, Harness.Live, TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
        }

        Assert.NotEqual(previous.RequestId, Last().RequestId);
        return Last();
    }

    /// <summary>
    /// The net's recovery that took in a genuine late start, whose snapshot complete the session takes before the reset
    /// is made: it cancels the reset, the recovery completes, and it covered the start. Nothing more is asked for it.
    /// </summary>
    [Fact]
    public void TheNetsRecoveryCompletedAfterItsSnapshotCompleteCancelledTheResetCoversTheLateStart()
    {
        long from = NetTakesInTheLateStart();
        var preflight = Last();
        Assert.True(preflight.After!.Value <= At(from));
        feed.Accept(preflight);
        feed.Machine.SnapshotComplete(1, Harness.Pre, preflight.RequestId);
        Assert.Empty(feed.Resets);
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.False(KeepsLateStart(1));
        Assert.Equal(-1, feed.Machine.GapFrom(1, Harness.Pre));
        for (int second = 0; second < 120; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            AlivesOnTheTenth();
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.LiveMessage(1, Harness.Live, TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
        }

        Assert.Equal(preflight.RequestId, Last().RequestId);
    }

    /// <summary>
    /// While the net's recovery that covers the late start it took in is in flight - a snapshot complete of it cancelled
    /// the reset - the late start stays that recovery's gap, which its completion closes.
    /// </summary>
    [Fact]
    public void ASnapshotCompleteCancellingTheResetLeavesTheLateStartWithTheRecoveryThatCoversIt()
    {
        feed = new Harness(EagerNet());
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        // the delay recovery of the late lane completes for both sessions
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Complete(Last(), 1, 2);
        // late again, and on time again inside the interval: the start is kept, genuine
        feed.RunWithAlives(TimeSpan.FromSeconds(25));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        long from = LateFrom(1);
        int before = feed.Calls.Count;
        for (int second = 1; second <= 300 && feed.Calls.Count == before; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            AlivesOnTheTenth();
            feed.LiveMessage(1, Harness.Live, TimeSpan.FromMinutes(3));
            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
        }

        Assert.True(feed.Calls.Count == before + 2, "the net asked");
        Assert.False(KeepsLateStart(1), "the late start went into the net's gap");
        Assert.True(feed.Machine.DelayGap(1, Harness.Pre));
        var preflight = Last();
        feed.Accept(preflight);
        // session 1's snapshot complete cancels the reset; session 2 still awaits the recovery
        feed.Machine.SnapshotComplete(1, Harness.Pre, preflight.RequestId);
        Assert.Empty(feed.Resets);
        Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        Assert.Equal(from, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.True(Down());
        feed.Machine.SnapshotComplete(2, Harness.Pre, preflight.RequestId);
        Assert.Equal(-1, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.False(Down());
    }

    /// <summary>The feed closing opens no gap: the start is kept, as the resume point shows.</summary>
    [Fact]
    public void AClosingFeedOpensNoGapAndKeepsTheStart()
    {
        long from = LateLane();
        feed.Machine.Closing();
        int before = feed.Calls.Count;
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(-1, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.Equal(before, feed.Calls.Count);
        Assert.Equal(from, LateFrom(1));
    }

    /// <summary>
    /// A lane that has turned quiet since the last look at the clock keeps where it was late from once the feed
    /// begins to close, as that look would have kept it. While the feed runs, only the tick looks.
    /// </summary>
    [Fact]
    public void ALaneQuietAsTheFeedBeginsToCloseKeepsWhereItWasLateFrom()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        WaitUnticked(LateBy);
        feed.Machine.QuietLanesAtClose();
        // while the feed runs
        Assert.False(KeepsLateStart(1));

        feed.Machine.Closing();
        // where it held from at its last take
        Assert.Equal(feed.Machine.Checkpoint(1, Harness.Pre), LateFrom(1));
    }

    /// <summary>
    /// A sample read at the close, not handled: a late live delivery of the session's current queue keeps where its
    /// lane was late from; a replayed message, a message with no time and one of a queue that is gone keep nothing.
    /// </summary>
    [Fact]
    public void ASampleReadAtTheCloseKeepsALateStartOnlyForALateLiveDeliveryOfTheCurrentQueue()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Machine.Closing();
        Stamp taken = feed.FeedClock.Stamp();
        long old = feed.Now() - (long)LateBy.TotalMilliseconds;

        feed.Machine.SampleAtClose(1, Harness.Pre, old, taken, RecoveryMachine.NewestQueue, 7);
        // a replayed message
        Assert.False(KeepsLateStart(1));
        feed.Machine.SampleAtClose(1, Harness.Pre, 0, taken, RecoveryMachine.NewestQueue, 0);
        // a message with no time
        Assert.False(KeepsLateStart(1));
        feed.Machine.ChannelLost(1, 3);
        feed.Machine.SampleAtClose(1, Harness.Pre, old, taken, 3, 0);
        // a message of the queue lost
        Assert.False(KeepsLateStart(1));
        feed.Machine.SampleAtClose(1, Harness.Pre, old, taken, 4, 0);
        // a late live message of the queue after it
        Assert.True(KeepsLateStart(1));
    }

    /// <summary>
    /// A sample read at the close with the producer's clock offset lapsed has no age, and an alive still queued, handled
    /// after it, would give it one: its lane keeps where it was late from all the same.
    /// </summary>
    [Fact]
    public void ASampleReadAtTheCloseWithTheOffsetLapsedKeepsItsStart()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Machine.Closing();
        // no alive: the offset has lapsed
        feed.Clock.Advance(TimeSpan.FromSeconds(25));
        Stamp taken = feed.FeedClock.Stamp();

        feed.Machine.SampleAtClose(
            1, Harness.Pre, feed.Now() - (long)LateBy.TotalMilliseconds, taken, RecoveryMachine.NewestQueue, 0);

        // where the lane held from
        Assert.Equal(feed.Machine.Checkpoint(1, Harness.Pre), LateFrom(1));
    }

    /// <summary>
    /// An alive left unhandled at the close takes the point back to where a lane it would make quiet was late from:
    /// the checkpoint the lane had at its last take. An alive too old to make a lane quiet takes nothing back.
    /// </summary>
    [Fact]
    public void AnAliveLeftAtTheCloseTakesThePointBackToWhereALaneItMakesQuietWasLateFrom()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        // no tick, no alive
        feed.Clock.Advance(LateBy);
        var backTo = new Dictionary<long, long>();

        feed.Machine.QuietStartsWithAlive(
            Harness.Pre, Mono() - (long)MaxInactivity.TotalMilliseconds - 1, backTo);
        // an alive too old
        Assert.Empty(backTo);
        feed.Machine.QuietStartsWithAlive(Harness.Pre, Mono(), backTo);
        Assert.Single(backTo);
        Assert.Equal(feed.Machine.Checkpoint(1, Harness.Pre), backTo[Harness.Pre]);
    }

    /// <summary>
    /// A lane's silence counts from the producer's enable when that is later than its last take: it is not quiet, nor
    /// late, for what its session dropped while the client had the producer disabled, neither at the tick nor as the
    /// feed begins to close.
    /// </summary>
    [Fact]
    public void ALaneIsQuietOnlyOnceTheLimitHasPassedSinceTheEnable()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Producers.SetProducerState(Harness.Pre, false);
        QuietFor(LateBy);
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Alive(Harness.Pre);
        feed.Complete(Last(), 1);
        QuietFor(TimeSpan.FromSeconds(10));
        // silent for ten seconds since the enable
        Assert.False(feed.Machine.Delayed(Harness.Pre));
        Assert.False(KeepsLateStart(1));
        feed.Machine.Closing();
        // as the feed begins to close
        Assert.False(KeepsLateStart(1));
    }

    /// <summary>
    /// An alive left unhandled at the close takes nothing back for a lane silent for less than the limit since the
    /// producer's enable, however long since its last take; once the limit has passed since the enable, it does.
    /// </summary>
    [Fact]
    public void AnAliveLeftAtTheCloseCountsALanesSilenceFromTheEnable()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Clock.Advance(LateBy);
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        var backTo = new Dictionary<long, long>();

        feed.Machine.QuietStartsWithAlive(Harness.Pre, Mono(), backTo);
        // silent for a second since the enable
        Assert.Empty(backTo);
        feed.Clock.Advance(MaxInactivity);
        feed.Machine.QuietStartsWithAlive(Harness.Pre, Mono(), backTo);
        Assert.Equal(new[] { Harness.Pre }, backTo.Keys);
    }

    /// <summary>The facts around the close of a feed with a late sample in a session's queue.</summary>
    private enum CloseFact
    {
        Closing,
        SampleAtClose,
        Alive,
        CloseSession1,
        CloseSession2,
        Publish,
        Tick
    }

    private static void Permutations(List<CloseFact> rest, List<CloseFact> chosen, List<List<CloseFact>> output)
    {
        if (rest.Count == 0)
        {
            output.Add(new List<CloseFact>(chosen));
            return;
        }

        foreach (CloseFact fact in rest)
        {
            var others = new List<CloseFact>(rest);
            others.Remove(fact);
            chosen.Add(fact);
            Permutations(others, chosen, output);
            chosen.RemoveAt(chosen.Count - 1);
        }
    }

    /// <summary>
    /// Two sessions on prematch. Session 1 took a message a minute ago, session 2 one ten seconds ago; session 1 then
    /// holds a message thirty seconds old in its queue, not handled yet (late: its checkpoint stays where it was). The
    /// facts around the close - the feed closing, the actor reading the held sample, a fresh alive, the two sessions'
    /// closures, a publication, a tick - come in every order the actor can have them in: the closing before the
    /// closures, and a session's sample read before its closure. The resume point published at the end is no later than
    /// session 1's checkpoint before the late message, whether the producer was silent for none, thirty or three
    /// hundred seconds.
    /// </summary>
    [Fact]
    public void TheResumePointAtTheCloseIsNeverLaterThanTheCheckpointBeforeALateSampleInEveryOrder()
    {
        var orders = new List<List<CloseFact>>();
        Permutations(Enum.GetValues<CloseFact>().ToList(), new List<CloseFact>(), orders);
        var failures = new List<string>();
        int played = 0;
        foreach (int silentSeconds in new[] { 0, 30, 300 })
        {
            foreach (var order in orders)
            {
                int closing = order.IndexOf(CloseFact.Closing);
                // a sample read only after the closure it belongs to is no fact of the actor, and a closure comes
                // once the feed is closing
                if (order.IndexOf(CloseFact.SampleAtClose) > order.IndexOf(CloseFact.CloseSession1)
                    || closing > order.IndexOf(CloseFact.CloseSession1)
                    || closing > order.IndexOf(CloseFact.CloseSession2))
                {
                    continue;
                }

                played++;
                string? why = ResumePointAfterTheClose(order, silentSeconds);
                if (why != null)
                {
                    failures.Add("silent for " + silentSeconds + " s [" + string.Join(", ", order) + "]: " + why);
                }
            }
        }

        // orders played
        Assert.True(played > 0);
        // orders that publish a point past the checkpoint
        Assert.Empty(failures);
    }

    /// <summary>Plays the facts of <paramref name="order"/> at the close; the reason the published point is too late, or null.</summary>
    private static string? ResumePointAfterTheClose(List<CloseFact> order, int silentSeconds)
    {
        var closing = new Harness(Harness.Settings(), false, 60);
        closing.Open(1, MessageInterest.AllMessages);
        closing.Open(2, MessageInterest.AllMessages);
        closing.Start();
        closing.BothUp(1, 2);
        closing.Advance(TimeSpan.FromSeconds(10));
        closing.Alive(Harness.Pre);
        closing.Alive(Harness.Live);
        closing.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long checkpoint = closing.Machine.Checkpoint(1, Harness.Pre);
        if (silentSeconds > 0)
        {
            // no alive for a while: the clock offset may be stale
            closing.Advance(TimeSpan.FromSeconds(silentSeconds));
        }
        else
        {
            for (int i = 0; i < 3; i++)
            {
                closing.Advance(TimeSpan.FromSeconds(10));
                closing.Alive(Harness.Pre);
                closing.Alive(Harness.Live);
                closing.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
            }
        }

        long taken = closing.Now();
        var stamp = closing.FeedClock.Stamp();
        foreach (CloseFact fact in order)
        {
            switch (fact)
            {
                case CloseFact.Closing:
                    closing.Machine.Closing();
                    break;
                case CloseFact.SampleAtClose:
                    closing.Machine.SampleAtClose(
                        1, Harness.Pre, taken - 30_000, stamp, RecoveryMachine.NewestQueue, 0);
                    // the late sample is of the current queue and sets the late start before the session leaves
                    if (closing.Machine.LateFrom(1, Harness.Pre) != checkpoint)
                    {
                        return "the late sample set no late start at the checkpoint before it";
                    }

                    break;
                case CloseFact.Alive:
                    closing.Alive(Harness.Pre);
                    break;
                case CloseFact.CloseSession1:
                    closing.Close(1);
                    break;
                case CloseFact.CloseSession2:
                    closing.Close(2);
                    break;
                case CloseFact.Publish:
                    closing.Machine.PublishResumePoints();
                    break;
                case CloseFact.Tick:
                    closing.Machine.Tick();
                    break;
            }

            // the actor publishes after every fact
            closing.Machine.PublishResumePoints();
        }

        var point = closing.TimestampForRecovery(Harness.Pre);
        if (point != null && point.Value.ToUnixTimeMilliseconds() > checkpoint)
        {
            return "published " + (point.Value.ToUnixTimeMilliseconds() - checkpoint)
                   + " ms after the checkpoint before the late message";
        }

        return null;
    }
}
