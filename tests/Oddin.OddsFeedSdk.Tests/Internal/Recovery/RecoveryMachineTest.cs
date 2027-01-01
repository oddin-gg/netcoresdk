using System.Globalization;
using System.Text;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Managers.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The recovery state machine, rule by rule, on a clock the test moves: when a recovery is asked
/// for and from where, what completes it, what joins it, what gives it up, how often it is asked for
/// again, and what the client hears.
/// </summary>
public class RecoveryMachineTest
{
    private readonly Harness feed = new();

    // ---- the first recovery

    [Fact]
    public void TheFirstAliveAsksForAFullSnapshotAndItsCompletionBringsTheProducerUp()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Advance(TimeSpan.FromSeconds(5));
        // requests before any alive
        Assert.Empty(feed.Calls);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));

        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal("pre", recovery.Producer);
        // a cold start with no recovery point
        Assert.Null(recovery.After);
        // producer 2 has sent no alive
        Assert.Empty(feed.Snapshots(Harness.Live));
        // status changes while the first recovery runs
        Assert.Empty(feed.Statuses);

        feed.Complete(recovery, 1);
        var up = feed.LastStatus(Harness.Pre)!;
        Assert.False(up.Down);
        Assert.Equal(StatusCause.FirstRecoveryCompleted, up.Cause);
        Assert.Equal(ProducerStatusReason.UpFirstRecoveryCompleted, up.Reason());
        Assert.Equal(feed.Now(), up.Timestamp);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        var info = feed.Producers.GetProducer(Harness.Pre)!.GetRecoveryInfo()!;
        Assert.Equal(recovery.RequestId, info.RequestId);
        Assert.True(info.Successful);
        Assert.Equal(Harness.Node, info.NodeId);
        // a full snapshot
        Assert.Equal(0, info.After);
        Assert.Equal(1, feed.Counters.Completed());
    }

    [Fact]
    public void AProducersStatusReadsAsTheClientWasLastToldIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        // down since the open, nothing told
        Assert.Null(feed.Producers.GetProducerStatus(Harness.Pre));

        feed.BothUp(1);
        var up = feed.Producers.GetProducerStatus(Harness.Pre)!;
        Assert.False(up.Down);
        Assert.Equal(ProducerStatusReason.UpFirstRecoveryCompleted, up.Reason);

        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.ConnectionDown();
        long lostAt = feed.Now();
        var down = feed.Producers.GetProducerStatus(Harness.Pre)!;
        Assert.True(down.Down);
        Assert.Equal(ProducerStatusReason.DownOther, down.Reason);
        Assert.Equal(lostAt, down.Timestamp.Created);

        // down for another cause, but for the same public reason: the public callback hears nothing
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        int told = feed.PublicStatuses.Count;
        feed.Machine.ConnectionUp();
        feed.Unsubscribed(Harness.Pre);
        Assert.Equal(StatusCause.Unsubscribed, feed.LastStatus(Harness.Pre)!.Cause);
        // told to the public callback
        Assert.Equal(told, feed.PublicStatuses.Count);
        // as last told
        Assert.Equal(lostAt, feed.Producers.GetProducerStatus(Harness.Pre)!.Timestamp.Created);
    }

    [Fact]
    public void ACompletionForAnIdNotInFlightIsIgnoredAndCounted()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.Machine.SnapshotComplete(1, Harness.Pre, 1);
        feed.Machine.SnapshotComplete(1, Harness.Pre, feed.LastSnapshot(Harness.Live).RequestId);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(2, feed.Counters.UnknownCompletions());
    }

    [Fact]
    public void AClientsAliveOnlySessionReceivesNoProducer()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(new SessionInfo(2, MessageInterest.SystemAliveOnlyMessages, true));
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        // up without the alive-only session's snapshot complete
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        // no lane
        Assert.Equal(-1, feed.Machine.Checkpoint(2, Harness.Pre));

        int before = feed.Statuses.Count;
        feed.Machine.ChannelLost(2);
        // after its channel was lost
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        // status changes
        Assert.Equal(before, feed.Statuses.Count);
        feed.Machine.ChannelReopened(2);
        // recoveries
        Assert.Single(feed.Snapshots(Harness.Pre));
    }

    [Fact]
    public void AFeedWhoseOnlySessionIsAliveOnlyAsksForNoRecoveryAndTellsNoProducerUp()
    {
        feed.Open(new SessionInfo(1, MessageInterest.SystemAliveOnlyMessages, true));
        feed.Start();
        // the producers' alives on the SDK's own channel; an alive-only session's dispatcher posts none
        for (int second = 1; second <= 120; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.Machine.Tick();
        }

        // recoveries asked for
        Assert.Empty(feed.Calls);
        // producers told up
        Assert.DoesNotContain(feed.Statuses, change => !change.Down);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ASessionThatClosesLeavesTheCompletionsAndTheCheckpointsAtOnce()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));

        feed.Close(2);
        // the closed session was all it waited for
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(-1, feed.Machine.Checkpoint(2, Harness.Pre));

        // the closed session's checkpoint no longer holds a recovery back
        // a millisecond after the completion: a take in its millisecond counts as one before it
        feed.Clock.Advance(TimeSpan.FromMilliseconds(1));
        feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), 0);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        feed.Alive(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()), feed.LastSnapshot(Harness.Pre).After);
        // a late fact of the closed session changes nothing
        feed.Machine.Processed(2, Harness.Pre, 1, Stamp.Of(feed.Now()), 0);
        feed.Machine.SnapshotComplete(2, Harness.Pre, feed.LastSnapshot(Harness.Pre).RequestId);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void ALowPrioritySessionOfAProducerAheadOfTheSdkPassesTheMarkByTheProducersOwnStamps()
    {
        long lead = 10_000;
        var split = new Harness();
        split.Open(1, MessageInterest.HighPriorityMessages);
        split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        split.Start();
        split.Alive(Harness.Pre);
        AheadAlive(split, lead, lead, true);
        split.Complete(split.LastSnapshot(Harness.Pre), 1);
        split.Complete(split.LastSnapshot(Harness.Live), 1);
        // session 2 takes an alive past the first recoveries' marks
        split.Clock.Advance(TimeSpan.FromSeconds(35));
        AheadAlive(split, lead, lead, true);
        split.Machine.SessionAlive(
            2, Harness.Live, split.Now() + lead, split.Now() + lead, split.FeedClock.Stamp(), true);
        split.Clock.Advance(TimeSpan.FromSeconds(5));
        split.Machine.Processed(
            2, Harness.Live, split.Now() + lead, split.Now() + lead, split.FeedClock.Stamp(), 0);
        AheadAlive(split, lead, lead, false);
        var recovery = split.LastSnapshot(Harness.Live);
        split.Complete(recovery, 1);
        long completedAt = split.Now();

        // both sessions take the alives: session 1's checkpoint is no part of what is held
        split.Clock.Advance(TimeSpan.FromSeconds(15));
        AheadAlive(split, lead, lead, true);
        split.Machine.SessionAlive(
            1, Harness.Live, split.Now() + lead, split.Now() + lead, split.FeedClock.Stamp(), true);
        split.Machine.SessionAlive(
            2, Harness.Live, split.Now() + lead, split.Now() + lead, split.FeedClock.Stamp(), true);
        // stamped inside the margin
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));

        split.Clock.Advance(TimeSpan.FromSeconds(10));
        AheadAlive(split, lead, lead, true);
        split.Machine.SessionAlive(
            1, Harness.Live, split.Now() + lead, split.Now() + lead, split.FeedClock.Stamp(), true);
        split.Machine.SessionAlive(
            2, Harness.Live, split.Now() + lead, split.Now() + lead, split.FeedClock.Stamp(), true);
        // stamped past the margin, the ms after the completion by the SDK's clock
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(split.Now()),
            split.TimestampForRecovery(Harness.Live));
        Assert.True(split.Now() > completedAt);
    }

    [Fact]
    public void AMaximumInactivityUnderASecondBreaksNoAlive()
    {
        var feed = new Harness(Harness.Settings(TimeSpan.Zero));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        // asked for at the first alive
        Assert.Single(feed.Snapshots(Harness.Pre));
        // the second alive handled
        Assert.Equal(feed.Now(), feed.Producers.GetProducer(Harness.Pre)!.GetLastMessageTimestamp());
    }

    [Fact]
    public void AMessageNotAheadOfItsProducerMovesTheCheckpointToItsOwnStamp()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Clock.Advance(TimeSpan.FromMinutes(1));
        long t = feed.Now();
        feed.Machine.Processed(1, Harness.Pre, t - 10_000, Stamp.Of(t), 0);
        Assert.Equal(t - 10_000, feed.Machine.Checkpoint(1, Harness.Pre));
        feed.Machine.SessionAlive(1, Harness.Pre, t - 5_000, Stamp.Of(t), true);
        Assert.Equal(t - 5_000, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void ACheckpointPastTheCompletionInsideTheMarginStillHoldsTheRecoveryAndOneAtTheMarkDoesNot()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        long mark = split.Now() + (long)split.ConfiguredSettings.MaxInactivity.TotalMilliseconds;
        split.Clock.Advance(TimeSpan.FromSeconds(30));

        split.Machine.SessionAlive(2, Harness.Live, mark - 1, split.FeedClock.Stamp(), true);
        // an alive sent after the completion, inside the margin
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));
        split.Machine.SessionAlive(2, Harness.Live, mark, split.FeedClock.Stamp(), true);
        // one sent at the mark
        var point = split.TimestampForRecovery(Harness.Live);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(split.Machine.Checkpoint(1, Harness.Live)),
            point);
        Assert.True(point!.Value > recovery.After!.Value);
    }

    [Fact]
    public void AMessageOfACompletedRecoveryTheSessionTakesAfterItsMarkShowsItStillHoldsIt()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        split.RunWithAlives(TimeSpan.FromSeconds(40));
        Assert.True(split.TimestampForRecovery(Harness.Live)!.Value > recovery.After!.Value);

        split.Machine.Processed(2, Harness.Live, split.Now(), split.FeedClock.Stamp(), recovery.RequestId);

        // what it sent is still in session 2's queue
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));
    }

    [Fact]
    public void AMessageOfARecoveryTheSessionHandlesAfterASnapshotCompleteItSawHoldsNothing()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var first = split.Snapshots(Harness.Live)[0];
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        split.RunWithAlives(TimeSpan.FromSeconds(40));
        var point = split.TimestampForRecovery(Harness.Live);
        Assert.NotNull(point);
        Assert.True(point!.Value > recovery.After!.Value);

        // messages session 1 took ahead of the snapshot complete, handled after it: of this recovery, and of the
        // first, whose snapshot complete it saw too
        split.Machine.Processed(1, Harness.Live, split.Now(), split.FeedClock.Stamp(), recovery.RequestId);
        split.Machine.Processed(1, Harness.Live, split.Now(), split.FeedClock.Stamp(), first.RequestId);

        // a session that saw the snapshot complete took all the recovery sent before it
        Assert.Equal(point, split.TimestampForRecovery(Harness.Live));
    }

    [Fact]
    public void AMessageStampedNoPositiveTimeDoesNotMoveTheLastProcessedTimestamp()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        long first = feed.Now() - 5_000;
        feed.Machine.Processed(1, Harness.Pre, first, Stamp.Of(feed.Now()), 0);
        foreach (long stamp in new[] { 0L, -3_600_000L })
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            feed.Machine.Processed(1, Harness.Pre, stamp, Stamp.Of(feed.Now()), 0);
            var producer = feed.Producers.GetProducer(Harness.Pre)!;
            // after a message stamped stamp
            Assert.Equal(first, producer.GetLastProcessedMessageGenTimestamp());
            // taken, though stamped stamp
            Assert.Equal(feed.Now(), producer.GetLastMessageTimestamp());
        }

        long second = feed.Now() - 1_000;
        feed.Machine.Processed(1, Harness.Pre, second, Stamp.Of(feed.Now()), 0);
        // after a later message
        Assert.Equal(second, feed.Producers.GetProducer(Harness.Pre)!.GetLastProcessedMessageGenTimestamp());
    }

    [Fact]
    public void AMessageStampedNoPositiveTimeIsNoAgeForTheSafetyNet()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int asked = feed.Snapshots(Harness.Pre).Count;
        int changes = feed.StatusesOf(Harness.Pre).Count;
        // the offset is fresh: read as an age, a stamp of 0 is the whole epoch
        for (int second = 1; second <= 25; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            feed.Machine.Processed(
                1,
                Harness.Pre,
                second % 2 == 0 ? 0 : -(long)TimeSpan.FromHours(1).TotalMilliseconds,
                Stamp.Of(feed.Now()),
                0);
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.Machine.Tick();
        }

        Assert.True(feed.StatusesOf(Harness.Pre).Count == changes, "no delay, no change");
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre), "not down");
        Assert.True(feed.Snapshots(Harness.Pre).Count == asked, "nothing asked for");
    }

    [Fact]
    public void AMessageTakenBeforeAnAliveDoesNotTakeTheLastMessageTimestampBack()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        long taken = feed.Now();
        feed.Clock.Advance(TimeSpan.FromSeconds(3));
        // the alive is handled while the session's callback for the message still runs
        feed.Alive(Harness.Pre);
        feed.Machine.Processed(1, Harness.Pre, taken - 1_000, Stamp.Of(taken), 0);
        // the alive's
        Assert.Equal(feed.Now(), feed.Producers.GetProducer(Harness.Pre)!.GetLastMessageTimestamp());
    }

    [Fact]
    public void AProducerDownOnlyForAClosedSessionsGapComesBack()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromMinutes(1));
        feed.Open(2, MessageInterest.PrematchMessagesOnly);
        feed.Alive(Harness.Pre);
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        feed.Close(2);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(StatusCause.RecoveryCompleted, feed.LastStatus(Harness.Pre)!.Cause);
    }

    [Fact]
    public void AProducerGoingDownIsAnInfoLine()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Log.Lines.Count;
        for (int second = 0; second < 21; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        // a state change
        Assert.Contains(
            feed.Log.Lines.Skip(before),
            line => line.StartsWith("INFO Producer 1 down: ", StringComparison.Ordinal));
    }

    [Fact]
    public void AProducerIsUpForItsFirstRecoveryTheFirstTimeItComesUpAfterAFollowUp()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        // the producer stops sending while the first recovery waits for the API
        feed.Unsubscribed(Harness.Pre);
        feed.Accept(first);
        feed.Machine.SnapshotComplete(1, Harness.Pre, first.RequestId);
        var followUp = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, followUp.RequestId);
        feed.Complete(followUp, 1);
        Assert.Equal(
            new[] { StatusCause.FirstRecoveryCompleted },
            feed.StatusesOf(Harness.Pre).Where(change => !change.Down).Select(change => change.Cause).ToArray());
    }

    [Fact]
    public void AProducerIsUpForItsFirstRecoveryWhenAClosedSessionBringsItUp()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Accept(first);
        feed.Open(2, MessageInterest.PrematchMessagesOnly);
        feed.Machine.SnapshotComplete(1, Harness.Pre, first.RequestId);
        // what session 2 misses is asked for, refused, and session 2 closes
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        feed.Close(2);
        var up = feed.LastStatus(Harness.Pre)!;
        Assert.False(up.Down);
        Assert.Equal(StatusCause.FirstRecoveryCompleted, up.Cause);
        Assert.Equal(ProducerStatusReason.UpFirstRecoveryCompleted, up.Reason());
    }

    [Fact]
    public void AProducerIsUpOnceEverySessionThatReceivesItHasSeenItsSnapshotComplete()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Open(2, MessageInterest.LiveMessagesOnly);
        feed.Open(3, MessageInterest.HighPriorityMessages);
        // next to a high-priority session the low-priority one takes no snapshot completes
        feed.Open(new SessionInfo(4, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);

        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        feed.Machine.SnapshotComplete(2, Harness.Pre, recovery.RequestId);
        // down with the high-priority session yet to see it
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        feed.Machine.SnapshotComplete(3, Harness.Pre, recovery.RequestId);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Single(feed.StatusesOf(Harness.Pre));
        // the live-only session's completion is no unknown id
        Assert.Equal(0, feed.Counters.UnknownCompletions());
    }

    [Fact]
    public void AProducerThatNeverSentAnAliveIsReportedDownOnceTheMaximumInactivityHasPassed()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        for (int second = 0; second < 21; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(
            new[] { StatusCause.AliveIntervalViolation, StatusCause.AliveIntervalViolation },
            feed.Statuses.Select(change => change.Cause).ToArray());
        // nothing was received to miss: the start's own gap stands
        feed.Alive(Harness.Pre);
        Assert.Null(feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void AProducerWithoutAlivesForTooLongIsDownUntilAnAliveBringsARecovery()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        long lastAlive = feed.Now();
        for (int second = 0; second < 20; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        // at the maximum inactivity
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        feed.Advance(TimeSpan.FromSeconds(1));
        var down = feed.LastStatus(Harness.Pre)!;
        Assert.Equal(StatusCause.AliveIntervalViolation, down.Cause);
        Assert.Equal(ProducerStatusReason.DownAliveIntervalViolation, down.Reason());
        // no recovery without an alive
        Assert.Single(feed.Snapshots(Harness.Pre));

        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        // from the last alive
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastAlive), recovery.After);
        feed.Complete(recovery, 1);
        Assert.Equal(ProducerStatusReason.UpReturnedFromInactivity, feed.LastStatus(Harness.Pre)!.Reason());
    }

    [Fact]
    public void ARecoveryCompletedOnTheApisAnswerIsHeldJustPastTheSnapshotCompleteTimeoutAndTheMargin()
    {
        var split = SplitFeedWhoseHighPrioritySessionClosed();
        var recovery = split.LastSnapshot(Harness.Live);
        split.RunWithAlives(TimeSpan.FromMinutes(4));
        // a message of its snapshot: it is still being published
        split.Machine.Processed(2, Harness.Live, split.Now(), split.FeedClock.Stamp(), recovery.RequestId);
        var wait = split.ConfiguredSettings.SnapshotCompleteTimeout + split.ConfiguredSettings.MaxInactivity;

        split.RunWithAlives(wait - TimeSpan.FromSeconds(10));
        // just inside the snapshot complete timeout and the margin
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));

        split.RunWithAlives(TimeSpan.FromSeconds(20));
        // just past it
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(split.Machine.Checkpoint(2, Harness.Live)),
            split.TimestampForRecovery(Harness.Live));
    }

    [Fact]
    public void ARecoveryCompletedOnTheApisAnswerIsHeldUntilNothingOfItCameForTheSnapshotCompleteTimeout()
    {
        var split = SplitFeedWhoseHighPrioritySessionClosed();
        var recovery = split.LastSnapshot(Harness.Live);
        split.RunWithAlives(TimeSpan.FromMinutes(4));
        // a message of its snapshot: it is still being published
        split.Machine.Processed(2, Harness.Live, split.Now(), split.FeedClock.Stamp(), recovery.RequestId);
        split.RunWithAlives(TimeSpan.FromMinutes(4));
        // four minutes after its last message
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));

        split.RunWithAlives(TimeSpan.FromMinutes(2));

        // nothing of it for longer than the snapshot complete timeout and the margin
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(split.Machine.Checkpoint(2, Harness.Live)),
            split.TimestampForRecovery(Harness.Live));
    }

    [Fact]
    public void ARecoveryOfAProducerThatWasNeverDisabledCompletesAsBefore()
    {
        var first = LiveFirstRecoveryInFlight(1);
        feed.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);
        Assert.Equal(1, feed.Counters.Completed());
        Assert.Equal(0, feed.Counters.Abandoned());
        Assert.Single(feed.Snapshots(Harness.Live));
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ADiscardOfAnEarlierRequestArrivingDuringTheNextTakesNothingOutOfIt()
    {
        var first = LiveFirstRecoveryInFlight(1);
        feed.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var second = feed.LastSnapshot(Harness.Live);
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.Equal(second.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        feed.Accept(second);

        // late, and of the request that is over: the second is the one in flight
        feed.Machine.RecoveryDiscarded(1, Harness.Live, first.RequestId);
        // the second still waits for its snapshot complete
        Assert.Equal(second.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        feed.Machine.SnapshotComplete(1, Harness.Live, second.RequestId);

        Assert.Equal(2, feed.Counters.Completed());
        Assert.Equal(0, feed.Counters.Abandoned());
        // no third one
        Assert.Equal(2, feed.Snapshots(Harness.Live).Count);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ADiscardOfARequestThisFeedNeverAskedForOrOfAnUnknownSessionOrProducerChangesNothing()
    {
        var first = LiveFirstRecoveryInFlight(1);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, 999);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, 0);
        feed.Machine.RecoveryDiscarded(1, 9, first.RequestId);
        feed.Machine.RecoveryDiscarded(5, Harness.Live, first.RequestId);
        Assert.Equal(first.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        feed.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);
        Assert.Equal(1, feed.Counters.Completed());
        Assert.Equal(0, feed.Counters.Abandoned());
        Assert.Single(feed.Snapshots(Harness.Live));
    }

    [Fact]
    public void ADiscardAfterTheSessionsOwnMarkerSaysNothingAgainstIt()
    {
        var first = LiveFirstRecoveryInFlight(1, 2);
        feed.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, first.RequestId);
        feed.Machine.SnapshotComplete(2, Harness.Live, first.RequestId);
        Assert.Equal(1, feed.Counters.Completed());
        Assert.Single(feed.Snapshots(Harness.Live));
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void WithTwoSessionsOnlyTheOneThatDiscardedKeepsItsGapAndItsCheckpoint()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        // session 1 has handled something it took after its first recoveries' snapshot completes, which moves no
        // checkpoint: a loss starts where they moved it
        // a millisecond after the completion: a take in its millisecond counts as one before it
        feed.Clock.Advance(TimeSpan.FromMilliseconds(1));
        feed.Machine.SessionAlive(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), false);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        // session 2 has taken a live message since, session 1 nothing: their checkpoints differ
        feed.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        long late = feed.Machine.Checkpoint(2, Harness.Live);
        long early = feed.Machine.Checkpoint(1, Harness.Live);
        Assert.True(late > early);
        // time passes, so that the request is later than what session 2 took
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Live);
        feed.Alive(Harness.Pre);

        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var first = feed.LastSnapshot(Harness.Live);
        // from the older checkpoint
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(early), first.After);
        feed.Accept(first);
        feed.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);
        feed.Machine.SnapshotComplete(2, Harness.Live, first.RequestId);

        // it got the snapshot
        Assert.True(feed.Machine.Checkpoint(1, Harness.Live) > early);
        // it did not
        Assert.Equal(late, feed.Machine.Checkpoint(2, Harness.Live));
        // the first recovery, the one after the loss, and again
        Assert.Equal(3, feed.Snapshots(Harness.Live).Count);
        // asked again from where the discarded one began: session 2 missed what it sent
        Assert.Equal(first.After, feed.LastSnapshot(Harness.Live).After);
        // the first two and the live one after the loss, which session 1 received
        Assert.Equal(3, feed.Counters.Completed());
        // a session that received it remains
        Assert.Equal(0, feed.Counters.Abandoned());
    }

    [Fact]
    public void ASessionThatHadNoGapOfItsOwnGetsOneWhereTheDiscardedRecoveryBegan()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.Alive(Harness.Live);
        // only session 1 lost its channel: session 2 has no gap, and the recovery is session 1's
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var first = feed.LastSnapshot(Harness.Live);
        feed.Accept(first);
        feed.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);
        feed.Machine.SnapshotComplete(2, Harness.Live, first.RequestId);

        // session 2 missed what it sent
        Assert.Equal(3, feed.Snapshots(Harness.Live).Count);
        Assert.Equal(first.After, feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void AnEventRecoveryWhoseSnapshotWasDiscardedWhileTheProducerWasDisabledEndsAsFailedAndIsNotReportedCompleted()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Live);
        var call = (IOutbox.Call.Event)feed.Calls[^1];
        feed.Accept(call);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, call.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);

        // no completion reported
        Assert.Empty(feed.Events);
        EventRecoveryStatus status = StatusOf(call);
        Assert.Equal(EventRecoveryStatus.State.Failed, status.StateValue);
        Assert.Equal("its snapshot was discarded while the producer was disabled", status.Reason);
        Assert.Equal(1, feed.Counters.EventAbandoned());
    }

    [Fact]
    public void AnEventRecoveryWhoseSnapshotCompleteCameBeforeTheApiAnswerAndWasDiscardedStillAnswersItsCaller()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Live);
        IOutbox.Call call = feed.Calls[^1];
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, call.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);

        // the API took it, as the snapshot complete says
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        Assert.Equal(EventRecoveryStatus.State.Failed, StatusOf(call).StateValue);
        Assert.Empty(feed.Events);
    }

    [Fact]
    public void AnEventRecoveryWaitsForTheMarkerOfASessionThatDiscardedAndIsCompletedByIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        feed.Machine.RecoveryDiscarded(2, Harness.Live, call.RequestId);
        // both sessions are still awaited
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(call).StateValue);
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        // session 2 may still run the rest of its replay
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(call).StateValue);
        feed.Machine.SnapshotComplete(2, Harness.Live, call.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, StatusOf(call).StateValue);
        Assert.Equal(
            new[] { "event recovery " + call.RequestId + " of " + Harness.Match + " completed" },
            feed.Events);
    }

    [Fact]
    public void AnEventRecoveryWhoseDiscardingSessionClosedBeforeItsMarkerCompletes()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        feed.Machine.RecoveryDiscarded(2, Harness.Live, call.RequestId);
        feed.Close(2);
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, StatusOf(call).StateValue);
    }

    [Fact]
    public void ASessionTakenOutOfARecoveryByItsDiscardIsNotGivenUpWithAChannelItLosesAfterwards()
    {
        var first = LiveFirstRecoveryInFlight(1, 2);
        feed.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);
        feed.Machine.ChannelLost(2);

        // the recovery awaits nothing of session 2 any more
        Assert.Equal(first.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.Equal(0, feed.Counters.Abandoned());
        feed.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);
        // by session 1's marker alone
        Assert.Equal(1, feed.Counters.Completed());
        // not up: session 2's gap stays, with its loss in it
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ASessionThatDiscardsKeepsTheStartOfTheProducerWideGapTheRecoveryCoveredNotOnlyItsOwnLaterGap()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        long lastSubscribedAlive = feed.Now();
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        // the session's checkpoint is later than the last subscribed alive, which the producer's own gap starts at
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        feed.Machine.ChannelLost(1);
        feed.Unsubscribed(Harness.Live);
        feed.Machine.ChannelReopened(1);
        var first = feed.LastSnapshot(Harness.Live);
        // from the older of the two gaps
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribedAlive), first.After);
        feed.Accept(first);
        Assert.True(feed.Machine.Checkpoint(1, Harness.Live) > lastSubscribedAlive);

        feed.Machine.RecoveryDiscarded(1, Harness.Live, first.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);

        // asked again
        Assert.Equal(3, feed.Snapshots(Harness.Live).Count);
        // from the producer's gap too, not from the session's later one
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribedAlive),
            feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ALowPrioritySessionsDiscardWhileTheRecoveryIsInFlightLeavesItsLaneAGapAndTheHighPriorityOneClosesItsOwn()
    {
        var split = SplitFeed();
        split.Alive(Harness.Live);
        var first = split.LastSnapshot(Harness.Live);
        split.Accept(first);
        long high = split.Machine.Checkpoint(1, Harness.Live);
        long low = split.Machine.Checkpoint(2, Harness.Live);

        split.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);
        // it awaits the high priority session's marker alone
        Assert.Equal(first.RequestId, split.Machine.InFlightRecovery(Harness.Live));
        split.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);

        // the high priority session got it
        Assert.Equal(1, split.Counters.Completed());
        // its lane closed normally
        Assert.True(split.Machine.Checkpoint(1, Harness.Live) > high);
        // the low priority lane did not
        Assert.Equal(low, split.Machine.Checkpoint(2, Harness.Live));
        // the low priority lane asks again
        Assert.Equal(2, split.Snapshots(Harness.Live).Count);
        Assert.Equal(first.After, split.LastSnapshot(Harness.Live).After);
        Assert.True(split.Producers.IsProducerDown(Harness.Live));

        split.Complete(split.LastSnapshot(Harness.Live), 1);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(2, split.Snapshots(Harness.Live).Count);
    }

    [Fact]
    public void ALowPrioritySessionsDiscardAfterTheHighPriorityMarkerCompletedTheRecoveryStillAsksForItAgain()
    {
        var split = SplitFeed();
        split.BothUp(1);
        var recovered = split.LastSnapshot(Harness.Live);
        // completed on the marker of session 1
        Assert.Equal(0, split.Machine.InFlightRecovery(Harness.Live));
        Assert.False(split.Producers.IsProducerDown(Harness.Live));

        split.Machine.RecoveryDiscarded(2, Harness.Live, recovered.RequestId);

        Assert.Equal(2, split.Snapshots(Harness.Live).Count);
        // from where the one it discarded began
        Assert.Equal(recovered.After, split.LastSnapshot(Harness.Live).After);
        Assert.True(split.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.RecoveryDiscarded, split.LastStatus(Harness.Live)!.Cause);
        split.Complete(split.LastSnapshot(Harness.Live), 1);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.RecoveryCompleted, split.LastStatus(Harness.Live)!.Cause);
        Assert.Equal(2, split.Snapshots(Harness.Live).Count);
    }

    [Fact]
    public void ALowPrioritySessionsDiscardOfARecoveryThatIsNotTheLatestCompletedOneStillAsksForIt()
    {
        var split = SplitFeed();
        split.BothUp(1);
        var early = split.LastSnapshot(Harness.Live);
        split.Machine.ChannelLost(1);
        split.Machine.ChannelReopened(1);
        var later = split.LastSnapshot(Harness.Live);
        split.Complete(later, 1);
        Assert.Equal(2, split.Snapshots(Harness.Live).Count);

        split.Machine.RecoveryDiscarded(2, Harness.Live, early.RequestId);
        // it is asked for again
        Assert.Equal(3, split.Snapshots(Harness.Live).Count);
        Assert.Equal(early.After, split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ADiscardToldWhileTheMachineRememberedTheRecoveryAsksForNothingWhenToldAgainOnceItIsForgotten()
    {
        var split = SplitFeed();
        split.BothUp(1);
        var first = split.LastSnapshot(Harness.Live);
        split.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);
        // asked for again
        Assert.Equal(2, split.Snapshots(Harness.Live).Count);
        split.Complete(split.LastSnapshot(Harness.Live), 1);
        for (int more = 0; more < 8; more++)
        {
            split.Machine.ChannelLost(1);
            split.Machine.ChannelReopened(1);
            split.Complete(split.LastSnapshot(Harness.Live), 1);
        }

        Assert.Equal(10, split.Snapshots(Harness.Live).Count);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));

        split.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);

        // nothing more asked for
        Assert.Equal(10, split.Snapshots(Harness.Live).Count);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ALaneKeepsItsLastEightForgottenDiscardsAndTheFirstToldAgainAfterThemAsksAgain()
    {
        var split = SplitFeed();
        split.BothUp(1);
        var completed = new List<IOutbox.Call.Snapshot> { split.LastSnapshot(Harness.Live) };
        for (int more = 0; more < 16; more++)
        {
            split.Machine.ChannelLost(1);
            split.Machine.ChannelReopened(1);
            split.Complete(split.LastSnapshot(Harness.Live), 1);
            completed.Add(split.LastSnapshot(Harness.Live));
        }

        // the machine remembers the last eight: the first nine are forgotten
        for (int i = 0; i < 9; i++)
        {
            int asked = split.Snapshots(Harness.Live).Count;
            split.Machine.RecoveryDiscarded(2, Harness.Live, completed[i].RequestId);
            // discard i+1 asked for again
            Assert.Equal(asked + 1, split.Snapshots(Harness.Live).Count);
            split.Complete(split.LastSnapshot(Harness.Live), 1);
        }

        int before = split.Snapshots(Harness.Live).Count;

        split.Machine.RecoveryDiscarded(2, Harness.Live, completed[8].RequestId);
        // the ninth told again
        Assert.Equal(before, split.Snapshots(Harness.Live).Count);
        split.Machine.RecoveryDiscarded(2, Harness.Live, completed[1].RequestId);
        // the second told again, still among the last eight
        Assert.Equal(before, split.Snapshots(Harness.Live).Count);
        split.Machine.RecoveryDiscarded(2, Harness.Live, completed[0].RequestId);
        // the first told again, no longer among the last eight
        Assert.Equal(before + 1, split.Snapshots(Harness.Live).Count);
    }

    [Fact]
    public void AQueueLostBackToARememberedRecoveryCountsAsItsDiscardOnceTheRecoveryIsForgotten()
    {
        var split = SplitFeed();
        split.BothUp(1);
        var first = split.LastSnapshot(Harness.Live);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        var again = split.LastSnapshot(Harness.Live);
        // asked for again after the loss
        Assert.NotEqual(first.RequestId, again.RequestId);
        split.Complete(again, 1);
        for (int more = 0; more < 8; more++)
        {
            split.Machine.ChannelLost(1);
            split.Machine.ChannelReopened(1);
            split.Complete(split.LastSnapshot(Harness.Live), 1);
        }

        int asked = split.Snapshots(Harness.Live).Count;

        split.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);

        // nothing more asked for
        Assert.Equal(asked, split.Snapshots(Harness.Live).Count);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ADiscardOfARequestTheMachineNoLongerRemembersAsksForNothingOnceTheLaneHasPassedWhatTheRecoveriesSent()
    {
        var split = SplitFeed();
        var first = LiveRecoveredNineTimesWhileTheLowPrioritySessionIsBehindTheFirst(split);
        // session 2 takes alives sent after the last recovery completed: its queue holds none of them
        split.RunWithAlives(TimeSpan.FromSeconds(30));

        split.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);

        Assert.Equal(9, split.Snapshots(Harness.Live).Count);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ALowPrioritySessionsDiscardOfARememberedRecoveryThatEndedWithoutCompletingAsksForNothingMore()
    {
        var split = SplitFeed();
        split.BothUp(1);
        var first = split.LastSnapshot(Harness.Live);
        // session 1 has handled something it took after its snapshot complete, which moves no checkpoint: a loss
        // starts where the completion moved it
        // a millisecond after the completion: a take in its millisecond counts as one before it
        split.Clock.Advance(TimeSpan.FromMilliseconds(1));
        split.Machine.SessionAlive(1, Harness.Live, split.Now(), Stamp.Of(split.Now()), false);
        split.Machine.ChannelLost(1);
        split.Machine.ChannelReopened(1);
        var refused = split.LastSnapshot(Harness.Live);
        // the refused one asks from later
        Assert.True(refused.After!.Value > first.After!.Value);
        split.Refuse(refused);
        int changes = split.StatusesOf(Harness.Live).Count;

        split.Machine.RecoveryDiscarded(2, Harness.Live, refused.RequestId);
        // nothing asked for
        Assert.Equal(2, split.Snapshots(Harness.Live).Count);
        // no status change
        Assert.Equal(changes, split.StatusesOf(Harness.Live).Count);

        split.Advance(TimeSpan.FromSeconds(6));
        // the retry after the backoff
        Assert.Equal(3, split.Snapshots(Harness.Live).Count);
        // from where the refused one began
        Assert.Equal(refused.After, split.LastSnapshot(Harness.Live).After);
    }

    /// <summary>
    /// The low priority session is still behind the payload of live's first recovery, which completed on the high
    /// priority marker, and discards that of an event recovery the API refused, which the machine still remembers:
    /// nothing is asked for, no gap opens and the producer stays up.
    /// </summary>
    [Fact]
    public void ALowPrioritySessionsDiscardOfARememberedEventRecoveryAsksForNothing()
    {
        var split = SplitFeed();
        split.BothUp(1);
        var reply = split.RecoverEvent(Harness.Live);
        IOutbox.Call eventCall = split.Calls[^1];
        split.Refuse(eventCall);
        // the caller hears the refusal
        Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(reply));
        int changes = split.StatusesOf(Harness.Live).Count;

        split.Machine.RecoveryDiscarded(2, Harness.Live, eventCall.RequestId);

        // nothing asked for
        Assert.Single(split.Snapshots(Harness.Live));
        // no status change
        Assert.Equal(changes, split.StatusesOf(Harness.Live).Count);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
        split.Advance(TimeSpan.FromSeconds(6));
        // nor later
        Assert.Single(split.Snapshots(Harness.Live));
    }

    [Fact]
    public void AHighPrioritySessionsDiscardTakesItOutAndTheLowPriorityLaneClosesItsGapAsUsual()
    {
        var split = SplitFeed();
        split.Alive(Harness.Live);
        var first = split.LastSnapshot(Harness.Live);
        split.Accept(first);
        long low = split.Machine.Checkpoint(2, Harness.Live);

        split.Machine.RecoveryDiscarded(1, Harness.Live, first.RequestId);

        // the only session awaited discarded
        Assert.Equal(1, split.Counters.Abandoned());
        Assert.Equal(0, split.Counters.Completed());
        // asked again for the high priority lane
        Assert.Equal(2, split.Snapshots(Harness.Live).Count);
        Assert.Equal(first.After, split.LastSnapshot(Harness.Live).After);
        Assert.Equal(low, split.Machine.Checkpoint(2, Harness.Live));
        split.Complete(split.LastSnapshot(Harness.Live), 1);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
        // the low priority lane's gap went with the first
        Assert.Equal(2, split.Snapshots(Harness.Live).Count);
    }

    [Fact]
    public void ALowPrioritySessionThatLosesItsQueueAfterTheHighPriorityMarkerCompletedTheRecoveryAsksFromItsStart()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));

        // the recovery's payload was still in session 2's queue
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);

        Assert.Equal(3, split.Snapshots(Harness.Live).Count);
        // session 2 lost what the recovery sent from the producer's gap on
        Assert.Equal(recovery.After, split.LastSnapshot(Harness.Live).After);
        Assert.True(split.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.ChannelLost, split.LastStatus(Harness.Live)!.Cause);
        split.Complete(split.LastSnapshot(Harness.Live), 1);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(3, split.Snapshots(Harness.Live).Count);
    }

    [Fact]
    public void ALowPrioritySessionThatLosesItsQueueWhileTheRecoveryIsInFlightAsksFromItsStartOnceItCompletes()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        // it does not wait for session 2
        Assert.Equal(recovery.RequestId, split.Machine.InFlightRecovery(Harness.Live));

        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);

        Assert.NotEqual(recovery.RequestId, split.LastSnapshot(Harness.Live).RequestId);
        // session 2 lost what the recovery sent from the producer's gap on
        Assert.Equal(recovery.After, split.LastSnapshot(Harness.Live).After);
        Assert.True(split.Producers.IsProducerDown(Harness.Live));
        split.Complete(split.LastSnapshot(Harness.Live), 1);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ALostConnectionAfterTheHighPriorityMarkerCompletedTheRecoveryAsksFromItsStart()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);

        split.Machine.ConnectionDown();
        split.Machine.ConnectionUp();

        Assert.Equal(3, split.Snapshots(Harness.Live).Count);
        // session 2's queue went with what the recovery sent
        Assert.Equal(recovery.After, split.LastSnapshot(Harness.Live).After);
        Assert.True(split.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ALoneLowPrioritySessionThatLosesItsQueueAfterTheRecoveryCompletedOnItsAcceptanceAsksFromItsStart()
    {
        var lone = new Harness();
        lone.Open(new SessionInfo(1, MessageInterest.LowPriorityMessages, false));
        lone.Start();
        lone.Alive(Harness.Pre);
        lone.Alive(Harness.Live);
        lone.Accept(lone.LastSnapshot(Harness.Pre));
        lone.Accept(lone.LastSnapshot(Harness.Live));
        // completed on the API's answer: held until nothing of them came for the snapshot complete timeout
        lone.RunWithAlives(TimeSpan.FromMinutes(6));
        lone.Clock.Advance(TimeSpan.FromSeconds(5));
        lone.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        lone.Unsubscribed(Harness.Live);
        var recovery = lone.LastSnapshot(Harness.Live);
        lone.Accept(recovery);
        // no session takes its snapshot complete: completed on the acceptance
        Assert.False(lone.Producers.IsProducerDown(Harness.Live));

        lone.Machine.ChannelLost(1);
        lone.Machine.ChannelReopened(1);

        Assert.NotEqual(recovery.RequestId, lone.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(recovery.After, lone.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void AHighPrioritySessionThatLosesItsQueueAfterItsMarkerAsksFromItsCheckpointAsBefore()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        // and has handled something it took since, which moves no checkpoint: nothing it took before its marker is
        // still on its way to the machine
        // a millisecond after the completion: a take in its millisecond counts as one before it
        split.Clock.Advance(TimeSpan.FromMilliseconds(1));
        split.Machine.SessionAlive(1, Harness.Live, split.Now(), Stamp.Of(split.Now()), false);
        long checkpoint = split.Machine.Checkpoint(1, Harness.Live);
        // its marker moved it to the request
        Assert.True(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint) > recovery.After!.Value);

        split.Machine.ChannelLost(1);
        split.Machine.ChannelReopened(1);

        Assert.Equal(3, split.Snapshots(Harness.Live).Count);
        // it took everything the recovery sent before its marker
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ASessionThatSawTheMarkerOfALaterRecoveryHasTakenWhatAnEarlierOneSentWithoutItsMarker()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        // a high priority session opened while the recovery is in flight: the recovery does not wait for it
        split.Open(3, MessageInterest.HighPriorityMessages);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        var next = split.LastSnapshot(Harness.Live);
        // asked for the session opened
        Assert.NotEqual(recovery.RequestId, next.RequestId);
        split.Complete(next, 1, 3);
        // and has handled something it took since, which moves no checkpoint: nothing it took before its marker is
        // still on its way to the machine
        // a millisecond after the completion: a take in its millisecond counts as one before it
        split.Clock.Advance(TimeSpan.FromMilliseconds(1));
        split.Machine.SessionAlive(3, Harness.Live, split.Now(), Stamp.Of(split.Now()), false);
        long checkpoint = split.Machine.Checkpoint(3, Harness.Live);
        Assert.True(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint) > recovery.After!.Value);

        split.Machine.ChannelLost(3);
        split.Machine.ChannelReopened(3);

        // what the first sent queued ahead of the marker it saw
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ASingleSessionThatLosesItsQueueAfterItsMarkerAsksFromItsCheckpointAsBefore()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        feed.Unsubscribed(Harness.Live);
        var recovery = feed.LastSnapshot(Harness.Live);
        feed.Complete(recovery, 1);
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Live);

        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);

        var after = feed.LastSnapshot(Harness.Live).After;
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), after);
        Assert.True(after!.Value > recovery.After!.Value);
    }

    [Fact]
    public void ALowPrioritySessionThatTookWhatTheProducerSentAfterTheRecoveryAsksFromItsCheckpointOnly()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        // alives in every session's queue, the last past the completion by more than the maximum inactivity
        split.RunWithAlives(TimeSpan.FromSeconds(40));
        long checkpoint = split.Machine.Checkpoint(2, Harness.Live);

        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);

        // what queued behind the recovery's payload is taken: the payload was too
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ASecondLossAfterTheLowPrioritySessionTookTheRepeatAsksOnlyFromItsCheckpoint()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        var repeat = split.LastSnapshot(Harness.Live);
        Assert.Equal(recovery.After, repeat.After);
        split.Complete(repeat, 1);
        split.RunWithAlives(TimeSpan.FromSeconds(40));
        long checkpoint = split.Machine.Checkpoint(2, Harness.Live);

        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);

        Assert.Equal(4, split.Snapshots(Harness.Live).Count);
        // neither the recovery nor its repeat is asked for again
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ADiscardOfACompletedRecoveryToldAfterTheLossAskedForItAgainAsksForNothingMore()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        var repeat = split.LastSnapshot(Harness.Live);
        Assert.Equal(recovery.After, repeat.After);

        // the dispatcher discarded a message of it from the queue that went, and tells it only now
        split.Machine.RecoveryDiscarded(2, Harness.Live, recovery.RequestId);
        split.Complete(repeat, 1);

        // the repeat covers it
        Assert.Equal(3, split.Snapshots(Harness.Live).Count);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ADiscardOfARecoveryInFlightAtTheLossToldOnceItCompletedAsksForNothingMore()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        var repeat = split.LastSnapshot(Harness.Live);
        Assert.Equal(recovery.After, repeat.After);

        split.Machine.RecoveryDiscarded(2, Harness.Live, recovery.RequestId);
        split.Complete(repeat, 1);

        // the repeat covers it
        Assert.Equal(3, split.Snapshots(Harness.Live).Count);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ADiscardOfAnEarlierRecoveryThanTheLossWentBackToStillAsksFromItsStart()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var first = split.Snapshots(Harness.Live)[0];
        // a full snapshot, which session 2 has taken
        Assert.Null(first.After);
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        var repeat = split.LastSnapshot(Harness.Live);
        Assert.Equal(recovery.After, repeat.After);

        // a message of the first its dispatcher discarded, told only now: the loss did not go back that far
        split.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);
        split.Complete(repeat, 1);

        Assert.NotEqual(repeat.RequestId, split.LastSnapshot(Harness.Live).RequestId);
        // from where the first began
        Assert.Null(split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ALowPrioritySessionThatLosesItsQueueAfterMoreThanEightCompletedRecoveriesAsksFromTheFirstsStart()
    {
        var split = new Harness();
        split.Open(1, MessageInterest.HighPriorityMessages);
        split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        split.Start();
        split.BothUp(1);
        split.RunWithAlives(TimeSpan.FromSeconds(40));
        split.Clock.Advance(TimeSpan.FromSeconds(5));
        split.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        var recoveries = new List<IOutbox.Call.Snapshot>();
        for (int i = 0; i < 10; i++)
        {
            split.Clock.Advance(TimeSpan.FromSeconds(1));
            if (i > 0)
            {
                // the next gap starts here, after session 2's checkpoint
                split.Alive(Harness.Live);
            }

            split.Unsubscribed(Harness.Live);
            recoveries.Add(split.LastSnapshot(Harness.Live));
            split.Complete(recoveries[^1], 1);
        }

        Assert.Equal(recoveries.Count, recoveries.Select(call => call.RequestId).Distinct().Count());
        // the last began after session 2's checkpoint
        Assert.True(
            recoveries[^1].After!.Value >
            DateTimeOffset.FromUnixTimeMilliseconds(split.Machine.Checkpoint(2, Harness.Live)));

        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);

        // the first's start is kept past the eight completed recoveries remembered
        Assert.Equal(recoveries[0].After, split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void AMergedRecordHoldsUntilTheLaterMark()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var first = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);
        split.Clock.Advance(TimeSpan.FromSeconds(15));
        split.Alive(Harness.Live);
        split.Unsubscribed(Harness.Live);
        var second = split.LastSnapshot(Harness.Live);
        Assert.NotEqual(first.RequestId, second.RequestId);
        split.Complete(second, 1);
        // session 2 takes an alive past the first's mark, not past the second's
        split.Clock.Advance(TimeSpan.FromSeconds(10));
        split.SessionAlive(2, Harness.Live);

        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);

        Assert.Equal(first.After, split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ALowPrioritySessionThatLosesItsQueueTwiceBeforeTheHighPriorityMarkerAsksOnceFromTheRecoverysStart()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        int asked = split.Snapshots(Harness.Live).Count;
        for (int loss = 0; loss < 2; loss++)
        {
            split.Machine.ChannelLost(2);
            split.Machine.ChannelReopened(2);
        }

        Assert.Equal(recovery.RequestId, split.Machine.InFlightRecovery(Harness.Live));

        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);

        Assert.Equal(asked + 1, split.Snapshots(Harness.Live).Count);
        Assert.Equal(recovery.After, split.LastSnapshot(Harness.Live).After);
        split.Complete(split.LastSnapshot(Harness.Live), 1);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
        // one repeat for both losses
        Assert.Equal(asked + 1, split.Snapshots(Harness.Live).Count);
    }

    [Fact]
    public void ASessionsOwnMessageOrAliveIsASampleOfTheProducersClockThatTheMarkCountsFrom()
    {
        foreach (bool alive in new[] { false, true })
        {
            var split = SplitFeed();
            split.Machine.Alive(Harness.Live, split.Now() - 10_000, split.FeedClock.Stamp(), true);
            var first = split.LastSnapshot(Harness.Live);
            if (alive)
            {
                split.SessionAlive(1, Harness.Live);
            }
            else
            {
                split.LiveMessage(1, Harness.Live, TimeSpan.Zero);
            }

            split.Complete(first, 1);
            split.Clock.Advance(TimeSpan.FromSeconds(16));
            split.Machine.Processed(2, Harness.Live, split.Now() - 1_000, split.FeedClock.Stamp(), 0);

            split.Machine.ChannelLost(2);
            split.Machine.ChannelReopened(2);

            // session 1's message or alive as the sample
            Assert.NotEqual(first.RequestId, split.LastSnapshot(Harness.Live).RequestId);
            Assert.Equal(first.After, split.LastSnapshot(Harness.Live).After);
        }
    }

    [Fact]
    public void AMessageSentBeforeAClockJumpedForwardDoesNotPassTheMarkOfARecoveryQueuedBehindIt()
    {
        long jump = (long)TimeSpan.FromHours(1).TotalMilliseconds;
        var split = SplitFeedRecoveringLivesOwnGap();
        var first = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);
        split.Clock.Advance(TimeSpan.FromSeconds(5));
        // the jump: stamped an hour ahead, marked at the producer's now by the alives of the last minute
        AheadAlive(split, jump, 0, false);
        var recovery = split.LastSnapshot(Harness.Live);
        Assert.NotEqual(first.RequestId, recovery.RequestId);
        long sentBefore = split.Now() + jump - 1_000;
        split.Complete(recovery, 1);

        // the minute is over: the dispatcher marks the live producer's stamps as they are
        for (int second = 1; second <= 70; second++)
        {
            split.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                AheadAlive(split, jump, jump, true);
            }
        }

        split.Machine.Processed(2, Harness.Live, sentBefore, sentBefore, split.FeedClock.Stamp(), 0);
        // session 2 has not taken what the recovery sent
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        Assert.NotEqual(recovery.RequestId, split.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(recovery.After, split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void AMessageSentBeforeAClockRanAheadAndSteppedBackDoesNotPassTheMarkOfARecoveryQueuedBehindIt()
    {
        foreach (long lead in new[]
                 {
                     (long)TimeSpan.FromMinutes(1).TotalMilliseconds,
                     (long)TimeSpan.FromHours(1).TotalMilliseconds
                 })
        {
            foreach (int delivered in new[] { 25, 35 })
            {
                string which = "a lead of " + lead + " ms, delivered " + delivered + " s after the completion";
                var split = new Harness();
                split.Open(1, MessageInterest.HighPriorityMessages);
                split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
                split.Start();
                split.BothUp(1);
                // the producer's clock runs ahead for longer than the dispatcher's minute; both sessions keep up
                for (int second = 1; second <= 70; second++)
                {
                    split.Clock.Advance(TimeSpan.FromSeconds(1));
                    if (second % 10 == 0)
                    {
                        AheadAlive(split, lead, lead, true);
                        foreach (int session in new[] { 1, 2 })
                        {
                            split.Machine.SessionAlive(
                                session,
                                Harness.Live,
                                split.Now() + lead,
                                Math.Min(split.Now() + lead, split.Now()),
                                split.FeedClock.Stamp(),
                                true);
                        }
                    }
                }

                long sentBeforeTheStep = split.Now() + lead - 1_000;
                // the step back: on time again, then unsubscribed, which asks for a recovery
                split.Clock.Advance(TimeSpan.FromSeconds(5));
                split.Alive(Harness.Live);
                split.Unsubscribed(Harness.Live);
                var recovery = split.LastSnapshot(Harness.Live);
                split.Clock.Advance(TimeSpan.FromSeconds(10));
                split.Alive(Harness.Live);
                split.Complete(recovery, 1);

                for (int second = 1; second <= delivered; second++)
                {
                    split.Clock.Advance(TimeSpan.FromSeconds(1));
                    if (second % 10 == 0)
                    {
                        split.Alive(Harness.Live);
                    }
                }

                split.Machine.Processed(2, Harness.Live, sentBeforeTheStep, split.Now(), split.FeedClock.Stamp(), 0);
                // session 2 has not taken what the recovery sent
                Assert.True(recovery.After == split.TimestampForRecovery(Harness.Live), which);
                split.Alive(Harness.Live);
                split.Machine.ChannelLost(2);
                split.Machine.ChannelReopened(2);
                Assert.True(recovery.RequestId != split.LastSnapshot(Harness.Live).RequestId, which);
                Assert.True(recovery.After == split.LastSnapshot(Harness.Live).After, which);
            }
        }
    }

    [Fact]
    public void ASteadilyDelayedAliveChannelDoesNotLetAMessageSentBeforeTheCompletionPassTheMark()
    {
        foreach (long delay in new[] { 12_000L, 15_000L })
        {
            string which = "alives " + delay + " ms late";
            var split = new Harness();
            split.Open(1, MessageInterest.HighPriorityMessages);
            split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
            split.Start();
            split.Alive(Harness.Pre);
            DelayedAlive(split, delay, true);
            split.Complete(split.LastSnapshot(Harness.Pre), 1);
            split.Complete(split.LastSnapshot(Harness.Live), 1);
            // session 2 takes the alives' copies past the first recoveries' marks
            for (int second = 1; second <= 60; second++)
            {
                split.Clock.Advance(TimeSpan.FromSeconds(1));
                if (second % 10 == 0)
                {
                    split.Alive(Harness.Pre);
                    DelayedAlive(split, delay, true);
                    split.Machine.SessionAlive(2, Harness.Live, split.Now() - delay, split.FeedClock.Stamp(), true);
                }
            }

            split.Clock.Advance(TimeSpan.FromSeconds(10));
            long lastStamp = split.Now() - delay;
            DelayedAlive(split, delay, false);
            var recovery = split.LastSnapshot(Harness.Live);
            // the completion, 21 or 24 s after the producer stamped the alive just taken
            split.Clock.Advance(TimeSpan.FromSeconds(9));
            split.Complete(recovery, 1);
            long sentBefore = split.Now();
            Assert.True(sentBefore - lastStamp == delay + 9_000, which);

            split.Machine.Processed(2, Harness.Live, sentBefore, split.FeedClock.Stamp(), 0);
            split.Machine.ChannelLost(2);
            split.Machine.ChannelReopened(2);
            // the recovery after session 2's loss
            Assert.True(recovery.RequestId != split.LastSnapshot(Harness.Live).RequestId, which);
            Assert.True(recovery.After == split.LastSnapshot(Harness.Live).After, which);
        }
    }

    [Fact]
    public void ABackloggedSampleStampedHigherDoesNotShortenTheHold()
    {
        long delay = 15_000;
        foreach (bool asAlive in new[] { false, true })
        {
            string which = asAlive ? "an alive copy" : "a live message";
            var split = new Harness();
            split.Open(1, MessageInterest.HighPriorityMessages);
            split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
            split.Start();
            split.Alive(Harness.Pre);
            DelayedAlive(split, delay, true);
            split.Complete(split.LastSnapshot(Harness.Pre), 1);
            split.Complete(split.LastSnapshot(Harness.Live), 1);
            for (int second = 1; second <= 60; second++)
            {
                split.Clock.Advance(TimeSpan.FromSeconds(1));
                if (second % 10 == 0)
                {
                    split.Alive(Harness.Pre);
                    DelayedAlive(split, delay, true);
                    split.Machine.SessionAlive(2, Harness.Live, split.Now() - delay, split.FeedClock.Stamp(), true);
                }
            }

            // T - 9 s: the alive stamped T - 24 s, unsubscribed, which asks for the recovery
            split.Clock.Advance(TimeSpan.FromSeconds(1));
            long completion = split.Now() + 9_000;
            DelayedAlive(split, delay, false);
            var recovery = split.LastSnapshot(Harness.Live);
            // T - 1 s: session 1 takes what was stamped T - 23 s
            split.Clock.Advance(TimeSpan.FromSeconds(8));
            long backlogged = completion - 23_000;
            if (asAlive)
            {
                split.Machine.SessionAlive(1, Harness.Live, backlogged, split.FeedClock.Stamp(), true);
            }
            else
            {
                split.Machine.Processed(1, Harness.Live, backlogged, split.FeedClock.Stamp(), 0);
            }

            split.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(completion, split.Now());
            split.Complete(recovery, 1);

            split.Machine.Processed(2, Harness.Live, completion - 500, split.FeedClock.Stamp(), 0);
            split.Machine.ChannelLost(2);
            split.Machine.ChannelReopened(2);
            // the recovery after session 2's loss, session 1 having taken the message or alive copy
            Assert.True(recovery.RequestId != split.LastSnapshot(Harness.Live).RequestId, which);
            Assert.True(recovery.After == split.LastSnapshot(Harness.Live).After, which);
        }
    }

    [Fact]
    public void AProducerClockSetBackByMoreThanTheMarginDoesNotLetAnOlderCheckpointPassTheMark()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        // session 2 takes alives while the recovery is on its way
        split.RunWithAlives(TimeSpan.FromSeconds(60));
        long checkpoint = split.Machine.Checkpoint(2, Harness.Live);
        // the producer's clock steps forty seconds back
        long now = split.Now();
        split.Machine.Alive(Harness.Live, now - 40_000, split.FeedClock.Stamp(), true);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        // the checkpoint is past the producer's now at the completion and the margin
        Assert.True(checkpoint > now - 40_000 + (long)split.ConfiguredSettings.MaxInactivity.TotalMilliseconds);

        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);

        // nothing session 2 took since was sent after what the recovery sent
        Assert.NotEqual(recovery.RequestId, split.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(recovery.After, split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ALaneThatTookMoreThanTheAliveChannelSawIsHeldUntilItsCheckpointPassesTheMarkToo()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        // the alive channel takes a subscribed alive, then none for longer than the margin, while session 2 takes
        // live messages: its checkpoint is ahead of everything the alive channel saw
        split.Clock.Advance(TimeSpan.FromSeconds(55));
        split.Alive(Harness.Live);
        long safePoint = split.Now();
        split.Clock.Advance(TimeSpan.FromSeconds(25));
        split.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        long checkpoint = split.Machine.Checkpoint(2, Harness.Live);
        // the lane's checkpoint is past the margin from the alive channel's marks
        Assert.True(checkpoint > safePoint + (long)split.ConfiguredSettings.MaxInactivity.TotalMilliseconds);
        // the producer's clock steps back to the safe point: its now and the last alive's mark lie there
        split.Machine.Alive(Harness.Live, safePoint, split.FeedClock.Stamp(), true);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);

        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);

        Assert.True(DateTimeOffset.FromUnixTimeMilliseconds(safePoint) > recovery.After!.Value);
        // what session 2 took is before the mark: the recovery's payload may be queued behind it
        Assert.NotEqual(recovery.RequestId, split.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(recovery.After, split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ARecoveryTheLowPrioritySessionPassedTheMarkOfIsNotAskedForAgainWithALaterOne()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var first = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);
        // session 2 takes alives past the first one's mark
        split.RunWithAlives(TimeSpan.FromSeconds(60));
        Assert.True(
            DateTimeOffset.FromUnixTimeMilliseconds(split.Machine.Checkpoint(2, Harness.Live)) > first.After!.Value);
        // a later recovery, whose mark session 2 has not passed
        split.Clock.Advance(TimeSpan.FromSeconds(5));
        split.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        split.Unsubscribed(Harness.Live);
        var second = split.LastSnapshot(Harness.Live);
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.True(second.After!.Value > first.After!.Value);
        split.Complete(second, 1);

        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);

        // what session 2 took of the first is not in its queue any more
        Assert.NotEqual(second.RequestId, split.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(second.After, split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void AMessageOfARecoveryWhoseSnapshotCompleteWasSeenHoldsTheSessionThatTookItOnly()
    {
        var split = SplitFeedWithTwoLowPrioritySessions(false);
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        split.RunWithAlives(TimeSpan.FromSeconds(40));

        split.Machine.Processed(2, Harness.Live, split.Now(), split.FeedClock.Stamp(), recovery.RequestId);

        // session 2 still held it
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));
        long checkpoint = split.Machine.Checkpoint(3, Harness.Live);
        split.Machine.ChannelLost(3);
        split.Machine.ChannelReopened(3);
        // session 3 took all of it before the alives it took since
        Assert.NotEqual(recovery.RequestId, split.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void AMessageOfARecoveryCompletedWithoutASnapshotCompleteHoldsEverySession()
    {
        var split = SplitFeedWithTwoLowPrioritySessions(true);
        var recovery = split.LastSnapshot(Harness.Live);
        Assert.Equal(0, split.Machine.InFlightRecovery(Harness.Live));
        split.RunWithAlives(TimeSpan.FromMinutes(6));

        split.Machine.Processed(2, Harness.Live, split.Now(), split.FeedClock.Stamp(), recovery.RequestId);

        split.Machine.ChannelLost(3);
        split.Machine.ChannelReopened(3);
        // it is still being published: session 3 may still get its part
        Assert.NotEqual(recovery.RequestId, split.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(recovery.After, split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ARecoveryCompletedOnTheApisAnswerIsHeldWhileItsSnapshotMayStillBePublished()
    {
        var split = SplitFeedWhoseHighPrioritySessionClosed();
        var recovery = split.LastSnapshot(Harness.Live);
        // alives go on in session 2's queue, ahead of a snapshot the API publishes later than its answer
        split.RunWithAlives(TimeSpan.FromSeconds(60));

        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);

        Assert.NotEqual(recovery.RequestId, split.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(recovery.After, split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ADiscardOfACompletedRecoveryToldAgainAsksForNothingMoreThanTheFirstTime()
    {
        var split = SplitFeed();
        split.BothUp(1);
        var recovered = split.LastSnapshot(Harness.Live);
        split.Machine.RecoveryDiscarded(2, Harness.Live, recovered.RequestId);
        var again = split.LastSnapshot(Harness.Live);
        Assert.Equal(2, split.Snapshots(Harness.Live).Count);

        // the dispatcher forgot it among eight others, and tells it again while the retry is in flight
        split.Machine.RecoveryDiscarded(2, Harness.Live, recovered.RequestId);
        split.Complete(again, 1);
        // the retry covers both
        Assert.Equal(2, split.Snapshots(Harness.Live).Count);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));

        // and once more after the retry completed
        split.Machine.RecoveryDiscarded(2, Harness.Live, recovered.RequestId);
        Assert.Equal(2, split.Snapshots(Harness.Live).Count);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ADiscardToldWhileTheRecoveryWasInFlightAndAgainOnceItCompletedAsksForItOnce()
    {
        var split = SplitFeed();
        split.Alive(Harness.Live);
        var first = split.LastSnapshot(Harness.Live);
        split.Accept(first);
        split.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);
        split.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);
        var again = split.LastSnapshot(Harness.Live);
        Assert.Equal(2, split.Snapshots(Harness.Live).Count);

        split.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);
        split.Complete(again, 1);
        // the retry covers both
        Assert.Equal(2, split.Snapshots(Harness.Live).Count);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ClosingTheLastSessionWhileTheConnectionIsDownKeepsTheProducerDownUntilItIsBack()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Machine.ConnectionDown();
        feed.Close(1);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        feed.Machine.ConnectionUp();
        // no session misses anything
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void ARecoveryThatFailsWithNothingLeftToRecoverBringsTheProducerUp()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Open(2, MessageInterest.PrematchMessagesOnly);
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        // the session it was for closes while it is in flight, then it is refused
        feed.Close(2);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        feed.Refuse(recovery);
        // nothing left missing
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void ASessionClosingBeforeTheApiAnswersLeavesTheAnswerToDecide()
    {
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.Alive(Harness.Pre);
        var accepted = feed.LastSnapshot(Harness.Pre);
        feed.Alive(Harness.Live);
        var refused = feed.LastSnapshot(Harness.Live);
        // the only session that takes snapshot completes closes while both requests wait for the API
        feed.Close(1);
        // no snapshot complete, no answer yet
        Assert.Equal(0, feed.Counters.Completed());
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));

        feed.Accept(accepted);
        // accepted, with nothing to wait for
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        feed.Refuse(refused);
        // refused
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(1, feed.Counters.Completed());
        Assert.Equal(1, feed.Counters.Failed());
        Assert.False(feed.Producers.GetProducer(Harness.Live)!.GetRecoveryInfo()!.Successful);
    }

    [Fact]
    public void ASessionThatOpensStartsFromTheProducersRecoveryPointAndAsksForARecovery()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromMinutes(1));
        long t = feed.Now();
        feed.Machine.Processed(1, Harness.Pre, t - 5_000, Stamp.Of(t), 0);

        feed.Open(2, MessageInterest.PrematchMessagesOnly);
        feed.Alive(Harness.Pre);
        Assert.Equal(t - 5_000, feed.Machine.Checkpoint(2, Harness.Pre));
        // not received
        Assert.Equal(-1, feed.Machine.Checkpoint(2, Harness.Live));
        Assert.Equal(StatusCause.SessionOpened, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(t - 5_000), recovery.After);
        feed.Accept(recovery);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        // waiting for the new session
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        feed.Machine.SnapshotComplete(2, Harness.Pre, recovery.RequestId);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void ASessionThatSawTheSnapshotCompleteAndClosedStillCompletesIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        // quicker than the API's answer, as a snapshot complete may be
        feed.Machine.SnapshotComplete(2, Harness.Pre, recovery.RequestId);
        feed.Close(1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void ASessionsCheckpointIsTheMostRecentLiveMessageOrSubscribedAliveItFinished()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        long requestedAt = feed.Now();
        // having seen the snapshot complete, it has everything up to the request
        Assert.Equal(requestedAt, feed.Machine.Checkpoint(1, Harness.Pre));

        feed.Clock.Advance(TimeSpan.FromMinutes(1));
        long t = feed.Now();
        feed.Machine.Processed(1, Harness.Pre, t - 10_000, Stamp.Of(t), 0);
        Assert.Equal(t - 10_000, feed.Machine.Checkpoint(1, Harness.Pre));
        feed.Machine.Processed(1, Harness.Pre, t - 50_000, Stamp.Of(t), 0);
        // an older message
        Assert.Equal(t - 10_000, feed.Machine.Checkpoint(1, Harness.Pre));
        feed.Machine.Processed(1, Harness.Pre, t, Stamp.Of(t), feed.LastSnapshot(Harness.Pre).RequestId);
        // a snapshot message
        Assert.Equal(t - 10_000, feed.Machine.Checkpoint(1, Harness.Pre));
        feed.Machine.SessionAlive(1, Harness.Pre, t - 5_000, Stamp.Of(t), false);
        // an unsubscribed alive
        Assert.Equal(t - 10_000, feed.Machine.Checkpoint(1, Harness.Pre));
        feed.Machine.SessionAlive(1, Harness.Pre, t - 5_000, Stamp.Of(t), true);
        // a subscribed alive
        Assert.Equal(t - 5_000, feed.Machine.Checkpoint(1, Harness.Pre));
        // the other producer
        Assert.Equal(requestedAt, feed.Machine.Checkpoint(1, Harness.Live));
    }

    [Fact]
    public void ASnapshotCompleteQuickerThanTheApisAnswerCompletesTheRecovery()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.True(feed.Producers.GetProducer(Harness.Pre)!.GetRecoveryInfo()!.Successful);
        feed.Accept(recovery);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void AStampFarPastTheSdksClockDoesNotCountForTheMark()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.Processed(1, Harness.Live, long.MaxValue - 1, split.FeedClock.Stamp(), 0);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);

        split.Machine.Processed(2, Harness.Live, split.Now(), split.FeedClock.Stamp(), 0);
        // a message sent before the completion
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));

        split.Clock.Advance(TimeSpan.FromSeconds(21));
        split.Alive(Harness.Live);
        split.Machine.Processed(1, Harness.Live, split.Now(), split.FeedClock.Stamp(), 0);
        split.Machine.Processed(2, Harness.Live, split.Now(), split.FeedClock.Stamp(), 0);
        // one sent past the margin
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(split.Now()),
            split.TimestampForRecovery(Harness.Live));
    }

    [Fact]
    public void AStampFarPastTheSdksClockTakenByALaneReleasesNoLaterHold()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        long farAhead = split.Now() + (long)TimeSpan.FromDays(2).TotalMilliseconds;
        split.Machine.Processed(2, Harness.Live, farAhead, split.Now(), split.FeedClock.Stamp(), 0);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);

        split.Machine.Processed(2, Harness.Live, split.Now(), split.FeedClock.Stamp(), 0);
        // a message sent before the completion, after the bad stamp
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));
    }

    [Fact]
    public void AnAliveSayingAProducerStillDownIsUnsubscribedRaisesOnlyTheCauseEvent()
    {
        // down, and for the same public reason, so 0.0.x's callback hears nothing
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Pre);
        // alives change no status
        Assert.Empty(feed.Statuses);
        feed.Unsubscribed(Harness.Pre);
        // events for 0.0.x's callback
        Assert.Empty(feed.PublicStatuses);
        Assert.Equal(
            new[] { StatusCause.Unsubscribed },
            feed.Statuses.Select(change => change.Cause).ToArray());
        feed.Unsubscribed(Harness.Pre);
        // the same cause again
        Assert.Single(feed.Statuses);
        // the recovery still asked for, and joined
        Assert.Single(feed.Snapshots(Harness.Pre));
    }

    [Fact]
    public void CausesSharingAPublicReasonRaiseOnePublicEventAndACauseEventEach()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int publicBefore = feed.PublicStatuses.Count;
        int causesBefore = feed.Statuses.Count;
        feed.Unsubscribed(Harness.Pre);
        feed.Machine.ChannelLost(1);
        // down, for OTHER, once
        Assert.Equal(
            new[] { StatusCause.Unsubscribed },
            feed.PublicStatuses.Skip(publicBefore)
                .Where(change => change.ProducerId == Harness.Pre)
                .Select(change => change.Cause)
                .ToArray());
        Assert.Equal(
            new[] { StatusCause.Unsubscribed, StatusCause.ChannelLost },
            feed.Statuses.Skip(causesBefore)
                .Where(change => change.ProducerId == Harness.Pre)
                .Select(change => change.Cause)
                .ToArray());

        // another public reason: both events
        for (int second = 0; second < 21; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(
            new[]
            {
                StatusCause.FirstRecoveryCompleted,
                StatusCause.Unsubscribed,
                StatusCause.ChannelLost,
                StatusCause.AliveIntervalViolation
            },
            feed.Statuses
                .Where(change => change.ProducerId == Harness.Pre)
                .Select(change => change.Cause)
                .ToArray());
        Assert.Equal(
            new[]
            {
                ProducerStatusReason.UpFirstRecoveryCompleted,
                ProducerStatusReason.DownOther,
                ProducerStatusReason.DownAliveIntervalViolation
            },
            feed.PublicStatuses
                .Where(change => change.ProducerId == Harness.Pre)
                .Select(change => change.Reason())
                .ToArray());
    }

    [Fact]
    public void AMessageStampedAheadOfItsProducerMovesTheCheckpointOnlyToTheMarkItIsGiven()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Clock.Advance(TimeSpan.FromMinutes(1));
        long t = feed.Now();
        long tenMinutesAhead = t + (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        feed.Machine.Processed(1, Harness.Pre, tenMinutesAhead, t, Stamp.Of(t), 0);
        Assert.Equal(t, feed.Machine.Checkpoint(1, Harness.Pre));

        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Machine.ConnectionDown();
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Machine.ConnectionUp();
        feed.Alive(Harness.Pre);
        // the last real stamp, not the request's time
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(t), feed.LastSnapshot(Harness.Pre).After);
        // what the client reads of the producer is the message's own stamp
        Assert.Equal(
            tenMinutesAhead,
            feed.Producers.GetProducer(Harness.Pre)!.GetLastProcessedMessageGenTimestamp());
    }

    [Fact]
    public void AnAliveOfTheSessionStampedAheadOfItsProducerMovesTheCheckpointOnlyToTheMarkItIsGiven()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Clock.Advance(TimeSpan.FromMinutes(1));
        long t = feed.Now();
        feed.Machine.SessionAlive(1, Harness.Pre, t + (long)TimeSpan.FromMinutes(10).TotalMilliseconds, t, Stamp.Of(t), true);
        Assert.Equal(t, feed.Machine.Checkpoint(1, Harness.Pre));

        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Machine.ConnectionDown();
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Machine.ConnectionUp();
        feed.Alive(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(t), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void AnAliveStampedAheadOfItsProducerMovesTheSafePointOnlyToTheMarkItIsGiven()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Clock.Advance(TimeSpan.FromMinutes(1));
        long t = feed.Now();
        feed.Machine.Alive(Harness.Pre, t + 600_000, t, feed.FeedClock.Stamp(), true);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Unsubscribed(Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        // the producer's gap starts at the last safe point, which is the mark
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(t),
            feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void AnAliveStampedBeforeTheProducerClockSteppedBackQueuedAheadOfTheRecoveryDoesNotPassTheMark()
    {
        var split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        // the alive channel takes live's alives for a minute, while session 2 lags and takes none of them
        for (int second = 1; second <= 60; second++)
        {
            split.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                split.Alive(Harness.Live);
            }
        }

        long queuedAlive = split.Now() - 5_000;
        // the producer's clock steps forty seconds back; the recovery completes on session 1's marker
        split.Clock.Advance(TimeSpan.FromSeconds(5));
        split.Machine.Alive(Harness.Live, split.Now() - 40_000, split.FeedClock.Stamp(), true);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);

        // session 2 takes an alive sent before the step, which was queued ahead of what the recovery sent
        split.Machine.SessionAlive(2, Harness.Live, queuedAlive, split.FeedClock.Stamp(), true);

        // session 2 has not taken what the recovery sent
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));
    }

    [Fact]
    public void AnUnsubscribedAliveBeforeTheProducerTookTheRecoveryJoinsItAndAsksForOneMoreAfterIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        // sent before the API had answered: the producer may not have seen the request yet
        feed.Unsubscribed(Harness.Pre);
        feed.Accept(recovery);
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        // one more
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void AnUnsubscribedAliveReceivedBeforeTheApisAnswerAndHandledAfterItJoinsTheRecovery()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        long receivedEarlier = feed.Now() + 1_000;
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.Accept(recovery);
        // alives reach the actor apart from the answers: this one was received before the answer
        feed.Machine.Alive(Harness.Pre, receivedEarlier, Stamp.Of(receivedEarlier), false);
        // joined, not given up
        Assert.Equal(recovery.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(0, feed.Counters.Abandoned());
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        // one more
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void AnUnsubscribedAliveRecoversFromTheLastSubscribedOneEvenWithSessionsBehind()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromMinutes(1));
        // the alive channel has seen these two; the session has not finished either yet
        long lastWhileUp = feed.Now() - 2_000;
        feed.Machine.Alive(Harness.Pre, lastWhileUp, Stamp.Of(feed.Now()), true);
        feed.Machine.Alive(Harness.Pre, lastWhileUp + 1_000, Stamp.Of(feed.Now()), false);

        var down = feed.LastStatus(Harness.Pre)!;
        Assert.True(down.Down);
        Assert.Equal(StatusCause.Unsubscribed, down.Cause);
        Assert.Equal(ProducerStatusReason.DownOther, down.Reason());
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastWhileUp), recovery.After);

        feed.Complete(recovery, 1);
        var back = feed.LastStatus(Harness.Pre)!;
        Assert.False(back.Down);
        Assert.Equal(StatusCause.RecoveryCompleted, back.Cause);
        Assert.Equal(ProducerStatusReason.UpReturnedFromInactivity, back.Reason());
    }

    [Fact]
    public void NothingIsAskedForBeforeStartOrWithoutASessionToReceiveIt()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Alive(Harness.Pre);
        // before start
        Assert.Empty(feed.Calls);
        feed.Start();
        feed.Alive(Harness.Live);
        // no session takes the live producer
        Assert.Empty(feed.Snapshots(Harness.Live));
        feed.Alive(Harness.Pre);
        Assert.Single(feed.Snapshots(Harness.Pre));
    }

    [Fact]
    public void TheFirstSessionsSnapshotCompleteSaysTheApiTookARecoveryWhateverItAnswersLater()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        var refusedLate = feed.LastSnapshot(Harness.Pre);
        var acceptedLate = feed.LastSnapshot(Harness.Live);
        feed.Machine.SnapshotComplete(1, Harness.Pre, refusedLate.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, acceptedLate.RequestId);
        feed.Refuse(refusedLate);
        feed.Accept(acceptedLate);
        // a refusal after the snapshot complete
        Assert.Equal(0, feed.Counters.Failed());
        // nothing asked for again
        Assert.Single(feed.Snapshots(Harness.Pre));
        Assert.True(feed.Producers.GetProducer(Harness.Pre)!.GetRecoveryInfo()!.Successful);
        // waiting for session 2
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        feed.Machine.SnapshotComplete(2, Harness.Pre, refusedLate.RequestId);
        feed.Machine.SnapshotComplete(2, Harness.Live, acceptedLate.RequestId);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void TriggersWhileARecoveryIsInFlightJoinItAndWhatOpenedSinceAsksForOneMore()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        // before the producer took the request: it may not have seen it yet
        feed.Unsubscribed(Harness.Pre);
        feed.Alive(Harness.Pre);
        feed.Accept(recovery);
        // another session's gap: the producer still has what the recovery is sending
        feed.Open(2, MessageInterest.AllMessages);
        feed.Advance(TimeSpan.FromSeconds(5));
        // one in flight at a time
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);

        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        var more = feed.LastSnapshot(Harness.Pre);
        // one more, for what opened since it was asked for
        Assert.NotEqual(recovery.RequestId, more.RequestId);
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));

        feed.Complete(more, 1, 2);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
    }

    // ---- our own rules

    [Theory]
    [InlineData(600_000, 0, 0)]
    [InlineData(600_000, -3_000, -3_000)]
    [InlineData(-5_000, 2_000, 0)]
    public void ASessionsCheckpointMovesToTheMarkButNotPastTheReceipt(long stamped, long marked, long expected)
    {
        var byMessage = Harness.UpWith(MessageInterest.AllMessages);
        byMessage.Clock.Advance(TimeSpan.FromMinutes(1));
        long t = byMessage.Now();
        byMessage.Machine.Processed(1, Harness.Pre, t + stamped, t + marked, Stamp.Of(t), 0);
        Assert.Equal(t + expected, byMessage.Machine.Checkpoint(1, Harness.Pre));

        var byAlive = Harness.UpWith(MessageInterest.AllMessages);
        byAlive.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(t, byAlive.Now());
        byAlive.Machine.SessionAlive(1, Harness.Pre, t + stamped, t + marked, Stamp.Of(t), true);
        Assert.Equal(t + expected, byAlive.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void ASessionOpenedDuringARecoveryKeepsItsGapWhenTheRecoveryCompletes()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Accept(first);
        // the only gap the recovery in flight does not cover
        feed.Open(2, MessageInterest.AllMessages);

        feed.Machine.SnapshotComplete(1, Harness.Pre, first.RequestId);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);

        feed.Complete(second, 1, 2);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void AGapOpenedAfterARecoveryGivenUpDoesNotAskForItsFullSnapshotAgain()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Live);
        var first = feed.LastSnapshot(Harness.Live);
        // session 1 closes before the API's answer: the recovery stays in flight, waiting for nobody
        feed.Close(1);
        // a session opened now starts from the last subscribed alive, which the recovery does not cover
        feed.Open(2, MessageInterest.AllMessages);
        // the connection goes, and the recovery with it
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();

        var next = feed.LastSnapshot(Harness.Live);
        Assert.NotEqual(first.RequestId, next.RequestId);
        // from session 2's gap, not a full snapshot
        Assert.NotNull(next.After);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Machine.Checkpoint(2, Harness.Live)), next.After);
    }

    [Fact]
    public void ALostQueueOfAFullSnapshotRecoveryAsksForAFullSnapshotAgain()
    {
        var feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromHours(1)));
        // the client's start is too old for the producer's window: its first recovery must be a full snapshot
        Assert.Throws<ArgumentException>(() => feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, feed.Now() - (long)TimeSpan.FromDays(4).TotalMilliseconds));
        feed.Open(new SessionInfo(1, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.Alive(Harness.Live);
        var first = feed.LastSnapshot(Harness.Live);
        Assert.Null(first.After);
        feed.Accept(first);
        // the session takes no snapshot complete: the recovery completes on the acceptance, and its payload may
        // still be in the session's queue
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));

        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);

        var next = feed.LastSnapshot(Harness.Live);
        Assert.NotEqual(first.RequestId, next.RequestId);
        // what the full snapshot sent went with the queue: asked for as a full snapshot again
        Assert.Null(next.After);
    }

    [Fact]
    public void AMarkerOfASessionTheRecoveryDoesNotWaitForSaysTheApiTookItButCompletesNothing()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        // opened after the request, so the recovery does not wait for it
        feed.Open(2, MessageInterest.AllMessages);

        feed.Machine.SnapshotComplete(2, Harness.Pre, first.RequestId);
        Assert.True(feed.Producers.GetProducer(Harness.Pre)!.GetRecoveryInfo()!.Successful);
        Assert.Equal(first.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        // a refusal after the marker fails nothing
        feed.Refuse(first);
        Assert.Equal(0, feed.Counters.Failed());
        Assert.Equal(first.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));

        feed.Machine.SnapshotComplete(1, Harness.Pre, first.RequestId);
        // the next one, for the gap of session 2
        Assert.NotEqual(first.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void AMarkerOfAnUnknownSessionDoesNotSayTheApiTookTheRecovery()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);

        feed.Machine.SnapshotComplete(7, Harness.Pre, first.RequestId);

        Assert.Null(feed.Producers.GetProducer(Harness.Pre)!.GetRecoveryInfo());
    }

    [Fact]
    public void ARecoveryIsAskedForOnlyOnceTheConnectionIsUp()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Machine.Start();
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(feed.Calls);

        feed.Machine.ConnectionUp();

        Assert.Single(feed.Snapshots(Harness.Pre));
    }

    [Fact]
    public void AQueueLostAfterACompletionAsksFromTheCheckpointBeforeItWhileAnEarlierDeliveryMayBeUnhandled()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        var handled = feed.Clock.GetUtcNow();
        feed.Clock.Advance(TimeSpan.FromSeconds(3));
        feed.Unsubscribed(Harness.Live);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));

        // the machine has handled nothing the session took since the completion: the queue may hold what came before it
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);

        Assert.Equal(handled, feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void AQueueLostAfterADeliveryTakenSinceTheCompletionAsksFromThatDelivery()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        feed.Clock.Advance(TimeSpan.FromSeconds(3));
        feed.Unsubscribed(Harness.Live);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        var handled = feed.Clock.GetUtcNow();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));

        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);

        Assert.Equal(handled, feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ADeliveryTakenInTheMillisecondOfACompletionCountsAsTakenBeforeIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        var handled = feed.Clock.GetUtcNow();
        feed.Clock.Advance(TimeSpan.FromSeconds(3));
        feed.Unsubscribed(Harness.Live);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        feed.LiveMessage(1, Harness.Live, TimeSpan.FromSeconds(3));

        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);

        Assert.Equal(handled, feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void AQueueLostAfterMoreThanEightCompletionsStillAsksFromTheCheckpointBeforeTheFirst()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        var handled = feed.Clock.GetUtcNow();
        for (int completion = 0; completion < 10; completion++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            feed.Alive(Harness.Live);
            feed.Unsubscribed(Harness.Live);
            feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        }

        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);

        Assert.Equal(12, feed.Snapshots(Harness.Live).Count);
        Assert.Equal(handled, feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ASafePointIsTheMarkOfTheAliveAlsoWhenItIsEarlierThanTheReceipt()
    {
        var up = Harness.UpWith(MessageInterest.AllMessages);
        up.Clock.Advance(TimeSpan.FromMinutes(1));
        long t = up.Now();
        up.Machine.Alive(Harness.Pre, t - 1_000, t - 3_000, up.FeedClock.Stamp(), true);
        up.Clock.Advance(TimeSpan.FromSeconds(10));

        up.Unsubscribed(Harness.Pre);

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(t - 3_000), up.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void WithNoSubscribedAliveYetAnUnsubscribedOneAfterARecoveryAsksAgainFromTheFirstAlive()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        long firstAlive = feed.Now();
        feed.Unsubscribed(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));

        // the producer lost the subscription somewhere between the recovery and this alive
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Unsubscribed(Harness.Pre);

        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(firstAlive), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void ASilenceOfAProducerNeverSubscribedAsksFromTheFirstAlive()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        long firstAlive = feed.Now();
        feed.Unsubscribed(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        // the last alive before the silence is not the first one
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Unsubscribed(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Assert.False(feed.LastStatus(Harness.Pre)!.Down);

        for (int second = 0; second < 21; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(StatusCause.AliveIntervalViolation, feed.LastStatus(Harness.Pre)!.Cause);
        // no recovery without an alive
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);

        feed.Alive(Harness.Pre);
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(firstAlive), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void AnUnsubscribedAliveStampedBeforeTheFirstAsksFromItsOwnStamp()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        long earlier = feed.Now() - 5_000;
        feed.Unsubscribed(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Unsubscribed(Harness.Pre);
        feed.Accept(feed.LastSnapshot(Harness.Pre));

        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Machine.Alive(Harness.Pre, earlier, feed.FeedClock.Stamp(), false);
        // given up, the next alive asks
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        // the clock this alive shows is past both, so it caps neither
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Unsubscribed(Harness.Pre);

        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(earlier), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void AnAliveStampedNextToNothingHidesNoLaterLossOfTheSubscription()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Machine.Start();
        feed.Unsubscribed(Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        // places the first alive before 1970
        feed.Machine.Alive(Harness.Pre, 1, feed.FeedClock.Stamp(), false);
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.Machine.ConnectionUp();
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));

        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        long again = feed.Now();
        feed.Unsubscribed(Harness.Pre);

        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(again), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void AnUnsubscribedAliveAsksFromTheSubscribedAliveNotTheFirst()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Unsubscribed(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        long subscribed = feed.Now();
        feed.Alive(Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Unsubscribed(Harness.Pre);

        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(subscribed), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void ASilenceWithNoAliveHandledOpensNoGap()
    {
        long from = feed.Now() - 600_000;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        for (int second = 0; second < 21; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        feed.Alive(Harness.Pre);

        Assert.Single(feed.Snapshots(Harness.Pre));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void AfterAnAcceptedRecoveryAnUnsubscribedAliveMakesTheNextRequestWaitForTheNextAlive()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        long lastSubscribed = feed.Now();
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Unsubscribed(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), first.After);
        feed.Accept(first);
        feed.Unsubscribed(Harness.Pre);
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);

        feed.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);

        feed.Alive(Harness.Pre);
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(first.After, second.After);
    }

    [Fact]
    public void AFailedRequestIsAskedForAgainAfterFiveSecondsDoubledEachTime()
    {
        var feed = new Harness(Harness.Settings(TimeSpan.FromMinutes(10)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first);

        feed.Advance(TimeSpan.FromSeconds(4));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.Advance(TimeSpan.FromSeconds(1));
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.Refuse(second);

        feed.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.Advance(TimeSpan.FromSeconds(1));
        var third = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(second.RequestId, third.RequestId);
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
        feed.Refuse(third);

        feed.Advance(TimeSpan.FromSeconds(19));
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(3, feed.Counters.Reissued());
    }

    [Theory]
    [InlineData(120_000, 300_000, "no snapshot complete within PT2M")]
    [InlineData(1_500, 300_000, "no snapshot complete within PT1.5S")]
    [InlineData(600_000, 180_000, "no snapshot complete, nor anything on its way, within PT3M")]
    [InlineData(600_000, 1_500, "no snapshot complete, nor anything on its way, within PT1.5S")]
    public void ATimeoutLogsItsDurationAsJavaDoes(long maxRecoveryMillis, long snapshotCompleteMillis, string reason)
    {
        var feed = new Harness(Harness.Settings(
            TimeSpan.FromMilliseconds(maxRecoveryMillis),
            TimeSpan.FromMilliseconds(snapshotCompleteMillis)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(Math.Min(maxRecoveryMillis, snapshotCompleteMillis) + 1_000));

        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains(
                "failed, " + reason + "; asked for again in 5000 ms",
                StringComparison.Ordinal));
    }

    [Fact]
    public void ASilentProducerGivesUpAnAcceptedRecoveryAndAsksAgainFromNoLaterAtItsNextAlive()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Unsubscribed(Harness.Pre);
        var lost = feed.LastSnapshot(Harness.Pre);
        feed.Accept(lost);
        for (int second = 0; second < 21; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        var down = feed.LastStatus(Harness.Pre)!;
        Assert.True(down.Down);
        Assert.Equal(StatusCause.AliveIntervalViolation, down.Cause);
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Contains(lost.RequestId, feed.Cancelled);
        Assert.Equal(1, feed.Counters.Abandoned());
        Assert.Equal(0, feed.Counters.Failed());
        // not without an alive
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);

        feed.Alive(Harness.Pre);
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
        Assert.NotEqual(lost.RequestId, again.RequestId);
        Assert.True(again.After <= lost.After);
        feed.Complete(again, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void AnAcceptedRecoveryWhoseLastAwaitedSessionClosesBeforeAnySnapshotCompleteStillCompletes()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));

        feed.Close(1);

        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(1, feed.Counters.Completed());
        Assert.Equal(0, feed.Counters.Abandoned());
    }

    [Fact]
    public void ASessionThatSawTheSnapshotCompleteAndClosedFirstStillCompletesOnTheOtherSessionsMarker()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Machine.SnapshotComplete(2, Harness.Pre, recovery.RequestId);

        feed.Close(2);

        // session 1 has not seen its marker yet
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(0, feed.Counters.Completed());
        Assert.Equal(recovery.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));

        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);

        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(1, feed.Counters.Completed());
    }

    [Fact]
    public void ThePublishedResumePointWhileAFullSnapshotIsOwedIsZeroOrTheTimedStartWithAnInitialInterval()
    {
        foreach (TimeSpan? interval in new TimeSpan?[] { null, TimeSpan.FromHours(1) })
        {
            var feed = new Harness(interval == null ? Harness.Settings() : Harness.WithInitialSnapshotInterval(interval));
            long from = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
            feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
            // too old for the producer's window: its first recovery owes a full snapshot
            Assert.Throws<ArgumentException>(() => feed.Producers.SetProducerRecoveryFromTimestamp(
                Harness.Pre, feed.Now() - (long)TimeSpan.FromDays(4).TotalMilliseconds));
            feed.Open(1, MessageInterest.AllMessages);
            feed.Start();
            feed.Alive(Harness.Pre);
            Assert.Null(feed.LastSnapshot(Harness.Pre).After);

            if (interval == null)
            {
                Assert.Null(feed.TimestampForRecovery(Harness.Pre));
            }
            else
            {
                // 0 would be read as a cold start by a restart
                Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.TimestampForRecovery(Harness.Pre));
            }
        }
    }

    [Theory]
    [InlineData(60_000, 300_000)]
    [InlineData(300_000, 60_000)]
    public void ARecoveryWithoutASnapshotCompleteTimesOutJustPastItsDeadlineAndAsksAgainFromNoLater(
        long maxRecoveryMillis, long snapshotCompleteMillis)
    {
        var feed = new Harness(Harness.Settings(
            TimeSpan.FromMilliseconds(maxRecoveryMillis),
            TimeSpan.FromMilliseconds(snapshotCompleteMillis)));
        feed.Open(new SessionInfo(1, MessageInterest.LiveMessagesOnly, false));
        feed.Open(2, MessageInterest.LiveMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Live);
        feed.Complete(feed.LastSnapshot(Harness.Live), 2);
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(1);
        feed.Machine.ChannelReopened(2);
        var recovery = feed.LastSnapshot(Harness.Live);
        Assert.Null(recovery.After);
        feed.Accept(recovery);
        Assert.Equal(recovery.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        int asked = feed.Snapshots(Harness.Live).Count;

        long deadline = Math.Min(maxRecoveryMillis, snapshotCompleteMillis);
        int seconds = (int)(deadline / 1_000);
        for (int second = 1; second <= seconds; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Live);
            }

            feed.Machine.Tick();
        }

        // not one millisecond earlier
        Assert.Equal(recovery.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.Equal(0, feed.Counters.TimedOut());
        Assert.Equal(asked, feed.Snapshots(Harness.Live).Count);

        feed.Clock.Advance(TimeSpan.FromMilliseconds(1));
        feed.Machine.Tick();

        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.Equal(1, feed.Counters.TimedOut());
        Assert.Contains(recovery.RequestId, feed.Cancelled);
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.False(feed.Producers.GetProducer(Harness.Live)!.GetRecoveryInfo()!.Successful);
        Assert.Equal(asked, feed.Snapshots(Harness.Live).Count);
        // the low priority session with the gap at 0 closes, leaving only the later gap
        feed.Close(1);

        for (int second = 1; second <= 4; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            feed.Machine.Tick();
        }

        Assert.Equal(asked, feed.Snapshots(Harness.Live).Count);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.Tick();

        Assert.Equal(asked + 1, feed.Snapshots(Harness.Live).Count);
        var again = feed.LastSnapshot(Harness.Live);
        Assert.NotEqual(recovery.RequestId, again.RequestId);
        // from no later than before: a full snapshot again
        Assert.Null(again.After);
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Theory]
    [InlineData(60_000, 300_000, "no snapshot complete within")]
    [InlineData(300_000, 60_000, "nor anything on its way, within")]
    public void ARecoveryTimedOutByAnEarlierTickWaitsItsWholeBackoffFromNow(
        long maxRecoveryMillis, long snapshotCompleteMillis, string reason)
    {
        var feed = new Harness(Harness.Settings(
            TimeSpan.FromMilliseconds(maxRecoveryMillis),
            TimeSpan.FromMilliseconds(snapshotCompleteMillis)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(recovery.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));

        // the tick judges by a time 30 s before now, still past the recovery's deadline
        feed.Clock.Advance(TimeSpan.FromSeconds(60 + 31));
        long now = feed.Now();
        feed.Alive(Harness.Pre);
        feed.Machine.Tick(now - 30_000);

        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(1, feed.Counters.Failed());
        Assert.Equal(1, feed.Counters.TimedOut());
        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains(reason, StringComparison.Ordinal)
                && line.Contains("asked for again in 5000 ms", StringComparison.Ordinal));
        int asked = feed.Snapshots(Harness.Pre).Count;
        Assert.Equal(1, asked);

        feed.Clock.Advance(TimeSpan.FromMilliseconds(4_999));
        feed.Machine.Tick();
        Assert.Equal(asked, feed.Snapshots(Harness.Pre).Count);

        feed.Clock.Advance(TimeSpan.FromMilliseconds(1));
        feed.Machine.Tick();
        Assert.Equal(asked + 1, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void AnAliveAfterSilenceResetsTheBackoffAndAsksAgainAtOnce()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(10));
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(20));
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        // the cap is spent: the next reissue waits for the cool-down, and the alive after the silence re-arms it
        feed.Alive(Harness.Pre);
        for (int second = 0; second < 21; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(StatusCause.AliveIntervalViolation, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);

        feed.Alive(Harness.Pre);

        Assert.Equal(5, feed.Snapshots(Harness.Pre).Count);
        Assert.NotEqual(feed.Snapshots(Harness.Pre)[3].RequestId, feed.LastSnapshot(Harness.Pre).RequestId);
    }

    [Fact]
    public void TheClientsRecoveryPointSeedsTheFirstRecovery()
    {
        long from = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.LastSnapshot(Harness.Pre).After);
        Assert.Equal(from, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void TheFirstRecoveryStartsFromWhatTheClientSetNotWhatTheProducerReports()
    {
        long from = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        // what the producer reports for recovery follows the feed; the seed is the client's own
        feed.Producers.SetResumePoint(Harness.Pre, feed.Now());
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void TheFirstAliveCountsTheInitialIntervalBackFromTheProducersClock()
    {
        foreach (bool openedBeforeStart in new[] { true, false })
        {
            var feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromSeconds(30)));
            if (openedBeforeStart)
            {
                feed.Open(1, MessageInterest.AllMessages);
            }

            feed.Start();
            if (!openedBeforeStart)
            {
                feed.Open(1, MessageInterest.AllMessages);
            }

            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            feed.Machine.Alive(
                Harness.Pre,
                feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds,
                feed.FeedClock.Stamp(),
                true);
            long want = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds - 30_000;
            // the first recovery, and the session's start
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(want), feed.LastSnapshot(Harness.Pre).After);
            Assert.Equal(want, feed.Machine.Checkpoint(1, Harness.Pre));
        }
    }

    [Fact]
    public void AClientsStartIsCappedAtTheProducersClockWithoutTheInitialInterval()
    {
        var feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromSeconds(30)));
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now());
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long producerNow = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Machine.Alive(Harness.Pre, producerNow, feed.FeedClock.Stamp(), true);

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(producerNow), feed.LastSnapshot(Harness.Pre).After);
        Assert.Equal(producerNow, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void AProducerDisabledAndEnabledWhileTheMachineHasNotHeardItAsksForNothingAndTellsNoStatus()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int snapshots = feed.Snapshots(Harness.Pre).Count;
        int statuses = feed.StatusesOf(Harness.Pre).Count;
        int publicStatuses = feed.PublicStatuses.Count(change => change.ProducerId == Harness.Pre);
        feed.HoldChanges();

        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.Unsubscribed(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(snapshots, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(statuses, feed.StatusesOf(Harness.Pre).Count);
        Assert.Equal(publicStatuses, feed.PublicStatuses.Count(change => change.ProducerId == Harness.Pre));

        // disabled and enabled again, neither heard: the state reads enabled, its epoch does not
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Alive(Harness.Pre);
        feed.Unsubscribed(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(snapshots, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(statuses, feed.StatusesOf(Harness.Pre).Count);
        Assert.Equal(publicStatuses, feed.PublicStatuses.Count(change => change.ProducerId == Harness.Pre));
    }

    [Fact]
    public void AnAliveWithoutAPositiveStampIsNoLivenessNoRequestAndNoTimestamp()
    {
        foreach (long stamp in new[] { 0L, -1L })
        {
            var feed = new Harness();
            long from = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
            feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
            feed.Open(1, MessageInterest.AllMessages);
            feed.Start();

            feed.Machine.Alive(Harness.Pre, stamp, feed.FeedClock.Stamp(), true);

            Assert.Empty(feed.Snapshots(Harness.Pre));
            Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
            Assert.Equal(0, feed.Producers.GetProducer(Harness.Pre)!.GetLastMessageTimestamp());
            // no liveness and no start taken back: the first real alive asks from the client's start
            feed.Alive(Harness.Pre);
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.LastSnapshot(Harness.Pre).After);
        }
    }

    [Fact]
    public void AnOffsetSeenWithoutAPositiveStampIsNotKept()
    {
        foreach (long stamp in new[] { 0L, -1L })
        {
            var feed = new Harness();
            feed.Open(1, MessageInterest.AllMessages);
            feed.Start();

            feed.Machine.OffsetSeen(Harness.Pre, stamp, feed.FeedClock.Stamp());

            Assert.Equal(0, feed.Machine.OffsetsKept(Harness.Pre));
            Assert.Empty(feed.Snapshots(Harness.Pre));
            Assert.Equal(0, feed.Producers.GetProducer(Harness.Pre)!.GetLastMessageTimestamp());
            feed.Machine.OffsetSeen(Harness.Pre, feed.Now(), feed.FeedClock.Stamp());
            Assert.Equal(1, feed.Machine.OffsetsKept(Harness.Pre));
        }
    }

    [Fact]
    public void ASessionAliveWithoutAPositiveStampMovesNoCheckpointAndNoTimestamp()
    {
        foreach (long stamp in new[] { 0L, -1L })
        {
            var feed = Harness.UpWith(MessageInterest.AllMessages);
            feed.Clock.Advance(TimeSpan.FromMinutes(1));
            long t = feed.Now();
            feed.Machine.Processed(1, Harness.Pre, t - 10_000, Stamp.Of(t), 0);
            long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
            long processed = feed.Producers.GetProducer(Harness.Pre)!.GetLastProcessedMessageGenTimestamp();
            Assert.Equal(t - 10_000, processed);
            feed.Clock.Advance(TimeSpan.FromSeconds(1));

            feed.Machine.SessionAlive(1, Harness.Pre, stamp, feed.Now(), feed.FeedClock.Stamp(), true);

            Assert.Equal(checkpoint, feed.Machine.Checkpoint(1, Harness.Pre));
            Assert.Equal(processed, feed.Producers.GetProducer(Harness.Pre)!.GetLastProcessedMessageGenTimestamp());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAwaitedSessionsQueueLostBeforeItsMarkerGivesTheRecoveryUpAndAsksAgainOnceANewOneIsBound(bool full)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        if (!full)
        {
            feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            feed.Unsubscribed(Harness.Pre);
        }

        var lost = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(full, lost.After == null);
        feed.Accept(lost);
        // moves the checkpoint past where the recovery asked from: the gap still reaches back to it
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        int asked = feed.Snapshots(Harness.Pre).Count;
        long completed = feed.Counters.Completed();

        feed.Machine.ChannelLost(1);

        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Contains(lost.RequestId, feed.Cancelled);
        Assert.Equal(1, feed.Counters.Abandoned());
        Assert.Equal(0, feed.Counters.Failed());
        // no queue to send to yet
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(asked, feed.Snapshots(Harness.Pre).Count);
        // the marker of the recovery given up completes nothing
        feed.Machine.SnapshotComplete(1, Harness.Pre, lost.RequestId);
        Assert.Equal(completed, feed.Counters.Completed());
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));

        feed.Machine.ChannelReopened(1);

        var again = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(asked + 1, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(lost.After, again.After);
        feed.Complete(again, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void AQueueLostAfterItsMarkerLeavesTheRecoveryToTheOtherSessionsAndTheProducerDownForOneMore()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Open(2, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Complete(recovery, 1);

        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);

        // it waits for session 2 only
        Assert.Equal(recovery.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.DoesNotContain(recovery.RequestId, feed.Cancelled);
        Assert.Single(feed.Snapshots(Harness.Pre));

        feed.Machine.SnapshotComplete(2, Harness.Pre, recovery.RequestId);

        Assert.Equal(1, feed.Counters.Completed());
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        var again = feed.LastSnapshot(Harness.Pre);
        feed.Complete(again, 1);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        feed.Machine.SnapshotComplete(2, Harness.Pre, again.RequestId);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(2, feed.Counters.Completed());
    }

    [Fact]
    public void NothingIsAskedForAProducerUntilEveryLostQueueThatReceivesItIsBoundAndAnotherProducerGoesOn()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Open(2, MessageInterest.PrematchMessagesOnly);
        feed.Open(3, MessageInterest.LiveMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1, 2);

        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));

        // session 2 has no queue yet
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.Alive(Harness.Live);
        feed.Complete(feed.LastSnapshot(Harness.Live), 3);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));

        feed.Machine.ChannelReopened(2);

        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void AFirstRecoveryNobodyIsLeftOfTakesNoProducerUpWhenItIsAccepted()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Machine.RecoveryDiscarded(1, Harness.Pre, recovery.RequestId);
        feed.Close(1);

        feed.Accept(recovery);

        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(1, feed.Counters.Abandoned());
        Assert.Equal(0, feed.Counters.Completed());
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.DoesNotContain(feed.StatusesOf(Harness.Pre), change => !change.Down);
    }

    [Fact]
    public void AForgottenRecoveryDiscardedIsAskedForAgainFromWhereItBeganNotFromTheSessionsCheckpoint()
    {
        var split = SplitFeed();
        split.BothUp(1);
        var first = split.LastSnapshot(Harness.Live);
        // the low priority session is past the first recovery's start, not past what it sent
        split.Machine.Processed(
            2, Harness.Live, first.After!.Value.ToUnixTimeMilliseconds() + 60_000, split.FeedClock.Stamp(), 0);
        Assert.True(split.Machine.Checkpoint(2, Harness.Live) > first.After!.Value.ToUnixTimeMilliseconds());
        for (int more = 0; more < 9; more++)
        {
            split.Machine.ChannelLost(1);
            split.Machine.ChannelReopened(1);
            split.Complete(split.LastSnapshot(Harness.Live), 1);
        }

        var last = split.LastSnapshot(Harness.Live);

        split.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);

        Assert.NotEqual(last.RequestId, split.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(first.After, split.LastSnapshot(Harness.Live).After);
    }

    // ---- asking again

    [Fact]
    public void AFailedRecoveryIsAskedForAgainWithBackoffThreeTimesThenNotUntilTheCooldown()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        long[] pauses = { 5, 10, 20 };
        foreach (long pause in pauses)
        {
            feed.Refuse(feed.LastSnapshot(Harness.Pre));
            int asked = feed.Snapshots(Harness.Pre).Count;
            feed.RunWithAlives(TimeSpan.FromSeconds(pause - 1));
            Assert.Equal(asked, feed.Snapshots(Harness.Pre).Count);
            feed.RunWithAlives(TimeSpan.FromSeconds(1));
            Assert.Equal(asked + 1, feed.Snapshots(Harness.Pre).Count);
        }

        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        var failed = feed.LastStatus(Harness.Pre)!;
        Assert.Equal(StatusCause.RecoveryFailed, failed.Cause);
        Assert.True(failed.Down);
        Assert.Equal(4, feed.Counters.Failed());
        Assert.Equal(3, feed.Counters.Reissued());

        feed.RunWithAlives(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(5, feed.Snapshots(Harness.Pre).Count);
        // re-armed: three more tries before the cap is spent again
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        Assert.Equal(6, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void OnlyTheFirstFailureOfAStreakIsAWarningAndTheCapSpentOneToo()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        long[] pauses = { 5, 10, 20 };
        foreach (long pause in pauses)
        {
            feed.Refuse(feed.LastSnapshot(Harness.Pre));
            feed.RunWithAlives(TimeSpan.FromSeconds(pause));
        }

        feed.Refuse(feed.LastSnapshot(Harness.Pre));

        var failures = feed.Log.Lines
            .Where(line => line.Contains("Recovery ", StringComparison.Ordinal)
                           && line.Contains(" failed, ", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(4, failures.Count);
        Assert.StartsWith("WARN ", failures[0]);
        Assert.Contains("asked for again in 5000 ms", failures[0]);
        Assert.StartsWith("DEBUG ", failures[1]);
        Assert.Contains("asked for again in 10000 ms", failures[1]);
        Assert.StartsWith("DEBUG ", failures[2]);
        Assert.Contains("asked for again in 20000 ms", failures[2]);
        Assert.StartsWith("WARN ", failures[3]);
        Assert.Contains("the producer stays down for", failures[3]);
    }

    [Fact]
    public void AnAliveAfterAGapReArmsASpentCapAtOnce()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            feed.Refuse(feed.LastSnapshot(Harness.Pre));
            feed.RunWithAlives(TimeSpan.FromSeconds(20));
        }

        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(StatusCause.RecoveryFailed, feed.LastStatus(Harness.Pre)!.Cause);

        for (int second = 0; second < 21; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(StatusCause.AliveIntervalViolation, feed.LastStatus(Harness.Pre)!.Cause);
        feed.Alive(Harness.Pre);
        Assert.Equal(5, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void AProducerBroughtUpWithNothingMissingHasItsCapReArmed()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Open(2, MessageInterest.PrematchMessagesOnly);
        feed.Alive(Harness.Pre);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            feed.Refuse(feed.LastSnapshot(Harness.Pre));
            feed.RunWithAlives(TimeSpan.FromSeconds(20));
        }

        Assert.Equal(StatusCause.RecoveryFailed, feed.LastStatus(Harness.Pre)!.Cause);
        feed.Close(2);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        int asked = feed.Snapshots(Harness.Pre).Count;
        feed.Unsubscribed(Harness.Pre);
        // asked for at once, not after the cool-down
        Assert.Equal(asked + 1, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void AProducerThatNeverRecoveredDoesNotReArmItsSpentCapWhenItsOnlySessionCloses()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        long[] pauses = { 5, 10, 20 };
        foreach (long pause in pauses)
        {
            feed.Refuse(feed.LastSnapshot(Harness.Pre));
            feed.RunWithAlives(TimeSpan.FromSeconds(pause));
        }

        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(StatusCause.RecoveryFailed, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);

        feed.Close(1);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        feed.Open(2, MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(5, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ARecoveryWhoseSnapshotCompleteIsLostIsAskedForAgainAfterItsDeadline()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        // the session takes the snapshot, and live messages after it; its snapshot complete never comes
        feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), recovery.RequestId);
        feed.RunWithAlives(TimeSpan.FromMinutes(5));
        // at the deadline
        Assert.Single(feed.Snapshots(Harness.Pre));
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.TimedOut());
        // the timed-out one
        Assert.False(feed.Producers.GetProducer(Harness.Pre)!.GetRecoveryInfo()!.Successful);
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        // after the first backoff
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        // up within minutes
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void ASnapshotStillOnItsWayPutsOffTheDeadlineForItsSnapshotComplete()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Open(new SessionInfo(2, MessageInterest.PrematchMessagesOnly, false));
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        long requestedAt = feed.Now();
        // a slow session: first what was queued before the request, then the snapshot
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Pre, requestedAt - 1_000, Stamp.Of(feed.Now()), 0);
        }

        for (int minute = 1; minute <= 4; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), recovery.RequestId);
            // a session that takes no snapshot completes is not waited for, nor heard
            feed.Machine.Processed(2, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), recovery.RequestId);
        }

        // ten minutes in, still coming
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromMinutes(5));
        // five minutes after the last of it
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.TimedOut());

        // only what the awaited sessions take puts it off
        int asked = feed.Snapshots(Harness.Pre).Count;
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        Assert.Equal(asked + 1, feed.Snapshots(Harness.Pre).Count);
        var again = feed.LastSnapshot(Harness.Pre);
        for (int minute = 1; minute <= 5; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(2, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), again.RequestId);
        }

        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(2, feed.Counters.TimedOut());
    }

    [Fact]
    public void AnAliveSentBeforeTheRequestPutsOffTheDeadlineForItsSnapshotComplete()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        long requestedAt = feed.Now();
        // a slow session takes nothing but alives from before the request
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.SessionAlive(1, Harness.Pre, requestedAt - 1_000, Stamp.Of(feed.Now()), true);
        }

        // six minutes in, still coming
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromMinutes(5));
        // five minutes after the last of it
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    [Fact]
    public void AMessageBetweenTheProducersAndTheSdksTimeOfTheRequestPutsOffTheDeadlineOnlyWhenItIsBeforeTheProducers()
    {
        // the producer's clock ahead of the SDK's: a message between the SDK's time of the request and
        // the producer's is before the producer's, and puts the deadline off
        var ahead = new Harness();
        ahead.Open(1, MessageInterest.PrematchMessagesOnly);
        ahead.Start();
        long t0 = ahead.Now();
        const long Lead = 60_000;
        ahead.Machine.Alive(Harness.Pre, t0 + Lead, t0 + Lead, ahead.FeedClock.Stamp(), true);
        var recovery = ahead.LastSnapshot(Harness.Pre);
        ahead.Accept(recovery);
        long between = t0 + (Lead / 2);
        for (int minute = 1; minute <= 6; minute++)
        {
            RunShifted(ahead, TimeSpan.FromMinutes(1), Lead);
            ahead.Machine.Processed(1, Harness.Pre, between, Stamp.Of(ahead.Now()), 0);
        }

        Assert.Equal(0, ahead.Counters.TimedOut());
        RunShifted(ahead, TimeSpan.FromMinutes(5), Lead);
        Assert.Equal(0, ahead.Counters.TimedOut());
        RunShifted(ahead, TimeSpan.FromSeconds(1), Lead);
        Assert.Equal(1, ahead.Counters.TimedOut());

        // the producer's clock behind the SDK's: a message between the producer's time of the request
        // and the SDK's is after the producer's, and does not
        var behind = new Harness();
        behind.Open(1, MessageInterest.PrematchMessagesOnly);
        behind.Start();
        t0 = behind.Now();
        behind.Machine.Alive(Harness.Pre, t0 - Lead, t0 - Lead, behind.FeedClock.Stamp(), true);
        recovery = behind.LastSnapshot(Harness.Pre);
        behind.Accept(recovery);
        between = t0 - (Lead / 2);
        RunShifted(behind, TimeSpan.FromMinutes(1), -Lead);
        behind.Machine.Processed(1, Harness.Pre, between, Stamp.Of(behind.Now()), 0);
        RunShifted(behind, TimeSpan.FromMinutes(4), -Lead);
        Assert.Equal(0, behind.Counters.TimedOut());
        RunShifted(behind, TimeSpan.FromSeconds(1), -Lead);
        Assert.Equal(1, behind.Counters.TimedOut());
    }

    /// <summary>Seconds of ticking with an alive every ten seconds, the producer's clock <paramref name="shift"/> off the SDK's.</summary>
    private static void RunShifted(Harness feed, TimeSpan total, long shift)
    {
        var seconds = (long)total.TotalSeconds;
        for (long second = 1; second <= seconds; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                long now = feed.Now();
                feed.Machine.Alive(Harness.Pre, now + shift, now + shift, feed.FeedClock.Stamp(), true);
            }
        }
    }

    [Fact]
    public void ASessionsAliveWithoutAPositiveStampDoesNotPutOffTheDeadlineForItsSnapshotComplete()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        // stamps that are no time: as numbers they are before the request, which an alive must be
        // to put the deadline off
        for (int minute = 1; minute <= 4; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.SessionAlive(1, Harness.Pre, 0, Stamp.Of(feed.Now()), true);
            feed.Machine.SessionAlive(1, Harness.Pre, -3_600_000, Stamp.Of(feed.Now()), true);
        }

        // four minutes in
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(
            feed.ConfiguredSettings.SnapshotCompleteTimeout - TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(1));
        // the snapshot complete timeout after the request
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    [Fact]
    public void ARecoveryStillOnItsWayAtTheMaximumRecoveryTimeTimesOut()
    {
        var feed = new Harness(Harness.Settings() with { MaxRecoveryTime = TimeSpan.FromMinutes(30) });
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        for (int minute = 1; minute <= 30; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), recovery.RequestId);
        }

        // at the maximum recovery time
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.TimedOut());

        // asked for again after the backoff, behind what the timed-out one still sends
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(recovery.RequestId, again.RequestId);
        feed.Accept(again);
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), recovery.RequestId);
        }

        // the next one, still behind it
        Assert.Equal(1, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        Assert.Equal(2, feed.Counters.TimedOut());
    }

    [Fact]
    public void TheSnapshotOfARecoveryGivenUpPutsOffTheDeadlineOfTheNextOne()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Unsubscribed(Harness.Pre);
        var lost = feed.LastSnapshot(Harness.Pre);
        feed.Accept(lost);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Unsubscribed(Harness.Pre);
        Assert.Equal(1, feed.Counters.Abandoned());
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(lost.RequestId, again.RequestId);
        feed.Accept(again);
        // a slow session takes what the one given up had sent, which the new one's queues behind
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), lost.RequestId);
        }

        // six minutes in, still coming
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromMinutes(5));
        // five minutes after the last of it
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    [Fact]
    public void TheSnapshotOfACompletedRecoveryPutsOffTheDeadlineOfTheNextOne()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Complete(first, 1);
        feed.Unsubscribed(Harness.Pre);
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, again.RequestId);
        feed.Accept(again);
        // a slow session takes what the completed one had sent, which the new one's queues behind
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), first.RequestId);
        }

        // six minutes in, still coming
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromMinutes(5));
        // five minutes after the last of it
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    [Fact]
    public void OnlyTheLastEightRecoveriesThatEndedPutOffTheDeadline()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        var ended = new List<long>();
        // the producer restarts nine times, each time after it took the recovery
        for (int restart = 1; restart <= 9; restart++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(10));
            feed.Unsubscribed(Harness.Pre);
            var lost = feed.LastSnapshot(Harness.Pre);
            feed.Accept(lost);
            feed.Clock.Advance(TimeSpan.FromSeconds(10));
            feed.Unsubscribed(Harness.Pre);
            ended.Add(lost.RequestId);
        }

        Assert.Equal(9, feed.Counters.Abandoned());
        feed.Alive(Harness.Pre);
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.DoesNotContain(again.RequestId, ended);
        feed.Accept(again);
        // what the first of them sent no longer counts
        for (int minute = 1; minute <= 5; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), ended[0]);
        }

        // at the deadline
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        // five minutes after the request
        Assert.Equal(1, feed.Counters.TimedOut());

        // the timed-out one is remembered now, and the third of the nine is the oldest that counts
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        var third = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(again.RequestId, third.RequestId);
        feed.Accept(third);
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), ended[2]);
        }

        // six minutes in, still coming
        Assert.Equal(1, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromMinutes(5));
        // five minutes after the last of it
        Assert.Equal(1, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(2, feed.Counters.TimedOut());
    }

    [Fact]
    public void WhatTwoRecoveriesGivenUpStillSendBothPutOffTheDeadlineOfTheNextOne()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        var lost = new List<long>();
        // the producer restarts twice, each time after it took the recovery
        for (int restart = 1; restart <= 2; restart++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(10));
            feed.Unsubscribed(Harness.Pre);
            var recovery = feed.LastSnapshot(Harness.Pre);
            feed.Accept(recovery);
            feed.Clock.Advance(TimeSpan.FromSeconds(10));
            feed.Unsubscribed(Harness.Pre);
            lost.Add(recovery.RequestId);
        }

        Assert.Equal(2, feed.Counters.Abandoned());
        feed.Alive(Harness.Pre);
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.DoesNotContain(next.RequestId, lost);
        feed.Accept(next);
        // a slow session takes what the first sent, then what the second sent, then the next one's
        foreach (long requestId in lost)
        {
            for (int minute = 1; minute <= 6; minute++)
            {
                feed.RunWithAlives(TimeSpan.FromMinutes(1));
                feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), requestId);
            }
        }

        // twelve minutes in, still coming
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromMinutes(5));
        // five minutes after the last of it
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    [Fact]
    public void EventRecoveriesAskedForSinceDoNotPutOffTheDeadlineForItsSnapshotComplete()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        // its snapshot complete is lost, while an event recovery a minute sends its snapshot
        for (int minute = 1; minute <= 5; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
            var eventCall = (IOutbox.Call.Event)feed.Calls[^1];
            feed.Accept(eventCall);
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), eventCall.RequestId);
            feed.Machine.SnapshotComplete(1, Harness.Pre, eventCall.RequestId);
        }

        // at the deadline
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        // five minutes after the request
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    [Fact]
    public void AnEventRecoveryAskedForBeforeTheRecoveryIsAheadOfItsSnapshotAndPutsOffTheDeadline()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        var eventCall = (IOutbox.Call.Event)feed.Calls[^1];
        feed.Accept(eventCall);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Unsubscribed(Harness.Pre);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        // a slow session takes the event recovery's snapshot, which the recovery's queues behind
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), eventCall.RequestId);
        }

        // six minutes in, still coming
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromMinutes(5));
        // five minutes after the last of it
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    [Fact]
    public void TheSnapshotOfARecoveryGivenUpPutsOffTheDeadlineOfAnEventRecoveryAskedForAfterIt()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Unsubscribed(Harness.Pre);
        var lost = feed.LastSnapshot(Harness.Pre);
        feed.Accept(lost);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Unsubscribed(Harness.Pre);
        Assert.Equal(1, feed.Counters.Abandoned());
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        var eventCall = (IOutbox.Call.Event)feed.Calls[^1];
        feed.Accept(eventCall);
        // a slow session takes what the one given up had sent, which the event recovery's queues behind
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), lost.RequestId);
        }

        // six minutes in, still coming
        Assert.Equal(0, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(eventCall).StateValue);
        feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), eventCall.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Pre, eventCall.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, StatusOf(eventCall).StateValue);
        Assert.Equal(0, feed.Counters.EventExpired());
    }

    [Fact]
    public void TheSnapshotOfAnEventRecoveryThatExpiredPutsOffTheDeadlineOfOneAskedForAfterIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call earlier = feed.Calls[^1];
        feed.Accept(earlier);
        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout + TimeSpan.FromSeconds(1));
        Assert.Equal(EventRecoveryStatus.State.TimedOut, StatusOf(earlier).StateValue);
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call later = feed.Calls[^1];
        feed.Accept(later);
        // a slow session takes what the expired one had sent, which the later one's queues behind
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.Advance(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), earlier.RequestId);
        }

        // six minutes in, still coming
        Assert.Equal(1, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(later).StateValue);
        feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), later.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, later.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, StatusOf(later).StateValue);
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void TheSnapshotOfAnEventRecoveryThatExpiredPutsOffTheDeadlineOfARecoveryAskedForAfterIt()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        var eventCall = (IOutbox.Call.Event)feed.Calls[^1];
        feed.Accept(eventCall);
        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout + TimeSpan.FromSeconds(1));
        Assert.Equal(EventRecoveryStatus.State.TimedOut, StatusOf(eventCall).StateValue);
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(eventCall.RequestId, recovery.RequestId);
        feed.Accept(recovery);
        // a slow session takes what the event recovery had sent, which the recovery's queues behind
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), eventCall.RequestId);
        }

        // six minutes in, still coming
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(feed.ConfiguredSettings.SnapshotCompleteTimeout);
        // five minutes after the last of it
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    [Fact]
    public void TheSnapshotOfAnEventRecoveryTheApiRefusedPutsOffTheDeadlineOfOneAskedForAfterIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call refused = feed.Calls[^1];
        feed.Refuse(refused);
        Assert.Equal(EventRecoveryStatus.State.Failed, StatusOf(refused).StateValue);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call later = feed.Calls[^1];
        feed.Accept(later);
        // a slow session takes what the refused one had sent, which the later one's queues behind
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.Advance(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), refused.RequestId);
        }

        // six minutes in, still coming
        Assert.Equal(0, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(later).StateValue);
        feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), later.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, later.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, StatusOf(later).StateValue);
        Assert.Equal(0, feed.Counters.EventExpired());
    }

    [Fact]
    public void TheSnapshotOfAnEventRecoveryGivenUpWithALostQueuePutsOffTheDeadlineOfOneAskedForAfterIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call lost = feed.Calls[^1];
        feed.Accept(lost);
        feed.Machine.ConnectionDown();
        Assert.Equal(EventRecoveryStatus.State.Failed, StatusOf(lost).StateValue);
        Assert.Equal(1, feed.Counters.EventAbandoned());
        feed.Machine.ConnectionUp();
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call later = feed.Calls[^1];
        feed.Accept(later);
        // a slow session takes what the one given up had sent, which the later one's queues behind
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.Advance(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), lost.RequestId);
        }

        // six minutes in, still coming
        Assert.Equal(0, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(later).StateValue);
        feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), later.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, later.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, StatusOf(later).StateValue);
    }

    [Fact]
    public void TheSnapshotOfAnEventRecoveryAskedForAfterTheRecoveryDoesNotPutOffItsDeadlineOnceTheEventRecoveryEnded()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        IOutbox.Call later = feed.Calls[^1];
        feed.Refuse(later);
        Assert.Equal(EventRecoveryStatus.State.Failed, StatusOf(later).StateValue);
        // what the later one sent is behind the recovery's snapshot, not ahead of it
        for (int minute = 1; minute <= 4; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), later.RequestId);
        }

        // under five minutes
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromMinutes(1));
        // five minutes after the request
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    [Fact]
    public void TheSnapshotOfARecoveryGivenUpDoesNotPutOffTheDeadlineOfAnEventRecoveryAskedForBeforeIt()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        var eventCall = (IOutbox.Call.Event)feed.Calls[^1];
        feed.Accept(eventCall);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Unsubscribed(Harness.Pre);
        var lost = feed.LastSnapshot(Harness.Pre);
        feed.Accept(lost);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Unsubscribed(Harness.Pre);
        Assert.Equal(1, feed.Counters.Abandoned());
        // what the one given up sent was asked for after the event recovery: its snapshot is not behind it
        for (int i = 0; i < 4; i++)
        {
            feed.RunWithAlives(TimeSpan.FromSeconds(70));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), lost.RequestId);
        }

        // under five minutes since it was accepted
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        // five minutes since it was accepted
        Assert.Equal(1, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.TimedOut, StatusOf(eventCall).StateValue);
    }

    [Fact]
    public void AProducerThatRestartsDuringARecoveryGivesItUpAndIsAskedAgainAtTheNextAlive()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.Unsubscribed(Harness.Pre);
        var lost = feed.LastSnapshot(Harness.Pre);
        feed.Accept(lost);
        feed.Machine.SnapshotComplete(1, Harness.Pre, lost.RequestId);
        long downAt = feed.Now();

        // the producer took the request, then restarted: it says unsubscribed again
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Unsubscribed(Harness.Pre);
        // given up
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(1, feed.Counters.Abandoned());
        // not the request's failure
        Assert.Equal(0, feed.Counters.Failed());
        feed.Advance(TimeSpan.FromSeconds(5));
        // not before the next alive
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);

        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.Unsubscribed(Harness.Pre);
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(lost.RequestId, again.RequestId);
        // from the same point
        Assert.Equal(lost.After, again.After);
        // what the lost one would have completed changes nothing
        feed.Machine.SnapshotComplete(2, Harness.Pre, lost.RequestId);
        Assert.Equal(1, feed.Counters.UnknownCompletions());
        feed.Complete(again, 1, 2);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        // up again within seconds
        Assert.True(feed.Now() - downAt < 30_000);
    }

    [Fact]
    public void AProducerSilentDuringARecoveryGivesItUpAndIsAskedAgainAtItsNextAlive()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Unsubscribed(Harness.Pre);
        var lost = feed.LastSnapshot(Harness.Pre);
        feed.Accept(lost);
        for (int second = 0; second < 21; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(StatusCause.AliveIntervalViolation, feed.LastStatus(Harness.Pre)!.Cause);
        // given up
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(1, feed.Counters.Abandoned());
        Assert.Equal(0, feed.Counters.Failed());
        // not without an alive
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);

        feed.Alive(Harness.Pre);
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(lost.RequestId, again.RequestId);
        Assert.Equal(lost.After, again.After);
        feed.Complete(again, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void ALostConnectionGivesUpTheRecoveryInFlightWhoseSnapshotWentWithTheQueues()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var lost = feed.LastSnapshot(Harness.Pre);
        feed.Accept(lost);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        feed.Alive(Harness.Pre);
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(lost.RequestId, again.RequestId);
        Assert.Equal(1, feed.Counters.Abandoned());
        // not the API's failure
        Assert.Equal(0, feed.Counters.Failed());

        feed.Machine.SnapshotComplete(1, Harness.Pre, lost.RequestId);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(1, feed.Counters.UnknownCompletions());
        feed.Complete(again, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void ASessionsLostChannelRecoversFromItsCheckpointAndGivesUpARecoveryWaitingForIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.Clock.Advance(TimeSpan.FromMinutes(1));
        long t = feed.Now();
        feed.Machine.Processed(1, Harness.Pre, t - 1_000, Stamp.Of(t), 0);
        feed.Machine.Processed(2, Harness.Pre, t - 30_000, Stamp.Of(t), 0);
        feed.Alive(Harness.Pre);
        feed.Unsubscribed(Harness.Pre);
        var waiting = feed.LastSnapshot(Harness.Pre);
        feed.Accept(waiting);
        feed.Machine.SnapshotComplete(1, Harness.Pre, waiting.RequestId);

        feed.Machine.ChannelLost(2);
        Assert.Equal(StatusCause.ChannelLost, feed.LastStatus(Harness.Pre)!.Cause);
        feed.Alive(Harness.Pre);
        // nothing asked for before the new channel is bound
        Assert.Equal(waiting.RequestId, feed.LastSnapshot(Harness.Pre).RequestId);
        feed.Machine.ChannelReopened(2);
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(waiting.RequestId, again.RequestId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(t - 30_000), again.After);
        Assert.Equal(1, feed.Counters.Abandoned());
        // the live producer is asked for at its next alive
        Assert.Single(feed.Snapshots(Harness.Live));
        feed.Alive(Harness.Live);
        Assert.Equal(2, feed.Snapshots(Harness.Live).Count);
    }

    [Fact]
    public void ASnapshotMessageStampedNoPositiveTimeStillPutsOffTheDeadlineForItsSnapshotComplete()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        // the snapshot is on its way, its messages stamped with no time
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(
                1,
                Harness.Pre,
                minute % 2 == 0 ? 0 : -3_600_000,
                Stamp.Of(feed.Now()),
                recovery.RequestId);
        }

        // six minutes in, still coming
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromMinutes(5));
        // five minutes after the last of it
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    [Fact]
    public void AnAliveGeneratedAtTheRequestDoesNotPutOffTheDeadlineForItsSnapshotComplete()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        long requestedAt = feed.Now();
        // a slow session takes an alive and a live message generated at the request, not before it
        for (int minute = 1; minute <= 5; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.SessionAlive(1, Harness.Pre, requestedAt, Stamp.Of(feed.Now()), true);
            feed.Machine.Processed(1, Harness.Pre, requestedAt, Stamp.Of(feed.Now()), 0);
        }

        // five minutes in, still within it
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        // the timeout since the request, whatever came in between
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    [Fact]
    public void ALiveMessageStampedNoPositiveTimeDoesNotPutOffTheDeadlineForTheSnapshotComplete()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        // live messages with no time keep coming, and every one would look older than the request
        for (int minute = 1; minute <= 5; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(
                1, Harness.Pre, minute % 2 == 0 ? 0 : -3_600_000, Stamp.Of(feed.Now()), 0);
        }

        // five minutes in, still within it
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        // the timeout since the request, whatever came in between
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    // ---- the tick's own time and the cool-down

    [Fact]
    public void AMaximumRecoveryTimeDeadlineIsJudgedByTheTicksOwnTime()
    {
        var feed = new Harness(Harness.Settings(
            TimeSpan.FromSeconds(60),
            TimeSpan.FromMinutes(5)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        long issuedAt = feed.Now();

        // the clock is past the deadline, the tick judges by a time exactly at it
        feed.Clock.Advance(TimeSpan.FromSeconds(61));
        feed.Alive(Harness.Pre);
        feed.Machine.Tick(issuedAt + 60_000);

        Assert.Equal(recovery.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(0, feed.Counters.TimedOut());
        Assert.Equal(0, feed.Counters.Failed());
    }

    [Fact]
    public void ASnapshotCompleteTimeoutDeadlineIsJudgedByTheTicksOwnTime()
    {
        var feed = new Harness(Harness.Settings(
            TimeSpan.FromMinutes(10),
            TimeSpan.FromSeconds(60)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        long issuedAt = feed.Now();

        // the clock is past the deadline, the tick judges by a time exactly at it
        feed.Clock.Advance(TimeSpan.FromSeconds(61));
        feed.Alive(Harness.Pre);
        feed.Machine.Tick(issuedAt + 60_000);

        Assert.Equal(recovery.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(0, feed.Counters.TimedOut());
        Assert.Equal(0, feed.Counters.Failed());
    }

    [Fact]
    public void TheCooldownCountsFromWhenTheFailedRecoveryIsHandledNotFromAnEarlierTickTime()
    {
        // the cool-down is shorter than the backoff of a fourth failure, so a RetryAt set with the cap
        // would hold the request back past the cool-down
        var feed = new Harness(Harness.Settings() with
        {
            Cooldown = TimeSpan.FromSeconds(30),
            SnapshotCompleteTimeout = TimeSpan.FromSeconds(60)
        });
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(10));
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(20));
        var fourth = feed.LastSnapshot(Harness.Pre);
        feed.Accept(fourth);
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);

        // the tick judges the timeout by a time 9 s ago, still past the deadline; the clock is past it
        feed.Clock.Advance(TimeSpan.FromSeconds(70));
        long now = feed.Now();
        feed.Alive(Harness.Pre);
        feed.Machine.Tick(now - 9_000);

        Assert.Equal(StatusCause.RecoveryFailed, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.Equal(1, feed.Counters.TimedOut());
        Assert.Equal(4, feed.Counters.Failed());

        feed.RunWithAlives(TimeSpan.FromSeconds(29));
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(5, feed.Snapshots(Harness.Pre).Count);
        Assert.Contains(
            feed.Log.Lines,
            line => line == "INFO Recovery of producer 1 re-armed after the cool-down");
    }

    [Fact]
    public void AConnectionLostAndRestoredDuringABackoffKeepsTheFailuresAndTheTime()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(1, feed.Counters.Failed());

        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.Advance(TimeSpan.FromMilliseconds(4_999));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);

        // the next failure takes the next step of the backoff
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(2, feed.Counters.Failed());
        feed.Advance(TimeSpan.FromMilliseconds(9_999));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void AConnectionLostAndRestoredDuringTheCoolDownKeepsTheTime()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        long[] pauses = { 5, 10, 20 };
        foreach (long pause in pauses)
        {
            feed.Refuse(feed.LastSnapshot(Harness.Pre));
            feed.RunWithAlives(TimeSpan.FromSeconds(pause));
        }

        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(StatusCause.RecoveryFailed, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.Equal(4, feed.Counters.Failed());
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);

        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        RunShifted(feed, TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1), 0);
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        RunShifted(feed, TimeSpan.FromSeconds(1), 0);
        Assert.Equal(5, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(4, feed.Counters.Failed());
    }

    [Fact]
    public void TheCoolDownCountsByTheMonotonicClockWithASplitClockAndAStepOfTheWallClock()
    {
        var feed = new Harness(Harness.Settings(), true);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        long[] pauses = { 5, 10, 20 };
        foreach (long pause in pauses)
        {
            feed.Refuse(feed.LastSnapshot(Harness.Pre));
            feed.RunWithAlives(TimeSpan.FromSeconds(pause));
        }

        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(StatusCause.RecoveryFailed, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);

        feed.StepWall(TimeSpan.FromHours(1));
        feed.RunWithAlives(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(5, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void TheDeadlineOfProgressCountsByTheMonotonicClockWithASplitClockAndAStepOfTheWallClock()
    {
        var feed = new Harness(Harness.Settings(), true);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        feed.RunWithAlives(TimeSpan.FromMinutes(4));
        feed.Machine.Processed(1, Harness.Pre, feed.Now(), feed.FeedClock.Stamp(), recovery.RequestId);
        feed.StepWall(TimeSpan.FromHours(1));
        feed.RunWithAlives(TimeSpan.FromMinutes(4));
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromMinutes(1));
        Assert.Equal(0, feed.Counters.TimedOut());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    // ---- the producer's clock at its first alive

    // The actor tells the machine the earliest alive of every slot, not only of the first: once an alive of the
    // producer was handled, what one more shows of the producer's clock lowers no checkpoint.
    [Fact]
    public void AnEarlierAliveOfASlotToldAfterTheFirstAliveLowersNoCheckpoint()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long taken = feed.Now();
        Assert.Equal(taken, feed.Machine.Checkpoint(1, Harness.Pre));

        long earlier = taken - 10_000;
        feed.Machine.ClockSeen(
            Harness.Pre, earlier, earlier, feed.FeedClock.Stamp(), feed.Producers.EnableEpoch(Harness.Pre));

        Assert.Equal(taken, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void AnEarlierAliveToldWhileTheFirstRecoveryIsInFlightMovesNothing()
    {
        // the client's start gives the session a checkpoint an earlier clock could take back
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now() - 30_000);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        long from = feed.Now() - 60_000;
        feed.Machine.Alive(Harness.Pre, from, feed.FeedClock.Stamp(), true);
        Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Pre));
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        Assert.True(checkpoint > from - 30_000);
        DateTimeOffset? point = feed.TimestampForRecovery(Harness.Pre);

        feed.Machine.ClockSeen(
            Harness.Pre,
            from - 30_000,
            from - 30_000,
            feed.FeedClock.Stamp(),
            feed.Producers.EnableEpoch(Harness.Pre));

        Assert.Equal(checkpoint, feed.Machine.Checkpoint(1, Harness.Pre));
        Assert.Equal(point, feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void ClockSeenOfAProducerTheListDoesNotHaveIsCounted()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();

        feed.Machine.ClockSeen(9, feed.Now(), feed.Now(), feed.FeedClock.Stamp(), 0);

        Assert.Equal(1, feed.Counters.UnknownProducers());
    }

    [Fact]
    public void ClockSeenOfAnAliveWithoutAPositiveStampCapsNothing()
    {
        long from = feed.Now() + 59_000;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long now = feed.Now();

        feed.Machine.ClockSeen(
            Harness.Pre, 0, now - 30_000, feed.FeedClock.Stamp(), feed.Producers.EnableEpoch(Harness.Pre));

        Assert.Equal(from, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void ClockSeenCapsAStartAtTheSdksClockAtItsReceipt()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now() + 59_000);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        Stamp received = feed.FeedClock.Stamp();

        feed.Machine.ClockSeen(
            Harness.Pre,
            received.Wall + 10_000,
            received.Wall + 10_000,
            received,
            feed.Producers.EnableEpoch(Harness.Pre));

        Assert.Equal(received.Wall, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void ClockSeenKeepsTheEarliestReceiptAsTheFirstClock()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now() + 59_000);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long t0 = feed.Now();
        long epoch = feed.Producers.EnableEpoch(Harness.Pre);
        feed.Machine.ClockSeen(Harness.Pre, t0, t0, Stamp.Of(t0), epoch);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        long second = feed.Now();
        feed.Machine.ClockSeen(Harness.Pre, second - 30_000, second - 30_000, Stamp.Of(second), epoch);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        long third = feed.Now();

        feed.Machine.Alive(Harness.Pre, third - 30_000, third - 30_000, Stamp.Of(third), true);

        Assert.Equal(t0 - 30_000, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void ClockSeenKeepsTheEarliestReceiptWhenToldOutOfOrder()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now() + 59_000);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long t0 = feed.Now();
        long epoch = feed.Producers.EnableEpoch(Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        long later = feed.Now();
        feed.Machine.ClockSeen(Harness.Pre, later - 30_000, later - 30_000, Stamp.Of(later), epoch);
        feed.Machine.ClockSeen(Harness.Pre, t0, t0, Stamp.Of(t0), epoch);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        long third = feed.Now();

        feed.Machine.Alive(Harness.Pre, third - 30_000, third - 30_000, Stamp.Of(third), true);

        Assert.Equal(t0 - 30_000, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void ClockSeenKeepsTheEarliestReceiptWhenTheWallClockIsSetBackBetweenTheAlives()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now() + 59_000);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long t0 = feed.Now();
        long epoch = feed.Producers.EnableEpoch(Harness.Pre);
        // a producer thirty seconds behind whose first alive does not show it; the wall clock then goes back by fifteen
        feed.Machine.ClockSeen(Harness.Pre, t0, t0, Stamp.Of(t0), epoch);
        long second = t0 + 10_000;
        feed.Machine.ClockSeen(
            Harness.Pre, second - 30_000, second - 30_000, new Stamp(second - 15_000, second), epoch);
        long third = t0 + 20_000;

        feed.Machine.Alive(
            Harness.Pre, third - 30_000, third - 30_000, new Stamp(third - 15_000, third), true);

        Assert.Equal(t0 - 30_000, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void ClockSeenKeepsTheFirstOfTwoAlivesReceivedAtTheSameMoment()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now() + 59_000);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long t0 = feed.Now();
        long epoch = feed.Producers.EnableEpoch(Harness.Pre);
        feed.Machine.ClockSeen(Harness.Pre, t0, t0, new Stamp(t0, t0), epoch);
        feed.Machine.ClockSeen(Harness.Pre, t0 + 500, t0 + 500, new Stamp(t0 + 500, t0), epoch);
        long third = t0 + 20_000;

        feed.Machine.Alive(Harness.Pre, third - 30_000, third - 30_000, Stamp.Of(third), true);

        Assert.Equal(t0 - 30_000, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void ClockSeenKeepsTheEarliestPointWhenTheEarlierReceiptIsToldLast()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now() + 59_000);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long t0 = feed.Now();
        long epoch = feed.Producers.EnableEpoch(Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        long later = feed.Now();
        feed.Machine.ClockSeen(Harness.Pre, later - 30_000, later - 30_000, Stamp.Of(later), epoch);
        feed.Machine.ClockSeen(Harness.Pre, t0, t0, Stamp.Of(t0), epoch);
        feed.Open(1, MessageInterest.AllMessages);

        feed.Machine.Alive(Harness.Pre, later, Stamp.Of(later), false);

        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(t0 - 20_000),
            feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void ClockSeenKeepsTheEarliestPointWhenALaterAliveShowsALaterOne()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now() + 59_000);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long t0 = feed.Now();
        long epoch = feed.Producers.EnableEpoch(Harness.Pre);
        feed.Machine.ClockSeen(Harness.Pre, t0 - 30_000, t0 - 30_000, Stamp.Of(t0), epoch);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        long later = feed.Now();
        feed.Machine.ClockSeen(Harness.Pre, later, later, Stamp.Of(later), epoch);
        feed.Open(1, MessageInterest.AllMessages);

        feed.Machine.Alive(Harness.Pre, later, Stamp.Of(later), false);

        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(t0 - 30_000),
            feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void ClockSeenLowersTheFirstPointFromALaterReceipt()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now() + 59_000);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long t0 = feed.Now();
        long epoch = feed.Producers.EnableEpoch(Harness.Pre);
        feed.Machine.ClockSeen(Harness.Pre, t0, t0, Stamp.Of(t0), epoch);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        long later = feed.Now();
        feed.Machine.ClockSeen(Harness.Pre, later - 30_000, later - 30_000, Stamp.Of(later), epoch);
        feed.Open(1, MessageInterest.AllMessages);

        feed.Machine.Alive(Harness.Pre, later, Stamp.Of(later), false);

        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(t0 - 20_000),
            feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void AClientsRecoveryPointInTheFutureAsksFromNow()
    {
        long from = feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()), feed.LastSnapshot(Harness.Pre).After);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()), feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void AColdStartWithAnInitialSnapshotIntervalAsksThatFarBack()
    {
        var feed = new Harness(Harness.Settings() with { InitialSnapshotInterval = TimeSpan.FromMinutes(30) });
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(3));
        feed.Alive(Harness.Pre);
        long boundary = feed.Now() - 3_000 - (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
        // from when the feed opened
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(boundary), feed.LastSnapshot(Harness.Pre).After);

        // asked for again a minute later: the boundary stays where it was
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromMinutes(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(boundary), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void AColdStartWithAnInitialSnapshotIntervalResumesFromThatInterval()
    {
        var feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(30)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        long boundary = feed.Now() - (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
        feed.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(boundary), feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void AGapOlderThanTheCheckpointHoldsTheResumePointUntilItsRecoveryCompletes()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Clock.Advance(TimeSpan.FromMinutes(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long lost = feed.Now();
        feed.Machine.ConnectionDown();
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lost), feed.TimestampForRecovery(Harness.Pre));

        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Machine.ConnectionUp();
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        Assert.Equal(feed.Now(), feed.Machine.Checkpoint(1, Harness.Pre));
        // the gap's start, older than the checkpoint
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lost), feed.TimestampForRecovery(Harness.Pre));

        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lost), recovery.After);
        long requestedAt = feed.Now();
        // while the recovery is in flight
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lost), feed.TimestampForRecovery(Harness.Pre));
        feed.Complete(recovery, 1);
        // the recovery's request, past the checkpoint
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(requestedAt), feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void ALaterAliveAfterARefusedFirstRecoveryStillTakesTheStartBackToTheProducersClockAtTheFirstAlive()
    {
        long behind = 30_000;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now() + 59_000);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long first = feed.Now();
        feed.Machine.Alive(Harness.Pre, first + 20_000, first, feed.FeedClock.Stamp(), true);
        var refused = feed.LastSnapshot(Harness.Pre);
        // the first recovery's start
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(first), refused.After);
        feed.Refuse(refused);

        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Machine.Alive(Harness.Pre, feed.Now() - behind, feed.FeedClock.Stamp(), true);
        // the session's start
        Assert.Equal(first - behind, feed.Machine.Checkpoint(1, Harness.Pre));
        var again = feed.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(refused.RequestId, again.RequestId);
        // the start of the recovery asked for again
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(first - behind), again.After);
    }

    [Fact]
    public void ALaterAliveBeforeTheFirstRecoveryTakesTheStartBackToTheProducersClockAtTheFirstAlive()
    {
        long behind = 30_000;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now() + 59_000);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelLost(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long first = feed.Now();
        feed.Machine.Alive(Harness.Pre, first + 20_000, first, feed.FeedClock.Stamp(), true);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Machine.Alive(Harness.Pre, feed.Now() - behind, feed.FeedClock.Stamp(), true);
        // recoveries while the queue is not bound
        Assert.Empty(feed.Snapshots(Harness.Pre));
        // the session's start
        Assert.Equal(first - behind, feed.Machine.Checkpoint(1, Harness.Pre));
        for (int i = 0; i < 6; i++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(10));
            feed.Machine.Alive(Harness.Pre, feed.Now() - behind, feed.FeedClock.Stamp(), true);
        }

        // the resume point a minute on
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(first - behind), feed.TimestampForRecovery(Harness.Pre));

        feed.Machine.ChannelReopened(1);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(first - behind), feed.LastSnapshot(Harness.Pre).After);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Machine.Alive(Harness.Pre, feed.Now() - 2 * behind, feed.FeedClock.Stamp(), true);
        // the session's start once the recovery was asked for
        Assert.Equal(first - behind, feed.Machine.Checkpoint(1, Harness.Pre));

        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        long completed = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Machine.Alive(Harness.Pre, feed.Now() - 3 * behind, feed.FeedClock.Stamp(), true);
        // the session's checkpoint once the recovery completed
        Assert.Equal(completed, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void ALaterAliveDoesNotMoveTheResumePointPastWhatTheSessionProcessed()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long checkpoint = feed.Now();
        // the alive channel is ahead of the session, whose queue still holds what came since
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        Assert.Equal(checkpoint, feed.Machine.Checkpoint(1, Harness.Pre));
        // the session's checkpoint, not the later alive
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void ALossToldBeforeAColdStartLeavesTheFirstRecoveryAtTheIntervalBeforeTheStart()
    {
        foreach (string loss in new[] { "connection", "channel" })
        {
            var feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(30)));
            feed.Open(1, MessageInterest.AllMessages);
            Lose(feed, loss);
            feed.Clock.Advance(TimeSpan.FromMinutes(1));
            feed.Start();
            long boundary = feed.Now() - (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
            feed.Alive(Harness.Pre);
            // the loss lost a minute before start
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(boundary), feed.LastSnapshot(Harness.Pre).After);
        }
    }

    [Fact]
    public void ALossToldBeforeStartLeavesTheFirstRecoveryAtTheClientsRecoveryPoint()
    {
        foreach (RecoverySettings settings in new[]
                 {
                     Harness.Settings(),
                     Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(30))
                 })
        {
            foreach (string loss in new[] { "connection", "channel" })
            {
                var feed = new Harness(settings);
                // more recent than the interval, so neither a full snapshot nor the interval hides it
                long from = feed.Now() - (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
                feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
                feed.Open(1, MessageInterest.AllMessages);
                Lose(feed, loss);
                feed.Clock.Advance(TimeSpan.FromSeconds(3));
                feed.Start();
                feed.Alive(Harness.Pre);
                // the loss lost before start, with an initial interval of settings.InitialSnapshotInterval
                Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.LastSnapshot(Harness.Pre).After);
                Assert.Equal(from, feed.Machine.Checkpoint(1, Harness.Pre));
            }
        }
    }

    [Fact]
    public void ALostConnectionRecoversFromTheOldestCheckpointOfTheSessionsThatReceiveTheProducer()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.PrematchMessagesOnly);
        feed.Open(3, MessageInterest.LiveMessagesOnly);
        feed.Start();
        feed.BothUp(1, 2, 3);
        feed.Clock.Advance(TimeSpan.FromMinutes(1));
        long t = feed.Now();
        feed.Machine.Processed(1, Harness.Pre, t - 10_000, Stamp.Of(t), 0);
        feed.Machine.Processed(2, Harness.Pre, t - 40_000, Stamp.Of(t), 0);
        feed.Machine.Processed(1, Harness.Live, t - 5_000, Stamp.Of(t), 0);
        feed.Machine.Processed(3, Harness.Live, t - 2_000, Stamp.Of(t), 0);

        feed.Machine.ConnectionDown();
        Assert.Equal(StatusCause.ConnectionLost, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.Equal(ProducerStatusReason.DownOther, feed.LastStatus(Harness.Pre)!.Reason());
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        feed.Alive(Harness.Pre);
        // while the connection is down
        Assert.Single(feed.Snapshots(Harness.Pre));

        feed.Machine.ConnectionUp();
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(t - 40_000), feed.LastSnapshot(Harness.Pre).After);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(t - 5_000), feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void AMessageFromTheProducersFutureMovesNeitherTheResumePointNorTheRecoveryPastItsNow()
    {
        foreach (long offset in new long[] { 0, 600_000, -600_000 })
        {
            var feed = Harness.UpWith(MessageInterest.AllMessages);
            feed.Clock.Advance(TimeSpan.FromSeconds(5));
            // the producer's clock behind the SDK's by the offset, or ahead of it, as its alive says
            feed.Machine.Alive(Harness.Pre, feed.Now() - offset, Stamp.Of(feed.Now()), true);
            long producerNow = feed.Now() - offset;
            // one message stamped an hour ahead: a component's fast clock, or a bad value
            long ahead = producerNow + 3_600_000;
            long takenAt = feed.Now();
            feed.Machine.Processed(1, Harness.Pre, ahead, Stamp.Of(takenAt), 0);
            // the checkpoint keeps it, no later than the SDK's clock
            Assert.Equal(takenAt, feed.Machine.Checkpoint(1, Harness.Pre));
            // the resume point, with an offset of offset ms
            Assert.Equal(
                DateTimeOffset.FromUnixTimeMilliseconds(Math.Min(producerNow, feed.Now())),
                feed.TimestampForRecovery(Harness.Pre));

            feed.Machine.ConnectionDown();
            feed.Clock.Advance(TimeSpan.FromSeconds(10));
            feed.Machine.ConnectionUp();
            feed.Machine.Alive(Harness.Pre, feed.Now() - offset, Stamp.Of(feed.Now()), true);
            // from the checkpoint the SDK's clock held, or the producer's now if that is earlier
            long from = Math.Min(takenAt, Math.Min(feed.Now() - offset, feed.Now()));
            // the recovery, with an offset of offset ms
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.LastSnapshot(Harness.Pre).After);
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.TimestampForRecovery(Harness.Pre));
        }
    }

    [Fact]
    public void AProducerGapAfterTheLastSessionClosedWhileTheFeedRunsChangesNothing()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        var processed = DateTimeOffset.FromUnixTimeMilliseconds(feed.Now());
        Assert.Equal(processed, feed.TimestampForRecovery(Harness.Pre));
        feed.Close(1);
        feed.Unsubscribed(Harness.Pre);
        // no session receives it: it keeps what it had
        Assert.Equal(processed, feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void AProducerNoSessionReceivesReportsTheClientsStartAndOneWhoseSessionClosedItsLastPoint()
    {
        long from = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Live, from);
        feed.Open(1, MessageInterest.LiveMessagesOnly);
        feed.Open(new SessionInfo(2, MessageInterest.SystemAliveOnlyMessages, true));
        feed.Start();
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        // no session receives it
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.TimestampForRecovery(Harness.Pre));

        // the session's last alive is its checkpoint once the recovery has closed its gap
        long checkpoint = feed.Now();
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), feed.TimestampForRecovery(Harness.Live));
        feed.Close(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        // its only session closed
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), feed.TimestampForRecovery(Harness.Live));
    }

    [Fact]
    public void AProducerThatStopsSendingHoldsTheResumePointAtItsLastSubscribedAlive()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        long lastSubscribed = feed.Now();
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()), feed.TimestampForRecovery(Harness.Pre));
        feed.Unsubscribed(Harness.Pre);
        // the producer's gap, older than the session's checkpoint
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void AProducersClockAheadOfTheSdksThatStepsBackLeavesNothingUncovered()
    {
        long lead = (long)TimeSpan.FromHours(1).TotalMilliseconds;
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        for (int i = 0; i < 3; i++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(10));
            long ahead = feed.Now() + lead;
            feed.Machine.Alive(Harness.Pre, ahead, ahead, Stamp.Of(feed.Now()), true);
            feed.Machine.Processed(1, Harness.Pre, ahead, ahead, Stamp.Of(feed.Now()), 0);
            feed.Machine.SessionAlive(1, Harness.Pre, ahead, ahead, Stamp.Of(feed.Now()), true);
        }

        // a mark no later than the SDK's clock
        Assert.Equal(feed.Now(), feed.Machine.Checkpoint(1, Harness.Pre));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()), feed.TimestampForRecovery(Harness.Pre));
        feed.Machine.ConnectionDown();
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.Machine.ConnectionUp();
        var first = feed.LastSnapshot(Harness.Pre);
        long requestedAt = feed.Now();
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(requestedAt - 2_000), first.After);
        feed.Complete(first, 1);
        // the session has handled something it took since, which moves no checkpoint: nothing it took before the
        // snapshot complete is still on its way to the machine, so a loss starts where the completion moved it
        // a millisecond after the completion: a take in its millisecond counts as one before it
        feed.Clock.Advance(TimeSpan.FromMilliseconds(1));
        long stamp = feed.Now() + lead;
        feed.Machine.SessionAlive(1, Harness.Pre, stamp, stamp, Stamp.Of(feed.Now()), false);
        // the request's time, no later than the SDK's clock
        Assert.Equal(requestedAt, feed.Machine.Checkpoint(1, Harness.Pre));

        // the producer's clock steps back to the SDK's
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        long steppedAt = feed.Now();
        feed.Alive(Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        int before = feed.Snapshots(Harness.Pre).Count;
        feed.Machine.ConnectionDown();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.ConnectionUp();
        // a recovery after the loss
        Assert.Equal(before + 1, feed.Snapshots(Harness.Pre).Count);
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);
        // the recovery after the loss, the clock stepped back at steppedAt
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(requestedAt), second.After);
        Assert.True(second.After <= DateTimeOffset.FromUnixTimeMilliseconds(steppedAt));
    }

    [Fact]
    public void ARecoveryAskedForAgainStartsFromTheSamePoint()
    {
        long from = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Accept(first);
        // live messages and alives go on while the snapshot comes, and some of it arrives
        long t = feed.Now();
        feed.Machine.Processed(1, Harness.Pre, t - 1_000, Stamp.Of(t), first.RequestId);
        feed.Machine.Processed(1, Harness.Pre, t, Stamp.Of(t), 0);
        feed.SessionAlive(1, Harness.Pre);
        Assert.Equal(t, feed.Machine.Checkpoint(1, Harness.Pre));

        // the rest never comes: past the deadline for its snapshot complete it is asked for again
        feed.RunWithAlives(TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(6)));
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.Equal(1, feed.Counters.TimedOut());
        Assert.Equal(first.After, again.After);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), again.After);
    }

    [Fact]
    public void ASessionOpenedAfterStartThatProcessedNothingKeepsItsInitialBoundaryForALaterLoss()
    {
        var feed = new Harness(Harness.Settings() with { InitialSnapshotInterval = TimeSpan.FromMinutes(30) });
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromMinutes(5));
        // opened after start, before any alive, and taking no snapshot completes
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        long boundary = feed.Now() - (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
        feed.Alive(Harness.Pre);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        feed.Clock.Advance(TimeSpan.FromHours(1));
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        feed.Alive(Harness.Pre);
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        // from where it started when it opened, not 30 minutes before the loss
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(boundary), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void ASessionOpenedLaterStartsNoLaterThanTheSdksClock()
    {
        long lead = (long)TimeSpan.FromHours(1).TotalMilliseconds;
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        long ahead = feed.Now() + lead;
        feed.Machine.Alive(Harness.Pre, ahead, ahead, Stamp.Of(feed.Now()), true);
        feed.Machine.Processed(1, Harness.Pre, ahead, ahead, Stamp.Of(feed.Now()), 0);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Open(2, MessageInterest.AllMessages);
        Assert.True(feed.Machine.Checkpoint(2, Harness.Pre) <= feed.Now());
        Assert.True(feed.TimestampForRecovery(Harness.Pre) <= DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()));
    }

    /// <summary>
    /// The prematch producer's clock runs an hour ahead of the SDK's, for longer than the alive dispatcher's
    /// minute. A recovery and an event recovery of it are asked for together, and the API accepts both. Near
    /// their deadlines the session takes a live message the producer sent just before them, by its own stamp:
    /// queued ahead of both snapshots, it puts both deadlines off. Whether a message was sent before a request
    /// reads the producer's clock as its last alive shows it, an hour ahead; read at the point a request is
    /// placed at, the SDK's clock, the message would count as sent after, and both would time out.
    /// </summary>
    [Fact]
    public void AMessageOfAProducerAheadOfTheSdkSentBeforeARequestPutsOffItsDeadline()
    {
        long lead = (long)TimeSpan.FromHours(1).TotalMilliseconds;
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        RunAhead(feed, lead, 70);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        IOutbox.Call eventCall = feed.Calls[^1];
        long sentBefore = feed.Now() + lead - 1_000;
        feed.Accept(recovery);
        feed.Accept(eventCall);

        RunAhead(feed, lead, (int)(feed.ConfiguredSettings.SnapshotCompleteTimeout - TimeSpan.FromSeconds(10)).TotalSeconds);
        feed.Machine.Processed(1, Harness.Pre, sentBefore, feed.Now(), feed.FeedClock.Stamp(), 0);
        RunAhead(feed, lead, 20);

        // recoveries timed out
        Assert.Equal(0, feed.Counters.TimedOut());
        Assert.Equal(recovery.RequestId, feed.LastSnapshot(Harness.Pre).RequestId);
        EventRecoveryStatus? status = feed.RecoveryStatuses.Get(eventCall.RequestId);
        Assert.NotNull(status);
        Assert.Equal(EventRecoveryStatus.State.Pending, status.StateValue);
    }

    /// <summary>
    /// Second by second for <paramref name="seconds"/>, ticking, with the prematch producer's alives stamped and marked
    /// <paramref name="lead"/> ahead of the SDK's clock, as the dispatcher marks them a minute on, and the live producer's
    /// on time, every ten seconds.
    /// </summary>
    private static void RunAhead(Harness feed, long lead, int seconds)
    {
        for (int second = 1; second <= seconds; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                long ahead = feed.Now() + lead;
                feed.Machine.Alive(Harness.Pre, ahead, ahead, feed.FeedClock.Stamp(), true);
                feed.Alive(Harness.Live);
            }

            feed.Machine.Tick();
        }
    }

    [Fact]
    public void ASessionOpenedLaterTakesAStartInTheProducersFutureCappedAtItsNow()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre, feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long producerNow = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Machine.Alive(Harness.Pre, producerNow, Stamp.Of(feed.Now()), false);
        feed.Open(1, MessageInterest.AllMessages);
        // the session's checkpoint, the producer's clock an hour behind
        Assert.Equal(producerNow, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void ASessionThatProcessedNothingKeepsItsInitialBoundaryForALaterLoss()
    {
        var feed = new Harness(Harness.Settings() with { InitialSnapshotInterval = TimeSpan.FromMinutes(30) });
        feed.Open(1, MessageInterest.HighPriorityMessages);
        // the low-priority session takes no snapshot completes, so nothing moves its checkpoint
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        long boundary = feed.Now() - (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Clock.Advance(TimeSpan.FromHours(1));
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        feed.Alive(Harness.Pre);
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        // from where its first recovery started, not 30 minutes before the loss
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(boundary), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void AStartCappedAtTheProducersNowIsNoClamp()
    {
        // the client's start is an hour ahead of the producer's clock: the recovery asks from its now
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre, feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        // capped at the producer's now
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()), feed.LastSnapshot(Harness.Pre).After);
        Assert.DoesNotContain(
            feed.Log.Lines,
            line => line.Contains("stateful recovery window", StringComparison.Ordinal));
    }

    [Fact]
    public void AStartInTheProducersFutureIsCappedInTheGapItOpensWhileNothingCanBeAskedFor()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre, feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelLost(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long firstAlive = feed.Now();
        feed.Alive(Harness.Pre);
        // nothing asked while the channel is away
        Assert.Empty(feed.Snapshots(Harness.Pre));
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.Machine.ChannelReopened(1);
        // from the producer's now at its first alive
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(firstAlive), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void AStartInTheProducersFutureIsNotKeptAsTheCheckpointOnceTheProducersNowIsKnown()
    {
        foreach (long offset in new long[] { 0, 3_600_000 })
        {
            var feed = new Harness();
            feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now() + 3_600_000);
            feed.Open(1, MessageInterest.AllMessages);
            feed.Start();
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            long requestedAt = feed.Now() - offset;
            feed.Machine.Alive(Harness.Pre, requestedAt, Stamp.Of(feed.Now()), true);
            var first = feed.LastSnapshot(Harness.Pre);
            // capped at the producer's now
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(requestedAt), first.After);
            feed.Complete(first, 1);
            // the checkpoint after the first recovery
            Assert.Equal(requestedAt, feed.Machine.Checkpoint(1, Harness.Pre));

            for (int i = 0; i < 3; i++)
            {
                feed.Clock.Advance(TimeSpan.FromSeconds(10));
                feed.Machine.Alive(Harness.Pre, feed.Now() - offset, Stamp.Of(feed.Now()), true);
            }

            // the resume point 30 s on, nothing processed
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(requestedAt), feed.TimestampForRecovery(Harness.Pre));
            feed.Machine.ConnectionDown();
            feed.Clock.Advance(TimeSpan.FromSeconds(2));
            feed.Machine.ConnectionUp();
            var second = feed.LastSnapshot(Harness.Pre);
            Assert.NotEqual(first.RequestId, second.RequestId);
            // the recovery after a loss
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(requestedAt), second.After);
        }
    }

    [Fact]
    public void AZeroInitialSnapshotIntervalAsksFromTheFeedClocksNowWithNoHistory()
    {
        var feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.Zero));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        long opened = feed.Now();
        feed.Clock.Advance(TimeSpan.FromSeconds(3));
        feed.Alive(Harness.Pre);
        // from when the feed opened, not a full snapshot as for an interval that is not set
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(opened), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void AnAliveFromTheProducersFutureMovesNoRecoveryPastItsNow()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        long ahead = feed.Now() + 3_600_000;
        feed.Machine.Alive(Harness.Pre, ahead, Stamp.Of(feed.Now()), true);
        // the next alive is on time again: the offset is back to none
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        long onTime = feed.Now();
        feed.Alive(Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        // the producer stopped sending: every session misses what came after its last subscribed alive
        int before = feed.Snapshots(Harness.Pre).Count;
        feed.Unsubscribed(Harness.Pre);
        Assert.Equal(before + 1, feed.Snapshots(Harness.Pre).Count);
        // not the alive an hour ahead: the last one on time
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(onTime), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void AnAliveStampedAheadOfItsProducerMovesNeitherTheCheckpointNorTheResumePointPastTheRequest()
    {
        foreach (int aheadAlives in new[] { 1, 3 })
        {
            var feed = Harness.UpWith(MessageInterest.AllMessages);
            feed.Clock.Advance(TimeSpan.FromSeconds(5));
            long processed = feed.Now();
            feed.Machine.Processed(1, Harness.Pre, processed, Stamp.Of(feed.Now()), 0);
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            feed.Machine.ConnectionDown();
            // longer than the maximum inactivity: the next alive asks for the recovery
            feed.Advance(TimeSpan.FromSeconds(30));
            feed.Machine.ConnectionUp();
            int before = feed.Snapshots(Harness.Pre).Count;

            long requestedAt = 0;
            for (int i = 0; i < aheadAlives; i++)
            {
                if (i > 0)
                {
                    feed.Clock.Advance(TimeSpan.FromSeconds(10));
                }

                long now = feed.Now();
                requestedAt = i == 0 ? now : requestedAt;
                feed.Machine.Alive(Harness.Pre, now + 3_600_000, now, Stamp.Of(now), true);
            }

            // the first alive asks for the recovery
            Assert.Equal(before + 1, feed.Snapshots(Harness.Pre).Count);
            var first = feed.LastSnapshot(Harness.Pre);
            // from the oldest gap: the silence's, at the last alive before
            Assert.True(first.After <= DateTimeOffset.FromUnixTimeMilliseconds(processed));
            feed.Complete(first, 1);
            // the session has handled something it took since, which moves no checkpoint: nothing it took before the
            // snapshot complete is still on its way to the machine, so a loss starts where the completion moved it
            // a millisecond after the completion: a take in its millisecond counts as one before it
            feed.Clock.Advance(TimeSpan.FromMilliseconds(1));
            long stamp = feed.Now() + 3_600_000;
            feed.Machine.SessionAlive(1, Harness.Pre, stamp, feed.Now(), Stamp.Of(feed.Now()), false);
            // the checkpoint once the snapshot completed, and the resume point
            Assert.Equal(requestedAt, feed.Machine.Checkpoint(1, Harness.Pre));
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(requestedAt), feed.TimestampForRecovery(Harness.Pre));

            // the producer's alives are on time again; the session processes nothing
            feed.Clock.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            // the resume point after an alive on time
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(requestedAt), feed.TimestampForRecovery(Harness.Pre));
            feed.Machine.ConnectionDown();
            feed.Clock.Advance(TimeSpan.FromSeconds(2));
            feed.Machine.ConnectionUp();
            var second = feed.LastSnapshot(Harness.Pre);
            Assert.NotEqual(first.RequestId, second.RequestId);
            // the recovery after a loss
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(requestedAt), second.After);
        }
    }

    [Fact]
    public void AnAliveWithoutAPositiveTimestampMovesNeitherTheResumePointNorTheRecovery()
    {
        foreach (long stamp in new long[] { 0, -3_600_000 })
        {
            var feed = Harness.UpWith(MessageInterest.AllMessages);
            feed.Clock.Advance(TimeSpan.FromSeconds(5));
            long processed = feed.Now();
            feed.Machine.Processed(1, Harness.Pre, processed, Stamp.Of(feed.Now()), 0);
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            // a bad value: as an offset it would put the producer's now at or before the epoch
            feed.Machine.Alive(Harness.Pre, stamp, Stamp.Of(feed.Now()), true);
            // the resume point, after an alive stamped stamp
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(processed), feed.TimestampForRecovery(Harness.Pre));

            int before = feed.Snapshots(Harness.Pre).Count;
            feed.Machine.Alive(Harness.Pre, stamp, Stamp.Of(feed.Now()), false);
            // recoveries, after an unsubscribed alive stamped stamp
            Assert.Equal(before, feed.Snapshots(Harness.Pre).Count);
            Assert.False(feed.Producers.IsProducerDown(Harness.Pre));

            feed.Machine.ConnectionDown();
            feed.Clock.Advance(TimeSpan.FromSeconds(10));
            feed.Machine.ConnectionUp();
            feed.Alive(Harness.Pre);
            // the recovery after a loss, with an alive stamped stamp before it
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(processed), feed.LastSnapshot(Harness.Pre).After);
        }
    }

    [Fact]
    public void OneAliveStampedAheadOfAProducerBehindTheSdkMovesNoPoint()
    {
        long behind = 600_000;
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.Alive(Harness.Pre, feed.Now() - behind, Stamp.Of(feed.Now()), true);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        long producerNow = feed.Now() - behind;
        feed.Machine.Alive(Harness.Pre, feed.Now() + 3_600_000, producerNow, Stamp.Of(feed.Now()), true);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Complete(recovery, 1);
        // the checkpoint the recovery set
        Assert.Equal(producerNow, feed.Machine.Checkpoint(1, Harness.Pre));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(producerNow), feed.TimestampForRecovery(Harness.Pre));

        // the producer stops sending: its gap starts at the last subscribed alive, as marked
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.Alive(Harness.Pre, feed.Now() - behind, Stamp.Of(feed.Now()), false);
        // the recovery after the unsubscribed alive
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(producerNow), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void TheFirstAliveHandledLateCapsTheStartAtTheProducersClockAtItsReceipt()
    {
        long behind = 30_000;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now() + 59_000);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Stamp received = feed.FeedClock.Stamp();
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Machine.Alive(Harness.Pre, received.Wall - behind, received, true);
        // the first recovery's start
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(received.Wall - behind), feed.LastSnapshot(Harness.Pre).After);
        // the session's start
        Assert.Equal(received.Wall - behind, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void TheRecoveryTimestampIsTheClientsStartUntilTheStartThenTheFeedsOwn()
    {
        long from = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        feed.Open(1, MessageInterest.AllMessages);
        // before the start
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.TimestampForRecovery(Harness.Pre));
        // nothing set, before the start
        Assert.Null(feed.TimestampForRecovery(Harness.Live));

        feed.Start();
        feed.Producers.Opened();
        // seeded
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.TimestampForRecovery(Harness.Pre));
        // a session that misses everything
        Assert.Null(feed.TimestampForRecovery(Harness.Live));
        // a full snapshot is a point of its own: what the client sets now does not show through. Java ignores the
        // set after the start with a warning; here the setter throws once the feed is open, on purpose.
        Assert.Throws<InvalidOperationException>(
            () => feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Live, feed.Now()));
        // a full snapshot, whatever the client sets once the feed is open
        Assert.Null(feed.TimestampForRecovery(Harness.Live));
        Assert.Throws<InvalidOperationException>(
            () => feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now()));
        // a start the client sets once the feed is open
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.TimestampForRecovery(Harness.Pre));

        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        long requestedAt = feed.Now();
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        // the completed recovery's request
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(requestedAt), feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void TheResumePointAfterTheHighPriorityMarkerIsWhereTheRecoveryBeganWhileTheLowPriorityQueueMayHoldIt()
    {
        Harness split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
        Assert.True(
            DateTimeOffset.FromUnixTimeMilliseconds(split.Machine.Checkpoint(1, Harness.Live)) > recovery.After!.Value);
        Assert.True(
            DateTimeOffset.FromUnixTimeMilliseconds(split.Machine.Checkpoint(2, Harness.Live)) > recovery.After!.Value);
        // a restart now must not miss what session 2's queue may still hold of the recovery
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));
    }

    [Fact]
    public void TheResumePointIsTheCheckpointAgainOnceTheLowPrioritySessionTookWhatCameAfterTheRecovery()
    {
        Harness split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        split.RunWithAlives(TimeSpan.FromSeconds(40));

        long checkpoint = Math.Min(
            split.Machine.Checkpoint(1, Harness.Live), split.Machine.Checkpoint(2, Harness.Live));
        var point = split.TimestampForRecovery(Harness.Live);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), point);
        Assert.True(point > recovery.After);
    }

    [Fact]
    public void TheResumePointIsTheOldestCheckpointAmongTheSessions()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.Clock.Advance(TimeSpan.FromMinutes(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        // session 2 is half a minute behind: what it has not processed is only in its queue
        feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(30));
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - 30_000),
            feed.TimestampForRecovery(Harness.Pre));

        feed.Close(2);
        // with the session behind closed
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()), feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void TheResumePointOfASessionThatTakesSnapshotCompletesIsItsCheckpointAfterItsMarker()
    {
        foreach (MessageInterest interest in new[] { MessageInterest.AllMessages, MessageInterest.HighPriorityMessages })
        {
            var single = new Harness();
            single.Open(1, interest);
            single.Start();
            single.BothUp(1);
            single.Clock.Advance(TimeSpan.FromSeconds(5));
            single.LiveMessage(1, Harness.Live, TimeSpan.Zero);
            single.Unsubscribed(Harness.Live);
            var recovery = single.LastSnapshot(Harness.Live);
            single.Complete(recovery, 1);

            var point = single.TimestampForRecovery(Harness.Live);
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(single.Machine.Checkpoint(1, Harness.Live)), point);
            Assert.True(point > recovery.After);
        }
    }

    [Fact]
    public void TheResumePointWhileTheRecoveryIsInFlightIsWhereTheGapItCoversBegan()
    {
        Harness split = SplitFeedRecoveringLivesOwnGap();
        // the gap it covers is open until it completes
        Assert.Equal(split.LastSnapshot(Harness.Live).After, split.TimestampForRecovery(Harness.Live));
    }

    // ---- a disabled producer and the discards it brings

    [Fact]
    public void ADisabledProducerIsNotRecoveredAndAnUnknownOneIsCounted()
    {
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Live);
        feed.Unsubscribed(Harness.Live);
        feed.Machine.Alive(9, feed.Now(), Stamp.Of(feed.Now()), true);
        feed.Machine.Processed(1, 9, feed.Now(), Stamp.Of(feed.Now()), 0);
        Assert.Empty(feed.Calls);
        Assert.Empty(feed.Statuses);
        Assert.Equal(2, feed.Counters.UnknownProducers());
    }

    [Fact]
    public void ADiscardOfTheOnlySessionAwaitedEndsTheRecoveryAtOnceWithItsGapKeptAndItIsAskedAgainOnceEnabled()
    {
        var first = LiveFirstRecoveryInFlight(1);
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Live);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, first.RequestId);
        // before any snapshot complete: nothing more is awaited
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Live));
        feed.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);

        // the attempt is over
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Live));
        // not a completion
        Assert.Equal(0, feed.Counters.Completed());
        Assert.Equal(1, feed.Counters.Abandoned());
        Assert.Equal(0, feed.Counters.Failed());
        // the checkpoint stays
        Assert.Equal(checkpoint, feed.Machine.Checkpoint(1, Harness.Live));
        // no failure and no status of any kind
        Assert.Empty(feed.StatusesOf(Harness.Live));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        feed.Advance(TimeSpan.FromSeconds(1));
        // disabled: not asked for
        Assert.Single(feed.Snapshots(Harness.Live));

        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        // at the first tick after, with no backoff
        Assert.Equal(2, feed.Snapshots(Harness.Live).Count);
        // from where the first began
        Assert.Equal(first.After, feed.LastSnapshot(Harness.Live).After);
        // not up for the one that was discarded
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));

        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.FirstRecoveryCompleted, feed.LastStatus(Harness.Live)!.Cause);
        Assert.Equal(1, feed.Counters.Completed());
        Assert.Equal(0, feed.Counters.Failed());
    }

    [Fact]
    public void ASnapshotMessageDiscardedWhileDisabledEndsTheRecoveryTheSameWayWhenTheProducerIsEnabledAgainBeforeItsMarker()
    {
        var first = LiveFirstRecoveryInFlight(1);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, first.RequestId);
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);

        Assert.Equal(0, feed.Counters.Completed());
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        feed.Advance(TimeSpan.FromSeconds(1));
        // at the next tick, nothing holding it back
        Assert.Equal(2, feed.Snapshots(Harness.Live).Count);
        Assert.Equal(first.After, feed.LastSnapshot(Harness.Live).After);

        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(1, feed.Counters.Completed());
    }

    [Fact]
    public void TheMarkerOfASessionTakenOutStillSaysTheApiTookTheRequest()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Live);
        var first = feed.LastSnapshot(Harness.Live);
        feed.Producers.SetProducerState(Harness.Live, false);
        // the dispatcher tells the discard, then the marker; the API has not answered
        feed.Machine.RecoveryDiscarded(1, Harness.Live, first.RequestId);
        // not accepted yet, nothing seen: waits for the API
        Assert.Equal(first.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        feed.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);

        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.Equal(1, feed.Counters.Abandoned());
        Assert.Equal(0, feed.Counters.Completed());
    }

    [Fact]
    public void ARecoveryEveryAwaitedSessionDiscardedLeavesTheProducerNeverRecovered()
    {
        var first = LiveFirstRecoveryInFlight(1);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, first.RequestId);
        feed.Close(1);
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));

        // nothing is missing any more, but nothing was recovered either
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Empty(feed.StatusesOf(Harness.Live));
    }

    [Fact]
    public void AProducerThatIsDisabledAtTheDiscardIsDownForTheEnableAndAskedForAgainOnceItIsEnabled()
    {
        var split = SplitFeed();
        split.BothUp(1);
        var recovered = split.LastSnapshot(Harness.Live);
        split.Producers.SetProducerState(Harness.Live, false);
        split.Machine.RecoveryDiscarded(2, Harness.Live, recovered.RequestId);
        split.Advance(TimeSpan.FromSeconds(1));
        // disabled: not told
        Assert.False(split.Producers.IsProducerDown(Harness.Live));

        split.Producers.SetProducerState(Harness.Live, true);
        split.Advance(TimeSpan.FromSeconds(1));
        Assert.True(split.Producers.IsProducerDown(Harness.Live));
        // the enable's cause: the discard's gap joins the one from where the sessions had got to at the disable
        Assert.Equal(StatusCause.EnabledAgain, split.LastStatus(Harness.Live)!.Cause);
        // and asked for again
        Assert.Equal(2, split.Snapshots(Harness.Live).Count);
    }

    [Fact]
    public void ALowPrioritySessionsDiscardOfACompletedRecoveryTheMachineNoLongerRemembersStillAsksForIt()
    {
        var split = SplitFeed();
        var first = LiveRecoveredNineTimesWhileTheLowPrioritySessionIsBehindTheFirst(split);

        // the producer is disabled as session 2's dispatcher reaches the first one's payload
        split.Producers.SetProducerState(Harness.Live, false);
        split.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);
        split.Producers.SetProducerState(Harness.Live, true);
        split.Alive(Harness.Live);

        // it is asked for again
        Assert.Equal(10, split.Snapshots(Harness.Live).Count);
        // from where the first began
        Assert.Equal(first.After, split.LastSnapshot(Harness.Live).After);
        Assert.Equal(StatusCause.EnabledAgain, split.LastStatus(Harness.Live)!.Cause);
        var again = split.LastSnapshot(Harness.Live);

        // told again while the retry is in flight, and once it completed
        split.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);
        split.Complete(again, 1);
        split.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);
        // the retry covers it
        Assert.Equal(10, split.Snapshots(Harness.Live).Count);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void AProducerEnabledAfterALowPrioritySessionDiscardedItsRecoveryIsDownForItWhenAnAliveAsksBeforeAnyTick()
    {
        var split = SplitFeed();
        split.BothUp(1);
        var recovered = split.LastSnapshot(Harness.Live);
        split.Producers.SetProducerState(Harness.Live, false);
        split.Machine.RecoveryDiscarded(2, Harness.Live, recovered.RequestId);
        // disabled: not asked for
        Assert.Single(split.Snapshots(Harness.Live));

        var downAtRequest = new List<bool>();
        var causeAtRequest = new List<StatusCause>();
        split.OnRequest = call =>
        {
            if (call.ProducerId == Harness.Live)
            {
                downAtRequest.Add(split.Producers.IsProducerDown(Harness.Live));
                causeAtRequest.Add(split.LastStatus(Harness.Live)!.Cause);
            }
        };
        split.Producers.SetProducerState(Harness.Live, true);
        // its alive comes before any tick: the recovery of the discarded one goes out with the enable, or with it
        split.Alive(Harness.Live);
        // down when its recovery goes out
        Assert.Single(downAtRequest);
        Assert.True(downAtRequest[0]);
        Assert.Single(causeAtRequest);
        Assert.Equal(StatusCause.EnabledAgain, causeAtRequest[0]);
    }

    [Fact]
    public void AProducerEnabledAfterALowPrioritySessionDiscardedItsRecoveryIsDownForItAtTheTickWhileItsRequestIsHeldBack()
    {
        var split = SplitFeed();
        split.BothUp(1);
        var recovered = split.LastSnapshot(Harness.Live);
        split.Producers.SetProducerState(Harness.Live, false);
        split.Machine.RecoveryDiscarded(2, Harness.Live, recovered.RequestId);
        // session 1's channel goes: no recovery of live can go out until it is back
        split.Machine.ChannelLost(1);
        split.Producers.SetProducerState(Harness.Live, true);

        split.Machine.Tick();

        Assert.True(split.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.EnabledAgain, split.LastStatus(Harness.Live)!.Cause);
        // held back
        Assert.Single(split.Snapshots(Harness.Live));
    }

    [Fact]
    public void ADiscardToldAfterTheLossOfADisabledProducersQueuePutsItDownForTheRepeatOnceItIsEnabled()
    {
        Harness split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
        split.Producers.SetProducerState(Harness.Live, false);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        // what session 2's dispatcher discarded of the recovery while the producer was disabled, told after the loss
        split.Machine.RecoveryDiscarded(2, Harness.Live, recovery.RequestId);

        split.Producers.SetProducerState(Harness.Live, true);
        split.Advance(TimeSpan.FromSeconds(1));

        Assert.NotEqual(recovery.RequestId, split.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(recovery.After, split.LastSnapshot(Harness.Live).After);
        // down while the repeat runs
        Assert.True(split.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.EnabledAgain, split.LastStatus(Harness.Live)!.Cause);
    }

    [Fact]
    public void AMergedRecordHoldsUntilTheLaterMarkWhenTheLatestCompletionHasTheEarlierOne()
    {
        var split = SplitFeed();
        split.Alive(Harness.Live);
        var first = split.LastSnapshot(Harness.Live);
        split.Accept(first);
        // session 1 discards it with the producer disabled: it completes with no snapshot complete seen
        split.Producers.SetProducerState(Harness.Live, false);
        split.Machine.RecoveryDiscarded(1, Harness.Live, first.RequestId);
        Assert.Equal(0, split.Machine.InFlightRecovery(Harness.Live));
        split.Producers.SetProducerState(Harness.Live, true);
        split.Alive(Harness.Live);
        var second = split.LastSnapshot(Harness.Live);
        Assert.NotEqual(first.RequestId, second.RequestId);
        // a minute later, on session 1's marker: the margin from then, before the first's mark
        split.RunWithAlives(TimeSpan.FromMinutes(1));
        split.Complete(second, 1);
        // session 2 takes alives past the second's mark, not past the first's
        split.RunWithAlives(TimeSpan.FromSeconds(30));

        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);

        Assert.NotEqual(second.RequestId, split.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(first.After, split.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ADiscardToldWhileTheRecoveryIsInFlightAfterTheLossOfADisabledProducersQueuePutsItDownOnceEnabled()
    {
        var split = new Harness();
        split.Open(1, MessageInterest.HighPriorityMessages);
        split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        split.Start();
        split.BothUp(1);
        split.RunWithAlives(TimeSpan.FromSeconds(40));
        // session 1's queue goes while live is disabled: the loss tells nothing, and its recovery goes out once
        // enabled, with the recovery of what the sessions dropped meanwhile
        split.Producers.SetProducerState(Harness.Live, false);
        split.Machine.ChannelLost(1);
        split.Machine.ChannelReopened(1);
        split.Producers.SetProducerState(Harness.Live, true);
        split.Advance(TimeSpan.FromSeconds(1));
        var recovery = split.LastSnapshot(Harness.Live);
        Assert.Equal(recovery.RequestId, split.Machine.InFlightRecovery(Harness.Live));
        Assert.Equal(StatusCause.EnabledAgain, split.LastStatus(Harness.Live)!.Cause);

        // session 2's queue goes while live is disabled again, and what it discarded of the recovery is told after
        split.Producers.SetProducerState(Harness.Live, false);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        split.Machine.RecoveryDiscarded(2, Harness.Live, recovery.RequestId);
        split.Producers.SetProducerState(Harness.Live, true);
        split.Advance(TimeSpan.FromSeconds(1));

        Assert.True(split.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.EnabledAgain, split.LastStatus(Harness.Live)!.Cause);
    }

    [Fact]
    public void ADiscardToldAgainDoesNotTakeAGapThatBeginsAfterTheRecoveryForADiscardOfIt()
    {
        Harness split = SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        split.Machine.RecoveryDiscarded(2, Harness.Live, recovery.RequestId);
        split.Complete(split.LastSnapshot(Harness.Live), 1);
        split.RunWithAlives(TimeSpan.FromSeconds(40));
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
        int statuses = split.StatusesOf(Harness.Live).Count;

        // a later loss of a disabled producer's queue leaves a gap from the checkpoint, after the recovery began
        split.Producers.SetProducerState(Harness.Live, false);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        split.Machine.RecoveryDiscarded(2, Harness.Live, recovery.RequestId);
        Assert.True(
            split.Machine.GapFrom(2, Harness.Live) > recovery.After!.Value.ToUnixTimeMilliseconds());
        // the loss's gap begins after the recovery: it stands for no discard of it
        Assert.False(split.Machine.GapDropped(2, Harness.Live));
        split.Producers.SetProducerState(Harness.Live, true);
        split.Advance(TimeSpan.FromSeconds(1));

        // the gap stands for the loss, not for the discard told again
        Assert.DoesNotContain(
            split.StatusesOf(Harness.Live).Skip(statuses),
            change => change.Cause == StatusCause.RecoveryDiscarded);
    }

    [Fact]
    public void TheRestOfARecoveryEverySessionDiscardedPutsOffTheDeadlineOfTheOneAskedForAgain()
    {
        var first = LiveFirstRecoveryDiscardedByItsOnlySession();
        feed.Advance(TimeSpan.FromSeconds(1));
        var again = feed.LastSnapshot(Harness.Live);
        Assert.NotEqual(first.RequestId, again.RequestId);
        feed.Accept(again);
        // the producer is enabled, so the session now takes the rest of what the first sent, which the retry
        // queues behind
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), first.RequestId);
        }

        // six minutes in, still coming
        Assert.Equal(0, feed.Counters.TimedOut());
        Assert.Equal(again.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        feed.Complete(again, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void TheRestOfARecoveryEverySessionDiscardedPutsOffTheDeadlineOfAnEventRecoveryAskedForAfterIt()
    {
        var first = LiveFirstRecoveryDiscardedByItsOnlySession();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        var eventCall = (IOutbox.Call.Event)feed.Calls[^1];
        feed.Accept(eventCall);
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), first.RequestId);
        }

        // six minutes in, still coming
        Assert.Equal(0, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(eventCall).StateValue);
    }

    /// <summary>
    /// Two sessions that take snapshot completes, the producer up, and an event recovery of it asked for and accepted;
    /// session 1 discards it while the producer is disabled, and either the other session's marker completes it or its
    /// discard too ends it as failed; the producer is enabled again, with nothing in flight.
    /// </summary>
    private IOutbox.Call AnEventRecoverySessionOneDiscardedAndTheOtherEnded(bool completes)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1, 2);
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        IOutbox.Call first = feed.Calls[^1];
        Assert.IsType<IOutbox.Call.Event>(first);
        feed.Accept(first);
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Machine.RecoveryDiscarded(1, Harness.Pre, first.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Pre, first.RequestId);
        if (completes)
        {
            feed.Machine.SnapshotComplete(2, Harness.Pre, first.RequestId);
            Assert.Equal(EventRecoveryStatus.State.Completed, StatusOf(first).StateValue);
        }
        else
        {
            feed.Machine.RecoveryDiscarded(2, Harness.Pre, first.RequestId);
            Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(first).StateValue);
            feed.Machine.SnapshotComplete(2, Harness.Pre, first.RequestId);
            Assert.Equal(EventRecoveryStatus.State.Failed, StatusOf(first).StateValue);
        }

        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        return first;
    }

    /// <summary>Six minutes of alives; session 1 takes a message of <paramref name="earlier"/> each minute when <paramref name="takes"/>.</summary>
    private void SessionOneTakesTheRestOf(long earlier, bool takes)
    {
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            if (takes)
            {
                feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), earlier);
            }
        }
    }

    /// <summary>Whether an event recovery asked for after <paramref name="first"/> is still waited for after six minutes.</summary>
    private bool ALaterEventRecoverySurvives(IOutbox.Call first, bool sessionOneTakesTheRestOfFirst)
    {
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        IOutbox.Call later = feed.Calls[^1];
        feed.Accept(later);
        long expired = feed.Counters.EventExpired();
        SessionOneTakesTheRestOf(first.RequestId, sessionOneTakesTheRestOfFirst);
        return StatusOf(later).StateValue == EventRecoveryStatus.State.Pending
               && feed.Counters.EventExpired() == expired;
    }

    /// <summary>Whether a recovery of the producer asked for after <paramref name="first"/> is still waited for after six minutes.</summary>
    private bool ALaterRecoverySurvives(IOutbox.Call first, bool sessionOneTakesTheRestOfFirst)
    {
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        IOutbox.Call.Snapshot later = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, later.RequestId);
        feed.Accept(later);
        int asked = feed.Snapshots(Harness.Pre).Count;
        SessionOneTakesTheRestOf(first.RequestId, sessionOneTakesTheRestOfFirst);
        // the live producer's recovery, which nothing puts off, times out in either case: only this one is looked at
        return feed.Machine.InFlightRecovery(Harness.Pre) == later.RequestId
               && feed.Snapshots(Harness.Pre).Count == asked;
    }

    [Fact]
    public void AnEventRecoveryWhoseDiscardingSessionStillTakesTheRestOfItAfterTheOthersMarkerCompletedItPutsOffTheDeadlineOfALaterOne()
    {
        var first = AnEventRecoverySessionOneDiscardedAndTheOtherEnded(true);
        Assert.True(ALaterEventRecoverySurvives(first, true));
    }

    [Fact]
    public void AnEventRecoveryCompletedWhileASessionDiscardedItDoesNotPutOffTheDeadlineOfALaterOneWithNothingQueuedAheadOfIt()
    {
        var first = AnEventRecoverySessionOneDiscardedAndTheOtherEnded(true);
        // nothing of the first comes
        Assert.False(ALaterEventRecoverySurvives(first, false));
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void AnEventRecoveryWhoseDiscardingSessionStillTakesTheRestOfItAfterTheOthersMarkerCompletedItPutsOffTheDeadlineOfARecoveryOfTheProducer()
    {
        var first = AnEventRecoverySessionOneDiscardedAndTheOtherEnded(true);
        Assert.True(ALaterRecoverySurvives(first, true));
    }

    [Fact]
    public void AnEventRecoveryCompletedWhileASessionDiscardedItDoesNotPutOffTheDeadlineOfARecoveryOfTheProducerWithNothingQueuedAheadOfIt()
    {
        var first = AnEventRecoverySessionOneDiscardedAndTheOtherEnded(true);
        // nothing of the first comes
        Assert.False(ALaterRecoverySurvives(first, false));
        // asked for again after the deadline
        Assert.True(feed.Snapshots(Harness.Pre).Count > 2);
    }

    [Fact]
    public void AnEventRecoveryEverySessionDiscardedPutsOffTheDeadlineOfALaterEventRecoveryByWhatTheSessionStillTakesOfIt()
    {
        var first = AnEventRecoverySessionOneDiscardedAndTheOtherEnded(false);
        Assert.True(ALaterEventRecoverySurvives(first, true));
    }

    [Fact]
    public void AFirstRecoveryItsOnlySessionDiscardedBeforeItClosedDoesNotBringTheProducerUpWhenTheApiAcceptsItLast()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Live);
        var first = feed.LastSnapshot(Harness.Live);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, first.RequestId);
        feed.Close(1);
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Accept(first);

        Assert.Equal(1, feed.Counters.Abandoned());
        Assert.Equal(0, feed.Counters.Completed());
        // nothing is missing any more, but nothing was recovered either
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Empty(feed.StatusesOf(Harness.Live));

        // a session that receives it, and a recovery that reaches it
        feed.Open(2, MessageInterest.AllMessages);
        feed.Complete(feed.LastSnapshot(Harness.Live), 2);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.FirstRecoveryCompleted, feed.LastStatus(Harness.Live)!.Cause);
    }

    [Fact]
    public void TheMarkerOfASessionAnEventRecoveryNoLongerAwaitsStillSaysTheApiTookItWhileAnotherIsAwaited()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Live);
        IOutbox.Call call = feed.Calls[^1];
        feed.Producers.SetProducerState(Harness.Live, false);
        // session 2's dispatcher discards the event's snapshot and tells its marker; the API has not answered
        feed.Machine.RecoveryDiscarded(2, Harness.Live, call.RequestId);
        feed.Machine.SnapshotComplete(2, Harness.Live, call.RequestId);

        // the API took it, as the marker says
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        // session 1 is still awaited
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(call).StateValue);
        // the REST call times out after all: it changes nothing
        feed.Refuse(call);
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(call).StateValue);
        Assert.Equal(0, feed.Counters.EventRefused());

        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, StatusOf(call).StateValue);
        Assert.Equal(
            new[] { "event recovery " + call.RequestId + " of " + Harness.Match + " completed" },
            feed.Events);
    }

    [Fact]
    public void TheMarkerOfASessionAnEventRecoveryNoLongerAwaitsPutsOffItsDeadlineFromWhenItCame()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Live);
        IOutbox.Call call = feed.Calls[^1];
        feed.Producers.SetProducerState(Harness.Live, false);
        // the API has not answered; session 2's dispatcher discards the snapshot and tells its marker later
        feed.Advance(TimeSpan.FromMinutes(3));
        feed.Machine.RecoveryDiscarded(2, Harness.Live, call.RequestId);
        feed.Machine.SnapshotComplete(2, Harness.Live, call.RequestId);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);

        // past five minutes from the request, with nothing of session 1's since
        feed.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        // five minutes count from the marker, not from the request
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(call).StateValue);
        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout - TimeSpan.FromMinutes(2) - TimeSpan.FromSeconds(1));
        // five minutes after the marker
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.TimedOut, StatusOf(call).StateValue);
    }

    [Fact]
    public void ADiscardOfTheLastAwaitedSessionAfterTheOthersMarkerCompletesTheRecoveryAtOnce()
    {
        var first = LiveFirstRecoveryInFlight(1, 2);
        long before = feed.Machine.Checkpoint(2, Harness.Live);
        feed.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);
        // session 2 is still awaited
        Assert.Equal(first.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);

        // ended by the discard
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Live));
        // session 1 received it
        Assert.Equal(1, feed.Counters.Completed());
        Assert.Equal(0, feed.Counters.Abandoned());
        Assert.True(feed.Machine.Checkpoint(1, Harness.Live) > before);
        Assert.Equal(before, feed.Machine.Checkpoint(2, Harness.Live));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0, feed.Counters.TimedOut());
        // session 2's gap asks again
        Assert.Equal(2, feed.Snapshots(Harness.Live).Count);
        Assert.Equal(first.After, feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void AnEventRecoveryWhoseLastAwaitedSessionDiscardsAfterTheOthersMarkerCompletesWithTheMarkerOfThatSession()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        // session 2 is still awaited
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(call).StateValue);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.RecoveryDiscarded(2, Harness.Live, call.RequestId);

        // session 2 may still run the rest of its replay: its marker is behind it
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(call).StateValue);
        Assert.Empty(feed.Events);
        feed.Machine.SnapshotComplete(2, Harness.Live, call.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, StatusOf(call).StateValue);
        Assert.Equal(
            new[] { "event recovery " + call.RequestId + " of " + Harness.Match + " completed" },
            feed.Events);
    }

    /// <summary>Live's first recovery, accepted, which the only session discarded while live was disabled; live enabled again.</summary>
    private IOutbox.Call.Snapshot LiveFirstRecoveryDiscardedByItsOnlySession()
    {
        feed.Open(1, MessageInterest.LiveMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Live);
        var first = feed.LastSnapshot(Harness.Live);
        feed.Accept(first);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, first.RequestId);
        Assert.Equal(1, feed.Counters.Abandoned());
        feed.Producers.SetProducerState(Harness.Live, true);
        return first;
    }

    // ---- helpers

    /// <summary>The connection, or session 1's channel, lost and back, before the feed starts.</summary>
    private static void Lose(Harness feed, string loss)
    {
        if (loss == "connection")
        {
            feed.Machine.ConnectionDown();
        }
        else
        {
            feed.Machine.ChannelLost(1);
            feed.Machine.ChannelReopened(1);
        }
    }

    private IOutbox.Call.Snapshot LiveFirstRecoveryInFlight(params int[] sessions)
    {
        foreach (int session in sessions)
        {
            feed.Open(session, MessageInterest.AllMessages);
        }

        feed.Start();
        feed.Alive(Harness.Live);
        var first = feed.LastSnapshot(Harness.Live);
        feed.Accept(first);
        return first;
    }

    /// <summary>
    /// A high priority session 1 and a low priority session 2, both up; session 2 has taken a live message after
    /// live's last subscribed alive, then live says unsubscribed: its recovery starts at that alive, before session
    /// 2's checkpoint, and is accepted.
    /// </summary>
    internal static Harness SplitFeedRecoveringLivesOwnGap()
    {
        var split = new Harness();
        split.Open(1, MessageInterest.HighPriorityMessages);
        split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        split.Start();
        split.BothUp(1);
        // session 2 takes alives sent after the first recoveries completed: it has taken what they sent
        split.RunWithAlives(TimeSpan.FromSeconds(40));
        split.Clock.Advance(TimeSpan.FromSeconds(5));
        split.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        split.Unsubscribed(Harness.Live);
        var recovery = split.LastSnapshot(Harness.Live);
        split.Accept(recovery);
        // session 2's checkpoint is past where the recovery began
        Assert.True(split.Machine.Checkpoint(2, Harness.Live) > recovery.After!.Value.ToUnixTimeMilliseconds());
        return split;
    }

    /// <summary>
    /// A high priority session 1 and a low priority session 2, up; session 1 closes, so no session takes snapshot
    /// completes. Session 2 has taken a live message after live's last subscribed alive, then live says
    /// unsubscribed, and its recovery completes on the API's acceptance.
    /// </summary>
    private static Harness SplitFeedWhoseHighPrioritySessionClosed()
    {
        var split = new Harness();
        split.Open(1, MessageInterest.HighPriorityMessages);
        split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        split.Start();
        split.BothUp(1);
        split.RunWithAlives(TimeSpan.FromSeconds(40));
        split.Close(1);
        split.Clock.Advance(TimeSpan.FromSeconds(5));
        split.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        split.Unsubscribed(Harness.Live);
        var recovery = split.LastSnapshot(Harness.Live);
        split.Accept(recovery);
        // completed on the API's answer: nothing else would complete it
        Assert.Equal(0, split.Machine.InFlightRecovery(Harness.Live));
        return split;
    }

    /// <summary>An alive of the live producer, stamped <c>lead</c> and marked <c>markedLead</c> ahead of the SDK's clock.</summary>
    private static void AheadAlive(Harness feed, long lead, long markedLead, bool subscribed)
        => feed.Machine.Alive(Harness.Live, feed.Now() + lead, feed.Now() + markedLead, feed.FeedClock.Stamp(), subscribed);

    /// <summary>An alive of the live producer, on the SDK's clock, received <paramref name="delay"/> after it was stamped.</summary>
    private static void DelayedAlive(Harness feed, long delay, bool subscribed)
        => feed.Machine.Alive(Harness.Live, feed.Now() - delay, feed.FeedClock.Stamp(), subscribed);

    /// <summary>A high priority session 1 and a low priority session 2, started; the first recovery goes from a fixed time.</summary>
    private static Harness SplitFeed()
    {
        var split = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromHours(1)));
        split.Open(1, MessageInterest.HighPriorityMessages);
        split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        split.Start();
        return split;
    }

    /// <summary>
    /// A high priority session 1 and two low priority sessions, 2 and 3, up past their first recoveries; both low
    /// priority ones have taken a live message after live's last subscribed alive, then live says unsubscribed, and
    /// its recovery is asked for and accepted.
    /// </summary>
    private static Harness SplitFeedWithTwoLowPrioritySessions(bool highClosed)
    {
        var split = new Harness();
        split.Open(1, MessageInterest.HighPriorityMessages);
        split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        split.Open(new SessionInfo(3, MessageInterest.LowPriorityMessages, false));
        split.Start();
        split.BothUp(1);
        split.RunWithAlives(TimeSpan.FromSeconds(40));
        if (highClosed)
        {
            split.Close(1);
        }

        split.Clock.Advance(TimeSpan.FromSeconds(5));
        split.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        split.LiveMessage(3, Harness.Live, TimeSpan.Zero);
        split.Unsubscribed(Harness.Live);
        split.Accept(split.LastSnapshot(Harness.Live));
        return split;
    }

    /// <summary>
    /// Live's first recovery completed on the high priority marker, and eight more after it, while the low priority
    /// session is still behind the first one's payload: the machine remembers the last eight only.
    /// </summary>
    private static IOutbox.Call.Snapshot LiveRecoveredNineTimesWhileTheLowPrioritySessionIsBehindTheFirst(Harness split)
    {
        split.BothUp(1);
        var first = split.LastSnapshot(Harness.Live);
        for (int more = 0; more < 8; more++)
        {
            split.Machine.ChannelLost(1);
            split.Machine.ChannelReopened(1);
            split.Complete(split.LastSnapshot(Harness.Live), 1);
        }

        Assert.Equal(9, split.Snapshots(Harness.Live).Count);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
        return first;
    }

    // ---- the processing delay

    [Fact]
    public void ASessionThatProcessesLateTakesTheProducerDownAndOnTimeAgainAsksForWhatItMayHaveMissed()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(25));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var late = feed.LastStatus(Harness.Pre)!;
        Assert.Equal(StatusCause.ProcessingDelay, late.Cause);
        Assert.Equal(ProducerStatusReason.DownProcessingQueueDelayViolation, late.Reason());
        Assert.True(late.Delayed);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Single(feed.Snapshots(Harness.Pre));

        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        // nothing is asked while the session is late; on time again, a recovery from where it began to be late
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        var onTime = feed.LastStatus(Harness.Pre)!;
        Assert.True(onTime.Down);
        Assert.Equal(StatusCause.ProcessingDelay, onTime.Cause);
        Assert.False(onTime.Delayed);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        var back = feed.LastStatus(Harness.Pre)!;
        Assert.False(back.Down);
        Assert.Equal(StatusCause.RecoveryCompleted, back.Cause);
        Assert.Equal(ProducerStatusReason.UpReturnedFromInactivity, back.Reason());
        Assert.False(back.Delayed);
    }

    [Fact]
    public void ASessionThatTakesNothingWhileAlivesFlowIsLate()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        // alives on the alive channel only: the session's own queue does not move
        for (int second = 1; second <= 21; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.Machine.Tick();
        }

        Assert.Equal(StatusCause.ProcessingDelay, feed.LastStatus(Harness.Pre)!.Cause);
        // a producer the session has taken nothing of yet
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void AProducerDownForAProcessingDelayIsDownForARecoveryALowPrioritySessionDiscardedUntilItsRetryCompletes()
    {
        var split = SplitFeed();
        split.BothUp(1);
        var recovered = split.LastSnapshot(Harness.Live);
        // session 1 takes live's messages a minute late: down for the delay
        for (int second = 1; second <= 5; second++)
        {
            split.Clock.Advance(TimeSpan.FromSeconds(1));
            split.LiveMessage(1, Harness.Live, TimeSpan.FromMinutes(1));
            split.Machine.Tick();
        }

        Assert.Equal(StatusCause.ProcessingDelay, split.LastStatus(Harness.Live)!.Cause);

        split.Machine.RecoveryDiscarded(2, Harness.Live, recovered.RequestId);
        Assert.Equal(StatusCause.RecoveryDiscarded, split.LastStatus(Harness.Live)!.Cause);
        var again = split.LastSnapshot(Harness.Live);
        Assert.NotEqual(recovered.RequestId, again.RequestId);

        // on time again: the delay is over, the discarded recovery is not
        split.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        split.Advance(TimeSpan.FromSeconds(1));
        Assert.True(split.Producers.IsProducerDown(Harness.Live));
        split.Complete(again, 1);
        // and what session 1's queue may have dropped while it was late is asked for once the retry is done
        var delay = split.LastSnapshot(Harness.Live);
        Assert.NotEqual(again.RequestId, delay.RequestId);
        Assert.True(split.Producers.IsProducerDown(Harness.Live));
        split.Complete(delay, 1);
        Assert.False(split.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ARecoveryThatCompletesWhileASessionProcessesTheProducerLateKeepsItDownForThat()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(25));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Complete(recovery, 1);
        var late = feed.LastStatus(Harness.Pre)!;
        // recovered, but processed late
        Assert.True(late.Down);
        Assert.Equal(StatusCause.ProcessingDelay, late.Cause);
        Assert.DoesNotContain(
            feed.StatusesOf(Harness.Pre),
            change => change.Cause == StatusCause.RecoveryCompleted);

        // on time again: what the queue may have dropped while the session was late is asked for, and the
        // producer is up once that completes
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var delay = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(recovery.RequestId, delay.RequestId);
        Assert.Equal(StatusCause.ProcessingDelay, feed.LastStatus(Harness.Pre)!.Cause);
        feed.Complete(delay, 1);
        Assert.Equal(StatusCause.RecoveryCompleted, feed.LastStatus(Harness.Pre)!.Cause);
    }

    [Fact]
    public void AProducerLateAtItsFirstRecoveryIsUpForItsFirstRecoveryOnceOnTime()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(25));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Complete(first, 1);
        Assert.Equal(StatusCause.ProcessingDelay, feed.LastStatus(Harness.Pre)!.Cause);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        // up once the recovery of what the queue may have dropped while the session was late completes
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Assert.Equal(
            new[] { StatusCause.FirstRecoveryCompleted },
            feed.StatusesOf(Harness.Pre).Where(change => !change.Down).Select(change => change.Cause).ToArray());
    }

    // ---- the stateful recovery window

    [Fact]
    public void ARecoveryPointIsClampedToTheStatefulRecoveryWindow()
    {
        // inside the window when the client set it, outside once the feed has run an hour
        long from = feed.Now()
                    - (long)TimeSpan.FromDays(3).TotalMilliseconds
                    + (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromHours(1));
        feed.Alive(Harness.Pre);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(
                feed.Now() - (long)TimeSpan.FromDays(3).TotalMilliseconds + 60_000),
            feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void ARecoveryClampedToTheStatefulRecoveryWindowIsAWarningWithWhatIsDropped()
    {
        long from = feed.Now()
                    - (long)TimeSpan.FromDays(3).TotalMilliseconds
                    + (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromHours(1));
        feed.Alive(Harness.Pre);
        var asked = feed.LastSnapshot(Harness.Pre).After;
        var clamps = feed.Log.Lines
            .Where(line => line.Contains("stateful recovery window", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(
            new[]
            {
                "WARN Recovery " + feed.LastSnapshot(Harness.Pre).RequestId
                + " of producer 1: the gap began at " + InstantText(from)
                + ", before the producer's stateful recovery window of 4320"
                + " minutes; asking from " + InstantText(asked!.Value.ToUnixTimeMilliseconds())
                + ", so PT1H of what the producer sent cannot be recovered"
            },
            clamps);
    }

    [Fact]
    public void ARecoveryInsideTheStatefulRecoveryWindowIsNoWarning()
    {
        long from = feed.Now()
                    - (long)TimeSpan.FromDays(3).TotalMilliseconds
                    + (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.LastSnapshot(Harness.Pre).After);
        Assert.DoesNotContain(
            feed.Log.Lines,
            line => line.Contains("stateful recovery window", StringComparison.Ordinal));
    }

    [Fact]
    public void TheReissuesOfARecoveryClampedToTheWindowAreNoMoreWarnings()
    {
        long from = feed.Now()
                    - (long)TimeSpan.FromDays(3).TotalMilliseconds
                    + (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromHours(1));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first);
        feed.Advance(TimeSpan.FromSeconds(5));
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.Equal(first.After!.Value.AddSeconds(5), again.After);
        var clamps = feed.Log.Lines
            .Where(line => line.Contains("stateful recovery window", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(new[] { ClampLine("WARN", first, from), ClampLine("DEBUG", again, from) }, clamps);
    }

    [Fact]
    public void ANewGapClampedToTheWindowIsAWarningOfItsOwn()
    {
        long from = feed.Now()
                    - (long)TimeSpan.FromDays(3).TotalMilliseconds
                    + (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromHours(1));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Complete(first, 1);
        // the producer is quiet for four days: the gap its next alive finds began, at its last
        // alive, before the window
        long lastAlive = feed.Now();
        feed.Advance(TimeSpan.FromDays(4));
        feed.Alive(Harness.Pre);
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);
        var clamps = feed.Log.Lines
            .Where(line => line.Contains("stateful recovery window", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(new[] { ClampLine("WARN", first, from), ClampLine("WARN", second, lastAlive) }, clamps);
    }

    [Fact]
    public void AProducerWithNoStatefulWindowClampsNothing()
    {
        var feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        // quiet for ten days: the gap its next alive finds began at its last alive
        long lastAlive = feed.Now();
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastAlive), feed.LastSnapshot(Harness.Pre).After);
        Assert.DoesNotContain(
            feed.Log.Lines,
            line => line.Contains("stateful recovery window", StringComparison.Ordinal));
    }

    [Fact]
    public void AFullSnapshotIsNoClamp()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromHours(1));
        feed.Alive(Harness.Pre);
        Assert.Null(feed.LastSnapshot(Harness.Pre).After);
        Assert.DoesNotContain(
            feed.Log.Lines,
            line => line.Contains("stateful recovery window", StringComparison.Ordinal));
    }

    /// <summary>A 404 of a recovery that asks from no start says nothing of a start: it is asked for again, still a full one.</summary>
    [Fact]
    public void AFullSnapshotThatAnsweredWith404IsAskedForAgainAsAFullSnapshot()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        // a full snapshot
        Assert.Null(first.After);

        feed.Refuse(first, 404);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);

        var again = feed.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(first.RequestId, again.RequestId);
        // still a full snapshot
        Assert.Null(again.After);
    }

    /// <summary>
    /// A producer's clock steadily ahead of the SDK's by more than its stateful window, 90 minutes
    /// against 60: the session takes live messages after the first recovery, then loses its queue.
    /// The recovery after the loss asks from the window's start, all there is to ask for, with the
    /// warning of a recovery clamped to the window: capped at the SDK's clock, its start would lie half
    /// an hour before the window, which the API refuses. The checkpoint stays at the SDK's clock.
    /// </summary>
    [Fact]
    public void ARecoveryOfAProducerAheadOfTheSdkByMoreThanItsWindowAsksFromTheWindowsStart()
    {
        long lead = 90 * 60_000;
        var feed = new Harness(Harness.Settings(), false, 60);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        long ahead = feed.Now() + lead;
        // ahead for longer than the alive dispatcher's minute, so marked as stamped
        feed.Machine.Alive(Harness.Pre, ahead, ahead, feed.FeedClock.Stamp(), true);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        for (int i = 0; i < 3; i++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(10));
            ahead = feed.Now() + lead;
            feed.Machine.Alive(Harness.Pre, ahead, ahead, feed.FeedClock.Stamp(), true);
            feed.Machine.Processed(1, Harness.Pre, ahead, ahead, feed.FeedClock.Stamp(), 0);
        }

        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        Assert.Equal(feed.Now(), checkpoint);
        int before = feed.Snapshots(Harness.Pre).Count;
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        ahead = feed.Now() + lead;
        feed.Machine.Alive(Harness.Pre, ahead, ahead, feed.FeedClock.Stamp(), true);
        Assert.Equal(before + 1, feed.Snapshots(Harness.Pre).Count);
        var recovery = feed.LastSnapshot(Harness.Pre);
        var windowStart = DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() + lead - 60 * 60_000 + 60_000);
        Assert.Equal(windowStart, recovery.After);
        Assert.Contains(
            "WARN Recovery " + recovery.RequestId + " of producer 1: the gap began at "
            + InstantText(checkpoint)
            + ", before the producer's stateful recovery window of 60"
            + " minutes; asking from " + InstantText(windowStart.ToUnixTimeMilliseconds())
            + ", so PT31M of what the producer sent cannot be recovered",
            feed.Log.Lines);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Assert.Equal(feed.Now(), feed.Machine.Checkpoint(1, Harness.Pre));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()), feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void TheResumePointIsNotClampedToTheStatefulRecoveryWindow()
    {
        long from = feed.Now()
                    - (long)TimeSpan.FromDays(3).TotalMilliseconds
                    + (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromHours(1));
        feed.Alive(Harness.Pre);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(
                feed.Now() - (long)TimeSpan.FromDays(3).TotalMilliseconds + 60_000),
            feed.LastSnapshot(Harness.Pre).After);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.TimestampForRecovery(Harness.Pre));
        Assert.Throws<ArgumentException>(() => feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from));
    }

    [Fact]
    public void TheWindowIsCountedBackByTheProducersClockWhicheverWayItIsOff()
    {
        foreach (long offset in new[] { 10 * 60_000, -10 * 60_000 })
        {
            var feed = new Harness();
            long from = feed.Now()
                        - (long)TimeSpan.FromDays(3).TotalMilliseconds
                        + (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
            feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
            feed.Open(1, MessageInterest.AllMessages);
            feed.Start();
            feed.Clock.Advance(TimeSpan.FromHours(1));
            // the producer's clock behind the SDK's by the offset, or ahead of it
            feed.Machine.Alive(Harness.Pre, feed.Now() - offset, Stamp.Of(feed.Now()), true);
            Assert.Equal(
                DateTimeOffset.FromUnixTimeMilliseconds(
                    feed.Now() - offset - (long)TimeSpan.FromDays(3).TotalMilliseconds + 60_000),
                feed.LastSnapshot(Harness.Pre).After);
        }
    }

    [Fact]
    public void AGapTheDiscardLeavesGoesBackToTheStartOfAProducerWideGapTheStatefulWindowClamped()
    {
        var window = new Harness(Harness.Settings(), false, 60);
        window.Open(1, MessageInterest.AllMessages);
        window.Start();
        window.BothUp(1);
        long lastSubscribedAlive = window.Now();
        window.Advance(TimeSpan.FromSeconds(10));
        window.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        // silent for longer than the window: the producer's gap starts at the last subscribed alive
        window.Advance(TimeSpan.FromMinutes(70));
        window.Alive(Harness.Live);
        var first = window.LastSnapshot(Harness.Live);
        Assert.True(
            first.After!.Value > DateTimeOffset.FromUnixTimeMilliseconds(window.Machine.Checkpoint(1, Harness.Live)));
        window.Accept(first);

        window.Machine.RecoveryDiscarded(1, Harness.Live, first.RequestId);
        window.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);

        Assert.Equal(3, window.Snapshots(Harness.Live).Count);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribedAlive),
            window.TimestampForRecovery(Harness.Live));
    }

    /// <summary>
    /// As above, with the awaited session's discard told ten seconds after the clamped recovery was asked for: the
    /// recovery that asks again asks from where the discarded one asked, still inside the window, not from the edge
    /// as it is ten seconds later, and the client still resumes from the start of the producer's gap.
    /// </summary>
    [Fact]
    public void AnAwaitedSessionsDiscardOfARecoveryClampedToTheWindowAsksAgainFromWhereItAsked()
    {
        var window = new Harness(Harness.Settings(), false, 60);
        window.Open(1, MessageInterest.AllMessages);
        window.Start();
        window.BothUp(1);
        long lastSubscribedAlive = window.Now();
        window.Advance(TimeSpan.FromSeconds(10));
        window.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        window.Advance(TimeSpan.FromMinutes(70));
        window.Alive(Harness.Live);
        var first = window.LastSnapshot(Harness.Live);
        window.Accept(first);
        window.Advance(TimeSpan.FromSeconds(10));
        window.Alive(Harness.Live);

        window.Machine.RecoveryDiscarded(1, Harness.Live, first.RequestId);
        window.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);

        Assert.Equal(3, window.Snapshots(Harness.Live).Count);
        Assert.Equal(first.After, window.LastSnapshot(Harness.Live).After);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribedAlive),
            window.TimestampForRecovery(Harness.Live));
    }

    // ---- added tests without a Java twin

    [Fact]
    public void AnOnlyAliveStampedNearTheEndOfTimeStillGetsItsRecoveryAskedFor()
    {
        var feed = new Harness(Harness.Settings(), false, 60);
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, feed.Now() - 60_000);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();

        feed.Machine.Alive(Harness.Pre, long.MaxValue - 1, feed.FeedClock.Stamp(), true);

        Assert.Equal(
            DateTimeOffset.MaxValue.ToUnixTimeMilliseconds(),
            feed.LastSnapshot(Harness.Pre).After?.ToUnixTimeMilliseconds());
    }

    /// <summary>
    /// A producer that has sent only unsubscribed alives asks from its first alive, however old it is: at the
    /// window's start it is asked for whole, a millisecond before it is clamped to the edge with the warning, and
    /// long before it is clamped to the edge too; the snapshot complete then brings the producer up with nothing
    /// missing. The alives keep flowing so that the producer does not go silent.
    /// </summary>
    [Theory]
    [InlineData(3_600_000, false)]
    [InlineData(3_600_001, true)]
    [InlineData(7_200_000, true)]
    public void AProducerThatSentOnlyUnsubscribedAlivesAsksFromItsFirstAliveHoweverOldItIs(long age, bool clamped)
    {
        var feed = new Harness(Harness.Settings(), false, 60);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        long firstAlive = feed.Now();
        feed.Unsubscribed(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        // the session's own gap begins later than the producer's, and past the edge of a window that begins there:
        // only the producer's gap can say where to ask from
        feed.Clock.Advance(TimeSpan.FromSeconds(61));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(1);
        feed.Unsubscribed(Harness.Pre);
        Assert.Equal(feed.Now(), feed.Machine.GapFrom(1, Harness.Pre));
        long end = firstAlive + age;
        while (feed.Now() + 10_000 <= end)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Unsubscribed(Harness.Pre);
        }

        feed.Advance(TimeSpan.FromMilliseconds(end - feed.Now()));
        feed.Unsubscribed(Harness.Pre);
        feed.Machine.ChannelReopened(1);

        var recovery = feed.LastSnapshot(Harness.Pre);
        long windowStart = feed.Now() - 3_600_000;
        long expected = clamped ? windowStart + 60_000 : firstAlive;
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(expected), recovery.After);
        Assert.Equal(
            clamped,
            feed.Log.Lines.Any(line => line.StartsWith("WARN ", StringComparison.Ordinal)
                                       && line.Contains(
                                           "the gap began at " + InstantText(firstAlive), StringComparison.Ordinal)));
        feed.Complete(recovery, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(-1, feed.Machine.GapFrom(1, Harness.Pre));
    }

    /// <summary>
    /// A refusal with a 401 sets the flag too: once a call succeeds, the reissue counts the window back from the
    /// latest clock of the minute, so a gap inside the window by the earliest clock is asked from the edge.
    /// </summary>
    [Fact]
    public void ARefusalWith401SetsTheFlagTooAndTheReissueAsksFromTheEdgeByTheLatestClock()
    {
        var feed = new Harness(
            Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(59).Add(TimeSpan.FromSeconds(35))), false, 60);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Machine.Start();
        long t0 = feed.Now();
        long late = 40_000;
        feed.Machine.Alive(Harness.Pre, t0 - late, t0 - late, Stamp.Of(t0), true);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Machine.Alive(Harness.Pre, t0 + 10_000, t0 + 10_000 - late, Stamp.Of(t0 + 10_000), true);
        feed.Machine.ConnectionUp();

        var first = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - (3_600_000 + 25_000)),
            first.After);
        feed.Refuse(first, 401);
        Assert.True(feed.Machine.Refused(Harness.Pre));
        feed.LastSuccessAt = feed.FeedClock.MonoMillis() + 1;
        feed.Advance(TimeSpan.FromSeconds(5));

        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - 3_600_000 + 60_000),
            again.After);
    }


    /// <summary>A refusal that finds nothing missing any more clears the flag with the streak.</summary>
    [Fact]
    public void TheRefusalFlagIsClearedWhenTheFailureFindsNothingMissing()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Close(1);

        feed.Refuse(recovery);

        Assert.False(feed.Machine.Refused(Harness.Pre));
    }


    /// <summary>A window of nothing or less has no edge.</summary>
    [Fact]
    public void EdgeOfANonPositiveWindowIsZero()
    {
        Assert.Equal(0, RecoveryMachine.Edge(0));
        Assert.Equal(0, RecoveryMachine.Edge(-60_000));
    }

    /// <summary>
    /// A producer ahead of the SDK by more than its window: the recovery's messages are counted from the window's
    /// start by the producer's clock, even though that lies ahead of the SDK's clock, and a retry asks from there.
    /// </summary>
    [Fact]
    public void AProducerAheadByMoreThanItsWindowCountsItsRecoveryFromTheWindowsStart()
    {
        long lead = 90 * 60_000;
        var feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(10)), false, 60);
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        long ahead = feed.Now() + lead;
        feed.Machine.Alive(Harness.Pre, ahead, ahead, feed.FeedClock.Stamp(), true);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Complete(first, 1);

        feed.Machine.RecoveryDiscarded(2, Harness.Pre, first.RequestId);

        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() + lead - 60 * 60_000),
            again.After);
    }

    /// <summary>
    /// A recovery clamped to the window and given up at a deadline, the maximum recovery time or the one for its
    /// snapshot complete, is asked for again from the start it asked from, not from the edge as it lies by then.
    /// </summary>
    [Theory]
    [InlineData(6 * 60 * 60, 35, false)]
    [InlineData(40, 5 * 60, true)]
    public void AClampedRecoveryThatTimesOutIsAskedAgainFromWhereItAsked(
        int maxRecoveryTime, int snapshotCompleteTimeout, bool sessionAlives)
    {
        var slow = new Harness(
            Harness.Settings(TimeSpan.FromSeconds(maxRecoveryTime), TimeSpan.FromSeconds(snapshotCompleteTimeout)),
            false,
            60);
        // inside the window when the client set it, outside once the feed has run an hour
        slow.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, slow.Now() - 3_600_000 + 60_000);
        slow.Open(1, MessageInterest.AllMessages);
        slow.Start();
        slow.Clock.Advance(TimeSpan.FromHours(1));
        slow.Alive(Harness.Pre);
        var clamped = slow.LastSnapshot(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(slow.Now() - 3_600_000 + 60_000), clamped.After);
        slow.Accept(clamped);
        for (int i = 0; i < 5 && slow.Machine.InFlightRecovery(Harness.Pre) == clamped.RequestId; i++)
        {
            slow.Advance(TimeSpan.FromSeconds(10));
            slow.Alive(Harness.Pre);
            if (sessionAlives)
            {
                slow.SessionAlive(1, Harness.Pre);
            }
        }

        Assert.NotEqual(clamped.RequestId, slow.Machine.InFlightRecovery(Harness.Pre));
        slow.Advance(TimeSpan.FromSeconds(10));
        slow.Alive(Harness.Pre);

        var again = slow.LastSnapshot(Harness.Pre);
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// A start inside the window that the cap at the SDK's clock moves back is raised again as far as the edge
    /// past the window's start, no further than where it was.
    /// </summary>
    [Fact]
    public void ACappedStartInsideTheWindowIsRaisedAsFarAsTheEdge()
    {
        var stepped = new Harness(Harness.Settings(), true, 1);
        stepped.Open(1, MessageInterest.AllMessages);
        stepped.Start();
        stepped.BothUp(1);
        for (int i = 0; i < 3; i++)
        {
            stepped.Advance(TimeSpan.FromSeconds(10));
            stepped.Alive(Harness.Pre);
            stepped.Alive(Harness.Live);
        }

        stepped.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long producerClock = stepped.Now();
        stepped.StepWall(TimeSpan.FromSeconds(-50));
        stepped.Machine.ChannelLost(1);
        stepped.Machine.ChannelReopened(1);

        long windowStart = producerClock - 60_000;
        long edge = windowStart + 15_000;
        long checkpoint = stepped.Machine.Checkpoint(1, Harness.Pre);
        Assert.True(checkpoint > edge);
        Assert.True(stepped.Now() < edge);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(edge), stepped.LastSnapshot(Harness.Pre).After);
    }

    // ---- event recoveries

    [Fact]
    public void NothingIsAskedForBeforeTheTransportHasBoundEverySessionsChannel()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Machine.Start();
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        Assert.Empty(feed.Calls);
        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(feed.RecoverEvent(Harness.Live)));

        // the transport tells up once every session's channel is open
        feed.Machine.ConnectionUp();
        Assert.Single(feed.Snapshots(Harness.Pre));
        Assert.Empty(feed.Snapshots(Harness.Live));
        feed.Alive(Harness.Live);
        Assert.Single(feed.Snapshots(Harness.Live));
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(0, feed.Counters.Failed());
    }

    [Fact]
    public void ACallerWhoStoppedWaitingGetsNoInfoLine()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        var gone = Harness.NewReply();
        gone.TrySetResult(new EventRecoveryReply.Refused("the caller stopped waiting"));
        int before = feed.Log.Lines.Count;
        feed.Machine.RecoverEvent(Harness.Pre, Harness.Match, false, gone);
        Assert.DoesNotContain(
            feed.Log.Lines.Skip(before),
            line => line.StartsWith("INFO ", StringComparison.Ordinal)
                    || line.StartsWith("WARN ", StringComparison.Ordinal)
                    || line.StartsWith("ERROR ", StringComparison.Ordinal));
    }

    [Fact]
    public void ALostChannelHoldsTheRecoveryOfItsSessionsProducersUntilItsNewOneIsBound()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.LiveMessagesOnly);
        feed.Start();
        feed.BothUp(1, 2);
        int before = feed.Calls.Count;

        feed.Machine.ChannelLost(2);
        feed.RunWithAlives(TimeSpan.FromMinutes(1));
        Assert.True(feed.Calls.Count == before, "nothing for the live producer, whose snapshot would reach no queue of session 2");
        var reply = feed.RecoverEvent(Harness.Live);
        Assert.False(reply.Task.IsCompleted, "an event recovery waits too");
        Assert.True(feed.Calls.Count == before);
        // the prematch producer is not session 2's: nothing held it, and nothing was missing
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(0, feed.Counters.TimedOut());

        feed.Machine.ChannelReopened(2);
        Assert.Equal(2, feed.Snapshots(Harness.Live).Count);
        var eventCall = feed.Calls.OfType<IOutbox.Call.Event>().First();
        feed.Accept(eventCall);
        Assert.Equal(eventCall.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1, 2);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        // a second report of the same new channel changes nothing
        feed.Machine.ChannelReopened(2);
        Assert.Equal(2, feed.Snapshots(Harness.Live).Count);
    }

    [Fact]
    public void AnEventRecoveryAnswersWithItsRequestIdAndCompletesOnceItsSnapshotCompleteIsSeen()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.LiveMessagesOnly);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Live);
        var call = Assert.IsType<IOutbox.Call.Event>(feed.Calls[^1]);
        Assert.Equal("live", call.Producer);
        Assert.Equal(Harness.Match, call.EventId);
        Assert.False(call.Stateful);
        Assert.False(reply.Task.IsCompleted, "before the API answers");
        feed.Accept(call);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);

        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        Assert.Empty(feed.Events);
        feed.Machine.SnapshotComplete(2, Harness.Live, call.RequestId);
        Assert.Equal(
            new[] { "event recovery " + call.RequestId + " of " + Harness.Match + " completed" },
            feed.Events);
        feed.Machine.SnapshotComplete(2, Harness.Live, call.RequestId);
        Assert.Single(feed.Events);
        Assert.Equal(1, feed.Counters.UnknownCompletions());
    }

    [Fact]
    public void AnEventRecoveryTheApiRefusedAnswersNull()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Pre);
        IOutbox.Call call = feed.Calls[^1];
        feed.Refuse(call);
        var answer = Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(reply));
        Assert.Equal("the API did not accept it: 503", answer.Reason);
        Assert.Null(answer.HttpStatus);
        Assert.Equal(1, feed.Counters.EventRefused());
        feed.Machine.SnapshotComplete(1, Harness.Pre, call.RequestId);
        Assert.Empty(feed.Events);
    }

    [Fact]
    public void AnEventRecoveryOfAnUnknownProducerFails()
    {
        var reply = feed.RecoverEvent(9);
        // Java's future fails with an IllegalArgumentException; here every ask the SDK turns away is a typed refusal
        var answer = Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(reply));
        Assert.Equal("unknown producer 9", answer.Reason);
        Assert.Empty(feed.Calls);
    }

    [Fact]
    public void EventRecoveriesInFlightAreBoundedPerProducerAndOnesTheApiNeverAnsweredExpireAtTheMaximumRecoveryTime()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        for (int i = 0; i < 128; i++)
        {
            // none answered: the REST worker has its own deadlines, and the maximum recovery time bounds it
            Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        }

        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(feed.RecoverEvent(Harness.Live)));
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        feed.Advance(TimeSpan.FromHours(6));
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(129, feed.Counters.EventExpired());
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
    }

    private EventRecoveryStatus StatusOf(IOutbox.Call call)
    {
        EventRecoveryStatus? status = feed.RecoveryStatuses.Get(call.RequestId);
        Assert.NotNull(status);
        return status;
    }

    [Fact]
    public void AnAcceptedEventRecoveryWhoseSnapshotCompleteNeverComesGivesUpItsSlotAfterTheDeadline()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        var first = feed.Calls[^1];
        feed.Accept(first);
        for (int i = 1; i < 128; i++)
        {
            Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
            feed.Accept(feed.Calls[^1]);
        }

        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout);
        Assert.Equal(0, feed.Counters.EventExpired());
        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(feed.RecoverEvent(Harness.Live)));
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(128, feed.Counters.EventExpired());
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        var status = StatusOf(first);
        Assert.Equal(EventRecoveryStatus.State.TimedOut, status.StateValue);
        Assert.Contains("PT5M", status.Reason);
        Assert.Empty(feed.Events);
    }

    [Fact]
    public void AnAcceptedEventRecoveryWhoseSnapshotKeepsArrivingIsNotGivenUpAndCompletes()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        // four minutes apart, 16 in all: more than the deadline, never that long a silence
        for (int i = 0; i < 4; i++)
        {
            feed.Advance(TimeSpan.FromMinutes(4));
            feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), call.RequestId);
        }

        Assert.Equal(0, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(call).StateValue);
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        Assert.Equal(
            new[] { "event recovery " + call.RequestId + " of " + Harness.Match + " completed" },
            feed.Events);
        Assert.Equal(EventRecoveryStatus.State.Completed, StatusOf(call).StateValue);
    }

    [Fact]
    public void AnEventRecoveryIsGivenUpAfterTheDeadlineSinceTheLastOfItsSnapshotWasHeard()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), call.RequestId);
        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout);
        // five minutes after the last of it
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void TheDeadlineOfAnEventRecoveryCountsFromTheApisAcceptanceNotFromTheRequest()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        var call = feed.Calls[^1];
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Accept(call);
        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout);
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void AnEventRecoveryBehindAProducerRecoveryWhoseSnapshotIsStillBeingTakenIsNotGivenUp()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        var eventCall = (IOutbox.Call.Event)feed.Calls[^1];
        feed.Accept(eventCall);
        // the recovery's snapshot is taken for 16 minutes, with the event's snapshot queued behind it
        for (int i = 0; i < 4; i++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(4));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), recovery.RequestId);
        }

        // while the queue moves
        Assert.Equal(0, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(eventCall).StateValue);
        feed.RunWithAlives(feed.ConfiguredSettings.SnapshotCompleteTimeout);
        // five minutes after the last of it
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void ASnapshotCompleteOfOneSessionPutsOffTheDeadlineForTheOthers()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout);
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void ASnapshotCompleteOfASessionRepeatedIsNoSignOfLifeForTheOthers()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        feed.Advance(TimeSpan.FromMinutes(1));
        // five minutes after the first one
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.TimedOut, StatusOf(call).StateValue);
    }

    [Fact]
    public void ALiveMessageGeneratedBeforeAnEventRecoveryWasAskedForPutsOffItsDeadline()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        long askedAt = feed.Now();
        feed.Accept(call);
        feed.Advance(TimeSpan.FromMinutes(4));
        // queued ahead of the snapshot: sent just before the request
        feed.Machine.Processed(1, Harness.Live, askedAt - 1, Stamp.Of(feed.Now()), 0);
        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout);
        // five minutes after the last of it
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void AnAliveGeneratedBeforeAnEventRecoveryWasAskedForPutsOffItsDeadline()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        long askedAt = feed.Now();
        feed.Accept(call);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.SessionAlive(1, Harness.Live, askedAt - 1, Stamp.Of(feed.Now()), true);
        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout);
        // five minutes after the last of it
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void ALiveMessageOrAnAliveGeneratedWhenAnEventRecoveryWasAskedForOrAfterDoesNotPutOffItsDeadline()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        long askedAt = feed.Now();
        feed.Accept(call);
        feed.Advance(TimeSpan.FromMinutes(4));
        // the snapshot does not queue behind what the producer sent since
        feed.Machine.Processed(1, Harness.Live, askedAt, Stamp.Of(feed.Now()), 0);
        feed.Machine.SessionAlive(1, Harness.Live, askedAt, Stamp.Of(feed.Now()), true);
        feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), 0);
        feed.Machine.SessionAlive(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), true);
        feed.Advance(TimeSpan.FromMinutes(1));
        // five minutes in
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void TheSnapshotOfAnEventRecoveryAskedForEarlierPutsOffTheDeadlineOfOneAskedForAfterIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call earlier = feed.Calls[^1];
        feed.Accept(earlier);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call later = feed.Calls[^1];
        feed.Accept(later);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), earlier.RequestId);
        feed.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        // five minutes after the later one was accepted: it is behind the snapshot that came
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromMinutes(4));
        // five minutes after it
        Assert.Equal(2, feed.Counters.EventExpired());
    }

    [Fact]
    public void TheSnapshotOfAnEventRecoveryAskedForAfterDoesNotPutOffTheDeadlineOfAnEarlierOne()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call earlier = feed.Calls[^1];
        feed.Accept(earlier);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call later = feed.Calls[^1];
        feed.Accept(later);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), later.RequestId);
        feed.Advance(TimeSpan.FromMinutes(1));
        // the earlier one's snapshot does not queue behind the later one's
        Assert.Equal(1, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.TimedOut, StatusOf(earlier).StateValue);
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(later).StateValue);
    }

    [Fact]
    public void TheSnapshotOfAProducerRecoveryAskedForAfterAnEventRecoveryDoesNotPutOffItsDeadline()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        var eventCall = (IOutbox.Call.Event)feed.Calls[^1];
        feed.Accept(eventCall);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        for (int i = 0; i < 4; i++)
        {
            feed.RunWithAlives(TimeSpan.FromSeconds(70));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), recovery.RequestId);
        }

        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        // five minutes since it was accepted
        Assert.Equal(1, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.TimedOut, StatusOf(eventCall).StateValue);
    }

    [Fact]
    public void TheMaximumRecoveryTimeBoundsAnEventRecoveryWhoseSnapshotKeepsArriving()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        for (int i = 0; i < 90; i++)
        {
            feed.Advance(TimeSpan.FromMinutes(4));
            feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), call.RequestId);
        }

        // six hours in
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(1, feed.Counters.EventExpired());
        Assert.Contains("PT6H", StatusOf(call).Reason);
    }

    // ---- the maximum recovery time of an event recovery that waited for a channel

    /// <summary>An event recovery asked for while session 1's channel is lost, and the channel back after <paramref name="wait"/>.</summary>
    private IOutbox.Call.Event AskedLostAndReleasedAfter(TimeSpan wait)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelLost(1);
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted, "waits for the channel");
        feed.Advance(wait);
        feed.Machine.ChannelReopened(1);
        return Assert.IsType<IOutbox.Call.Event>(feed.Calls[^1]);
    }

    [Fact]
    public void TheMaximumRecoveryTimeOfAnEventRecoveryThatWaitedForAChannelCountsFromWhenItWasAskedFor()
    {
        var call = AskedLostAndReleasedAfter(TimeSpan.FromHours(5) + TimeSpan.FromMinutes(59));
        feed.Accept(call);
        // its snapshot keeps arriving, three minutes apart, past six hours since it was asked for
        feed.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, feed.Counters.EventExpired());
        for (int i = 0; i < 2; i++)
        {
            feed.Advance(TimeSpan.FromMinutes(3));
            feed.Machine.Processed(1, Harness.Live, feed.Now(), feed.FeedClock.Stamp(), call.RequestId);
        }

        Assert.Equal(1, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.TimedOut, StatusOf(call).StateValue);
        Assert.Contains("PT6H", StatusOf(call).Reason);
    }

    [Fact]
    public void TheSilenceDeadlineOfAnEventRecoveryThatWaitedForAChannelCountsFromWhenItWasSent()
    {
        var call = AskedLostAndReleasedAfter(TimeSpan.FromHours(5));
        feed.Accept(call);
        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout);
        Assert.Equal(0, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(call).StateValue);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
        Assert.Contains("nor anything of it heard", StatusOf(call).Reason);
    }

    [Fact]
    public void AnEventRecoveryPastTheMaximumRecoveryTimeWhenItsChannelReturnsIsNotSentAndExpires()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelLost(1);
        var reply = feed.RecoverEvent(Harness.Live);
        feed.Advance(TimeSpan.FromHours(6));
        Assert.False(reply.Task.IsCompleted, "at the maximum recovery time");
        // the channel is back before the tick that would expire it
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        int before = feed.Log.Lines.Count;
        feed.Machine.ChannelReopened(1);
        var lines = feed.Log.Lines.Skip(before).ToList();
        Assert.Single(lines);
        Assert.StartsWith(
            "WARN Event recovery of " + Harness.Match + " waited for a reset longer than PT6H",
            lines[0]);
        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(reply));
        Assert.Equal(1, feed.Counters.EventExpired());
        Assert.DoesNotContain(feed.Calls, call => call is IOutbox.Call.Event);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void AnEventRecoveryThatWaitedForAChannelIsStillRefusedWhileTheConnectionIsDown()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelLost(1);
        var reply = feed.RecoverEvent(Harness.Live);
        feed.Machine.ConnectionDown();
        feed.Machine.ChannelReopened(1);
        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(reply));
        Assert.Equal(1, feed.Counters.EventRefused());
        Assert.DoesNotContain(feed.Calls, call => call is IOutbox.Call.Event);
    }

    [Fact]
    public void AnEventRecoveryThatWaitedForAChannelIsNotSentOnceItsCallerStoppedWaiting()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelLost(1);
        var reply = feed.RecoverEvent(Harness.Live);
        reply.TrySetResult(new EventRecoveryReply.Refused("the caller stopped waiting"));
        feed.Machine.ChannelReopened(1);
        Assert.Equal(1, feed.Counters.EventCallerGone());
        Assert.DoesNotContain(feed.Calls, call => call is IOutbox.Call.Event);
    }

    [Fact]
    public void AnEventRecoveryThatWaitedForAChannelCountsAgainstTheCapOnceItIsSent()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelLost(1);
        for (int i = 0; i < 128; i++)
        {
            Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        }

        feed.Machine.ChannelReopened(1);
        Assert.Equal(128, feed.Calls.OfType<IOutbox.Call.Event>().Count());
        Assert.Equal(0, feed.Counters.EventRefused());
        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(feed.RecoverEvent(Harness.Live)));
        Assert.Equal(1, feed.Counters.EventRefused());
    }

    // ---- the order requests were sent in

    [Fact]
    public void TheSnapshotOfAnEventRecoveryAskedForAtOneClockReadingPutsOffTheDeadlineOfTheOneAskedForAfterIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call earlier = feed.Calls[^1];
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call later = feed.Calls[^1];
        feed.Accept(earlier);
        feed.Accept(later);
        // a slow session takes what the earlier one sent, which the later one's queues behind
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.Advance(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), earlier.RequestId);
        }

        // six minutes in, still coming
        Assert.Equal(0, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(later).StateValue);
        feed.Machine.SnapshotComplete(1, Harness.Live, earlier.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, later.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, StatusOf(later).StateValue);
    }

    [Fact]
    public void TheSnapshotOfAnEventRecoveryAskedForAtOneClockReadingDoesNotPutOffTheDeadlineOfTheOneAskedForBeforeIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call earlier = feed.Calls[^1];
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call later = feed.Calls[^1];
        feed.Accept(earlier);
        feed.Accept(later);
        for (int minute = 1; minute <= 4; minute++)
        {
            feed.Advance(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), later.RequestId);
        }

        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(earlier).StateValue);
        for (int minute = 5; minute <= 6; minute++)
        {
            feed.Advance(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), later.RequestId);
        }

        // six minutes of the later one's snapshot, none of its own
        Assert.Equal(EventRecoveryStatus.State.TimedOut, StatusOf(earlier).StateValue);
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(later).StateValue);
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void TheSnapshotOfAnEventRecoveryTheApiRefusedPutsOffTheDeadlineOfOneAskedForAtTheSameClockReading()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call refused = feed.Calls[^1];
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call later = feed.Calls[^1];
        feed.Refuse(refused);
        Assert.Equal(EventRecoveryStatus.State.Failed, StatusOf(refused).StateValue);
        feed.Accept(later);
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.Advance(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), refused.RequestId);
        }

        // six minutes in, still coming
        Assert.Equal(0, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(later).StateValue);
    }

    [Fact]
    public void TheSnapshotOfAnEventRecoveryPutsOffTheDeadlineOfARecoveryAskedForAtTheSameClockReading()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        var eventCall = (IOutbox.Call.Event)feed.Calls[^1];
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(eventCall);
        feed.Accept(recovery);
        // a slow session takes what the event recovery sent, which the recovery's queues behind
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), eventCall.RequestId);
        }

        // six minutes in, still coming
        Assert.Equal(0, feed.Counters.TimedOut());
    }

    [Fact]
    public void TheSnapshotOfARecoveryPutsOffTheDeadlineOfAnEventRecoveryAskedForAtTheSameClockReading()
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        var eventCall = (IOutbox.Call.Event)feed.Calls[^1];
        feed.Accept(recovery);
        feed.Accept(eventCall);
        for (int minute = 1; minute <= 6; minute++)
        {
            feed.RunWithAlives(TimeSpan.FromMinutes(1));
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), recovery.RequestId);
        }

        // six minutes in, still coming
        Assert.Equal(0, feed.Counters.EventExpired());
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(eventCall).StateValue);
    }

    /// <summary>
    /// Twenty event recoveries the API has not answered, asked for at one clock reading, and the
    /// order the machine hands their callers' futures to the outbox in once <paramref name="end"/> ends them:
    /// the order sent. The order in which separate callers hear their futures complete is the
    /// actor's, one thread each, and is not asserted.
    /// </summary>
    private void TheMachineEndsThemInTheOrderSent(Action end)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var sent = new List<TaskCompletionSource<EventRecoveryReply>>();
        for (int i = 0; i < 20; i++)
        {
            sent.Add(feed.RecoverEvent(Harness.Live));
        }

        Assert.Empty(feed.Replied);
        end();
        Assert.Equal(sent, feed.Replied);
    }

    [Fact]
    public void TheMachineEndsEventRecoveriesGivenUpWithTheConnectionInTheOrderSent()
        => TheMachineEndsThemInTheOrderSent(feed.Machine.ConnectionDown);

    [Fact]
    public void TheMachineEndsEventRecoveriesThatExpireTogetherInTheOrderSent()
        => TheMachineEndsThemInTheOrderSent(() => feed.Advance(TimeSpan.FromHours(6) + TimeSpan.FromSeconds(1)));

    [Fact]
    public void ASnapshotCompleteAfterAnEventRecoveryWasGivenUpIsCountedAndIgnored()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        var call = feed.Calls[^1];
        feed.Accept(call);
        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout + TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
        long unknown = feed.Counters.UnknownCompletions();
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        Assert.Empty(feed.Events);
        Assert.Equal(unknown + 1, feed.Counters.UnknownCompletions());
        Assert.Equal(EventRecoveryStatus.State.TimedOut, StatusOf(call).StateValue);
    }

    [Fact]
    public void ALostConnectionGivesUpTheEventRecoveriesInFlightAndAnswersThoseStillWaiting()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var answered = feed.RecoverEvent(Harness.Live);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        var waiting = feed.RecoverEvent(Harness.Live);
        feed.Machine.ConnectionDown();
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(answered)).RequestId);
        Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(waiting));
        Assert.Equal(2, feed.Counters.EventAbandoned());
        feed.Machine.ConnectionUp();
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        Assert.Empty(feed.Events);
    }

    [Fact]
    public void ASessionsLostChannelGivesUpTheEventRecoveriesWaitingForIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call seenByBoth = feed.Calls[^1];
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call seenByOne = feed.Calls[^1];
        feed.Accept(seenByBoth);
        feed.Accept(seenByOne);
        feed.Machine.SnapshotComplete(2, Harness.Live, seenByBoth.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, seenByOne.RequestId);

        feed.Machine.ChannelLost(2);
        Assert.Equal(1, feed.Counters.EventAbandoned());
        feed.Machine.SnapshotComplete(1, Harness.Live, seenByBoth.RequestId);
        Assert.Equal(
            new[] { "event recovery " + seenByBoth.RequestId + " of " + Harness.Match + " completed" },
            feed.Events);
    }

    [Fact]
    public void AnEventRecoveryWhoseCallerStoppedWaitingIsNeverAskedForAndTakesNoRoom()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelLost(1);
        // the caller of each stopped waiting while it waited for the session's channel
        for (int i = 0; i < 128; i++)
        {
            var reply = feed.RecoverEvent(Harness.Live);
            Assert.False(reply.Task.IsCompleted, "waiting for the session's channel");
            reply.TrySetResult(new EventRecoveryReply.Refused("the caller stopped waiting"));
        }

        var waiting = feed.RecoverEvent(Harness.Live);
        Assert.False(waiting.Task.IsCompleted, "one more, with room: the abandoned take none");
        feed.Machine.ChannelReopened(1);

        Assert.Single(feed.Calls.OfType<IOutbox.Call.Event>());
        Assert.Equal(128, feed.Counters.EventCallerGone());
        Assert.False(waiting.Task.IsCompleted);

        // and one whose caller stopped waiting before the actor took it
        var gone = Harness.NewReply();
        gone.TrySetResult(new EventRecoveryReply.Refused("the caller stopped waiting"));
        feed.Machine.RecoverEvent(Harness.Live, Harness.Match, false, gone);
        Assert.Single(feed.Calls.OfType<IOutbox.Call.Event>());
        Assert.Equal(129, feed.Counters.EventCallerGone());
    }

    [Fact]
    public void AnEventRecoveryWhileTheConnectionIsDownIsRefused()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ConnectionDown();
        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(feed.RecoverEvent(Harness.Live)));
        Assert.Empty(feed.Calls);
        Assert.Equal(1, feed.Counters.EventRefused());
        feed.Machine.ConnectionUp();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        Assert.Single(feed.Calls);
    }

    /// <summary>
    /// A recovery of the producer no session takes snapshot completes for completes when the API
    /// accepts it, since nothing else would ever complete it. An event recovery is the client's own:
    /// nothing says its snapshot reached the client, so it is not reported completed. It is asked for,
    /// and its caller hears its request id, as in 0.0.x; it ends as failed, with no completion.
    /// </summary>
    [Fact]
    public void ARecoveryNoSessionTakesSnapshotCompletesForCompletesWhenTheApiAcceptsItAnEventRecoveryFails()
    {
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.Close(1);
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));

        var reply = feed.RecoverEvent(Harness.Live);
        var eventCall = Assert.IsType<IOutbox.Call.Event>(feed.Calls[^1]);
        feed.Accept(eventCall);
        Assert.Equal(eventCall.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        Assert.Empty(feed.Events);
        AssertNotAwaited(StatusOf(eventCall));
        Assert.Equal(1, feed.Counters.EventAbandoned());
    }

    /// <summary>
    /// A live-only feed: the prematch producer is disabled, as the open disables it when no session
    /// asks for it, and no session receives it. An event recovery of it is refused before the API is
    /// asked: no session can receive its messages, so the caller hears that, and nothing is sent or tracked.
    /// </summary>
    [Fact]
    public void AnEventRecoveryNoSessionReceivesIsRefusedAndNeverSent()
    {
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Open(1, MessageInterest.LiveMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.Empty(feed.Snapshots(Harness.Pre));

        var reply = feed.RecoverEvent(Harness.Pre);
        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(reply));
        Assert.DoesNotContain(feed.Calls, call => call is IOutbox.Call.Event);
        Assert.Equal(1, feed.Counters.EventRefused());
        Assert.Empty(feed.Events);
        Assert.Equal(0, feed.RecoveryStatuses.Size());
    }

    /// <summary>
    /// The only session an event recovery awaited closes before its snapshot complete, after the API
    /// accepted it, or before the API's answer: no session saw its snapshot complete, and none is left
    /// to, so it ends as failed, with no completion, and its caller hears its request id once the API
    /// accepts it.
    /// </summary>
    [Fact]
    public void AnEventRecoveryWhoseOnlyAwaitedSessionClosesBeforeItsSnapshotCompleteFails()
    {
        foreach (bool answeredFirst in new[] { true, false })
        {
            var feed = new Harness();
            feed.Open(1, MessageInterest.HighPriorityMessages);
            feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
            feed.Start();
            feed.BothUp(1);
            var reply = feed.RecoverEvent(Harness.Live);
            IOutbox.Call eventCall = feed.Calls[^1];
            if (answeredFirst)
            {
                feed.Accept(eventCall);
                Assert.Equal(eventCall.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
            }

            feed.Close(1);
            if (!answeredFirst)
            {
                feed.Accept(eventCall);
                Assert.Equal(eventCall.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
            }

            Assert.Empty(feed.Events);
            AssertNotAwaited(feed.RecoveryStatuses.Get(eventCall.RequestId)!);
        }
    }

    /// <summary>
    /// Two sessions await an event recovery; the one that saw its snapshot complete closes, then the
    /// other closes without one. A session got the snapshot: it completes.
    /// </summary>
    [Fact]
    public void AnEventRecoveryASessionSawBeforeItClosedCompletesWhenTheLastAwaitedCloses()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        var reply = feed.RecoverEvent(Harness.Live);
        IOutbox.Call eventCall = feed.Calls[^1];
        feed.Accept(eventCall);
        feed.Machine.SnapshotComplete(1, Harness.Live, eventCall.RequestId);
        feed.Close(1);
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(eventCall).StateValue);
        feed.Close(2);
        Assert.Equal(eventCall.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, StatusOf(eventCall).StateValue);
        Assert.Equal(
            new[] { "event recovery " + eventCall.RequestId + " of " + Harness.Match + " completed" },
            feed.Events);
    }

    /// <summary>
    /// An event recovery no session awaits ends as failed on the API's acceptance, but its payload still
    /// goes to the sessions that receive its producer. A session opened since awaits a second event
    /// recovery and takes the first one's payload near the second one's deadline: queued ahead of the
    /// second one's snapshot, it puts that deadline off, as the payload of any event recovery that ended
    /// without completing does.
    /// </summary>
    [Fact]
    public void AnEventRecoveryNoSessionAwaitedStillPutsOffTheDeadlineOfALaterOneWithItsPayload()
    {
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        feed.Close(1);
        var reply = feed.RecoverEvent(Harness.Live);
        IOutbox.Call unawaited = feed.Calls[^1];
        feed.Accept(unawaited);
        Assert.Equal(unawaited.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        AssertNotAwaited(StatusOf(unawaited));

        feed.Open(3, MessageInterest.HighPriorityMessages);
        feed.Alive(Harness.Live);
        feed.Complete(feed.LastSnapshot(Harness.Live), 3);
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call later = feed.Calls[^1];
        feed.Accept(later);

        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout - TimeSpan.FromSeconds(10));
        feed.Machine.Processed(3, Harness.Live, feed.Now(), feed.FeedClock.Stamp(), unawaited.RequestId);
        feed.Advance(TimeSpan.FromSeconds(20));
        // the first one's payload was still arriving ahead of it
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(later).StateValue);
    }

    private static void AssertNotAwaited(EventRecoveryStatus status)
    {
        Assert.Equal(EventRecoveryStatus.State.Failed, status.StateValue);
        Assert.Equal(EventRecoveryStatuses.NotAwaited, status.Reason);
        Assert.NotNull(status.EndedAt);
    }

    [Fact]
    public void ASessionClosingBeforeTheApiAnswersAnEventRecoveryLeavesTheAnswerToDecide()
    {
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        var accepted = feed.RecoverEvent(Harness.Live);
        IOutbox.Call acceptedCall = feed.Calls[^1];
        var refused = feed.RecoverEvent(Harness.Live);
        IOutbox.Call refusedCall = feed.Calls[^1];
        feed.Close(1);
        Assert.Empty(feed.Events);

        feed.Refuse(refusedCall);
        Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(refused));
        Assert.Empty(feed.Events);
        feed.Accept(acceptedCall);
        Assert.Equal(acceptedCall.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(accepted)).RequestId);
        // the only session it awaited closed: nothing says its snapshot reached the client
        Assert.Empty(feed.Events);
        AssertNotAwaited(StatusOf(acceptedCall));
    }

    [Fact]
    public void AnEventRecoveryThatExpiresBeforeTheApiAnswersAnswersItsCallerNull()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Live);
        IOutbox.Call call = feed.Calls[^1];
        feed.Advance(TimeSpan.FromHours(6) + TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
        var answer = Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(reply));
        Assert.Equal("no snapshot complete within PT6H", answer.Reason);
        Assert.Null(answer.HttpStatus);
        // a late answer finds nothing to answer
        feed.Accept(call);
        Assert.Same(answer, Harness.Done(reply));
    }

    [Fact]
    public void AnEventRecoverysSnapshotCompleteBeforeTheApisAnswerSettlesItsCallerWithTheId()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Live);
        IOutbox.Call call = feed.Calls[^1];
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        Assert.Single(feed.Events);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        // the API's answer, late, and a failure: what the caller heard stands
        feed.Refuse(call);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        Assert.Equal(0, feed.Counters.EventRefused());
        feed.Advance(TimeSpan.FromHours(7));
        Assert.Equal(0, feed.Counters.EventExpired());
    }

    [Fact]
    public void TheFirstSessionsSnapshotCompleteOfAnEventRecoveryAnswersItsCallerAtOnce()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        var refusedLate = feed.RecoverEvent(Harness.Live);
        IOutbox.Call refusedCall = feed.Calls[^1];
        var acceptedLate = feed.RecoverEvent(Harness.Live);
        IOutbox.Call acceptedCall = feed.Calls[^1];
        feed.Machine.SnapshotComplete(1, Harness.Live, refusedCall.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, acceptedCall.RequestId);
        Assert.Equal(refusedCall.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(refusedLate)).RequestId);
        Assert.Equal(acceptedCall.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(acceptedLate)).RequestId);
        Assert.Empty(feed.Events);

        feed.Refuse(refusedCall);
        feed.Accept(acceptedCall);
        Assert.Equal(0, feed.Counters.EventRefused());
        feed.Machine.SnapshotComplete(2, Harness.Live, refusedCall.RequestId);
        feed.Machine.SnapshotComplete(2, Harness.Live, acceptedCall.RequestId);
        Assert.Equal(
            new[]
            {
                "event recovery " + refusedCall.RequestId + " of " + Harness.Match + " completed",
                "event recovery " + acceptedCall.RequestId + " of " + Harness.Match + " completed"
            },
            feed.Events);
    }

    [Fact]
    public void RequestIdsAreUniqueAmongThoseInFlight()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        var ids = feed.Calls.Select(call => call.RequestId).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.All(ids, id => Assert.InRange(id, 1, RequestIds.Max));
    }

    private static string ClampLine(string level, IOutbox.Call.Snapshot recovery, long gapStart)
    {
        long after = recovery.After!.Value.ToUnixTimeMilliseconds();
        return level + " Recovery " + recovery.RequestId + " of producer 1: the gap began at "
               + InstantText(gapStart) + ", before the producer's stateful recovery window of 4320"
               + " minutes; asking from " + InstantText(after) + ", so " + DurationText(after - gapStart)
               + " of what the producer sent cannot be recovered";
    }

    /// <summary>An instant as Java's <c>Instant.toString</c> writes it, from epoch millis.</summary>
    private static string InstantText(long millis)
    {
        DateTime time = DateTimeOffset.FromUnixTimeMilliseconds(millis).UtcDateTime;
        string format = millis % 1000 == 0 ? "yyyy-MM-dd'T'HH:mm:ss'Z'" : "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
        return time.ToString(format, CultureInfo.InvariantCulture);
    }

    /// <summary>A duration as Java's <c>Duration.toString</c> writes it, from millis.</summary>
    private static string DurationText(long totalMillis)
    {
        long seconds = totalMillis / 1000;
        long millis = totalMillis % 1000;
        long hours = seconds / 3600;
        long minutes = seconds % 3600 / 60;
        long secs = seconds % 60;
        var text = new StringBuilder("PT");
        if (hours != 0)
        {
            text.Append(hours.ToString(CultureInfo.InvariantCulture)).Append('H');
        }

        if (minutes != 0)
        {
            text.Append(minutes.ToString(CultureInfo.InvariantCulture)).Append('M');
        }

        if (secs != 0 || millis != 0 || (hours == 0 && minutes == 0))
        {
            text.Append(secs.ToString(CultureInfo.InvariantCulture));
            if (millis != 0)
            {
                text.Append('.')
                    .Append(millis.ToString("000", CultureInfo.InvariantCulture).TrimEnd('0'));
            }

            text.Append('S');
        }

        return text.ToString();
    }

    [Fact]
    public void WhileTheFeedClosesItsSessionsInEitherOrderTheResumePointOnlyGoesBack()
    {
        foreach (var order in new[] { new[] { 1, 2 }, new[] { 2, 1 } })
        {
            var feed = new Harness();
            feed.Open(1, MessageInterest.AllMessages);
            feed.Open(2, MessageInterest.AllMessages);
            feed.Start();
            feed.BothUp(1, 2);
            long lastSubscribed = feed.Now();
            feed.Clock.Advance(TimeSpan.FromMinutes(1));
            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
            feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(30));
            var behind = DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - 30_000);
            Assert.Equal(behind, feed.TimestampForRecovery(Harness.Pre));

            feed.Machine.Closing();
            feed.Close(order[0]);
            // session ... closed first
            Assert.Equal(behind, feed.TimestampForRecovery(Harness.Pre));
            // a gap opened meanwhile still takes it back
            feed.Unsubscribed(Harness.Pre);
            // closing ...
            Assert.Equal(
                DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), feed.TimestampForRecovery(Harness.Pre));
            feed.Close(order[1]);
            // every session closed, ...
            Assert.Equal(
                DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), feed.TimestampForRecovery(Harness.Pre));
        }
    }

    [Fact]
    public void AProducerGapAfterTheLastSessionClosedAtShutdownStillTakesThePointBack()
    {
        long from = Harness.StartAt.ToUnixTimeMilliseconds() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Live, from);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        long lastSubscribed = feed.Now();
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        var processed = DateTimeOffset.FromUnixTimeMilliseconds(feed.Now());
        Assert.Equal(processed, feed.TimestampForRecovery(Harness.Pre));

        // the documented order: closing, every session closed, then what is still queued
        feed.Machine.Closing();
        feed.Close(1);
        // the session closed
        Assert.Equal(processed, feed.TimestampForRecovery(Harness.Pre));
        feed.Unsubscribed(Harness.Pre);
        // the producer's gap, opened after its last session closed
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), feed.TimestampForRecovery(Harness.Pre));
        feed.Unsubscribed(Harness.Live);
        // a producer no session ever received keeps the client's start
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.TimestampForRecovery(Harness.Live));
    }

    [Fact]
    public void AProducersFirstPointIsPublishedEvenOnceTheFeedIsClosing()
    {
        var feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(30)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Machine.Start();
        // closing before anything was published: the first point still goes out
        feed.Machine.Closing();
        // the initial interval's start, not the client's none
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(
                feed.Now() - (long)TimeSpan.FromMinutes(30).TotalMilliseconds),
            feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void FactsLeftUnhandledAtTheCloseTakeThePointBackToTheLastSubscribedAliveOrAFullSnapshot()
    {
        long from = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Live, from);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        long lastSubscribed = feed.Now();
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()), feed.TimestampForRecovery(Harness.Pre));

        feed.Machine.Closing();
        feed.Machine.UnhandledAtClose(new Dictionary<long, long>());
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), feed.TimestampForRecovery(Harness.Pre));
        // no session receives it: the client's start
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.TimestampForRecovery(Harness.Live));

        // no subscribed alive yet: nothing says where a gap would start
        var cold = new Harness();
        long seed = cold.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        cold.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, seed);
        cold.Open(1, MessageInterest.AllMessages);
        cold.Start();
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(seed), cold.TimestampForRecovery(Harness.Pre));
        cold.Machine.Closing();
        cold.Machine.UnhandledAtClose(new Dictionary<long, long>());
        // a full snapshot
        Assert.Null(cold.TimestampForRecovery(Harness.Pre));

        var notStarted = new Harness();
        notStarted.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, seed);
        notStarted.Open(1, MessageInterest.AllMessages);
        notStarted.Machine.UnhandledAtClose(new Dictionary<long, long>());
        // never started: the client's start
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(seed), notStarted.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void FactsLeftUnhandledAtTheCloseWithNoSubscribedAliveKeepAPointAColdRestartCanUse()
    {
        var feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(5)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        long coldStart = feed.Now() - (long)TimeSpan.FromMinutes(5).TotalMilliseconds;
        feed.Advance(TimeSpan.FromMinutes(2));
        // processed, but no subscribed alive of the producer yet: nothing completed a recovery
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        var published = feed.TimestampForRecovery(Harness.Pre);
        Assert.NotNull(published);

        feed.Machine.Closing();
        feed.Machine.UnhandledAtClose(new Dictionary<long, long>());
        var persisted = feed.TimestampForRecovery(Harness.Pre);
        // 0 is a cold start to a restart: its own now minus the interval, later than what was never recovered
        // not a full snapshot, which a restart reads as a cold start
        Assert.NotNull(persisted);
        // no later than the published point and the cold start
        Assert.True(
            persisted.Value.ToUnixTimeMilliseconds()
            <= Math.Min(published.Value.ToUnixTimeMilliseconds(), coldStart));
    }

    [Fact]
    public void FactsLeftUnhandledAtTheCloseWithNoSubscribedAliveKeepTheClientsOlderStartWithAnInterval()
    {
        var feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(5)));
        long seed = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, seed);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(seed), feed.TimestampForRecovery(Harness.Pre));

        feed.Machine.Closing();
        feed.Machine.UnhandledAtClose(new Dictionary<long, long>());
        // the client's start, older than a cold start's
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(seed), feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void FactsLeftUnhandledAtTheCloseWithNoSubscribedAliveAndNoIntervalPersistAFullSnapshot()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Advance(TimeSpan.FromMinutes(2));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);

        feed.Machine.Closing();
        feed.Machine.UnhandledAtClose(new Dictionary<long, long>());
        // no interval: 0 is a full snapshot to a restart as well
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void FactsLeftUnhandledAtTheCloseKeepAPointAlreadyBehindTheLastSubscribedAlive()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        var processed = DateTimeOffset.FromUnixTimeMilliseconds(feed.Now());
        Assert.Equal(processed, feed.TimestampForRecovery(Harness.Pre));
        // a subscribed alive on the alive channel, ahead of what the session processed
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        Assert.Equal(processed, feed.TimestampForRecovery(Harness.Pre));

        feed.Machine.Closing();
        feed.Machine.UnhandledAtClose(new Dictionary<long, long>());
        // read as the actor leaves it: nothing publishes after the fallback
        // the published point, older than the last subscribed alive
        Assert.Equal(processed, feed.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery());
    }

    [Fact]
    public void SessionsClosingAtShutdownCompleteNoRecoveryAndBringNoProducerUp()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        // one session has its snapshot complete, the other's is still coming as the feed closes
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        int told = feed.Statuses.Count;

        feed.Machine.Closing();
        feed.Close(2);
        feed.Close(1);
        // never recovered
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        // completions
        Assert.Equal(0, feed.Counters.Completed());
        // status changes
        Assert.Equal(told, feed.Statuses.Count);
    }

    [Fact]
    public void AProducerDownOnlyForASessionsGapStaysDownAsTheFeedCloses()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromMinutes(1));
        feed.Open(2, MessageInterest.PrematchMessagesOnly);
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        int told = feed.Statuses.Count;

        feed.Machine.Closing();
        feed.Close(2);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        // status changes
        Assert.Equal(told, feed.Statuses.Count);
    }

    [Fact]
    public void AnEventRecoveryASessionClosingAtShutdownWasAllThatWaitedForDoesNotComplete()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Live);
        var call = feed.Calls[^1];
        feed.Accept(call);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        // accepted, its snapshot complete still coming
        Assert.Empty(feed.Events);

        feed.Machine.Closing();
        feed.Close(1);
        // events told
        Assert.Empty(feed.Events);
    }

    [Fact]
    public void AtShutdownTheResumePointKeepsWhereTheRecoveryBeganAndADiscardOfAnEarlierOneTakesItFurtherBack()
    {
        Harness split = SplitFeedRecoveringLivesOwnGap();
        var first = split.Snapshots(Harness.Live)[0];
        // the first recovery, a full snapshot
        Assert.Null(first.After);
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));

        split.Machine.Closing();
        split.Close(1);
        split.Close(2);
        // the sessions closing take it no further
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));

        // a discard of the recovery itself, told as the feed closes, moves it nowhere: it is there already
        split.Machine.RecoveryDiscarded(2, Harness.Live, recovery.RequestId);
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));
        // one of the earlier, full one takes it back to a full snapshot: the earliest wins
        split.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);
        Assert.Null(split.TimestampForRecovery(Harness.Live));
    }

    [Fact]
    public void ADiscardOfALowPrioritySessionThatClosedAtShutdownStillTakesThePointBackToWhereTheRecoveryBegan()
    {
        var split = SplitFeed();
        split.BothUp(1);
        var recovered = split.LastSnapshot(Harness.Live);
        // session 2 takes alives sent after the recovery completed: it has taken what it sent
        split.RunWithAlives(TimeSpan.FromSeconds(40));
        split.Clock.Advance(TimeSpan.FromSeconds(5));
        // both sessions have taken live messages since: the point is past where the recovery began
        split.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        split.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        var processed = DateTimeOffset.FromUnixTimeMilliseconds(split.Now());
        Assert.Equal(processed, split.TimestampForRecovery(Harness.Live));
        Assert.True(recovered.After < processed);

        // the feed closes its sessions before it waits for their dispatchers: session 2's discard, admitted
        // before the close, comes after its session closed
        split.Producers.SetProducerState(Harness.Live, false);
        split.Machine.Closing();
        split.Close(2);
        split.Machine.RecoveryDiscarded(2, Harness.Live, recovered.RequestId);

        // what session 2 did not get is asked for at the next start
        Assert.Equal(recovered.After, split.TimestampForRecovery(Harness.Live));
    }

    [Fact]
    public void ASnapshotCompleteAfterTheDiscardOfASessionThatClosedAtShutdownDoesNotCompleteAnEventRecovery()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        var call = feed.Calls[^1];
        feed.Accept(call);

        // the dispatcher admitted the discard and the marker before the close and posts both after it
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.Closing();
        feed.Close(1);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, call.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);

        EventRecoveryStatus status = StatusOf(call);
        Assert.Equal(EventRecoveryStatus.State.Failed, status.StateValue);
        Assert.Equal("its snapshot was discarded while the producer was disabled", status.Reason);
        // no completion reported
        Assert.Empty(feed.Events);
        Assert.Equal(1, feed.Counters.EventAbandoned());
    }

    [Fact]
    public void TheDiscardOfASessionThatClosedAtShutdownLeavesTheEventRecoveryToTheCloseWhenAnotherSessionHadItsMarker()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        var call = feed.Calls[^1];
        feed.Accept(call);
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);

        // session 2's discard, admitted before the close, comes after its session closed
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.Closing();
        feed.Close(2);
        feed.Machine.RecoveryDiscarded(2, Harness.Live, call.RequestId, true);

        // nothing is told once the feed is closing
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(call).StateValue);
        Assert.Empty(feed.Events);
        feed.Machine.Close();
        Assert.Equal(EventRecoveryStatuses.FeedClosed, StatusOf(call).Reason);
    }

    [Fact]
    public void ASnapshotCompleteAfterTheDiscardOfASessionThatClosedAtShutdownCompletesNoRecoveryAndBringsNoProducerUp()
    {
        var recovery = LiveFirstRecoveryInFlight(1);
        int told = feed.Statuses.Count;

        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.Closing();
        feed.Close(1);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, recovery.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);

        // completions
        Assert.Equal(0, feed.Counters.Completed());
        // never recovered
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        // status changes
        Assert.Equal(told, feed.Statuses.Count);
    }

    [Fact]
    public void TheApisAcceptanceAfterTheDiscardOfASessionThatClosedAtShutdownCountsTheRecoveryAsNotDelivered()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Live);
        var recovery = feed.LastSnapshot(Harness.Live);

        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.Closing();
        feed.Close(1);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, recovery.RequestId);
        // the API's answer comes after the discard: no session is left to wait for
        feed.Accept(recovery);

        // completions
        Assert.Equal(0, feed.Counters.Completed());
        Assert.Equal(1, feed.Counters.Abandoned());
    }

    [Fact]
    public void ADiscardAtShutdownOfARequestNeitherInFlightNorAmongTheCompletedOnesLeavesThePointAsItIs()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        var before = feed.TimestampForRecovery(Harness.Live);
        Assert.NotNull(before);

        feed.Machine.Closing();
        feed.Machine.RecoveryDiscarded(1, Harness.Live, feed.LastSnapshot(Harness.Live).RequestId + 1_000);

        Assert.Equal(before, feed.TimestampForRecovery(Harness.Live));
    }

    [Fact]
    public void TheMachineEndsEventRecoveriesStillInFlightWhenTheFeedClosesInTheOrderSent()
    {
        TheMachineEndsThemInTheOrderSent(feed.Machine.Close);
    }

    [Fact]
    public void AMarkerOfASessionThatClosedAtShutdownCompletesNoEventRecoveryItEndsFailedWhenTheMachineCloses()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        var reply = feed.RecoverEvent(Harness.Live);
        var eventCall = feed.Calls[^1];
        feed.Accept(eventCall);
        Assert.Equal(eventCall.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);

        feed.Machine.Closing();
        feed.Close(1);
        // before the marker
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(eventCall).StateValue);
        feed.Machine.SnapshotComplete(1, Harness.Live, eventCall.RequestId);
        // after the marker
        Assert.Equal(EventRecoveryStatus.State.Pending, StatusOf(eventCall).StateValue);
        Assert.Empty(feed.Events);
        feed.Machine.Close();
        Assert.Equal(EventRecoveryStatus.State.Failed, StatusOf(eventCall).StateValue);
    }

    [Fact]
    public void ClosingAnswersEveryoneStillWaitingWithNull()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Pre);
        feed.Machine.Close();
        // a request in flight: failed with the reason and no HTTP status
        var answer = Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(reply));
        Assert.Equal(EventRecoveryStatuses.FeedClosed, answer.Reason);
        Assert.Null(answer.HttpStatus);
    }
}
