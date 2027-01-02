using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public partial class SafetyNetTest
{
    [Fact]
    public void AProducerEnabledAgainAfterItsRecoveryOfTheResetsGapCompletedIsNotDownForTheResetAndALaterOrdinaryGapIsNoResets()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(55), () => false);
        feed.Producers.SetProducerState(Harness.Live, false);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.ResetDone();
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));

        int told = feed.StatusesOf(Harness.Live).Count;
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(
            feed.StatusesOf(Harness.Live).Skip(told).Select(change => change.Cause)
                .SequenceEqual(new List<StatusCause> { StatusCause.EnabledAgain }),
            "no gap of a reset is open any more: down for the enable only");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));

        feed.Machine.ChannelLost(1);
        Assert.Equal(StatusCause.ChannelLost, feed.LastStatus(Harness.Live)!.Cause);
    }

    [Fact]
    public void ALaggingSessionStopsLaggingWhenTheOffsetOfItsLastBehindLaneExpires()
    {
        Harness feed = LaggingWithBothLanesStale();
        // nothing more from either producer: both offsets are stale two alive intervals on
        for (int second = 1; second <= 25; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
        }

        Assert.False(feed.Machine.Lagging(1));
        Assert.Equal(new List<string> { "session 1 lagging", "session 1 caught up" }, feed.Events);
    }

    [Fact]
    public void ASnapshotCompleteThatCancelsTheResetDoesNotSwallowTheDisabledProducer()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Producers.SetProducerState(Harness.Pre, false);
        // the session sees live's snapshot complete before any tick has seen prematch disabled
        feed.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 1" }, feed.Events);
        Assert.Equal(new List<string> { "producer disabled" }, feed.FailureReasons);
        Assert.True(
            feed.FailureBackoffs.SequenceEqual(
                new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds }),
            "the net waits after it, as after a refusal");
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
    }

    [Fact]
    public void ASampleTakenBeforeTheProducerWasSeenDisabledDoesNotRestoreTheLanesStaleStateWhenItIsEnabledAgain()
    {
        Harness feed = LaggingWithBothLanesStale();
        Stamp early = feed.FeedClock.Stamp();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);
        // a message of live admitted while it was enabled, finished after: its sample comes late
        feed.Machine.Processed(1, Harness.Live, early.Wall - (long)Old.TotalMilliseconds, early, 0);
        feed.LiveMessage(1, Harness.Pre, Fresh);
        Assert.False(feed.Machine.Lagging(1), "live's lane is no longer behind");
    }

    [Fact]
    public void AnOlderOnTimeSampleDoesNotMoveTheJudgedTimeBackSoAStaleOneTakenBetweenStartsNoWindow()
    {
        Harness feed = UpWithNoDelayGap();
        int before = feed.Calls.Count;
        feed.Machine.Processed(1, Harness.Pre, feed.Now() - (long)Old.TotalMilliseconds, feed.FeedClock.Stamp(), 0);
        Quiet(feed, 10);
        Stamp t10 = feed.FeedClock.Stamp();
        Quiet(feed, 10);
        Stamp t20 = feed.FeedClock.Stamp();
        Quiet(feed, 10);
        feed.LiveMessage(1, Harness.Pre, Fresh);
        // the older on-time sample, then a stale one taken between the two, reach the machine late
        feed.Machine.Processed(1, Harness.Pre, t10.Wall - (long)Fresh.TotalMilliseconds, t10, 0);
        feed.Machine.Processed(1, Harness.Pre, t20.Wall - (long)Old.TotalMilliseconds, t20, 0);
        Quiet(feed, 50);
        feed.LiveMessage(1, Harness.Pre, Old);
        Assert.True(
            feed.Calls.Count == before,
            "sixty seconds after the stale sample taken between, but not stale since");
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(2), () => feed.Calls.Count > before) > 0,
            "a window that began with a current stale sample still triggers");
    }

    [Fact]
    public void AnOlderStaleSampleDoesNotReplaceTheAgeOfALaneANewerOnTimeOneJudged()
    {
        Harness feed = LaggingWithBothLanesStale();
        Stamp early = feed.FeedClock.Stamp();
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.LiveMessage(1, Harness.Pre, Fresh);
        feed.Machine.Processed(1, Harness.Pre, early.Wall - (long)Old.TotalMilliseconds, early, 0);
        feed.LiveMessage(1, Harness.Live, Fresh);
        Assert.False(feed.Machine.Lagging(1), "prematch's last age is the on-time one");
    }

    [Fact]
    public void AProducerDisabledBetweenTheLastAnswersCheckAndTheLastAcceptanceCancelsTheReset()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        // the client's thread disables prematch after the answer's own scan of the producers has looked
        int[] reads = { 0 };
        feed.Machine.EnabledView = id =>
        {
            if (id == Harness.Pre && ++reads[0] >= 2)
            {
                return false;
            }

            return feed.Producers.IsProducerEnabled(id);
        };
        feed.Accept(live);
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 1" }, feed.Events);
        Assert.Equal(new List<string> { "producer disabled" }, feed.FailureReasons);
        Assert.True(
            feed.FailureBackoffs.SequenceEqual(
                new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds }),
            "the net waits after it, as after a refusal");
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
    }

    [Fact]
    public void OnlyAnotherProducersOffsetExpiringBeforeTheLastAcceptanceCancelsTheReset()
    {
        var feed = new Harness(Harness.Settings(TimeSpan.FromSeconds(60)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Clock.Advance(TimeSpan.FromSeconds(15));
        feed.Alive(Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(15));
        feed.Accept(pre);
        feed.Accept(live);
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 2" }, feed.Events);
        Assert.Equal(new List<string> { "producer offset stale" }, feed.FailureReasons);
        Assert.True(
            feed.FailureBackoffs.SequenceEqual(
                new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds }),
            "the net waits after it, as after a refusal");
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
    }

    [Fact]
    public void ALaneWhoseOffsetIsStaleDoesNotKeepTheSessionLaggingWhenAnotherLaneIsOnTime()
    {
        Harness feed = LaggingWithBothLanesStale();
        _liveAlives = false;
        Quiet(feed, 25);
        Assert.True(feed.Machine.Lagging(1), "prematch is behind still");
        feed.LiveMessage(1, Harness.Pre, Fresh);
        Assert.False(feed.Machine.Lagging(1), "live's old age counts for nothing with its offset stale");
    }

    [Fact]
    public void ADisabledProducersLaneForgetsItsLastAgeSoItIsNotBehindWhenEnabledAgain()
    {
        Harness feed = LaggingWithBothLanesStale();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.LiveMessage(1, Harness.Pre, Fresh);
        Assert.False(feed.Machine.Lagging(1));
    }

    [Fact]
    public void AStaleWindowThatBeganBeforeTheProducersOffsetWentStaleDoesNotCountThatTime()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        // alives every two seconds, so that the offset is stale after a few seconds without one
        for (int second = 1; second <= 50; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            long now = feed.Now();
            if (second % 2 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.Machine.Processed(1, Harness.Pre, now - (long)Old.TotalMilliseconds, Stamp.Of(now), 0);
            feed.Machine.Tick();
        }

        Assert.True(feed.Calls.Count == before, "not yet");
        // no alive for fifteen seconds, and the session takes nothing of the producer meanwhile
        for (int second = 1; second <= 15; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
        }

        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.Tick();

        long healed = feed.Now();
        feed.Machine.Processed(1, Harness.Pre, healed - (long)Old.TotalMilliseconds, Stamp.Of(healed), 0);
        Assert.True(feed.Calls.Count == before, "a window of its own, not the one from before");
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before) > 55,
            "seconds to the net's request: a window from the first sample after the alive");
    }

    [Fact]
    public void ACheckpointInsideTheWindowButWithinTheMarginOfItsStartIsNotReset()
    {
        // a two minute window, a margin of a minute: the checkpoint, a minute back, is inside it and within it
        var feed = new Harness(Harness.Settings(), false, 2);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => false);
        Assert.True(feed.Calls.Count == before, "nothing asked for");
        Assert.Empty(feed.Resets);
        Assert.True(feed.Machine.Lagging(1));
    }

    [Fact]
    public void ACheckpointAMarginOfTenMinutesFromTheWindowsStartIsNotReset()
    {
        // an hour's window: the margin is ten minutes, not half the window; the net acts 61 s after the quiet time
        var feed = new Harness(Harness.Settings(), false, 60);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        // the checkpoint is 51 minutes back when the net acts: nine minutes from the window's start
        Quiet(feed, 51 * 60 - 61);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => false);
        Assert.True(feed.Calls.Count == before, "nothing asked for");
        Assert.True(feed.Machine.Lagging(1));
    }

    [Fact]
    public void ACheckpointJustOutsideTheMarginOfTenMinutesOfALongWindowIsResetThoughWithinHalfTheWindow()
    {
        // an hour's window, half of it thirty minutes: the checkpoint 49 minutes back is eleven minutes from the
        // window's start, outside the ten minutes' margin and inside half the window
        var feed = new Harness(Harness.Settings(), false, 60);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Quiet(feed, 49 * 60 - 61);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
    }

    [Fact]
    public void TheMarginIsAtMostHalfTheWindow()
    {
        // a six minute window: the margin is three minutes, not ten, and the edge's minute comes on top; the checkpoint
        // is a minute back
        var feed = new Harness(Harness.Settings(), false, 6);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
    }

    [Fact]
    public void TheNetResetsASessionThreeTimesPerCooldownWithBackoffThenTheSessionLags()
    {
        Harness feed = UpWithNoDelayGap();
        long start = feed.Now();
        List<long> resetAt = ResetUntilTheSessionLags(feed, start);
        Assert.True(
            resetAt.SequenceEqual(new List<long> { 61, 122, 242 }),
            "seconds of the resets: the window, then 1 and 2 minutes apart");
        Assert.True(feed.Machine.Lagging(1));
        Assert.Equal("session 1 lagging", feed.Events[^1]);
        Assert.True(
            feed.Statuses.Count(change => change.Cause == StatusCause.SafetyNetReset) == 6,
            "producers the net took down, once per reset each");

        // caught up
        Stale(feed, 1, Fresh, TimeSpan.FromSeconds(1), () => false);
        Assert.False(feed.Machine.Lagging(1));
        Assert.Equal("session 1 caught up", feed.Events[^1]);

        // the first reset ages out of the cool-down: the net may reset again
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(10), () => feed.Calls.Count > before);
        Assert.True((feed.Now() - start) / 1_000 == 661, "seconds to the next try");
    }

    [Fact]
    public void ALaggingSessionKeepsTheProducerDownForTheProcessingDelayUntilItIsOnTimeAgain()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        ResetUntilTheSessionLags(feed, feed.Now());
        Assert.True(feed.Machine.Lagging(1));

        // the net takes no producer down, the processing delay does: the session takes it three minutes late
        ProducerStatusChange late = feed.LastStatus(Harness.Pre)!;
        Assert.True(late.Down);
        Assert.Equal(StatusCause.ProcessingDelay, late.Cause);
        int changes = feed.StatusesOf(Harness.Pre).Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(2), () => false);
        Assert.True(feed.Machine.Lagging(1));
        Assert.True(feed.StatusesOf(Harness.Pre).Count == changes, "down all the while it lags");

        // on time again: the lag clears, and what the queue may have dropped while the session was late is asked for
        int asked = feed.Snapshots(Harness.Pre).Count;
        Stale(feed, 1, Fresh, TimeSpan.FromSeconds(1), () => false);
        Assert.False(feed.Machine.Lagging(1));
        Assert.True(feed.Snapshots(Harness.Pre).Count == asked + 1);
        Assert.True(
            feed.LastStatus(Harness.Pre)!.Cause == StatusCause.ProcessingDelay,
            "down for the delay until that recovery completes");
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        ProducerStatusChange back = feed.LastStatus(Harness.Pre)!;
        Assert.False(back.Down);
        Assert.Equal(StatusCause.RecoveryCompleted, back.Cause);
    }

    [Fact]
    public void ASnapshotCompleteBeforeTheApisAnswerCancelsTheReset()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Machine.SnapshotComplete(1, Harness.Pre, pre.RequestId);
        feed.Accept(pre);
        feed.Accept(live);
        Assert.True(feed.Resets.Count == 0, "a reset now would drop what the recovery sent");

        // the reset given up, the net may act again once the other recovery is done
        feed.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > after) == 61,
            "seconds to the net's next request: the window starts again when the recovery ends");
    }

    [Fact]
    public void ASnapshotCompleteBeforeTheApisAnswerLetsTheNetActAgainOnASessionOfOneProducer()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        feed.Machine.SnapshotComplete(1, Harness.Pre, pre.RequestId);
        feed.Accept(pre);
        Assert.Empty(feed.Resets);
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > after) == 61,
            "seconds to the net's next request: the window starts again when the recovery ends");
    }

    [Fact]
    public void AResetTheTransportCouldNotTakeAfterOneItMadeWaitsNoLongerThanTheOneItMade()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        feed.ResetDone();
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);

        int second = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > second) == 61);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        feed.ResetRefused();
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);

        int third = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > third) == 61,
            "seconds to the next try: the window, past the minute the reset made set, not two");
        Assert.Equal(1, feed.Counters.Resets());
    }

    [Fact]
    public void ARecoveryWhoseSessionTheTransportStillResetsDoesNotTimeOutAndIsAskedForAgainOnceItIsDone()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);

        // the new channel takes the transport longer than the deadline for a snapshot complete
        feed.RunWithAlives(TimeSpan.FromMinutes(6));
        Assert.Equal(0, feed.Counters.TimedOut());
        Assert.True(feed.Calls.Count == before + 2);
        feed.ResetDone();
        Assert.True(feed.Calls.Count == before + 4, "asked for again once it is done");
        Assert.Equal(0, feed.Counters.Failed());
    }

    [Fact]
    public void ALostConnectionWhileAResetWaitsMakesNone()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Machine.ConnectionDown();
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Empty(feed.Resets);
    }

    [Fact]
    public void ASessionTakenOutOfARecoveryItsResetWaitsForIsNotResetEvenWhenTheProducerIsEnabledAgain()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);

        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Machine.RecoveryDiscarded(1, Harness.Pre, pre.RequestId);
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Accept(pre);
        feed.Accept(live);

        Assert.True(feed.Resets.Count == 0, "what prematch sent did not reach the session");
        Assert.Equal(new List<string> { "session 1 not reset for producer 1" }, feed.Events);
        Assert.Equal(new List<string> { "producer disabled" }, feed.FailureReasons);
    }

    [Fact]
    public void ALowPrioritySessionsDiscardOfACompletedRecoveryWhileItsResetForAnotherProducerIsUnderWayAsksFromWhereItBegan()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        // session 2 takes alives sent after the first recoveries completed: it has taken what they sent
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        // the low priority session loses its channel: live's recovery starts at its checkpoint
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Complete(live, 1);
        // the session takes the recovery's messages, discarding them while live is disabled, and then what came
        // after them: its checkpoint passes the recovery's mark, so the reset holds nothing of it
        feed.RunWithAlives(TimeSpan.FromSeconds(25));
        feed.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        long began = live.After!.Value.ToUnixTimeMilliseconds();
        Assert.True(feed.Machine.Checkpoint(2, Harness.Live) > began);

        // the net resets the session for prematch, with live disabled
        int before = feed.Calls.Count;
        Stale(feed, 2, Old, TimeSpan.FromSeconds(55), () => false);
        feed.Producers.SetProducerState(Harness.Live, false);
        Stale(feed, 2, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        Assert.True(feed.Calls.Count == before + 1, "prematch's recovery alone");
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(new List<int> { 2 }, feed.Resets);

        // the dispatcher discards live's recovery while the transport replaces the queue
        feed.Machine.RecoveryDiscarded(2, Harness.Live, live.RequestId);
        feed.ResetDone();
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.NotEqual(live.RequestId, feed.LastSnapshot(Harness.Live).RequestId);
        Assert.True(
            feed.LastSnapshot(Harness.Live).After == live.After,
            "from where the discarded one began, not from the checkpoint the reset found");
    }

    // ---- a producer that is enabled again is brought up once nothing keeps it down

    // The recoveries here complete in the machine after the client disabled the producer, as they do when a session's
    // dispatcher took the snapshot complete while it was enabled and the actor handles the fact after the client
    // disabled it: the machine then has nothing to bring up, and no status change reaches the producer later. A
    // snapshot complete a session discarded for a disabled producer is no such completion: the session has a gap that
    // asks for the recovery again, which the machine's own tests show.

    [Fact]
    public void AProducerDisabledWhileItsRecoveryOfAResetCompletedIsBroughtUpOnceItIsEnabledAgain()
    {
        Harness feed = LiveDownForAResetWithNothingLeftToWaitFor();
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "disabled: nothing is reported for it");

        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Alive(Harness.Live);
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        int told = feed.StatusesOf(Harness.Live).Count;
        int toldPublic = feed.PublicStatuses.Count(change => change.ProducerId == Harness.Live);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "what it dropped while disabled is being recovered");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live), "nothing is missing and nothing is under way");
        ProducerStatusChange up = feed.LastStatus(Harness.Live)!;
        Assert.Equal(StatusCause.RecoveryCompleted, up.Cause);
        Assert.Equal(StatusCause.RecoveryCompleted.Reason(), up.Reason());
        for (int second = 0; second < 5; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.True(feed.StatusesOf(Harness.Live).Count == told + 1, "reported once");
        Assert.True(
            feed.PublicStatuses.Count(change => change.ProducerId == Harness.Live) == toldPublic + 1,
            "once to the 0.0.x callback too");
    }

    [Fact]
    public void AProducerDownForALostChannelThatIsDisabledWhileItsRecoveryCompletesIsBroughtUpOnceItIsEnabledAgain()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var live = feed.LastSnapshot(Harness.Live);
        Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Live));
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Complete(live, 1);
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "disabled: nothing brings it up");
        Assert.Equal(StatusCause.ChannelLost, feed.LastStatus(Harness.Live)!.Cause);

        feed.Producers.SetProducerState(Harness.Live, true);
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "until what it dropped is recovered");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.RecoveryCompleted, feed.LastStatus(Harness.Live)!.Cause);
        Assert.True(feed.Snapshots(Harness.Live).Count == 3, "one more, for what it dropped while disabled");
    }

    [Fact]
    public void AProducerDownForALostConnectionThatIsDisabledWhileItsRecoveryCompletesIsBroughtUpOnceItIsEnabledAgain()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var live = feed.LastSnapshot(Harness.Live);
        Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Live));
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Complete(live, 1);
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "disabled: nothing brings it up");
        Assert.Equal(StatusCause.ConnectionLost, feed.LastStatus(Harness.Live)!.Cause);

        feed.Producers.SetProducerState(Harness.Live, true);
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "until what it dropped is recovered");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.RecoveryCompleted, feed.LastStatus(Harness.Live)!.Cause);
        Assert.True(feed.Snapshots(Harness.Live).Count == 3, "one more, for what it dropped while disabled");
    }

    [Fact]
    public void AProducerDownForASessionThatOpenedAndIsDisabledWhileItsRecoveryCompletesIsBroughtUpOnceItIsEnabledAgain()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        var live = feed.LastSnapshot(Harness.Live);
        Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Live));
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Complete(live, 1, 2);
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "disabled: nothing brings it up");
        Assert.Equal(StatusCause.SessionOpened, feed.LastStatus(Harness.Live)!.Cause);

        feed.Producers.SetProducerState(Harness.Live, true);
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "until what it dropped is recovered");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1, 2);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.RecoveryCompleted, feed.LastStatus(Harness.Live)!.Cause);
        Assert.True(feed.Snapshots(Harness.Live).Count == 3, "one more, for what it dropped while disabled");
    }

    // ---- the tick brings an enabled producer up only after an alive since the client enabled it

    [Fact]
    public void AProducerEnabledAgainIsUpOnceTheRecoveryOfWhatItDroppedCompletesAndNotBefore()
    {
        Harness feed = LiveDisabledWhileItsRecoveryOfALostChannelCompletes();
        feed.Producers.SetProducerState(Harness.Live, true);
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        int told = feed.StatusesOf(Harness.Live).Count;
        for (int second = 0; second < 5; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "its recovery has not completed");
        Assert.True(feed.StatusesOf(Harness.Live).Count == told);

        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "an alive tells nothing of what was dropped");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        ProducerStatusChange up = feed.LastStatus(Harness.Live)!;
        Assert.Equal(StatusCause.RecoveryCompleted, up.Cause);
        Assert.True(feed.StatusesOf(Harness.Live).Count == told + 1, "told once");
    }

    [Fact]
    public void AnAliveThatCameWhileTheProducerWasDisabledIsNotTheAliveItWaitsFor()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(live);
        // no tick sees it disabled; its alive does, and the machine ignores it
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        feed.Alive(Harness.Live);
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(
            feed.Producers.IsProducerDown(Harness.Live),
            "down for the enable until the recovery of what it dropped completes");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void AProducerWhoseAlivesSaidUnsubscribedWhileItWasDisabledIsNotBroughtUpAtTheTickWhenItIsEnabledAgain()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Unsubscribed(Harness.Pre);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(StatusCause.Unsubscribed, feed.LastStatus(Harness.Pre)!.Cause);
        // the recovery completes while the client has the producer disabled, and the producer says unsubscribed
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.SnapshotComplete(1, Harness.Pre, feed.LastSnapshot(Harness.Pre).RequestId);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Unsubscribed(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));
        int told = feed.StatusesOf(Harness.Pre).Count;
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));

        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(
            feed.Producers.IsProducerDown(Harness.Pre),
            "down at the first tick: nothing is known since it was enabled");
        feed.Unsubscribed(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre), "down at its next alive");
        Assert.False(
            feed.StatusesOf(Harness.Pre).Skip(told).Any(change => !change.Down),
            "never told up");
    }

    [Fact]
    public void AProducerDisabledAndEnabledAgainBetweenTwoTicksIsNotBroughtUpOnTheAliveFromBeforeItWasDisabled()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(live);
        // nothing sees it disabled but the completion that was queued earlier, which tells nothing for it
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        feed.Producers.SetProducerState(Harness.Live, true);
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        int told = feed.StatusesOf(Harness.Live).Count;
        for (int second = 1; second <= 8; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            Assert.True(
                feed.StatusesOf(Harness.Live).Count == told,
                "told after the tick of second " + second + ": no alive read since it was enabled");
            Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        }

        feed.Alive(Harness.Live);
        Assert.True(feed.StatusesOf(Harness.Live).Count == told, "the alive alone tells nothing");
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.StatusesOf(Harness.Live).Count == told, "nor the tick after it");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        Assert.True(feed.StatusesOf(Harness.Live).Count == told + 1);
        Assert.Equal(StatusCause.RecoveryCompleted, feed.LastStatus(Harness.Live)!.Cause);
    }

    /// <summary>
    /// Live's recovery completes while the client has it disabled, and an alive delivered then is handled, and the
    /// tick runs, while the client enables it again: once its new state is written and before the count of changes is
    /// raised. The tick reads live enabled in the epoch of the enabling, which the alive was not delivered in, and does
    /// not bring it up: the enable tells it down for the disabled time. The first alive delivered after the enabling
    /// asks for the recovery of that time, whose completion brings it up.
    /// </summary>
    [Fact]
    public void AnAliveDeliveredWhileDisabledAndHandledAsTheProducerIsEnabledBringsItNotUp()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(live);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        // delivered now, while live is disabled
        long delivered = feed.Producers.StateChanges();
        long stamp = feed.Now();
        Stamp received = feed.FeedClock.Stamp();
        int told = feed.StatusesOf(Harness.Live).Count;
        bool[] ran = { false };
        feed.Producers.AfterStateWritten = () =>
        {
            ran[0] = true;
            feed.Machine.Alive(
                Harness.Live, stamp, stamp, received, true, feed.Producers.EnableEpochAt(Harness.Live, delivered));
            feed.Advance(TimeSpan.FromSeconds(1));
        };
        try
        {
            feed.Producers.SetProducerState(Harness.Live, true);
        }
        finally
        {
            feed.Producers.AfterStateWritten = () => { };
        }

        Assert.True(ran[0], "the hook ran");
        Assert.True(feed.StatusesOf(Harness.Live).Count == told + 1, "not told up: down for the disabled time");
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "down at the next tick too");

        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromSeconds(1));
        var disabledTime = feed.LastSnapshot(Harness.Live);
        Assert.True(
            disabledTime.RequestId != live.RequestId,
            "the recovery of the disabled time, asked after an alive delivered since the enabling");
        feed.Complete(disabledTime, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live), "up once it completes");
        Assert.True(feed.StatusesOf(Harness.Live).Count == told + 2);
    }

    [Fact]
    public void ARecoveryThatCompletesAfterAnUnsubscribedAliveAskedForItStillBringsTheProducerUp()
    {
        // as before: the recovery itself restores the subscription, so what its alive said no longer stands
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Unsubscribed(Harness.Pre);
        Assert.True(feed.Snapshots(Harness.Pre).Count == 1, "asked for on the unsubscribed alive");
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(StatusCause.FirstRecoveryCompleted, feed.LastStatus(Harness.Pre)!.Cause);
    }

    [Fact]
    public void ARecoveryAskedForOnTheUnsubscribedAliveOfAnUpProducerStillBringsItUpWhenItCompletes()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Unsubscribed(Harness.Pre);
        Assert.Equal(StatusCause.Unsubscribed, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.True(feed.Snapshots(Harness.Pre).Count == 2, "one more request");
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(StatusCause.RecoveryCompleted, feed.LastStatus(Harness.Pre)!.Cause);
    }

    // ---- a producer down for a cause with its own way back, whose recovery completed while it was disabled

    [Fact]
    public void AProducerDownForBeingUnsubscribedThatIsDisabledWhileItsRecoveryCompletesIsBroughtUpOnceItIsEnabledAgain()
    {
        Harness feed = LiveUnsubscribedWithItsRecoveryInFlight();
        LiveRecoveryCompletesWhileDisabled(feed);
        feed.Producers.SetProducerState(Harness.Live, true);
        AssertLiveComesUp(feed, StatusCause.RecoveryCompleted);
    }

    [Fact]
    public void AProducerDownForBeingUnsubscribedWhoseSubscribedAliveCameWhileItWasDisabledIsBroughtUpOnceItIsEnabledAgain()
    {
        Harness feed = LiveUnsubscribedWithItsRecoveryInFlight();
        LiveRecoveryCompletesWhileDisabled(feed);
        // the producer is subscribed again, which the machine is not told while the client has it disabled
        feed.Alive(Harness.Live);
        feed.Producers.SetProducerState(Harness.Live, true);
        AssertLiveComesUp(feed, StatusCause.RecoveryCompleted);
    }

    [Fact]
    public void AProducerStillUnsubscribedWhenItIsEnabledAgainStaysDownAndIsAskedForAgain()
    {
        Harness feed = LiveUnsubscribedWithItsRecoveryInFlight();
        LiveRecoveryCompletesWhileDisabled(feed);
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Unsubscribed(Harness.Live);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.True(feed.Machine.InFlightRecovery(Harness.Live) != 0, "asked for again");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.True(
            feed.Producers.IsProducerDown(Harness.Live),
            "the recovery asked at the enable does not cover the gap the alive opened after it");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void AProducerDownForSilenceThatIsDisabledWhileItsRecoveryCompletesIsBroughtUpOnceItIsEnabledAgain()
    {
        Harness feed = LiveSilentWithItsRecoveryInFlight();
        LiveRecoveryCompletesWhileDisabled(feed);
        feed.Producers.SetProducerState(Harness.Live, true);
        AssertLiveComesUp(feed, StatusCause.RecoveryCompleted);
    }

    [Fact]
    public void AProducerThatIsSilentAgainWhenItIsEnabledAgainStaysDownUntilItsAliveAndItsRecovery()
    {
        Harness feed = LiveSilentWithItsRecoveryInFlight();
        LiveRecoveryCompletesWhileDisabled(feed);
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(25));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.True(feed.Machine.InFlightRecovery(Harness.Live) == 0, "no alive to ask on");
        feed.Alive(Harness.Live);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void AProducerDownForASpentCapThatIsDisabledWhileItsRecoveryCompletesIsBroughtUpOnceItIsEnabledAgain()
    {
        Harness feed = LiveCapSpentWithItsRecoveryInFlight();
        LiveRecoveryCompletesWhileDisabled(feed);
        feed.Producers.SetProducerState(Harness.Live, true);
        AssertLiveComesUp(feed, StatusCause.RecoveryCompleted);
    }

    [Fact]
    public void AProducerWhoseCapIsSpentStaysDownThroughTheCoolDownEvenWhenItIsDisabledAndEnabledAgain()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        foreach (long pause in new long[] { 5, 10, 20 })
        {
            feed.Refuse(feed.LastSnapshot(Harness.Live));
            feed.RunWithAlives(TimeSpan.FromSeconds(pause));
        }

        feed.Refuse(feed.LastSnapshot(Harness.Live));
        int asked = feed.Snapshots(Harness.Live).Count;
        // disabled for less than the maximum inactivity: no silence is seen on enabling it
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.RunWithAlives(TimeSpan.FromMinutes(5));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.True(feed.Snapshots(Harness.Live).Count == asked, "not before the cool-down is over");
    }

    [Fact]
    public void AProducerStaysDownWhileItsRecoveryIsInFlight()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        for (int second = 0; second < 5; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void AProducerStaysDownWhileItsGapIsOpenAndItsRecoveryWaitsForItsRetry()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Refuse(feed.LastSnapshot(Harness.Live));
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Live));
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Machine.InFlightRecovery(Harness.Live) == 0, "in its backoff");
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.ChannelLost, feed.LastStatus(Harness.Live)!.Cause);
    }

    [Fact]
    public void AProducerEnabledWhileItsSessionsResetIsWithTheTransportStaysDownUntilItsRecoveryCompletes()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(55), () => false);
        feed.Producers.SetProducerState(Harness.Live, false);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(new List<int> { 1 }, feed.Resets);

        feed.Producers.SetProducerState(Harness.Live, true);
        for (int second = 0; second < 5; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.True(feed.Machine.InFlightRecovery(Harness.Live) == 0, "none can be asked until the queue is back");
        feed.ResetDone();
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void AProducerWhoseFirstRecoveryHasNotCompletedStaysDownWhenItsLastGapGoesWithAClosedSession()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        // down for a lost channel, before any recovery was done; its session closes while it is disabled
        feed.Machine.ChannelLost(1);
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Close(1);
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.NotEmpty(feed.StatusesOf(Harness.Pre));
        Assert.All(feed.StatusesOf(Harness.Pre), change => Assert.True(change.Down));
    }

    [Fact]
    public void AProducerThatNeverStartedItsFirstRecoveryStaysDownWhenItsOnlySessionClosedWhileItWasDisabled()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Close(1);
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Advance(TimeSpan.FromSeconds(1));

        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Empty(feed.StatusesOf(Harness.Pre));
    }

    [Fact]
    public void AProducerWhoseFirstRecoveryCompletedWhileItWasDisabledIsBroughtUpOnceItIsEnabledAgain()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Accept(first);
        feed.Producers.SetProducerState(Harness.Pre, false);
        // the dispatcher took the marker while the producer was enabled; the actor handles it after
        feed.Machine.SnapshotComplete(1, Harness.Pre, first.RequestId);
        Assert.Equal(1, feed.Counters.Completed());
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre), "disabled: nothing is told");

        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre), "until what it dropped is recovered");
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        ProducerStatusChange up = feed.LastStatus(Harness.Pre)!;
        Assert.Equal(StatusCause.FirstRecoveryCompleted, up.Cause);
        for (int second = 0; second < 3; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.True(
            feed.StatusesOf(Harness.Pre).Select(change => change.Cause)
                .SequenceEqual(new List<StatusCause> { StatusCause.EnabledAgain, StatusCause.FirstRecoveryCompleted }),
            "up reported once");
    }

    [Fact]
    public void AProducerDownForARecoveryASessionDiscardedIsBroughtUpOnceItIsEnabledAgainAfterTheRetryCompletedWhileDisabled()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        var recovered = feed.LastSnapshot(Harness.Live);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.RecoveryDiscarded(2, Harness.Live, recovered.RequestId);
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        var again = feed.LastSnapshot(Harness.Live);
        Assert.NotEqual(recovered.RequestId, again.RequestId);

        // it completes after the client disabled the producer again, and nothing tells the producer up
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Complete(again, 1);
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Live));
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));

        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "until what it dropped is recovered");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.RecoveryCompleted, feed.LastStatus(Harness.Live)!.Cause);
        Assert.True(feed.Snapshots(Harness.Live).Count == 3, "one more, for what it dropped while disabled again");
    }

    [Fact]
    public void AProducerDownForAResetWithNothingLeftIsNotBroughtUpWhileANewResetWaitsForItsRecovery()
    {
        Harness feed = LiveDownForAResetWithNothingLeftToWaitFor();
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Producers.SetProducerState(Harness.Live, true);
        // stale samples with no tick between: the window ends and the net asks for both recoveries first
        int asked = feed.Calls.Count;
        for (int second = 1; second <= 120 && feed.Calls.Count == asked; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                AliveBoth(feed);
            }

            long now = feed.Now();
            feed.Machine.Processed(1, Harness.Pre, now - (long)Old.TotalMilliseconds, Stamp.Of(now), 0);
        }

        Assert.True(feed.Machine.InFlightRecovery(Harness.Live) != 0, "the net asked for live");
        feed.Machine.Tick();
        Assert.True(
            feed.Producers.IsProducerDown(Harness.Live),
            "its reset is pending, and live's recovery is in flight");
    }

    // ---- a refused reset clears only the flags it set

    [Fact]
    public void ARefusedResetLeavesTheResetFlagOfAGapAnEarlierResetLeftOpenOnADisabledProducer()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(55), () => false);
        feed.Producers.SetProducerState(Harness.Live, false);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.ResetDone();
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);

        // a second reset, of prematch alone, which the transport cannot take
        int asked = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > asked);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.True(feed.Resets.Count == 2);
        feed.ResetRefused();

        feed.Producers.SetProducerState(Harness.Live, true);
        var downAtRequest = new List<bool>();
        feed.OnRequest = call =>
        {
            if (call.ProducerId == Harness.Live)
            {
                downAtRequest.Add(feed.Producers.IsProducerDown(Harness.Live));
            }
        };
        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(
            downAtRequest.SequenceEqual(new List<bool> { true }),
            "its recovery repeats what the first reset dropped: it is down for it");
    }

    [Fact]
    public void ALiveProducersRecoveryOfItsEnableHoldsTheNetBackUntilItCompletesAndThenTheNetAsks()
    {
        Harness feed = LiveDownForAResetWithNothingLeftToWaitFor();
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        var resetRecovery = feed.LastSnapshot(Harness.Live);
        int asked = feed.Calls.Count;
        feed.Producers.SetProducerState(Harness.Live, true);
        var enabled = feed.LastSnapshot(Harness.Live);
        Assert.True(feed.Calls.Count == asked + 1, "asked for at once");
        Assert.NotEqual(resetRecovery.RequestId, enabled.RequestId);
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        Assert.Equal(enabled.RequestId, feed.Machine.InFlightRecovery(Harness.Live));

        int resets = feed.Resets.Count;
        int before = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before) == -1,
            "no request while live's recovery is in flight");
        Assert.True(feed.Calls.Count == before, "neither producer asked for");
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "live stays down");
        Assert.Equal(enabled.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.True(feed.Resets.Count == resets, "no reset made");

        feed.Complete(enabled, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > after) == 1,
            "the net asks at the next stale sample once live's recovery is done");
        Assert.True(feed.Calls.Count == after + 2, "a recovery for each producer");
    }

    [Fact]
    public void AProducerEnabledAfterARefusedResetStaysDownForTheResetGapNotForTheEnable()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(55), () => false);
        feed.Producers.SetProducerState(Harness.Live, false);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.ResetDone();
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);

        // a second reset, of prematch alone, which the transport cannot take
        int asked = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > asked);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.True(feed.Resets.Count == 2);
        feed.ResetRefused();

        feed.Producers.SetProducerState(Harness.Live, true);
        var causeAtRequest = new List<StatusCause>();
        feed.OnRequest = call =>
        {
            if (call.ProducerId == Harness.Live)
            {
                causeAtRequest.Add(feed.LastStatus(Harness.Live)!.Cause);
            }
        };
        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(
            causeAtRequest.SequenceEqual(new List<StatusCause> { StatusCause.SafetyNetReset }),
            "down for the reset's gap, not for the enable");
    }

    // ---- every reset a recovery ends reports a disabled producer

    [Fact]
    public void ARecoverySnapshotCompleteThatEndsAnotherSessionsResetReportsTheDisabledProducer()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 2, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        feed.Accept(pre);
        feed.Producers.SetProducerState(Harness.Live, false);
        // the high-priority session delivers prematch's snapshot complete before any tick has seen live disabled
        feed.Machine.SnapshotComplete(1, Harness.Pre, pre.RequestId);
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 2 not reset for producer 2" }, feed.Events);
        Assert.Equal(new List<string> { "producer disabled" }, feed.FailureReasons);
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
        Assert.True(
            feed.FailureBackoffs.SequenceEqual(
                new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds }),
            "the net waits after it, as after a refusal");
    }

    // ---- a delay that clears while a recovery still awaits a marker

    /// <summary>
    /// A producer down for the processing delay does not come up because the delay stabilizes while a recovery of it
    /// is in flight: it comes up through the recovery's completion, once every session awaited has taken its marker.
    /// The net asks for a recovery while the producer is up; the high priority session replays it slowly, which delays
    /// what is queued behind the replay and excuses the delay, so it leaves no late start and no gap of its own. That
    /// session's marker comes before the API's answer, which cancels the net's reset and ends its gaps; the delay then
    /// clears, and the low priority session has still to take its own marker.
    /// </summary>
    [Fact]
    public void ADelayThatClearsDoesNotBringTheProducerUpWhileTheNetsRecoveryAwaitsAMarker()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(2, MessageInterest.LowPriorityMessages);
        feed.Start();
        feed.BothUp(1, 2);
        int before = feed.Calls.Count;
        long replayOf = feed.Snapshots(Harness.Pre)[0].RequestId;
        StaleByReplay(feed, 1, replayOf, () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        Assert.True(feed.Calls.Count > before, "the net asked for the recoveries");
        Assert.Equal(StatusCause.ProcessingDelay, feed.LastStatus(Harness.Pre)!.Cause);

        feed.Machine.SnapshotComplete(1, Harness.Pre, pre.RequestId);
        feed.Accept(pre);
        Assert.True(feed.Resets.Count == 0, "a reset now would drop what the recovery sent");
        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) == -1, "the reset's gap is closed");

        // the late session is on time again, with nothing it was late from kept: the replay excused its wait
        Stale(feed, 1, Fresh, TimeSpan.FromSeconds(30), () => false);
        Assert.False(feed.Machine.Delayed(Harness.Pre));
        Assert.True(feed.Machine.LateFrom(1, Harness.Pre) == null, "no late start kept");

        Assert.True(feed.Producers.IsProducerDown(Harness.Pre), "the low priority session has not taken its marker");
        Assert.DoesNotContain(
            feed.StatusesOf(Harness.Pre),
            change => change.Cause == StatusCause.DelayStabilized);

        feed.Machine.SnapshotComplete(2, Harness.Pre, pre.RequestId);

        ProducerStatusChange up = feed.LastStatus(Harness.Pre)!;
        Assert.False(up.Down);
        Assert.True(up.Cause == StatusCause.RecoveryCompleted, "up through the completion of the recovery");
    }

    // ---- the tick puts down a producer enabled after a reset whose request is held back

    [Fact]
    public void AProducerEnabledAfterAResetThatIsDoneIsDownAtTheTickWhileASiblingsLostChannelHoldsItsRequestBack()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(55), () => false);
        feed.Producers.SetProducerState(Harness.Live, false);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        feed.ResetDone();
        feed.Machine.ChannelLost(2);
        int asked = feed.Calls.Count;

        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Calls.Count == asked, "session 2 has no queue: nothing can be asked");
        Assert.True(
            feed.Producers.IsProducerDown(Harness.Live),
            "down for the reset's gap, which its recovery has yet to repeat");
        Assert.Equal(StatusCause.SafetyNetReset, feed.LastStatus(Harness.Live)!.Cause);
    }
}
