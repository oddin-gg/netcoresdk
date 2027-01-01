using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The machine's closing rules that Java does not have, and the close itself: an unsubscribed alive left at the close
/// takes the point back to where its gap would start, an API answer after the closing still brings the producer up,
/// and the close settles every pending ask once.
/// </summary>
public class ClosingRulesTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Behind = TimeSpan.FromMinutes(10);

    private static Harness StartedWithInterval(long? seed = null, bool split = false)
    {
        var feed = new Harness(Harness.WithInitialSnapshotInterval(Interval), split);
        if (seed != null)
        {
            feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, seed.Value);
        }

        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        return feed;
    }

    /// <summary>
    /// A producer whose only alive is unsubscribed and whose clock runs behind the SDK's by more than the initial
    /// snapshot interval, with a completed recovery and a live message that moved the point on.
    /// </summary>
    private static Harness WithCompletedRecoveryAndLiveMessage()
    {
        var feed = StartedWithInterval();
        long firstAlive = feed.Now() - (long)Behind.TotalMilliseconds;
        feed.Machine.Alive(Harness.Pre, firstAlive, feed.FeedClock.Stamp(), false);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.TimestampForRecovery(Harness.Pre);
        return feed;
    }

    /// <summary>The point the handled machine publishes after it handles the unsubscribed alive left at the close.</summary>
    private static DateTimeOffset? HandledFurtherAlive(Harness feed, long generatedAt)
    {
        feed.Machine.Closing();
        feed.Machine.Alive(Harness.Pre, generatedAt, feed.FeedClock.Stamp(), false);
        return feed.TimestampForRecovery(Harness.Pre);
    }

    /// <summary>The point the left machine publishes from the same alive through the actor's fallback.</summary>
    private static DateTimeOffset? LeftFurtherAlive(Harness feed, long generatedAt)
    {
        feed.Machine.Closing();
        Stamp received = feed.FeedClock.Stamp();
        var backTo = new Dictionary<long, long>();
        feed.Machine.AliveAtClose(Harness.Pre, generatedAt, received, received, false, backTo);
        feed.Machine.UnhandledAtClose(backTo);
        return feed.TimestampForRecovery(Harness.Pre);
    }

    [Fact]
    public void AnUnsubscribedAliveLeftAtTheCloseTakesThePointBackToWhereItsGapStarts()
    {
        long firstAlive = Harness.StartAt.ToUnixTimeMilliseconds() - (long)Behind.TotalMilliseconds;

        var handled = WithCompletedRecoveryAndLiveMessage();
        var handledPoint = HandledFurtherAlive(handled, handled.Now() - (long)Behind.TotalMilliseconds);

        var left = WithCompletedRecoveryAndLiveMessage();
        var leftPoint = LeftFurtherAlive(left, left.Now() - (long)Behind.TotalMilliseconds);

        Assert.NotNull(handledPoint);
        Assert.NotNull(leftPoint);
        // the second point is not later than the first
        Assert.True(leftPoint.Value <= handledPoint.Value);
        // where the gap would start, the first alive's mark
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(firstAlive), leftPoint);
    }

    [Fact]
    public void TheFirstAliveOfTheProducerLeftAtTheCloseTakesThePointBackToItsOwnStamp()
    {
        long seed = Harness.StartAt.ToUnixTimeMilliseconds();
        long coldStart = seed - (long)Interval.TotalMilliseconds;

        var handled = StartedWithInterval(seed);
        handled.TimestampForRecovery(Harness.Pre);
        long handledAlive = handled.Now() - (long)Behind.TotalMilliseconds;
        var handledPoint = HandledFurtherAlive(handled, handledAlive);

        var left = StartedWithInterval(seed);
        left.TimestampForRecovery(Harness.Pre);
        long leftAlive = left.Now() - (long)Behind.TotalMilliseconds;
        var leftPoint = LeftFurtherAlive(left, leftAlive);

        Assert.NotNull(handledPoint);
        Assert.NotNull(leftPoint);
        // the second point is not later than the first
        Assert.True(leftPoint.Value <= handledPoint.Value);
        // its own stamp, before the cold start by the SDK's clock
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(leftAlive), leftPoint);
        Assert.True(leftPoint.Value.ToUnixTimeMilliseconds() < coldStart);
    }

    [Fact]
    public void AnUnsubscribedAliveStampedBeforeTheFirstLeftAtTheCloseTakesThePointBackToItsOwnStamp()
    {
        long firstAlive = Harness.StartAt.ToUnixTimeMilliseconds() - (long)Behind.TotalMilliseconds;
        long earlier = firstAlive - 5_000;

        var handled = WithCompletedRecoveryAndLiveMessage();
        var handledPoint = HandledFurtherAlive(handled, earlier);

        var left = WithCompletedRecoveryAndLiveMessage();
        var leftPoint = LeftFurtherAlive(left, earlier);

        Assert.NotNull(handledPoint);
        Assert.NotNull(leftPoint);
        // the second point is not later than the first
        Assert.True(leftPoint.Value <= handledPoint.Value);
        // its own stamp
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(earlier), leftPoint);
    }

    [Fact]
    public void AnUnsubscribedAliveLeftAtTheCloseWithASubscribedAliveBeforeTakesThePointBackToThatAlive()
    {
        long first = Harness.StartAt.ToUnixTimeMilliseconds() - (long)Behind.TotalMilliseconds;
        long subscribed = Harness.StartAt.ToUnixTimeMilliseconds() + 10_000 - (long)Behind.TotalMilliseconds;

        Harness WithSubscribedAlive()
        {
            var feed = StartedWithInterval();
            feed.Machine.Alive(Harness.Pre, first, feed.FeedClock.Stamp(), false);
            feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
            feed.Clock.Advance(TimeSpan.FromSeconds(10));
            feed.Machine.Alive(Harness.Pre, subscribed, feed.FeedClock.Stamp(), true);
            feed.Clock.Advance(TimeSpan.FromSeconds(10));
            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
            feed.TimestampForRecovery(Harness.Pre);
            return feed;
        }

        var handled = WithSubscribedAlive();
        var handledPoint = HandledFurtherAlive(handled, handled.Now() - (long)Behind.TotalMilliseconds);

        var left = WithSubscribedAlive();
        var leftPoint = LeftFurtherAlive(left, left.Now() - (long)Behind.TotalMilliseconds);

        Assert.NotNull(handledPoint);
        Assert.NotNull(leftPoint);
        // the second point is not later than the first
        Assert.True(leftPoint.Value <= handledPoint.Value);
        // the last subscribed alive's mark
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(subscribed), leftPoint);
    }

    [Fact]
    public void AfterClosingAnApiAnswerThatEndsTheLastThingMissingStillMarksTheProducerUp()
    {
        var feed = new Harness();
        long seed = feed.Now() - 60_000;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, seed);
        feed.Open(new SessionInfo(1, MessageInterest.AllMessages, false));
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(seed), recovery.After);
        var before = feed.TimestampForRecovery(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(seed), before);

        feed.Machine.Closing();
        feed.Accept(recovery);

        // the producer's view reads up
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        // its published resume point has not moved forward
        Assert.Equal(before, feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void UnhandledAtCloseWithASubscribedAliveGoesBackToItAndASecondCallChangesAndLogsNothing()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        long aliveAt = feed.Now();
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        var moved = feed.TimestampForRecovery(Harness.Pre);
        Assert.NotNull(moved);
        Assert.True(moved.Value > DateTimeOffset.FromUnixTimeMilliseconds(aliveAt));

        Assert.False(feed.Machine.ClosingBegun());
        feed.Machine.Closing();
        Assert.True(feed.Machine.ClosingBegun());
        int lines = feed.Log.Lines.Count;
        feed.Machine.UnhandledAtClose(new Dictionary<long, long>());
        var point = feed.TimestampForRecovery(Harness.Pre);
        // back to the subscribed alive
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(aliveAt), point);
        int afterFirst = feed.Log.Lines.Count;
        Assert.True(afterFirst > lines, "the first call logs the fallback");

        feed.Machine.UnhandledAtClose(new Dictionary<long, long>());
        Assert.Equal(point, feed.TimestampForRecovery(Harness.Pre));
        Assert.Equal(afterFirst, feed.Log.Lines.Count);
    }

    [Fact]
    public void BackToKeepsTheEarlierOfTwoAndALossLeftAtTheCloseGoesBackToWhereItWouldStart()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        var backTo = new Dictionary<long, long>();
        feed.Machine.LostAtClose(1, backTo);
        // the loss opens each lane's gap at its checkpoint
        Assert.Equal(checkpoint, backTo[Harness.Pre]);
        Assert.True(backTo.ContainsKey(Harness.Live));
        feed.Machine.LostAtClose(99, backTo);
        Assert.Equal(2, backTo.Count);

        var connection = new Dictionary<long, long>();
        feed.Machine.ConnectionLostAtClose(connection);
        Assert.Equal(checkpoint, connection[Harness.Pre]);
        Assert.True(connection.ContainsKey(Harness.Live));

        var fresh = new Harness();
        fresh.Open(1, MessageInterest.AllMessages);
        fresh.Start();
        Stamp now = fresh.FeedClock.Stamp();
        var merged = new Dictionary<long, long>();
        fresh.Machine.AliveAtClose(Harness.Pre, now.Wall - 5_000, now, now, false, merged);
        fresh.Machine.AliveAtClose(Harness.Pre, now.Wall - 7_000, now, now, false, merged);
        // a merge keeps the earlier of the two
        Assert.Equal(now.Wall - 7_000, merged[Harness.Pre]);
        fresh.Machine.AliveAtClose(Harness.Pre, now.Wall - 6_000, now, now, false, merged);
        Assert.Equal(now.Wall - 7_000, merged[Harness.Pre]);
        // nothing for an unknown producer or a start not above 0
        fresh.Machine.AliveAtClose(999, 1_000, now, now, false, merged);
        fresh.Machine.AliveAtClose(Harness.Pre, 0, now, now, false, merged);
        Assert.Single(merged);
        Assert.Equal(now.Wall - 7_000, merged[Harness.Pre]);
        var none = new Dictionary<long, long>();
        fresh.Machine.AliveAtClose(Harness.Pre, 0, now, now, false, none);
        Assert.Empty(none);
    }

    /// <summary>
    /// The producer's first alives left at the close, with an initial snapshot interval: each shows how far the
    /// producer's clock runs behind, which a handled one takes the sessions' starts back by. The first is received a
    /// second after the start, or after a disable a second into it, and each further one a second later; with more than
    /// one the connection is down.
    /// </summary>
    [Theory]
    [InlineData(false, false, 10)]
    [InlineData(false, false, 600)]
    [InlineData(false, false, -10)]
    [InlineData(true, false, 10)]
    [InlineData(true, false, 600)]
    [InlineData(false, true, 10)]
    [InlineData(true, true, 600)]
    [InlineData(false, false, 0, 12)]
    [InlineData(true, false, 0, 12)]
    [InlineData(false, false, 12, 0)]
    [InlineData(false, true, 0, 12)]
    public void TheFirstAlivesLeftTakeThePointBackAsFarAsHandledOnes(bool subscribed, bool disabledBefore, params int[] behind)
    {
        DateTimeOffset? handled = Run(false);
        DateTimeOffset? left = Run(true);

        Assert.NotNull(handled);
        Assert.Equal(handled, left);

        DateTimeOffset? Run(bool leave)
        {
            var feed = StartedWithInterval();
            if (disabledBefore)
            {
                feed.Producers.SetProducerState(Harness.Pre, false);
                feed.Clock.Advance(TimeSpan.FromSeconds(1));
                feed.Producers.SetProducerState(Harness.Pre, true);
            }

            if (behind.Length > 1)
            {
                // no request goes out, which the first alive would make and the later ones would leave alone
                feed.Machine.ConnectionDown();
            }

            // the actor publishes after every fact, so a point is out before the close
            feed.Machine.PublishResumePoints();
            feed.Machine.Closing();
            var alives = new List<(long Generated, Stamp Received)>();
            foreach (int seconds in behind)
            {
                feed.Clock.Advance(TimeSpan.FromSeconds(1));
                alives.Add((feed.Now() - (seconds * 1_000L), feed.FeedClock.Stamp()));
            }

            var backTo = new Dictionary<long, long>();
            foreach (var (generated, received) in alives)
            {
                if (leave)
                {
                    feed.Machine.AliveAtClose(Harness.Pre, generated, received, alives[0].Received, subscribed, backTo);
                }
                else
                {
                    feed.Machine.Alive(Harness.Pre, generated, received, subscribed);
                }
            }

            if (leave)
            {
                feed.Machine.UnhandledAtClose(backTo);
            }

            return feed.TimestampForRecovery(Harness.Pre);
        }
    }

    /// <summary>
    /// With the first alive handled and no request out, a later alive left shows the producer's clock twelve seconds
    /// further behind: the sessions' starts go back from the first alive's receipt, or from a disable before it, also
    /// when the SDK's wall clock has stepped meanwhile.
    /// </summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 2)]
    [InlineData(false, -2)]
    [InlineData(true, 2)]
    public void ALaterAliveLeftPlacesTheProducersClockAtTheFirstAliveAsAHandledOne(bool disabledBefore, int stepMinutes)
    {
        DateTimeOffset? handled = Run(false);
        DateTimeOffset? left = Run(true);

        Assert.NotNull(handled);
        Assert.Equal(handled, left);

        DateTimeOffset? Run(bool leave)
        {
            var feed = StartedWithInterval(split: true);
            if (disabledBefore)
            {
                feed.Producers.SetProducerState(Harness.Pre, false);
                feed.Clock.Advance(TimeSpan.FromSeconds(1));
                feed.Producers.SetProducerState(Harness.Pre, true);
            }

            feed.Machine.ConnectionDown();
            feed.Clock.Advance(TimeSpan.FromSeconds(3));
            feed.Machine.Alive(Harness.Pre, feed.Now(), feed.FeedClock.Stamp(), false);
            feed.Machine.PublishResumePoints();
            feed.Machine.Closing();
            feed.StepWall(TimeSpan.FromMinutes(stepMinutes));
            feed.Clock.Advance(TimeSpan.FromSeconds(5));
            Stamp received = feed.FeedClock.Stamp();
            long generated = received.Wall - (long)TimeSpan.FromMinutes(stepMinutes).TotalMilliseconds - 12_000;
            if (leave)
            {
                var backTo = new Dictionary<long, long>();
                feed.Machine.AliveAtClose(Harness.Pre, generated, received, received, false, backTo);
                feed.Machine.UnhandledAtClose(backTo);
            }
            else
            {
                feed.Machine.Alive(Harness.Pre, generated, received, false);
            }

            return feed.TimestampForRecovery(Harness.Pre);
        }
    }

    /// <summary>
    /// The first alive left came before a disable and an enable the machine has not heard of, so it does not count handled
    /// (left out here), and the SDK's wall clock stepped back before the next: the point goes back from the next one's
    /// receipt, not from the first one's.
    /// </summary>
    [Fact]
    public void AnAliveLeftAfterOneThatDoesNotCountAndAStepBackGoesBackFromItsOwnReceipt()
    {
        DateTimeOffset? handled = Run(false);
        DateTimeOffset? left = Run(true);

        Assert.NotNull(handled);
        Assert.Equal(handled, left);

        DateTimeOffset? Run(bool leave)
        {
            var feed = StartedWithInterval(split: true);
            feed.Machine.PublishResumePoints();
            feed.Machine.Closing();
            Stamp first = feed.FeedClock.Stamp();
            long generated = feed.Now() - (long)Behind.TotalMilliseconds;
            feed.StepWall(-2 * Behind);
            Stamp received = feed.FeedClock.Stamp();
            if (leave)
            {
                var backTo = new Dictionary<long, long>();
                feed.Machine.AliveAtClose(Harness.Pre, generated, first, first, true, backTo);
                feed.Machine.AliveAtClose(Harness.Pre, generated, received, first, true, backTo);
                feed.Machine.UnhandledAtClose(backTo);
            }
            else
            {
                feed.Machine.Alive(Harness.Pre, generated, received, true);
            }

            return feed.TimestampForRecovery(Harness.Pre);
        }
    }

    /// <summary>A delayed alive shows the producer's clock earlier than the ones before it, and no point lies past it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADelayedAliveLeftAtTheCloseTakesThePointBackToItsStamp(bool subscribed)
    {
        DateTimeOffset? handled = Run(false);
        DateTimeOffset? left = Run(true);

        Assert.NotNull(handled);
        Assert.Equal(handled, left);

        DateTimeOffset? Run(bool leave)
        {
            var feed = Harness.UpWith(MessageInterest.AllMessages);
            feed.Machine.PublishResumePoints();
            feed.Machine.Closing();
            Stamp received = feed.FeedClock.Stamp();
            long generated = received.Wall - 2_000;
            if (leave)
            {
                var backTo = new Dictionary<long, long>();
                feed.Machine.AliveAtClose(Harness.Pre, generated, received, received, subscribed, backTo);
                feed.Machine.UnhandledAtClose(backTo);
            }
            else
            {
                feed.Machine.Alive(Harness.Pre, generated, received, subscribed);
            }

            return feed.TimestampForRecovery(Harness.Pre);
        }
    }

    [Fact]
    public void QuietStartsWithAliveTakesNothingBackForADisabledProducer()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Clock.Advance(TimeSpan.FromSeconds(25));
        feed.Producers.SetProducerState(Harness.Pre, false);
        var backTo = new Dictionary<long, long>();
        feed.Machine.QuietStartsWithAlive(Harness.Pre, feed.FeedClock.MonoMillis(), backTo);
        Assert.Empty(backTo);
    }

    [Fact]
    public void QuietLanesAtCloseKeepsNoLateStartForASessionWhoseQueueIsLost()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long now = feed.Now();
        feed.Machine.Processed(1, Harness.Pre, now, now, Stamp.Of(now), 2, 0);
        feed.Machine.ChannelLost(1, 1);
        feed.Clock.Advance(TimeSpan.FromSeconds(25));
        feed.Alive(Harness.Pre);
        feed.Machine.Closing();
        Assert.Null(feed.Machine.LateFrom(1, Harness.Pre));
        var backTo = new Dictionary<long, long>();
        feed.Machine.QuietStartsWithAlive(Harness.Pre, feed.FeedClock.MonoMillis(), backTo);
        Assert.Empty(backTo);

        // a lane that has taken nothing is no quiet lane
        var untouched = Harness.UpWith(MessageInterest.AllMessages);
        untouched.Clock.Advance(TimeSpan.FromSeconds(25));
        untouched.Alive(Harness.Pre);
        var taken = new Dictionary<long, long>();
        untouched.Machine.QuietStartsWithAlive(Harness.Pre, untouched.FeedClock.MonoMillis(), taken);
        Assert.Empty(taken);
    }

    [Fact]
    public void DiscardedAtCloseForAProducerGoesBackToWhereTheRecoverysMessagesBegan()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        Assert.NotNull(feed.TimestampForRecovery(Harness.Pre));

        feed.Machine.Closing();
        feed.Machine.DiscardedAtClose(999, first.RequestId);
        Assert.NotNull(feed.TimestampForRecovery(Harness.Pre));
        feed.Machine.DiscardedAtClose(Harness.Pre, first.RequestId);
        Assert.Null(feed.TimestampForRecovery(Harness.Pre));
    }

    [Fact]
    public void AProducerDownForAResetWithNothingLeftIsNotBroughtUpAtTheTickWhileTheFeedIsClosing()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        // 55 s of stale samples: the window is not over yet
        for (int second = 1; second <= 55; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            long now = feed.Now();
            feed.Machine.Processed(
                1, Harness.Pre, now - (long)TimeSpan.FromMinutes(3).TotalMilliseconds, Stamp.Of(now), 0);
            feed.Machine.Tick();
        }

        Assert.Equal(before, feed.Calls.Count);
        feed.Producers.SetProducerState(Harness.Live, false);
        for (int second = 56; second <= 300 && feed.Calls.Count == before; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            long now = feed.Now();
            feed.Machine.Processed(
                1, Harness.Pre, now - (long)TimeSpan.FromMinutes(3).TotalMilliseconds, Stamp.Of(now), 0);
            feed.Machine.Tick();
        }

        Assert.True(feed.Calls.Count > before, "the net asked for a recovery");
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.ResetDone();
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Live));

        // live disabled again, its recovery completed meanwhile: down for the reset, no gap, no recovery
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Live));

        // session 2 opens while live is disabled and does not receive live; session 1 closes at shutdown
        feed.Machine.Closing();
        feed.Open(new SessionInfo(2, MessageInterest.PrematchMessagesOnly, false));
        feed.Close(1);
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromSeconds(1));

        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void AfterTheDiscardsOfSessionsThatClosedAtShutdownTheApisAnswerCompletesNoRecovery()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);

        feed.Machine.Closing();
        feed.Close(1);
        feed.Close(2);
        feed.Machine.RecoveryDiscarded(1, Harness.Pre, recovery.RequestId);
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, recovery.RequestId);
        feed.Accept(recovery);

        Assert.Equal(0, feed.Counters.Completed());
        Assert.Equal(0, feed.Counters.Abandoned());

        // without a marker seen before the close, the discards take both sessions out of the recovery: it delivered
        // nothing, and the API's answer completes no recovery
        var unseen = new Harness();
        unseen.Open(1, MessageInterest.AllMessages);
        unseen.Open(2, MessageInterest.AllMessages);
        unseen.Start();
        unseen.Alive(Harness.Pre);
        var dropped = unseen.LastSnapshot(Harness.Pre);
        unseen.Machine.Closing();
        unseen.Close(1);
        unseen.Close(2);
        unseen.Machine.RecoveryDiscarded(1, Harness.Pre, dropped.RequestId);
        unseen.Machine.RecoveryDiscarded(2, Harness.Pre, dropped.RequestId);
        unseen.Accept(dropped);

        Assert.Equal(0, unseen.Counters.Completed());
        Assert.Equal(1, unseen.Counters.Abandoned());
    }

    /// <summary>
    /// An event recovery one session saw the marker of, with both sessions closed and a discard for each: the session
    /// that saw the marker takes none of it out, so it stays pending until the close fails it, and the discards count
    /// no abandoned recovery.
    /// </summary>
    [Fact]
    public void AnEventDiscardAfterOneSessionSawTheMarkerLeavesItPendingUntilClose()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Pre);
        var call = (IOutbox.Call.Event)feed.Calls[^1];
        feed.Machine.SnapshotComplete(1, Harness.Pre, call.RequestId);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);

        feed.Machine.Closing();
        feed.Close(1);
        feed.Close(2);
        feed.Machine.RecoveryDiscarded(1, Harness.Pre, call.RequestId, true);
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, call.RequestId, true);

        // session 1 saw the marker: its discard does not take it out, and session 2's leaves session 1 awaited
        Assert.Equal(EventRecoveryStatus.State.Pending, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);
        Assert.Equal(0, feed.Counters.EventAbandoned());

        feed.Machine.Close();
        EventRecoveryStatus status = feed.RecoveryStatuses.Get(call.RequestId)!;
        Assert.Equal(EventRecoveryStatus.State.Failed, status.StateValue);
        Assert.Equal(EventRecoveryStatuses.FeedClosed, status.Reason);
        Assert.Equal(0, feed.Counters.EventAbandoned());
    }

    [Fact]
    public void CloseSettlesTwoEventRecoveriesInFlightOneDeferredAndAProducerRecoveryOnce()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
        feed.Start();
        feed.Alive(Harness.Pre);
        var producerCall = feed.LastSnapshot(Harness.Pre);
        var first = feed.RecoverEvent(Harness.Pre);
        var firstCall = (IOutbox.Call.Event)feed.Calls[^1];
        var second = feed.RecoverEvent(Harness.Pre);
        var secondCall = (IOutbox.Call.Event)feed.Calls[^1];
        // session 2's channel is lost: a new event recovery waits for it, deferred
        feed.Machine.ChannelLost(2);
        var deferred = feed.RecoverEvent(Harness.Pre);
        Assert.Equal(3, feed.Calls.Count);
        Assert.True(firstCall.RequestId < secondCall.RequestId);

        long refusedBefore = feed.Counters.EventRefused();
        long expiredBefore = feed.Counters.EventExpired();
        long abandonedBefore = feed.Counters.EventAbandoned();
        feed.Machine.Close();

        // one reply each, in the order sent
        Assert.Equal(3, feed.Replied.Count);
        Assert.Same(first, feed.Replied[0]);
        Assert.Same(second, feed.Replied[1]);
        Assert.Same(deferred, feed.Replied[2]);
        var firstAnswer = Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(first));
        Assert.Equal(EventRecoveryStatuses.FeedClosed, firstAnswer.Reason);
        Assert.Null(firstAnswer.HttpStatus);
        var secondAnswer = Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(second));
        Assert.Equal(EventRecoveryStatuses.FeedClosed, secondAnswer.Reason);
        Assert.Null(secondAnswer.HttpStatus);
        var deferredAnswer = Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(deferred));
        Assert.Equal("the recovery actor is closed", deferredAnswer.Reason);
        // statuses failed with the reason, in the order sent
        var firstStatus = feed.RecoveryStatuses.Get(firstCall.RequestId);
        var secondStatus = feed.RecoveryStatuses.Get(secondCall.RequestId);
        Assert.NotNull(firstStatus);
        Assert.NotNull(secondStatus);
        Assert.Equal(EventRecoveryStatus.State.Failed, firstStatus.StateValue);
        Assert.Equal(EventRecoveryStatuses.FeedClosed, firstStatus.Reason);
        Assert.Equal(EventRecoveryStatus.State.Failed, secondStatus.StateValue);
        Assert.Equal(EventRecoveryStatuses.FeedClosed, secondStatus.Reason);
        // every call cancelled once
        Assert.Equal(
            new[] { producerCall.RequestId, firstCall.RequestId, secondCall.RequestId }, feed.Cancelled);
        // no counter of ended event recoveries moves
        Assert.Equal(refusedBefore, feed.Counters.EventRefused());
        Assert.Equal(expiredBefore, feed.Counters.EventExpired());
        Assert.Equal(abandonedBefore, feed.Counters.EventAbandoned());
        Assert.Equal(2, feed.Counters.EventRequested());
        Assert.Equal(0, feed.Machine.PendingCompletions());

        feed.Machine.Close();

        // a second close adds nothing
        Assert.Equal(3, feed.Replied.Count);
        Assert.Equal(3, feed.Cancelled.Count);
        Assert.Equal(refusedBefore, feed.Counters.EventRefused());
        Assert.Equal(expiredBefore, feed.Counters.EventExpired());
        Assert.Equal(abandonedBefore, feed.Counters.EventAbandoned());
        Assert.Equal(2, feed.Counters.EventRequested());
        Assert.Equal(EventRecoveryStatus.State.Failed, feed.RecoveryStatuses.Get(firstCall.RequestId)!.StateValue);
        Assert.Equal(EventRecoveryStatus.State.Failed, feed.RecoveryStatuses.Get(secondCall.RequestId)!.StateValue);
    }

    [Fact]
    public void WhenTheFirstCallerIsAnsweredAtCloseEveryEventRecoveryHasEnded()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.RecoverEvent(Harness.Pre);
        long first = feed.Calls[^1].RequestId;
        feed.RecoverEvent(Harness.Pre);
        long second = feed.Calls[^1].RequestId;
        var seen = new List<EventRecoveryStatus.State>();
        var cancelled = new List<long>();
        feed.OnReply = () =>
        {
            if (feed.Replied.Count == 1)
            {
                seen.Add(feed.RecoveryStatuses.Get(first)!.StateValue);
                seen.Add(feed.RecoveryStatuses.Get(second)!.StateValue);
                cancelled.AddRange(feed.Cancelled);
            }
        };

        feed.Machine.Close();

        Assert.Equal(2, feed.Replied.Count);
        Assert.Equal(new[] { EventRecoveryStatus.State.Failed, EventRecoveryStatus.State.Failed }, seen);
        Assert.Equal(new[] { first, second }, cancelled);
    }

    /// <summary>
    /// A high priority session and a low priority one, both taking producer 1, with a completed recovery whose
    /// messages the low priority session may still hold: it has passed what that recovery owes it, so the
    /// published point lies past the recovery's start, and a further replayed message of it is in its queue.
    /// </summary>
    private static Harness LowPriorityHoldingACompletedRecovery(out long recoveredFrom, out long requestId)
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        recoveredFrom = feed.Machine.Checkpoint(1, Harness.Pre);
        for (int second = 2; second <= 25; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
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
        Assert.True(feed.Machine.Checkpoint(2, Harness.Pre) > recoveredFrom);
        // session 1's queue is lost: its recovery completes on its own snapshot complete
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(recoveredFrom), recovery.After);
        feed.Complete(recovery, 1);
        requestId = recovery.RequestId;
        // session 2 takes on-time messages past what the completed recovery owes it
        feed.RunWithAlives(TimeSpan.FromSeconds(25));
        Assert.True(feed.TimestampForRecovery(Harness.Pre) > DateTimeOffset.FromUnixTimeMilliseconds(recoveredFrom));
        return feed;
    }

    /// <summary>
    /// A replayed message left at the close is heard as a handled one is: a low priority session that still takes
    /// what a completed recovery sent holds from where that recovery began, though its checkpoint has passed it.
    /// Java does not do this.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AReplayedMessageLeftAtTheCloseGoesBackToWhereTheCompletedRecoveryBegan(
        bool zeroTimestamp, bool obsoleteQueue)
    {
        long recoveredFrom = 0;
        DateTimeOffset? handled = Run(false, out long handledRequest);
        DateTimeOffset? left = Run(true, out long leftRequest);

        Assert.Equal(handledRequest, leftRequest);
        Assert.NotNull(handled);
        Assert.NotNull(left);
        // the second point is not later than the first
        Assert.True(left.Value <= handled.Value);
        // where the completed recovery began
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(recoveredFrom), handled);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(recoveredFrom), left);

        DateTimeOffset? Run(bool leave, out long requestId)
        {
            var feed = LowPriorityHoldingACompletedRecovery(out long from, out requestId);
            recoveredFrom = from;
            Stamp taken = feed.FeedClock.Stamp();
            long generated = zeroTimestamp ? 0 : from;
            long queueEpoch = obsoleteQueue ? 0 : RecoveryMachine.NewestQueue;
            feed.Machine.Closing();
            if (leave)
            {
                feed.Machine.SampleAtClose(2, Harness.Pre, generated, taken, queueEpoch, requestId);
                feed.Machine.PublishResumePoints();
            }
            else
            {
                feed.Machine.Processed(2, Harness.Pre, generated, generated, taken, queueEpoch, requestId);
                feed.Machine.PublishResumePoints();
            }

            // a replayed message is no delay
            Assert.Null(feed.Machine.LateFrom(2, Harness.Pre));
            return feed.TimestampForRecovery(Harness.Pre);
        }
    }

    /// <summary>
    /// A session that saw the completed recovery's snapshot complete holds nothing of it: a replayed message left at
    /// the close keeps its point, as a handled one does. Java does not do this.
    /// </summary>
    [Fact]
    public void ASessionThatSawTheCompletedRecoverysSnapshotCompleteKeepsItsPointForAReplayedMessageLeftAtTheClose()
    {
        DateTimeOffset? handled = Run(false);
        DateTimeOffset? left = Run(true);

        Assert.NotNull(handled);
        Assert.NotNull(left);
        // the second point is not later than the first
        Assert.True(left.Value <= handled.Value);
        Assert.Equal(handled, left);

        DateTimeOffset? Run(bool leave)
        {
            var feed = LowPriorityHoldingACompletedRecovery(out long recoveredFrom, out long requestId);
            DateTimeOffset? before = feed.TimestampForRecovery(Harness.Pre);
            Assert.NotNull(before);
            Assert.True(before.Value > DateTimeOffset.FromUnixTimeMilliseconds(recoveredFrom));
            Stamp taken = feed.FeedClock.Stamp();
            long generated = taken.Wall - 30_000;
            feed.Machine.Closing();
            if (leave)
            {
                feed.Machine.SampleAtClose(1, Harness.Pre, generated, taken, RecoveryMachine.NewestQueue, requestId);
            }
            else
            {
                feed.Machine.Processed(1, Harness.Pre, generated, taken, requestId);
            }

            feed.Machine.PublishResumePoints();
            Assert.Null(feed.Machine.LateFrom(1, Harness.Pre));
            return feed.TimestampForRecovery(Harness.Pre);
        }
    }

    /// <summary>
    /// A lost channel left at the close goes back to where the loss starts, which is earlier than the lane's
    /// checkpoint once a completion has moved the checkpoint past a delivery taken before it.
    /// </summary>
    [Fact]
    public void AChannelLostLeftAtTheCloseGoesBackToWhereTheLossStartsBeforeTheCheckpoint()
    {
        DateTimeOffset? handled = Run(false);
        DateTimeOffset? left = Run(true);

        Assert.NotNull(handled);
        Assert.NotNull(left);
        // the second point is not later than the first
        Assert.True(left.Value <= handled.Value);
        Assert.Equal(handled, left);

        DateTimeOffset? Run(bool leave)
        {
            long start = Harness.StartAt.ToUnixTimeMilliseconds();
            var feed = Harness.UpWith(MessageInterest.AllMessages);
            feed.RunWithAlives(TimeSpan.FromSeconds(30));
            feed.Clock.Advance(TimeSpan.FromMilliseconds(500));
            Stamp taken = feed.FeedClock.Stamp();
            feed.Clock.Advance(TimeSpan.FromMilliseconds(500));
            feed.Alive(Harness.Pre);
            feed.Unsubscribed(Harness.Pre);
            var recovery = feed.LastSnapshot(Harness.Pre);
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(start + 31_000), recovery.After);
            feed.Complete(recovery, 1);
            // a delivery taken before the completion, handled after it: the completion moved the checkpoint on
            feed.Machine.Processed(1, Harness.Pre, taken.Wall, taken, 0);
            long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
            Assert.Equal(start + 31_000, checkpoint);
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), feed.TimestampForRecovery(Harness.Pre));
            feed.Machine.Closing();
            if (leave)
            {
                var backTo = new Dictionary<long, long>();
                feed.Machine.LostAtClose(1, backTo);
                // where the queue held from, before the completion moved the checkpoint on
                Assert.Equal(start + 30_000, backTo[Harness.Pre]);
                Assert.True(backTo[Harness.Pre] < checkpoint);
                feed.Machine.UnhandledAtClose(backTo);
            }
            else
            {
                feed.Machine.ChannelLost(1);
                feed.Machine.PublishResumePoints();
            }

            return feed.TimestampForRecovery(Harness.Pre);
        }
    }

    /// <summary>
    /// A lost connection left at the close goes back to the earliest start of its sessions: the second session
    /// opened has the earlier start, before its own checkpoint.
    /// </summary>
    [Fact]
    public void AConnectionLostLeftAtTheCloseGoesBackToTheEarlierStartOfTheSecondSession()
    {
        DateTimeOffset? handled = Run(false);
        DateTimeOffset? left = Run(true);

        Assert.NotNull(handled);
        Assert.NotNull(left);
        // the second point is not later than the first
        Assert.True(left.Value <= handled.Value);
        Assert.Equal(handled, left);

        DateTimeOffset? Run(bool leave)
        {
            long start = Harness.StartAt.ToUnixTimeMilliseconds();
            var feed = new Harness();
            feed.Open(1, MessageInterest.AllMessages);
            feed.Start();
            feed.BothUp(1);
            feed.RunWithAlives(TimeSpan.FromSeconds(30));
            // the second session opens after the first, with its start at the first one's position
            feed.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
            feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
            feed.Complete(feed.LastSnapshot(Harness.Live), 1);
            for (int second = 31; second <= 60; second++)
            {
                feed.Clock.Advance(TimeSpan.FromSeconds(1));
                if (second % 10 == 0)
                {
                    feed.Alive(Harness.Pre);
                    feed.Alive(Harness.Live);
                    feed.SessionAlive(1, Harness.Pre);
                    feed.SessionAlive(1, Harness.Live);
                }

                if (second == 45)
                {
                    feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
                }

                feed.Machine.Tick();
            }

            // session 2's checkpoint is past where its queue held from; session 1's is later still
            Assert.Equal(start + 45_000, feed.Machine.Checkpoint(2, Harness.Pre));
            Assert.Equal(start + 60_000, feed.Machine.Checkpoint(1, Harness.Pre));
            Assert.Equal(
                DateTimeOffset.FromUnixTimeMilliseconds(start + 30_000), feed.TimestampForRecovery(Harness.Pre));
            feed.Machine.Closing();
            if (leave)
            {
                var backTo = new Dictionary<long, long>();
                feed.Machine.ConnectionLostAtClose(backTo);
                // the second session's start, earlier than its checkpoint
                Assert.Equal(start + 30_000, backTo[Harness.Pre]);
                Assert.True(backTo[Harness.Pre] < feed.Machine.Checkpoint(2, Harness.Pre));
                feed.Machine.UnhandledAtClose(backTo);
            }
            else
            {
                feed.Machine.ConnectionDown();
                feed.Machine.PublishResumePoints();
            }

            return feed.TimestampForRecovery(Harness.Pre);
        }
    }

    /// <summary>
    /// After a discard of an earlier recovery takes the point back, a discard of the later one told again leaves it
    /// where the earlier one took it.
    /// </summary>
    [Fact]
    public void ADiscardOfTheEarlierRecoveryTakesThePointBackAndALaterOneDiscardedAgainLeavesItThere()
    {
        Harness split = RecoveryMachineTest.SplitFeedRecoveringLivesOwnGap();
        var first = split.Snapshots(Harness.Live)[0];
        // the first recovery, a full snapshot
        Assert.Null(first.After);
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));

        split.Machine.Closing();
        split.Close(1);
        split.Close(2);
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));

        // a discard of the recovery itself moves it nowhere: it is there already
        split.Machine.RecoveryDiscarded(2, Harness.Live, recovery.RequestId);
        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));
        // one of the earlier, full one takes it back to a full snapshot: the earliest wins
        split.Machine.RecoveryDiscarded(2, Harness.Live, first.RequestId);
        Assert.Null(split.TimestampForRecovery(Harness.Live));

        // the later one discarded once more leaves the point where the earlier one took it
        split.Machine.RecoveryDiscarded(2, Harness.Live, recovery.RequestId);
        Assert.Null(split.TimestampForRecovery(Harness.Live));
    }

    /// <summary>
    /// A caller waiting for an event recovery's API answer when the feed closes, the session closes and its
    /// discard is posted: it is answered once with the request id, the status is failed as discarded, the call is
    /// cancelled once, and neither the close nor a late API answer adds anything.
    /// </summary>
    [Fact]
    public void AWaitingCallerOfADiscardAtTheCloseIsAnsweredOnceAndALateApiAnswerAddsNothing()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Pre);
        var call = (IOutbox.Call.Event)feed.Calls[^1];
        Assert.False(reply.Task.IsCompleted);

        feed.Machine.Closing();
        feed.Close(1);
        feed.Machine.RecoveryDiscarded(1, Harness.Pre, call.RequestId, true);

        // answered once, with the request's id
        Assert.Single(feed.Replied);
        var answer = Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply));
        Assert.Equal(call.RequestId, answer.RequestId);
        Assert.Equal(new[] { call.RequestId }, feed.Cancelled);
        // failed as discarded
        EventRecoveryStatus status = feed.RecoveryStatuses.Get(call.RequestId)!;
        Assert.Equal(EventRecoveryStatus.State.Failed, status.StateValue);
        Assert.Equal("its snapshot was discarded while the producer was disabled", status.Reason);
        Assert.NotNull(status.EndedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()), status.EndedAt.Value);
        Assert.Equal(1, feed.Counters.EventAbandoned());

        feed.Machine.Close();
        Assert.Single(feed.Replied);
        Assert.Equal(new[] { call.RequestId }, feed.Cancelled);
        EventRecoveryStatus? afterClose = feed.RecoveryStatuses.Get(call.RequestId);
        Assert.NotNull(afterClose);
        Assert.Equal(status, afterClose);

        // a late API answer changes nothing
        feed.Accept(call);
        Assert.Single(feed.Replied);
        Assert.Equal(new[] { call.RequestId }, feed.Cancelled);
        EventRecoveryStatus? afterAnswer = feed.RecoveryStatuses.Get(call.RequestId);
        Assert.NotNull(afterAnswer);
        Assert.Equal(status, afterAnswer);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
    }

    /// <summary>
    /// A sample on time left at the close, with a fresh clock offset and in the current queue, keeps no late start
    /// and moves no point.
    /// </summary>
    [Fact]
    public void ASampleOnTimeLeftAtTheCloseKeepsNoLateStartAndMovesNoPoint()
    {
        var feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Open(new SessionInfo(2, MessageInterest.SystemAliveOnlyMessages, false));
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        DateTimeOffset? before = feed.TimestampForRecovery(Harness.Pre);
        Assert.NotNull(before);

        feed.Machine.Closing();
        Stamp taken = feed.FeedClock.Stamp();
        feed.Machine.SampleAtClose(1, Harness.Pre, taken.Wall, taken, RecoveryMachine.NewestQueue, 0);

        Assert.Null(feed.Machine.LateFrom(1, Harness.Pre));
        Assert.Equal(before, feed.TimestampForRecovery(Harness.Pre));

        // an unknown session, an unknown producer and a session without a lane change nothing
        feed.Machine.SampleAtClose(99, Harness.Pre, taken.Wall, taken, RecoveryMachine.NewestQueue, 0);
        feed.Machine.SampleAtClose(1, 999, taken.Wall, taken, RecoveryMachine.NewestQueue, 0);
        feed.Machine.SampleAtClose(2, Harness.Pre, taken.Wall, taken, RecoveryMachine.NewestQueue, 0);
        Assert.Null(feed.Machine.LateFrom(1, Harness.Pre));
        Assert.Equal(before, feed.TimestampForRecovery(Harness.Pre));
    }

    /// <summary>
    /// A sample read at the close with a fresh clock offset is judged by the producer's age as a handled one is: a
    /// producer ahead of the SDK makes a delivery late that looks on time by the SDK's clock, and one behind makes a
    /// delivery on time that looks late. The late start and the resume point match the handled path.
    /// </summary>
    [Theory]
    [InlineData(-15_000L, 10_000L)]
    [InlineData(15_000L, 30_000L)]
    public void ASampleLeftAtTheCloseWithAFreshClockOffsetIsJudgedByTheCorrectedAge(long offset, long rawAge)
    {
        long limit = (long)Harness.Settings().MaxInactivity.TotalMilliseconds;
        long corrected = rawAge - offset;
        // the raw and corrected ages lie on opposite sides of the maximum inactivity
        Assert.NotEqual(rawAge > limit, corrected > limit);
        bool late = corrected > limit;

        DateTimeOffset? handledPoint = Run(false, out long? handledLate);
        DateTimeOffset? leftPoint = Run(true, out long? leftLate);

        Assert.Equal(late, handledLate != null);
        Assert.Equal(handledLate, leftLate);
        Assert.NotNull(handledPoint);
        Assert.NotNull(leftPoint);
        Assert.Equal(handledPoint, leftPoint);

        DateTimeOffset? Run(bool leave, out long? lateFrom)
        {
            var feed = Harness.UpWith(MessageInterest.AllMessages);
            feed.Machine.PublishResumePoints();
            feed.Clock.Advance(TimeSpan.FromSeconds(30));
            long now = feed.Now();
            // the producer's clock behind the SDK's by the offset, or ahead of it, as its alive says
            feed.Machine.Alive(Harness.Pre, now - offset, Stamp.Of(now), true);
            Stamp taken = feed.FeedClock.Stamp();
            long generated = taken.Wall - rawAge;
            feed.Machine.Closing();
            if (leave)
            {
                feed.Machine.SampleAtClose(1, Harness.Pre, generated, taken, RecoveryMachine.NewestQueue, 0);
            }
            else
            {
                feed.Machine.Processed(1, Harness.Pre, generated, taken, 0);
            }

            lateFrom = feed.Machine.LateFrom(1, Harness.Pre);
            return feed.TimestampForRecovery(Harness.Pre);
        }
    }

    [Fact]
    public void ClosingKeepsNoLateStartForAQuietLaneOfADisabledProducer()
    {
        Assert.Null(QuietLaneAtClose(disabled: true).Machine.LateFrom(1, Harness.Pre));
        // the lane was quiet: without the disable the close keeps its late start
        Assert.NotNull(QuietLaneAtClose(disabled: false).Machine.LateFrom(1, Harness.Pre));

        static Harness QuietLaneAtClose(bool disabled)
        {
            var feed = Harness.UpWith(MessageInterest.AllMessages);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
            feed.Advance(TimeSpan.FromSeconds(25));
            feed.Alive(Harness.Pre);
            if (disabled)
            {
                feed.Producers.SetProducerState(Harness.Pre, false);
            }

            feed.Machine.Closing();
            return feed;
        }
    }
}
