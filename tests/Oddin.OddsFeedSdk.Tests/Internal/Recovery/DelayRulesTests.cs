using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The rules of the processing delay and of the starts to repeat that no other test of the delay gap notices.
/// </summary>
public class DelayRulesTests
{
    private static readonly TimeSpan LateBy = TimeSpan.FromSeconds(25);

    private Harness feed = new();

    // ---- helpers

    /// <summary>One session receiving both producers, both up, and the session's lane of producer 1 found late.</summary>
    private long LateLane() => LateLane(Harness.UpWith(MessageInterest.AllMessages));

    private long LateLane(Harness up)
    {
        feed = up;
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

    /// <summary>Session 1 takes the replay of <paramref name="requestId"/> of <paramref name="producer"/> for <paramref name="d"/>, a second each.</summary>
    private void TakeReplay(long producer, long requestId, TimeSpan d)
    {
        for (long second = 0; second < d.TotalSeconds; second++)
        {
            Replayed(1, producer, requestId, TimeSpan.FromSeconds(1));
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

    private long Mono() => feed.FeedClock.MonoMillis();

    private int Snapshots() => feed.Snapshots(Harness.Pre).Count;

    private IOutbox.Call.Snapshot Last() => feed.LastSnapshot(Harness.Pre);

    private bool Down() => feed.Producers.IsProducerDown(Harness.Pre);

    private List<ProducerStatusChange> Public(long producer)
        => feed.PublicStatuses.Where(change => change.ProducerId == producer).ToList();

    private static DateTimeOffset At(long millis) => DateTimeOffset.FromUnixTimeMilliseconds(millis);

    // ---- the rules

    /// <summary>
    /// A delay gap waiting behind a recovery in flight goes back into the late start when the lane is late again,
    /// though replay traffic explains the renewed lateness: the start stays genuine, and the one recovery goes out
    /// from the original start once the lane is on time and the interval is over.
    /// </summary>
    [Fact]
    public void ADelayGapTakenBackStaysGenuine()
    {
        long from = LateLane();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Refuse(Last());
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));

        // the replay of the other producer explains the renewed lateness
        feed.Unsubscribed(Harness.Live);
        var replay = feed.LastSnapshot(Harness.Live);
        feed.Accept(replay);
        TakeReplay(Harness.Live, replay.RequestId, LateBy);
        feed.LiveMessage(1, Harness.Pre, LateBy);

        Assert.Equal(-1, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre), "the gap taken back stays genuine");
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

        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(KeepsLateStart(1));
        Assert.False(feed.Machine.Delayed(Harness.Pre));
        Assert.False(Down());
    }

