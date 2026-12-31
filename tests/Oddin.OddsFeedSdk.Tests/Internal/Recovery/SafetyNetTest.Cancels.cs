using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public partial class SafetyNetTest
{
    [Fact]
    public void ARecoveryThatEndsAfterItsAcceptanceBeforeTheOthersCancelsTheReset()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(pre);

        // the producer says it is unsubscribed since it took the request: the recovery is given up
        feed.Unsubscribed(Harness.Pre);
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.True(feed.Events.Count == 0, "cancelled when it ended, with no failure to report");
        feed.Accept(live);
        Assert.True(feed.Resets.Count == 0, "the reset is not made on the last acceptance");
        Assert.True(feed.Events.Count == 0, "it was cancelled before, not now");
        Assert.Equal(0, feed.Counters.ResetRequestsFailed());
    }

    [Fact]
    public void ARecoveryGivenUpByAnUnsubscribedAliveReportsTheDisabledProducerOfTheResetAndStartsTheNetsBackoff()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        // live is disabled before any tick has seen it, and prematch's accepted recovery is given up
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Unsubscribed(Harness.Pre);

        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 2" }, feed.Events);
        Assert.Equal(new List<string> { "producer disabled" }, feed.FailureReasons);
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
    }

    [Fact]
    public void ALostConnectionThatEndsTheRecoveriesOfAResetWithADisabledProducerReportsNothingAndStartsNoBackoff()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.ConnectionDown();

        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.True(feed.Events.Count == 0, "a loss is no failure of the net's request");
        Assert.Equal(0, feed.Counters.ResetRequestsFailed());
        Assert.Equal(0, feed.Machine.ResetBackoffLeft(1));
        Assert.Empty(feed.Resets);
    }

    [Fact]
    public void ARecoveryOfTheNetThatTimesOutBeforeTheResetCancelsItAndTheNetBacksOff()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        // nothing of either is heard: the snapshot complete is waited for no longer than five minutes
        feed.RunWithAlives(TimeSpan.FromMinutes(6));
        Assert.Equal(2, feed.Counters.TimedOut());
        Assert.Empty(feed.Resets);
        Assert.True(
            feed.Events.SequenceEqual(new List<string> { "session 1 not reset for producer 1" }),
            "one reset, one report");
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
    }

    [Fact]
    public void ALostConnectionCancelsTheResetAndStartsNoBackoffOfTheNets()
    {
        Harness feed = WithSlowBackoff();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Machine.ConnectionDown();
        Assert.True(feed.Events.Count == 0, "a loss is no failure of the net's request");
        feed.Machine.ConnectionUp();
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > after) == 61,
            "seconds to the net's next request: the window again, no ten minutes' backoff");
    }

    [Fact]
    public void ALostChannelOfASessionThatWaitedForTheRecoveriesCancelsTheResetAndStartsNoBackoffOfTheNets()
    {
        Harness feed = WithSlowBackoff();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));

        // session 2 has not seen their snapshot completes: they went with its queue, and the reset is given up
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        Assert.True(feed.Events.Count == 0, "a loss is no failure of the net's request");
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1, 2);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1, 2);
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > after) == 61,
            "seconds to the net's next request: the window again, no ten minutes' backoff");
    }

    /// <summary>
    /// A low priority session, which no recovery waits for, lags, and loses its channel while the net's reset waits
    /// for its recoveries: the reset is not made, and what the net's recoveries sent into the queue that went is
    /// asked for again from where they began, once the high priority marker completed them.
    /// </summary>
    [Fact]
    public void ALowPrioritySessionThatLosesItsChannelWhileItsResetWaitsAsksAgainFromWhereTheNetsRecoveriesBegan()
    {
        var split = new Harness();
        split.Open(1, MessageInterest.HighPriorityMessages);
        split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        split.Start();
        split.BothUp(1);
        // session 2 takes alives sent after the first recoveries completed: it holds nothing of them
        split.RunWithAlives(TimeSpan.FromSeconds(40));
        int before = split.Calls.Count;
        Stale(split, 2, Old, TimeSpan.FromMinutes(5), () => split.Calls.Count > before);
        var pre = split.LastSnapshot(Harness.Pre);
        var live = split.LastSnapshot(Harness.Live);
        split.Accept(pre);

        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        split.Accept(live);
        Assert.True(split.Resets.Count == 0, "the loss cancelled the reset");
        Assert.Equal(pre.RequestId, split.Machine.InFlightRecovery(Harness.Pre));

        split.Machine.SnapshotComplete(1, Harness.Pre, pre.RequestId);
        split.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        Assert.NotEqual(pre.RequestId, split.LastSnapshot(Harness.Pre).RequestId);
        Assert.Equal(pre.After, split.LastSnapshot(Harness.Pre).After);
        Assert.NotEqual(live.RequestId, split.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(live.After, split.LastSnapshot(Harness.Live).After);
        Assert.Empty(split.Resets);
    }

    [Fact]
    public void EveryProducerIsMarkedDownBeforeTheOutboxIsToldToResetTheChannel()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        var downWhenTold = new List<bool>();
        feed.OnReset = () =>
        {
            downWhenTold.Add(feed.Producers.IsProducerDown(Harness.Pre));
            downWhenTold.Add(feed.Producers.IsProducerDown(Harness.Live));
            downWhenTold.Add(feed.LastStatus(Harness.Pre)!.Cause == StatusCause.SafetyNetReset);
            downWhenTold.Add(feed.LastStatus(Harness.Live)!.Cause == StatusCause.SafetyNetReset);
        };
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        Assert.All(downWhenTold, value => Assert.True(value));
        Assert.Equal(4, downWhenTold.Count);
    }

    [Fact]
    public void ALowPrioritySessionsFollowUpsGoOutInTheStepTheResetIsDoneWhileTheHighPrioritySessionHasNotCompletedThem()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        // session 2 takes alives sent after the first recoveries completed: it has taken what they sent
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        int before = feed.Calls.Count;
        Stale(feed, 2, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(pre);
        feed.Accept(live);
        Assert.Equal(new List<int> { 2 }, feed.Resets);

        // session 1 has completed neither, and session 2 never waits for them: both stay in flight until given up
        Assert.Equal(pre.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(live.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        feed.ResetDone();
        Assert.True(feed.Calls.Count == before + 4, "both asked for again in this step");
        Assert.Equal(feed.LastSnapshot(Harness.Pre).RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.NotEqual(pre.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(feed.LastSnapshot(Harness.Live).RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.NotEqual(live.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.Equal(pre.After, feed.LastSnapshot(Harness.Pre).After);
        Assert.Equal(0, feed.Counters.Failed());
        Assert.True(feed.Counters.Abandoned() >= 2);
    }

    [Fact]
    public void AResetTheTransportCouldNotTakeLeavesTheRecoveriesTheSessionDidNotWaitForInFlight()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 2, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(pre);
        feed.Accept(live);
        Assert.Equal(new List<int> { 2 }, feed.Resets);

        // the queue kept what the recoveries sent, and session 1, whose snapshot completes were not ignored,
        // still waits for them: they stay
        feed.ResetRefused();
        Assert.Equal(pre.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(live.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.Equal(before + 2, feed.Calls.Count);
        feed.Machine.SnapshotComplete(1, Harness.Pre, pre.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        Assert.Equal(0, feed.Counters.Failed());
        Assert.True(
            feed.Calls.Count == before + 2,
            "they cover what the reset that was not made marked: nothing more is asked for");
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Live));
    }

    [Fact]
    public void ALowPrioritySessionsResetAsksFromWhereARecoveryBeganWhenItsNewQueueIsHeardFromBeforeTheResetIsDone()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        feed.Unsubscribed(Harness.Live);
        var recovered = feed.LastSnapshot(Harness.Live);
        feed.Complete(recovered, 1);
        int before = feed.Calls.Count;
        Stale(feed, 2, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 2 }, feed.Resets);

        // the transport consumes from the new queue before it reports the reset done: its first alive, sent long
        // after the recovery completed, is handled first, though the old queue went with what the recovery sent
        long now = feed.Now();
        feed.Machine.SessionAlive(2, Harness.Live, now, Stamp.Of(now), true);
        feed.ResetDone();

        Assert.Equal(recovered.After, feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void AConnectionLostWhileAResetWaitsForItsRecoveriesAsksFromWhatTheSessionsTookNotFromWhereTheNetAsked()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        int before = feed.Calls.Count;
        StaleWhileLiveFlows(feed, 2, () => feed.Calls.Count > before);
        var live = feed.LastSnapshot(Harness.Live);
        Assert.Equal(live.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.Empty(feed.Resets);

        // both sessions take live messages sent after the net asked, queued ahead of the rest of what it sends:
        // session 2 has taken every message the recovery would repeat
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        feed.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        long taken = Math.Min(feed.Machine.Checkpoint(1, Harness.Live), feed.Machine.Checkpoint(2, Harness.Live));
        Assert.True(DateTimeOffset.FromUnixTimeMilliseconds(taken) > live.After);

        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();

        Assert.NotEqual(live.RequestId, feed.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(taken), feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ADiscardOfARecoveryToldAfterTheResetWentBackToWhereItBeganAsksForNothingMore()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        feed.Unsubscribed(Harness.Live);
        var recovered = feed.LastSnapshot(Harness.Live);
        feed.Complete(recovered, 1);
        int before = feed.Calls.Count;
        Stale(feed, 2, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        long now = feed.Now();
        feed.Machine.SessionAlive(2, Harness.Live, now, Stamp.Of(now), true);
        feed.ResetDone();
        var repeat = feed.LastSnapshot(Harness.Live);
        Assert.Equal(recovered.After, repeat.After);

        // what session 2's dispatcher discarded of the recovery from the queue the reset dropped, told only now
        feed.Machine.RecoveryDiscarded(2, Harness.Live, recovered.RequestId);
        feed.Complete(repeat, 1);

        Assert.Equal(repeat.RequestId, feed.LastSnapshot(Harness.Live).RequestId);
    }

    [Fact]
    public void ALowPrioritySessionThatMayStillHoldARecoveryTheWindowClampedLagsInsteadOfBeingReset()
    {
        var feed = new Harness(Harness.Settings(), false, 60);
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        // session 2 takes alives sent after the first recoveries completed: it has taken what they sent
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        // both producers silent for longer than the window: their recoveries are clamped to it
        feed.Advance(TimeSpan.FromMinutes(70));
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        // session 2 takes messages sent since, with what the recoveries sent still ahead of them in its queue
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        int before = feed.Calls.Count;

        Stale(feed, 2, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before || feed.Machine.Lagging(2));

        Assert.True(
            feed.Calls.Count == before,
            "a reset would drop what the recoveries sent from before the window's start");
        Assert.Empty(feed.Resets);
        Assert.True(feed.Machine.Lagging(2));
    }

    [Fact]
    public void ALowPrioritySessionsResetAfterTheHighPriorityMarkerCompletedARecoveryAsksFromWhereThatRecoveryBegan()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        // session 2 takes alives sent after the first recoveries completed: it has taken what they sent
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        feed.Unsubscribed(Harness.Live);
        var recovered = feed.LastSnapshot(Harness.Live);
        feed.Complete(recovered, 1);
        Assert.True(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Machine.Checkpoint(2, Harness.Live)) > recovered.After,
            "a live message took session 2's checkpoint past where the recovery began");

        // session 2 lags, with the recovery's payload still in its queue, and is reset
        int before = feed.Calls.Count;
        StaleWhileLiveFlows(feed, 2, () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Machine.Checkpoint(2, Harness.Live)), live.After);
        feed.Accept(pre);
        feed.Accept(live);
        Assert.Equal(new List<int> { 2 }, feed.Resets);
        feed.ResetDone();

        Assert.NotEqual(live.RequestId, feed.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(recovered.After, feed.LastSnapshot(Harness.Live).After);
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void AProducerDisabledOnTheVerySampleThatCrossesTheWindowStartsNoResetOfTheOthers()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(60), () => false);
        // the client's callback disables the producer as the sample that crosses the window is handled
        feed.Producers.SetProducerState(Harness.Pre, false);
        Stale(feed, 1, Old, TimeSpan.FromSeconds(1), () => false);
        Assert.True(feed.Calls.Count == before, "nothing asked for live on a sample of a disabled producer");
        Assert.True(feed.Events.Count == 0, "no lagging either");
        Assert.False(feed.Machine.Lagging(1));
    }

    [Fact]
    public void ALoneLowPrioritySessionNoOneTakesSnapshotCompletesForIsResetAndAsksAgainAfterIt()
    {
        var feed = new Harness();
        feed.Open(new SessionInfo(1, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp();
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        Assert.True(feed.Calls.Count == before + 2, "both asked for");
        // each ends with its acceptance, with nothing to wait for
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        Assert.True(feed.Events.Count == 0, "no failed request");
        Assert.Equal(0, feed.Counters.ResetRequestsFailed());
        feed.ResetDone();
        Assert.Equal(new List<string> { "session 1 reset for producer 1" }, feed.Events);
        Assert.True(feed.Calls.Count == before + 4, "both asked for again");
    }

    [Fact]
    public void ASilentProducerOrAnUnsubscribedAliveCancelsTheResetWithTheNetsBackoff()
    {
        // the producer goes silent while the reset waits
        Harness feed = WithSlowBackoff();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        _liveAlives = false;
        // the inactivity tick gives live's recovery up, and the reset with it
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromSeconds(60), () => feed.Machine.InFlightRecovery(Harness.Live) == 0)
            > 0);
        long cancelledAt = feed.Now();
        // prematch's request, still pending, is refused: the reset is gone already, so there is nothing to report
        feed.Refuse(pre);
        Assert.True(feed.Events.Count == 0, "no failed request of the net's");
        Assert.Equal(0, feed.Counters.ResetRequestsFailed());
        Assert.Empty(feed.Resets);
        _liveAlives = true;
        feed.Alive(Harness.Live);
        Assert.NotEqual(live.RequestId, feed.LastSnapshot(Harness.Live).RequestId);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        int after = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(15), () => feed.Calls.Count > after);
        Assert.InRange(
            feed.Now() - cancelledAt,
            (long)TimeSpan.FromMinutes(10).TotalMilliseconds,
            (long)TimeSpan.FromMinutes(11).TotalMilliseconds);
    }

    [Fact]
    public void AnUnsubscribedAliveAfterTheAcceptanceCancelsTheResetWithTheNetsBackoff()
    {
        Harness feed = WithSlowBackoff();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Unsubscribed(Harness.Pre);
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        // the next alive asks for prematch again, for its own gap; it completes
        Stale(feed, 1, Old, TimeSpan.FromSeconds(30), () => feed.Machine.InFlightRecovery(Harness.Pre) != 0);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(15), () => feed.Calls.Count > after) > 500,
            "seconds to the net's next request after the give-up: past the ten minutes' backoff");
    }

    [Fact]
    public void AProducerWhoseCheckpointLiesOutsideTheCutoffMakesTheSessionLagWhileTheTriggeringOnesIsInside()
    {
        // a four minute window, a margin of two: a checkpoint is outside once it is more than two minutes back
        var feed = new Harness(Harness.Settings(), false, 4);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Quiet(feed, 100);
        // prematch's messages are old, but its checkpoint moves with them; live's stays 161 s back
        TakeStaleWithCheckpoints(feed, 61);
        Assert.True(feed.Calls.Count == before, "nothing is asked for");
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 lagging" }, feed.Events);
        Assert.True(feed.Machine.Lagging(1));
    }

    [Fact]
    public void ARecoveryThatReplacesOneThatEndedOnItsAcceptanceCancelsTheResetAtTheLastAcceptance()
    {
        var feed = new Harness();
        feed.Open(new SessionInfo(1, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp();
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(pre);
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        // prematch stops sending: a gap opens, and a recovery of its own, not the one the net asked for, starts
        feed.Unsubscribed(Harness.Pre);
        Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.NotEqual(pre.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        feed.Accept(live);
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 1" }, feed.Events);
        Assert.Equal(new List<string> { "recovery changed" }, feed.FailureReasons);
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
    }

    [Fact]
    public void AnAcceptedRecoveryThatTimesOutWhileTheOtherIsPendingCancelsTheResetOnceWithTheNetsBackoff()
    {
        Harness feed = WithSlowBackoff();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(pre);
        // live's snapshot messages keep arriving, so only prematch's recovery goes quiet and times out
        for (int second = 1; second <= 6 * 60; second++)
        {
            feed.RunWithAlives(TimeSpan.FromSeconds(1));
            if (second % 30 == 0)
            {
                feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), live.RequestId);
            }
        }

        Assert.Equal(1, feed.Counters.TimedOut());
        Assert.Equal(new List<string> { "session 1 not reset for producer 1" }, feed.Events);
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
        feed.Accept(live);
        Assert.Empty(feed.Resets);
        Assert.Single(feed.Events);

        feed.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(15), () => feed.Calls.Count > after) > 500,
            "seconds to the net's next request: past the ten minutes' backoff");
    }

    [Fact]
    public void AProducerThatWentSilentAfterItsAcceptanceCancelsTheResetAtTheLastAcceptance()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(pre);
        // prematch has sent nothing for longer than the maximum inactivity, and no tick has run since; live is alive
        feed.Clock.Advance(TimeSpan.FromSeconds(25));
        feed.Alive(Harness.Live);
        feed.Accept(live);
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 1" }, feed.Events);
        Assert.Equal(new List<string> { "producer cannot be asked" }, feed.FailureReasons);
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
    }

    [Fact]
    public void AReplacementRecoveryRefusedBeforeTheLastAcceptanceCancelsTheResetAsChanged()
    {
        var feed = new Harness();
        feed.Open(new SessionInfo(1, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp();
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        // a recovery of prematch's own starts, and is refused: the producer is in its retry backoff
        feed.Unsubscribed(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        feed.Accept(live);
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 1" }, feed.Events);
        Assert.Equal(new List<string> { "recovery changed" }, feed.FailureReasons);
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
    }

    [Fact]
    public void ACheckpointAfterTheProducersClockMakesTheNetWaitUntilTheClockHasCaughtUp()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        TakeStaleWithCheckpoints(feed, 5);
        // the producers' clock steps back ten minutes: the checkpoints are after its now
        _preSkew = (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        _liveSkew = _preSkew;
        AliveBoth(feed);
        long seconds = Stale(feed, 1, Old, TimeSpan.FromMinutes(20), () => feed.Calls.Count > before);
        Assert.True(feed.Events.Count == 0, "it waited, with no lagging");
        Assert.InRange(seconds, 500L, 620L);
        Assert.True(feed.Calls.Count == before + 2, "a recovery for each producer");
    }

    [Fact]
    public void ACheckpointAfterTheProducersClockAtTheLastAcceptanceCancelsTheReset()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        // the producers' clock steps back ten minutes before the API's answers come
        _preSkew = (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        _liveSkew = _preSkew;
        AliveBoth(feed);
        feed.Accept(pre);
        feed.Accept(live);
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 1" }, feed.Events);
        Assert.Equal(new List<string> { "checkpoint ahead of the producer" }, feed.FailureReasons);
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
    }

    [Fact]
    public void ARecoveryThatPassesTheMaximumRecoveryTimeWhileItsSessionIsBeingResetIsGivenUpAndAskedAgainAtOnce()
    {
        var feed = new Harness(Harness.Settings(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);

        // the transport takes longer than the maximum recovery time, and the recoveries run out of it
        feed.RunWithAlives(TimeSpan.FromSeconds(125));
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(0, feed.Counters.TimedOut());
        Assert.Equal(0, feed.Counters.Failed());
        feed.ResetDone();
        Assert.True(feed.Calls.Count == before + 4, "both asked for again in the step the reset is done");
    }

    [Fact]
    public void AProducerEnabledWhileASessionThatReceivesItIsBeingResetIsDownForTheReset()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        // disabled just before the net acts, so no alive of it has been missed for long when it is enabled again
        Stale(feed, 1, Old, TimeSpan.FromSeconds(55), () => false);
        feed.Producers.SetProducerState(Harness.Live, false);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));

        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.SafetyNetReset, feed.LastStatus(Harness.Live)!.Cause);
        feed.ResetDone();
        feed.Alive(Harness.Live);
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "until the recovery after the reset");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void AProducerEnabledDuringAResetStaysDownWhenAnotherSessionCompletesItsOldRecovery()
    {
        var feed = new Harness();
        // the low-priority session waits for no snapshot complete: the high-priority one completes them
        feed.Open(new SessionInfo(1, MessageInterest.LowPriorityMessages, false));
        feed.Open(2, MessageInterest.HighPriorityMessages);
        feed.Start();
        feed.BothUp(2);
        // live has a recovery of its own in flight when it is disabled
        feed.Unsubscribed(Harness.Live);
        var old = feed.LastSnapshot(Harness.Live);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(55), () => false);
        feed.Producers.SetProducerState(Harness.Live, false);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(new List<int> { 1 }, feed.Resets);

        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Complete(old, 2);
        Assert.True(
            feed.Producers.IsProducerDown(Harness.Live),
            "its old recovery is complete, but session 1's queue is being replaced");
        feed.ResetDone();
        feed.Alive(Harness.Live);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1, 2);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ASessionStopsLaggingWhenTheOnlyLaneStillOverTheLimitBelongsToADisabledProducer()
    {
        Harness feed = LaggingWithBothLanesStale();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        // a sample of the disabled producer taken after the tick that saw it disabled still reaches the net, and
        // puts its lane over the limit again; the next tick has not seen it yet
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.Processed(1, Harness.Live, feed.Now() - (long)Old.TotalMilliseconds, Stamp.Of(feed.Now()), 0);
        feed.LiveMessage(1, Harness.Pre, Fresh);
        Assert.False(feed.Machine.Lagging(1));
        Assert.Equal(new List<string> { "session 1 lagging", "session 1 caught up" }, feed.Events);
    }

    [Fact]
    public void DisablingAProducerForgetsItsLanesStaleWindowSoItIsNotOverTheLimitWhenEnabledAgain()
    {
        Harness feed = LaggingWithBothLanesStale();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.LiveMessage(1, Harness.Pre, Fresh);
        Assert.False(feed.Machine.Lagging(1));
    }

    [Fact]
    public void ALiveProducerAsTheTriggerAsksBothProducersAndResets()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        StaleOf(feed, 1, Harness.Live, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        Assert.True(feed.Calls.Count == before + 2, "a recovery for each producer");
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        feed.ResetDone();
        Assert.True(feed.Calls.Count == before + 4, "both asked for again");
    }

    [Fact]
    public void ALiveProducerDisabledOnTheVerySampleThatCrossesTheWindowStartsNoResetOfTheOthers()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        StaleOf(feed, 1, Harness.Live, Old, TimeSpan.FromSeconds(60), () => false);
        feed.Producers.SetProducerState(Harness.Live, false);
        StaleOf(feed, 1, Harness.Live, Old, TimeSpan.FromSeconds(1), () => false);
        Assert.True(feed.Calls.Count == before);
        Assert.True(feed.Events.Count == 0);
        Assert.False(feed.Machine.Lagging(1));
    }

    [Fact]
    public void AProducerDownForTheProcessingDelayThatIsEnabledDuringAResetDoesNotComeUpBeforeTheRecoveryAfterIt()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        // live's messages come late for a few seconds: it is down for the delay
        for (int second = 1; second <= 5; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            long now = feed.Now();
            feed.Machine.Processed(1, Harness.Live, now - (long)Old.TotalMilliseconds, Stamp.Of(now), 0);
            feed.Machine.Processed(1, Harness.Pre, now - (long)Old.TotalMilliseconds, Stamp.Of(now), 0);
            feed.Machine.Tick();
        }

        Assert.Equal(StatusCause.ProcessingDelay, feed.LastStatus(Harness.Live)!.Cause);
        Stale(feed, 1, Old, TimeSpan.FromSeconds(50), () => false);
        feed.Producers.SetProducerState(Harness.Live, false);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(new List<int> { 1 }, feed.Resets);

        // enabled while session 1's queue is being replaced, and its messages come on time again
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.LiveMessage(1, Harness.Live, Fresh);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(
            feed.Producers.IsProducerDown(Harness.Live),
            "on time again, but the recovery after the reset has not completed");
        feed.ResetDone();
        feed.Alive(Harness.Live);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void AReplacementRecoveryThatAlsoEndedOnItsAcceptanceDoesNotPassTheMarkerOfTheFirst()
    {
        var feed = new Harness();
        feed.Open(new SessionInfo(1, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp();
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        // an ordinary recovery of prematch starts, and ends with its acceptance as well, before live answers
        feed.Unsubscribed(Harness.Pre);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        feed.Accept(live);
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 1" }, feed.Events);
    }

    [Fact]
    public void DisablingTheLastStaleLaneOfALaggingSessionEndsTheLagging()
    {
        // a one minute window: the session lags, with its single lane over the limit
        var feed = new Harness(Harness.Settings(), false, 1);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => false);
        Assert.True(feed.Machine.Lagging(1));

        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.False(feed.Machine.Lagging(1), "nothing is left to lag on");
        Assert.Equal(new List<string> { "session 1 lagging", "session 1 caught up" }, feed.Events);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Events.Count == 2, "told once");
    }

    [Fact]
    public void ALiveProducerWhoseClockStepsBackWhilePrematchTriggersHoldsTheNetBack()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        TakeStaleWithCheckpoints(feed, 5);
        // only live's clock steps back ten minutes; prematch's checkpoint is behind its own clock
        _liveSkew = (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        AliveBoth(feed);
        TakeStaleWithCheckpoints(feed, 5);
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before) == -1,
            "seconds to a request while live's checkpoint is after its clock");
        Assert.True(feed.Events.Count == 0, "it waits, with no lagging");
        Assert.False(feed.Machine.Lagging(1));
    }

    [Fact]
    public void ALiveProducerWhoseClockStepsBackBeforeTheLastAcceptanceCancelsTheResetWhilePrematchIsInside()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        _liveSkew = (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        AliveBoth(feed);
        feed.Accept(pre);
        feed.Accept(live);
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 2" }, feed.Events);
        Assert.Equal(new List<string> { "checkpoint ahead of the producer" }, feed.FailureReasons);
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
    }

    [Fact]
    public void AnUnsubscribedAliveWhilePreflightRequestsAreOutstandingLeavesThemInFlightAndTheLastAcceptanceCancelsTheReset()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(pre);
        // live stops sending before the API has answered for it: a gap opens, and the request stays in flight
        feed.Unsubscribed(Harness.Live);
        Assert.Equal(live.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.True(feed.Events.Count == 0, "nothing cancelled it");
        feed.Accept(live);
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 2" }, feed.Events);
        Assert.Equal(new List<string> { "producer has a gap open" }, feed.FailureReasons);
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
    }

    [Fact]
    public void AnUnsubscribedAliveBeforeASiblingsSnapshotCompleteSuppliesTheLastAcceptanceCancelsTheReset()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 2, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(pre);
        feed.Unsubscribed(Harness.Live);
        // the high-priority session's snapshot complete says the API took it, before the REST answer
        feed.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 2 not reset for producer 2" }, feed.Events);
        Assert.Equal(new List<string> { "producer has a gap open" }, feed.FailureReasons);
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
    }

    [Fact]
    public void ALaggingSessionWhoseLaneWasNotOverTheLimitStopsLaggingWhenItsProducerIsDisabled()
    {
        var feed = new Harness(Harness.Settings(), false, 1);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => false);
        Assert.True(feed.Machine.Lagging(1));
        // a recovery of the producer's own is in flight, and the session's next sample clears its lane
        feed.Unsubscribed(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, Old);
        Assert.True(feed.Machine.Lagging(1), "nothing yet says it caught up");

        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.False(feed.Machine.Lagging(1));
        Assert.Equal(new List<string> { "session 1 lagging", "session 1 caught up" }, feed.Events);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Events.Count == 2, "told once");
    }

    // ---- offset freshness, producers disabled, one predicate for lagging

    [Fact]
    public void AClockOffsetThatWentStaleBeforeTheLastAcceptanceCancelsTheReset()
    {
        // a minute's maximum inactivity: an alive is recent for a minute, its offset fresh for two intervals
        var feed = new Harness(Harness.Settings(TimeSpan.FromSeconds(60)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Clock.Advance(TimeSpan.FromSeconds(30));
        feed.Accept(pre);
        feed.Accept(live);
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 1" }, feed.Events);
        Assert.Equal(new List<string> { "producer offset stale" }, feed.FailureReasons);
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
    }

    [Fact]
    public void TheNetWaitsWhileAnotherProducersClockOffsetIsStaleAndActsOnceItIsFreshAgain()
    {
        var feed = new Harness(Harness.Settings(TimeSpan.FromSeconds(60)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(30), () => false);
        _liveAlives = false;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromSeconds(40), () => feed.Calls.Count > before) == -1,
            "a request while live's offset is stale, its alive still recent");
        Assert.True(feed.Events.Count == 0, "it waits, with no lagging");
        _liveAlives = true;
        Assert.InRange(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(1), () => feed.Calls.Count > before),
            1L,
            10L);
    }

    [Fact]
    public void AProducerEnabledAfterAResetItWasDisabledThroughIsDownWhileItsGapIsOpen()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(55), () => false);
        feed.Producers.SetProducerState(Harness.Live, false);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        feed.ResetDone();

        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(
            feed.Producers.IsProducerDown(Harness.Live),
            "its recovery of the reset's gap runs, and it is not up for it");
        Assert.Equal(StatusCause.SafetyNetReset, feed.LastStatus(Harness.Live)!.Cause);
        Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Live));
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void AProducerEnabledAfterAnOrdinaryGapItWasDisabledThroughIsDownForTheEnableUntilOneRecoveryCompletes()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Producers.SetProducerState(Harness.Live, false);
        // session 1's channel is lost and comes back while live is disabled: a gap that put it down for no one
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        int before = feed.Snapshots(Harness.Live).Count;
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        Assert.True(
            feed.Snapshots(Harness.Live).Count == before + 1,
            "one recovery for the loss and the disabled time");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void AProducerAcceptedForTheResetAndDisabledSinceCancelsItAtTheNextTick()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new List<string> { "session 1 not reset for producer 1" }, feed.Events);
        Assert.Equal(new List<string> { "producer disabled" }, feed.FailureReasons);
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Empty(feed.Resets);
    }

    [Fact]
    public void AProducerAcceptedForTheResetAndDisabledSinceCancelsItWhenTheLastAnswerArrivesBeforeAnyTick()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Accept(live);
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "producer disabled" }, feed.FailureReasons);
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
    }

    [Fact]
    public void DisablingAnUnrelatedProducerDoesNotEndTheLaggingWhileAnotherLaneIsStillBehind()
    {
        Harness feed = LaggingWithBothLanesStale();
        // prematch's recovery runs, and the session's next sample of it clears its window; its last age stays old
        feed.Unsubscribed(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, Old);
        Assert.True(feed.Machine.Lagging(1));
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Machine.Lagging(1), "prematch is behind still");
        Assert.Equal(new List<string> { "session 1 lagging" }, feed.Events);
    }

    [Fact]
    public void AnOnTimeSampleOfOneLaneDoesNotEndTheLaggingWhileAnotherLanesLastAgeIsOverTheLimit()
    {
        Harness feed = LaggingWithBothLanesStale();
        feed.Unsubscribed(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, Old);
        feed.LiveMessage(1, Harness.Live, Fresh);
        Assert.True(feed.Machine.Lagging(1));
        // prematch's messages are on time too, once its recovery is done
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, Fresh);
        Assert.False(feed.Machine.Lagging(1));
        Assert.Equal(new List<string> { "session 1 lagging", "session 1 caught up" }, feed.Events);
    }

    [Fact]
    public void TheNetDoesNotActWhenTheTriggeringProducerIsDisabledBetweenTheCheckAndTheCollection()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(60), () => false);
        // the client's thread disables prematch after the trigger has looked: its next reading says disabled
        bool[] looked = { false };
        feed.Machine.EnabledView = id =>
        {
            if (id == Harness.Pre && looked[0])
            {
                return false;
            }

            looked[0] |= id == Harness.Pre;
            return feed.Producers.IsProducerEnabled(id);
        };
        Stale(feed, 1, Old, TimeSpan.FromSeconds(1), () => false);
        Assert.True(feed.Calls.Count == before, "live is not asked for on a sample of a producer that is gone");
        Assert.True(feed.Events.Count == 0);
    }

    [Fact]
    public void ASampleTakenBeforeTheNewestJudgedOneDoesNotStartTheStaleWindowAtItsEarlierTime()
    {
        Harness feed = UpWithNoDelayGap();
        int before = feed.Calls.Count;
        feed.Machine.Processed(1, Harness.Pre, feed.Now() - (long)Old.TotalMilliseconds, feed.FeedClock.Stamp(), 0);
        Quiet(feed, 10);
        Stamp early = feed.FeedClock.Stamp();
        Quiet(feed, 20);
        feed.LiveMessage(1, Harness.Pre, Fresh);
        // the older message's sample reaches the machine after the newer, on-time one
        feed.Machine.Processed(1, Harness.Pre, early.Wall - (long)Old.TotalMilliseconds, early, 0);
        Quiet(feed, 40);
        feed.LiveMessage(1, Harness.Pre, Old);
        Assert.True(feed.Calls.Count == before, "forty seconds after the on-time sample, not a window");
    }

    [Fact]
    public void ALaneWhoseGapTheNetCancelledNeedsAFullNewStaleWindowWhenItsProducerIsEnabledAgainBeforeTheFirstTick()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.OnRequest = call =>
        {
            if (call.ProducerId == Harness.Pre)
            {
                feed.Producers.SetProducerState(Harness.Live, false);
            }
        };
        int before = feed.Calls.Count;
        for (int second = 1; second <= 60; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            long sampleAt = feed.Now();
            if (second <= 30)
            {
                feed.Machine.Processed(1, Harness.Live, sampleAt - (long)Old.TotalMilliseconds, Stamp.Of(sampleAt), 0);
            }

            feed.Machine.Processed(1, Harness.Pre, sampleAt - (long)Old.TotalMilliseconds, Stamp.Of(sampleAt), 0);
            feed.Machine.Tick();
        }

        // the sample of the 61st second cancels the reset, and live is enabled again before any tick has seen it off
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long now = feed.Now();
        feed.Machine.Processed(1, Harness.Pre, now - (long)Old.TotalMilliseconds, Stamp.Of(now), 0);
        feed.OnRequest = _ => { };
        Assert.Equal(new List<string> { "session 1 not reset for producer 2" }, feed.Events);
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Machine.Tick();
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Assert.True(
            feed.Calls.Count == before + 2,
            "prematch asked for, and live for what it dropped while disabled");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);

        // past the backoff and with no message of live, a stale one starts a window of its own
        int asked = feed.Calls.Count;
        for (int second = 1; second <= 70; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.Machine.Tick();
        }

        long late = feed.Now();
        feed.Machine.Processed(1, Harness.Live, late - (long)Old.TotalMilliseconds, Stamp.Of(late), 0);
        Assert.True(feed.Calls.Count == asked, "not at once: the window of the cancelled gap does not carry over");
    }

    [Fact]
    public void AProducerEnabledAfterAResetItWasDisabledThroughIsDownAtTheRequestOfItsRecoveryBeforeAnyTick()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(55), () => false);
        feed.Producers.SetProducerState(Harness.Live, false);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.ResetDone();

        var downAtRequest = new List<bool>();
        var causeAtRequest = new List<StatusCause>();
        feed.OnRequest = call =>
        {
            if (call.ProducerId == Harness.Live)
            {
                downAtRequest.Add(feed.Producers.IsProducerDown(Harness.Live));
                causeAtRequest.Add(feed.LastStatus(Harness.Live)!.Cause);
            }
        };
        feed.Producers.SetProducerState(Harness.Live, true);
        // its alive comes before any tick: the recovery of the reset's gap goes out with the enable, or with it
        feed.Alive(Harness.Live);
        Assert.Equal(new List<bool> { true }, downAtRequest);
        Assert.Equal(new List<StatusCause> { StatusCause.SafetyNetReset }, causeAtRequest);
        feed.OnRequest = _ => { };
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live), "up once the recovery completed");
    }

    [Fact]
    public void AProducerEnabledAfterTheSessionThatWasResetHasClosedIsNotDownForTheResetForAnotherSessionsOrdinaryGap()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.LiveMessagesOnly);
        feed.Start();
        feed.BothUp(1, 2);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(55), () => false);
        feed.Producers.SetProducerState(Harness.Live, false);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.ResetDone();
        feed.Close(1);
        // session 2 loses its channel and gets it back while live is disabled: a gap of its own
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);

        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        feed.Complete(feed.LastSnapshot(Harness.Live), 2);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        Assert.DoesNotContain(feed.StatusesOf(Harness.Live), change => change.Cause == StatusCause.SafetyNetReset);
    }

    [Fact]
    public void AProducerEnabledAfterAResetTheTransportCouldNotTakeIsDownForTheEnableNotForTheReset()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(55), () => false);
        feed.Producers.SetProducerState(Harness.Live, false);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        feed.ResetRefused();

        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        Assert.DoesNotContain(feed.StatusesOf(Harness.Live), change => change.Cause == StatusCause.SafetyNetReset);
    }
}
