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

    // ---- helpers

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
}