    /// <summary>An on-time sample with the offset lapsed before the tick is no evidence either.</summary>
    [Fact]
    public void AnOnTimeSampleWithTheOffsetLapsedBeforeTheTickIsNoEvidence()
    {
        long from = LateLane();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Clock.Advance(TimeSpan.FromSeconds(25));
        int before = Snapshots();
        feed.Machine.Tick();
        Assert.Equal(-1, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.Equal(from, LateFrom(1));
        Assert.Equal(before, Snapshots());
    }

    /// <summary>A stamp taken before the producer was disabled and enabled again, with ticks between, sets no age.</summary>
    [Fact]
    public void AStampTakenBeforeADisableAndAnEnableSetsNoAge()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        Stamp taken = feed.FeedClock.Stamp();
        long generated = feed.Now() - (long)LateBy.TotalMilliseconds;
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Pre, true);
        TakenAt(taken, generated);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(feed.Machine.Delayed(Harness.Pre));
    }

    /// <summary>
    /// A start that is not genuine is dropped when a recovery goes out for another reason with the lane on time, and
    /// that recovery does not count toward the interval of the delay recoveries.
    /// </summary>
    [Fact]
    public void AStartThatIsNotGenuineIsDroppedWhenARecoveryGoesOutForAnotherReason()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Live);
        var replay = feed.LastSnapshot(Harness.Live);
        feed.Accept(replay);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Clock.Advance(LateBy - TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        for (int second = 0; second < 10; second++)
        {
            Replayed(1, Harness.Live, replay.RequestId, TimeSpan.FromSeconds(1));
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        long from = LateFrom(1);
        Assert.False(feed.Machine.GenuinelyLate(1, Harness.Pre));

        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Unsubscribed(Harness.Pre);
        Assert.False(KeepsLateStart(1));
        Assert.False(feed.Machine.DelayGap(1, Harness.Pre));
        Assert.True(Last().After > At(from));
        Assert.Equal(0, feed.Machine.DelayNotBefore(Harness.Pre));
    }

    /// <summary>
    /// A lane that stays late until its checkpoint has moved past its late start, then a disable and an enable: the
    /// published resume point while disabled and the enable recovery's start are not later than the late start.
    /// </summary>
    [Fact]
    public void ADisabledLaneKeepsTheLateStartInTheDisabledStartAndTheEnableRecovery()
    {
        long from = LateLane();
        LateFor(TimeSpan.FromSeconds(30));
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > from, "the checkpoint moved past the late start");
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        var published = feed.TimestampForRecovery(Harness.Pre);
        Assert.NotNull(published);
        Assert.True(published.Value <= At(from), "the published point while disabled is not later than the late start");
        feed.Producers.SetProducerState(Harness.Pre, true);
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.NotNull(recovery.After);
        Assert.True(recovery.After!.Value <= At(from), "the enable recovery asks from no later than the late start");
    }

    /// <summary>
    /// A delay recovery is in flight, the checkpoint moves on, the lane is late again and the request fails: while
    /// late nothing goes out, the original start and the published point stay, and once on time and the interval over
    /// exactly one request goes out from the original start.
    /// </summary>
    [Fact]
    public void AFailedDelayRecoveryIsTakenBackIntoTheLateStartAndAskedOnceAfterTheInterval()
    {
        long from = LateLane();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = Last();
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        Assert.Equal(recovery.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));

        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > from, "the checkpoint moved on");

        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre), "the gap stays covered");

        feed.Refuse(recovery);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(-1, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.Equal(from, LateFrom(1));
        Assert.True(feed.Machine.GenuinelyLate(1, Harness.Pre));
        Assert.Equal(At(from), feed.TimestampForRecovery(Harness.Pre));

        int before = Snapshots();
        LateFor(TimeSpan.FromSeconds(30));
        Assert.Equal(before, Snapshots());
        Assert.True(Down());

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

    /// <summary>
    /// A delivery 25 s old is excused only for the replay time in its wait: 5 s of replay leaves it not genuine, 1 ms
    /// less makes it genuine; after catching up no request goes out in the first case, one in the second.
    /// </summary>
    [Fact]
    public void ALateDeliveryIsExcusedOnlyForTheReplayTimeInItsWait()
    {
        LateAfterReplay(5_000, genuine: false);
        LateAfterReplay(4_999, genuine: true);
    }

    private void LateAfterReplay(long replayMillis, bool genuine)
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long remaining = replayMillis;
        for (int i = 0; i < 5; i++)
        {
            long spent = Math.Min(1_000, remaining);
            remaining -= spent;
            Replayed(1, Harness.Live, 9999, TimeSpan.FromMilliseconds(spent));
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        feed.Clock.Advance(TimeSpan.FromSeconds(20));
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        Assert.True(KeepsLateStart(1));
        Assert.Equal(genuine, feed.Machine.GenuinelyLate(1, Harness.Pre));

        int before = Snapshots();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(genuine ? before + 1 : before, Snapshots());
    }

    /// <summary>
    /// A lane whose queue was lost and reopened has a gap that another cause opened; a late delivery and then an
    /// on-time one do not make it a gap of lateness alone.
    /// </summary>
    [Fact]
    public void ALostQueueGapStaysNotOnlyLateWhenTheLaneIsLateAgain()
    {
        feed = new Harness();
        feed.Open(new SessionInfo(1, MessageInterest.AllMessages, false));
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        Assert.NotEqual(-1, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.False(feed.Machine.DelayGapOnly(1, Harness.Pre));
        Assert.Equal(recovery, feed.LastSnapshot(Harness.Pre));

        feed.LiveMessage(1, Harness.Pre, LateBy);
        Assert.True(KeepsLateStart(1));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(KeepsLateStart(1), "the late start went into the gap");
        Assert.NotEqual(-1, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.False(feed.Machine.DelayGapOnly(1, Harness.Pre));
    }

    /// <summary>
    /// A lane late and holding a start to repeat while a full snapshot, asked for its own gap with a repeat, completes:
    /// the start to repeat stays.
    /// </summary>
    [Fact]
    public void AFullSnapshotAskedForTheLanesGapLeavesTheLanesStartToRepeat()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        long x = first.After!.Value.ToUnixTimeMilliseconds();
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        Assert.Equal<long?>(x, feed.Machine.LateRepeat(1, Harness.Pre));
        feed.Refuse(first, 404);

        // on time again: the late start goes into a gap of lateness alone, with its repeat
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Machine.Tick();
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));
        Assert.Equal(x, feed.Machine.GapRepeat(1, Harness.Pre));

        // the backoff passes: the next request asks from the gap with its repeat
        for (int step = 0; step < 4; step++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (Tenth())
            {
                feed.Alive(Harness.Pre);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
        }

        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.NotNull(second.After);
        long y = second.After!.Value.ToUnixTimeMilliseconds();

        // late again while the request is in flight
        feed.LiveMessage(1, Harness.Pre, LateBy);
        Assert.Equal<long?>(y, feed.Machine.LateRepeat(1, Harness.Pre));
        feed.Refuse(second, 404);

        // the backoff passes without a tick: an alive asks for a full snapshot, for the lane's gap with its repeat
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        var full = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(second.RequestId, full.RequestId);
        Assert.Null(full.After);
        feed.Complete(full, 1);
        Assert.Equal<long?>(y, feed.Machine.LateRepeat(1, Harness.Pre));
    }

    /// <summary>
    /// A recovery completes that one session did not see complete while that session holds a start to repeat before
    /// the window's start: the session keeps it.
    /// </summary>
    [Fact]
    public void ARecoveryASessionDidNotSeeCompleteLeavesItsStartToRepeat()
    {
        feed = new Harness(Harness.Settings(), false, 1);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var own = feed.LastSnapshot(Harness.Pre);
        long x = own.After!.Value.ToUnixTimeMilliseconds();
        feed.LiveMessage(2, Harness.Pre, LateBy);
        feed.Complete(own, 1);
        Assert.Equal<long?>(x, feed.Machine.LateRepeat(2, Harness.Pre));

        // the producer goes silent, its gap from x opens, and x leaves the one-minute window
        feed.Advance(TimeSpan.FromSeconds(25));
        feed.Advance(TimeSpan.FromSeconds(55));
        Assert.True(feed.Now() - (long)TimeSpan.FromMinutes(1).TotalMilliseconds > x, "x left the window");
        feed.Alive(Harness.Pre);
        var clamped = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(own.RequestId, clamped.RequestId);
        Assert.True(clamped.After > At(x), "from the window's edge");
        feed.Complete(clamped, 1);
        Assert.Equal<long?>(x, feed.Machine.LateRepeat(2, Harness.Pre));
    }

    // ---- the delayed flag told between ticks

    /// <summary>
    /// Two sessions take a late message with no tick between, then one catches up: the tick takes the producer down
    /// for the delay and tells that a session is late now, in one public and one cause-level event.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void OneSessionCatchesUpWhileTheOtherIsLateTellsDelayed(int caughtUp)
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.LiveMessage(2, Harness.Pre, LateBy);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(caughtUp, Harness.Pre, TimeSpan.FromSeconds(1));
        int publicBefore = Public(Harness.Pre).Count;
        int causesBefore = feed.StatusesOf(Harness.Pre).Count;
        feed.Machine.Tick();
        Assert.Equal(publicBefore + 1, Public(Harness.Pre).Count);
        Assert.Equal(causesBefore + 1, feed.StatusesOf(Harness.Pre).Count);
        var told = Public(Harness.Pre)[^1];
        Assert.True(told.Down);
        Assert.True(told.Delayed);
        Assert.Equal(StatusCause.ProcessingDelay, told.Cause);
        var cause = feed.LastStatus(Harness.Pre)!;
        Assert.True(cause.Down);
        Assert.True(cause.Delayed);
        Assert.Equal(StatusCause.ProcessingDelay, cause.Cause);
        Assert.True(feed.Producers.GetProducerStatus(Harness.Pre)!.Delayed);
    }

    /// <summary>
    /// One session takes a late message and catches up between ticks while the other is not late at all: the
    /// producer goes down for the delay, told once and not delayed.
    /// </summary>
    [Fact]
    public void ACaughtUpSessionAloneTellsNotDelayed()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        int publicBefore = Public(Harness.Pre).Count;
        int causesBefore = feed.StatusesOf(Harness.Pre).Count;
        feed.Machine.Tick();
        Assert.Equal(publicBefore + 1, Public(Harness.Pre).Count);
        Assert.Equal(causesBefore + 1, feed.StatusesOf(Harness.Pre).Count);
        var told = Public(Harness.Pre)[^1];
        Assert.True(told.Down);
        Assert.False(told.Delayed);
        Assert.Equal(StatusCause.ProcessingDelay, told.Cause);
        var cause = feed.LastStatus(Harness.Pre)!;
        Assert.True(cause.Down);
        Assert.False(cause.Delayed);
        Assert.Equal(StatusCause.ProcessingDelay, cause.Cause);
        Assert.False(feed.Producers.GetProducerStatus(Harness.Pre)!.Delayed);
    }

    /// <summary>
    /// A recovery completes between two ticks after the session's first late message: the public status says
    /// delayed, and the next tick tells nothing more.
    /// </summary>
    [Fact]
    public void ACompletionAfterAFirstLateMessageTellsDelayed()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Unsubscribed(Harness.Pre);
        var recovery = Last();
        feed.Accept(recovery);
        int publicBefore = Public(Harness.Pre).Count;
        int causesBefore = feed.StatusesOf(Harness.Pre).Count;
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        Assert.Equal(publicBefore + 1, Public(Harness.Pre).Count);
        Assert.Equal(causesBefore + 1, feed.StatusesOf(Harness.Pre).Count);
        var told = Public(Harness.Pre)[^1];
        Assert.True(told.Down);
        Assert.True(told.Delayed);
        Assert.Equal(StatusCause.ProcessingDelay, told.Cause);
        Assert.True(feed.LastStatus(Harness.Pre)!.Delayed);
        Assert.True(feed.Producers.GetProducerStatus(Harness.Pre)!.Delayed);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(publicBefore + 1, Public(Harness.Pre).Count);
        Assert.Equal(causesBefore + 1, feed.StatusesOf(Harness.Pre).Count);
    }

    /// <summary>
    /// A recovery completes after the session's first late message and the session catches up, all before the next
    /// tick: the producer was told delayed, which was true then, so that tick tells at the cause level that it is not
    /// any more.
    /// </summary>
    [Fact]
    public void ACatchUpAfterTheCompletionIsToldAtTheCauseLevel()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Unsubscribed(Harness.Pre);
        var recovery = Last();
        feed.Accept(recovery);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        Assert.True(feed.LastStatus(Harness.Pre)!.Delayed);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        int publicBefore = Public(Harness.Pre).Count;
        int causesBefore = feed.StatusesOf(Harness.Pre).Count;
        feed.Machine.Tick();
        Assert.Equal(publicBefore, Public(Harness.Pre).Count);
        Assert.Equal(causesBefore + 1, feed.StatusesOf(Harness.Pre).Count);
        var cause = feed.LastStatus(Harness.Pre)!;
        Assert.True(cause.Down);
        Assert.False(cause.Delayed);
        Assert.Equal(StatusCause.ProcessingDelay, cause.Cause);
    }

    /// <summary>
    /// A tick sees the session late during a recovery, the session catches up and the recovery completes before the
    /// next tick: the public status is down for the delay and not delayed, and the next tick keeps it down and asks
    /// for a delay recovery.
    /// </summary>
    [Fact]
    public void ACompletionAfterTheSessionCatchesUpTellsNotDelayed()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var recovery = Last();
        feed.Accept(recovery);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Machine.Tick();
        Assert.True(feed.Machine.Delayed(Harness.Pre), "the tick saw the session late");
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        int publicBefore = Public(Harness.Pre).Count;
        int causesBefore = feed.StatusesOf(Harness.Pre).Count;
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        Assert.Equal(publicBefore + 1, Public(Harness.Pre).Count);
        Assert.Equal(causesBefore + 1, feed.StatusesOf(Harness.Pre).Count);
        var told = Public(Harness.Pre)[^1];
        Assert.True(told.Down);
        Assert.False(told.Delayed);
        Assert.Equal(StatusCause.ProcessingDelay, told.Cause);
        var cause = feed.LastStatus(Harness.Pre)!;
        Assert.True(cause.Down);
        Assert.False(cause.Delayed);
        Assert.Equal(StatusCause.ProcessingDelay, cause.Cause);
        Assert.False(feed.Producers.GetProducerStatus(Harness.Pre)!.Delayed);
        int snapshots = Snapshots();
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(Down(), "the next tick keeps it down");
        Assert.Equal(StatusCause.ProcessingDelay, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.Equal(snapshots + 1, Snapshots());
        Assert.Equal(publicBefore + 1, Public(Harness.Pre).Count);
        Assert.Equal(causesBefore + 1, feed.StatusesOf(Harness.Pre).Count);
    }
}
