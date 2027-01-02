using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public partial class SafetyNetTest
{
    [Fact]
    public void LiveMessagesTooOldForTheWindowGetRecoveriesFirstAndTheResetOnceAllAreAccepted()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        long seconds = Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        Assert.True(seconds == 61, "seconds to the first request: the window after the first stale sample");
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        Assert.True(feed.Calls.Count == before + 2, "one recovery for each producer of the session");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Machine.Checkpoint(1, Harness.Pre)), pre.After);
        Assert.True(feed.Resets.Count == 0, "before the API has accepted");

        feed.Accept(pre);
        Assert.True(feed.Resets.Count == 0, "with one of two accepted");
        feed.Accept(live);
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        Assert.True(feed.Events.Count == 0, "before the transport has made it");
        Assert.Equal(0, feed.Counters.Resets());
        Assert.Equal(StatusCause.SafetyNetReset, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.Equal(StatusCause.SafetyNetReset, feed.LastStatus(Harness.Live)!.Cause);
        Assert.True(feed.Calls.Count == before + 2, "nothing more while the transport resets");

        // what the first two sent before the reset may have gone with the old queue
        feed.ResetDone();
        Assert.Equal(new List<string> { "session 1 reset for producer 1" }, feed.Events);
        Assert.Equal(1, feed.Counters.Resets());
        var preAgain = feed.LastSnapshot(Harness.Pre);
        var liveAgain = feed.LastSnapshot(Harness.Live);
        Assert.True(feed.Calls.Count == before + 4, "asked for again once the reset is done");
        Assert.Equal(pre.After, preAgain.After);
        Assert.Equal(live.After, liveAgain.After);
        feed.Complete(preAgain, 1);
        feed.Complete(liveAgain, 1);
        Assert.Equal(StatusCause.ProcessingDelay, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    /// <summary>
    /// The producer's clock runs an hour ahead of the SDK's, and its alives and messages are marked as
    /// stamped. Its points are placed no later than the SDK's clock, but ages read the producer's clock
    /// as its last alive shows it: messages three minutes old by that clock are old, and the net acts on
    /// them after the window, as for a producer on the SDK's clock.
    /// </summary>
    [Fact]
    public void AgesOfAProducerWhoseClockRunsAheadOfTheSdksAreReadByItsOwnClock()
    {
        _preSkew = -(long)TimeSpan.FromHours(1).TotalMilliseconds;
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        AliveBoth(feed);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        int before = feed.Calls.Count;
        long seconds = Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        Assert.True(seconds == 61, "seconds to the first request: the window after the first stale sample");
    }

    [Fact]
    public void ASessionsAliveWithoutAPositiveTimestampIsNoSampleAndMovesNothing()
    {
        foreach (long stamp in new long[] { 0, -(long)TimeSpan.FromHours(1).TotalMilliseconds })
        {
            Harness feed = Harness.UpWith(MessageInterest.AllMessages);
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            long processedAt = feed.Now();
            feed.Machine.Processed(1, Harness.Pre, processedAt, Stamp.Of(feed.Now()), 0);
            long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
            int before = feed.Calls.Count;
            // the session takes nothing but such alives, past the window after the limit
            for (int second = 1; second <= (int)TimeSpan.FromMinutes(5).TotalSeconds; second++)
            {
                feed.Clock.Advance(TimeSpan.FromSeconds(1));
                if (second % 10 == 0)
                {
                    AliveBoth(feed);
                }

                feed.Machine.SessionAlive(1, Harness.Pre, stamp, Stamp.Of(feed.Now()), second % 2 == 0);
                feed.Machine.Tick();
            }

            Assert.True(feed.Calls.Count == before, "requests, with the session's alives stamped " + stamp);
            Assert.Equal(checkpoint, feed.Machine.Checkpoint(1, Harness.Pre));
            Assert.Equal(processedAt, feed.Producers.GetProducer(Harness.Pre)!.GetLastProcessedMessageGenTimestamp());
        }
    }

    [Fact]
    public void ASnapshotCompleteWhileTheResetIsUnderWayIsIgnoredAndTheRecoveryAskedForAgain()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(pre);
        feed.Accept(live);
        Assert.Equal(new List<int> { 1 }, feed.Resets);

        // the transport has not replaced the channel yet: these come from the old queue
        feed.Machine.SnapshotComplete(1, Harness.Pre, pre.RequestId);
        feed.Machine.SnapshotComplete(2, Harness.Pre, pre.RequestId);
        feed.RunWithAlives(TimeSpan.FromSeconds(20));
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre), "while the reset is under way");
        Assert.True(feed.Calls.Count == before + 2, "nothing asked for while it is");

        feed.ResetDone();
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(pre.RequestId, again.RequestId);
        feed.Complete(again, 1, 2);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        // a late report of the same reset changes nothing
        feed.ResetDone();
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void ASnapshotCompleteWhileTheResetIsUnderWayLeavesTheRecoveryInFlightAndTheCheckpointAsTheyWere()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(pre);
        feed.Accept(live);
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        long inFlight = feed.Machine.InFlightRecovery(Harness.Pre);
        long completed = feed.Counters.Completed();
        long unknown = feed.Counters.UnknownCompletions();
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        Assert.Equal(pre.RequestId, inFlight);

        // the transport has not replaced the channel yet: these come from the old queue
        feed.Machine.SnapshotComplete(1, Harness.Pre, pre.RequestId);
        feed.Machine.SnapshotComplete(2, Harness.Pre, pre.RequestId);

        Assert.Equal(inFlight, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(completed, feed.Counters.Completed());
        Assert.Equal(unknown, feed.Counters.UnknownCompletions());
        Assert.Equal(checkpoint, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void ARecoveryTheResetAskedForThatIsRefusedIsAskedAgainFromTheSameStartAndCompletesTheProducer()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        feed.Accept(pre);
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        feed.ResetDone();
        var afterReset = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(pre.RequestId, afterReset.RequestId);
        Assert.Equal(pre.After, afterReset.After);
        long gap = feed.Machine.GapFrom(1, Harness.Pre);
        Assert.NotEqual(-1, gap);
        long backoff = feed.Machine.ResetBackoffLeft(1);

        feed.Refuse(afterReset);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre), "down after the refusal");
        Assert.Equal(StatusCause.SafetyNetReset, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.Equal(gap, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.Equal(1, feed.Counters.Failed());
        Assert.Equal(0, feed.Counters.TimedOut());
        Assert.Equal(backoff, feed.Machine.ResetBackoffLeft(1));

        int asked = feed.Snapshots(Harness.Pre).Count;
        feed.RunWithAlives(TimeSpan.FromSeconds(4));
        Assert.True(feed.Snapshots(Harness.Pre).Count == asked, "before the backoff of 5 s");
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        Assert.True(feed.Snapshots(Harness.Pre).Count == asked + 1, "after the backoff");
        var retry = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(afterReset.RequestId, retry.RequestId);
        Assert.Equal(afterReset.After, retry.After);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre), "down until the recovery completes");
        feed.Complete(retry, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(StatusCause.RecoveryCompleted, feed.LastStatus(Harness.Pre)!.Cause);
    }

    [Fact]
    public void ARecoveryTheResetAskedForThatTimesOutIsAskedAgainFromTheSameStartAndCompletesTheProducer()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        feed.Accept(pre);
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        feed.ResetDone();
        var afterReset = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(pre.RequestId, afterReset.RequestId);
        Assert.Equal(pre.After, afterReset.After);
        long gap = feed.Machine.GapFrom(1, Harness.Pre);
        Assert.NotEqual(-1, gap);

        feed.RunWithAlives(TimeSpan.FromSeconds(301));
        Assert.Equal(1, feed.Counters.TimedOut());
        Assert.Equal(1, feed.Counters.Failed());
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre), "down after the timeout");
        Assert.Equal(StatusCause.SafetyNetReset, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.Equal(gap, feed.Machine.GapFrom(1, Harness.Pre));
        Assert.Equal(0, feed.Machine.ResetBackoffLeft(1));

        int asked = feed.Snapshots(Harness.Pre).Count;
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        Assert.True(feed.Snapshots(Harness.Pre).Count == asked + 1, "after the backoff");
        var retry = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(afterReset.RequestId, retry.RequestId);
        Assert.Equal(afterReset.After, retry.After);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre), "down until the recovery completes");
        feed.Complete(retry, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(StatusCause.RecoveryCompleted, feed.LastStatus(Harness.Pre)!.Cause);
    }

    [Fact]
    public void AResetDoneBeforeTheChannelIsReopenedAsksNothingUntilItIsAndThenFromWhatWasLost()
    {
        Harness feed = ResetUnderWay();
        long preLostFrom = feed.Machine.Checkpoint(1, Harness.Pre);
        long liveLostFrom = feed.Machine.Checkpoint(1, Harness.Live);
        int before = feed.Calls.Count;
        feed.Machine.ChannelLost(1, 1);
        Assert.True(feed.Calls.Count == before, "nothing asked while the channel is lost");
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        feed.Machine.ResetDone(1, feed.ResetNumbers[^1], true, 1, 2);
        Assert.True(feed.Calls.Count == before, "nothing asked with a queue epoch not open yet");
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));

        feed.Machine.ChannelReopened(1, 2);
        Assert.True(feed.Calls.Count == before + 2, "a recovery for each producer once the channel is bound");
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(preLostFrom),
            feed.LastSnapshot(Harness.Pre).After);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(liveLostFrom),
            feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void TheNetWaitsWhileAnotherProducerOfTheSessionHasARecoveryInFlight()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Unsubscribed(Harness.Live);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(live);
        int before = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before) == -1,
            "a request while the live producer recovers");
        Assert.Empty(feed.Resets);

        feed.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before) == 1,
            "seconds to the net's request once it is done: stale all along");
        Assert.Equal(before + 2, feed.Calls.Count);
    }

    [Fact]
    public void AProducerWithItsCapSpentHoldsTheNetBackUntilItsCooldownIsOver()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Unsubscribed(Harness.Live);
        feed.Refuse(feed.LastSnapshot(Harness.Live));
        int pre = feed.Snapshots(Harness.Pre).Count;
        // the live producer's recovery is refused each time it is asked for again, until its cap is spent
        for (int second = 0; second < 120; second++)
        {
            Stale(feed, 1, Old, TimeSpan.FromSeconds(1), () => false);
            var live = feed.LastSnapshot(Harness.Live);
            if (feed.Machine.InFlightRecovery(Harness.Live) == live.RequestId)
            {
                feed.Refuse(live);
            }
        }

        Assert.Equal(4, feed.Counters.Failed());
        Assert.True(feed.Snapshots(Harness.Pre).Count == pre, "the session has been stale past the window, and the net asked for nothing");
        Assert.True(feed.Events.Count == 0, "it waits, with no lagging");
        Assert.False(feed.Machine.Lagging(1));
        Assert.Empty(feed.Resets);

        // the cool-down over, live is asked for on its own account at an alive: its gap comes first
        int liveCount = feed.Snapshots(Harness.Live).Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(11), () => feed.Machine.InFlightRecovery(Harness.Live) != 0) > 0);
        Assert.Equal(liveCount + 1, feed.Snapshots(Harness.Live).Count);
        Assert.True(feed.Snapshots(Harness.Pre).Count == pre, "the net still waits");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        int before = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before) == 1,
            "seconds to the net's request once no producer holds it back: stale all along, no backoff");
        Assert.True(feed.Calls.Count == before + 2, "a recovery for each producer");
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        feed.ResetDone();
        Assert.True(feed.Calls.Count == before + 4, "both asked for again in the step of the reset");
    }

    [Fact]
    public void ASilentProducerHoldsTheNetBackUntilItSpeaksAgainAndItsRecoveryIsDone()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        _liveAlives = false;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before) == -1,
            "seconds to a request: none, with the live producer silent since 20 s");
        Assert.Equal(StatusCause.AliveIntervalViolation, feed.LastStatus(Harness.Live)!.Cause);
        Assert.True(feed.Events.Count == 0, "it waits, with no lagging");
        Assert.False(feed.Machine.Lagging(1));

        // it speaks, and is recovered on its own account first
        _liveAlives = true;
        feed.Alive(Harness.Live);
        Assert.True(feed.Calls.Count == before + 1, "only the live producer's own recovery");
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > after) == 1,
            "seconds to the net's request: stale all along");
        Assert.True(feed.Calls.Count == after + 2, "a recovery for each producer");
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        feed.ResetDone();
        Assert.True(feed.Calls.Count == after + 4, "both asked for again in the step of the reset");
    }

    [Fact]
    public void AProducerIsNotUpWhileALowPrioritySessionIsBeingReset()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.HighPriorityMessages);
        // next to a high-priority session the low-priority one takes no snapshot completes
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

        // the high-priority session completes them while the low-priority one is still being reset
        feed.Machine.SnapshotComplete(1, Harness.Pre, pre.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        feed.RunWithAlives(TimeSpan.FromSeconds(20));
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre), "while the reset is under way");
        Assert.True(feed.Calls.Count == before + 2, "nothing asked for into a queue about to go");

        feed.ResetDone();
        Assert.True(feed.Calls.Count == before + 4, "asked for again once the reset is done");
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void AResetTheTransportCouldNotTakeAsksAgainForWhatItIgnoredAndDropsNothing()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        feed.Accept(pre);
        feed.Accept(feed.LastSnapshot(Harness.Live));
        // ignored while the reset was meant to be under way
        feed.Machine.SnapshotComplete(1, Harness.Pre, pre.RequestId);
        feed.ResetRefused();
        Assert.True(feed.Calls.Count == before + 4, "asked for again, nothing else waiting for the session");
        Assert.Equal(pre.After, feed.LastSnapshot(Harness.Pre).After);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.Equal(StatusCause.ProcessingDelay, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ASessionThatSeesTheSnapshotCompleteOfARecoveryItsResetAskedForIsNotReset()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        feed.Accept(pre);
        // the lagging session has what the recovery sent; the other session has yet to see it
        feed.Machine.SnapshotComplete(1, Harness.Pre, pre.RequestId);
        Assert.True(
            feed.Machine.ResetBackoffLeft(1) == (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds,
            "the net waits, as after a refusal");
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.True(feed.Resets.Count == 0, "a reset now would drop what it just got");
    }

    [Fact]
    public void AResetTheTransportCouldNotTakeCountsAgainstNeitherTheCapNorTheBackoff()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        long start = feed.Now();
        for (int round = 1; round <= 4; round++)
        {
            int before = feed.Calls.Count;
            Assert.True(
                Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before) == 61,
                "seconds to the net's request in round " + round);
            feed.Accept(feed.LastSnapshot(Harness.Pre));
            feed.Accept(feed.LastSnapshot(Harness.Live));
            feed.ResetRefused();
            feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
            feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        }

        Assert.True(!feed.Machine.Lagging(1), "four resets not made spend nothing");
        Assert.Equal(0, feed.Counters.Resets());
        Assert.Equal(4 * 61 * 1000L, feed.Now() - start);
    }

    [Fact]
    public void AProducerCappedForAnotherSessionsGapHoldsTheNetBack()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.LiveMessagesOnly);
        feed.Start();
        feed.BothUp(1, 2);
        // the live producer's cap spent, for a gap of session 2 that starts far ahead
        feed.Machine.Processed(
            2, Harness.Live, feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds, Stamp.Of(feed.Now()), 0);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            feed.Refuse(feed.LastSnapshot(Harness.Live));
            feed.RunWithAlives(TimeSpan.FromSeconds(20));
        }

        Assert.Equal(StatusCause.RecoveryFailed, feed.LastStatus(Harness.Live)!.Cause);

        int before = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before) == -1,
            "seconds to a request: none, a producer session 1 receives is capped");
        Assert.True(feed.Events.Count == 0, "it waits, with no lagging");
        Assert.False(feed.Machine.Lagging(1));
        Assert.Empty(feed.Resets);
    }

    [Fact]
    public void ASessionNoOneTakesSnapshotCompletesForIsResetOnceTheApiAcceptedEveryRecovery()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        feed.Close(1);
        int before = feed.Calls.Count;
        Stale(feed, 2, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        // each completes on its acceptance, with nothing to wait for; that delivered nothing yet
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.Empty(feed.Resets);
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 2 }, feed.Resets);
    }

    [Fact]
    public void ALaggingSessionStopsLaggingOnceTheTransportHasMadeTheNextReset()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        while (!feed.Machine.Lagging(1))
        {
            int before = feed.Calls.Count;
            Stale(
                feed,
                1,
                Old,
                TimeSpan.FromMinutes(10),
                () => feed.Calls.Count > before || feed.Machine.Lagging(1));
            if (feed.Calls.Count > before)
            {
                feed.Accept(feed.LastSnapshot(Harness.Pre));
                feed.Accept(feed.LastSnapshot(Harness.Live));
                feed.ResetDone();
                feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
                feed.Complete(feed.LastSnapshot(Harness.Live), 1);
            }
        }

        // still behind, until the first reset ages out of the cool-down and the net acts again
        int beforeNext = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(10), () => feed.Calls.Count > beforeNext);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.True(feed.Machine.Lagging(1), "until the transport has made the reset");
        feed.ResetDone();
        Assert.False(feed.Machine.Lagging(1));
        Assert.Equal(
            new List<string> { "session 1 reset for producer 1", "session 1 caught up" },
            feed.Events.Skip(feed.Events.Count - 2));
    }

    [Fact]
    public void AResetWithTheTransportWhenTheSessionsChannelGoesStillCountsWhenItIsDone()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);

        feed.Machine.ChannelLost(1);
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        // the reset opens the new channel, and then reports itself done
        feed.Machine.ChannelReopened(1);
        Assert.True(feed.Calls.Count == before + 2, "nothing asked for while the reset may still drop the new channel's queue");
        feed.ResetDone();
        Assert.True(feed.Calls.Count == before + 4, "asked for once it is done");
        Assert.Equal(1, feed.Counters.Resets());
    }

    [Fact]
    public void ARecoveryTheResetAskedForThatCompletesBeforeTheResetCancelsItWhoseSessionDidNotWaitForIt()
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
        // the high-priority session completes one before the API has answered the other: the recovery
        // is over, and what the reset would drop of it is not repeated by a recovery that is in flight
        feed.Machine.SnapshotComplete(1, Harness.Pre, pre.RequestId);
        Assert.True(feed.Events.Count == 0, "a recovery that completed is no failure");
        Assert.True(
            feed.Machine.ResetBackoffLeft(2) == (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds,
            "the net waits, as after a refusal");
        feed.Accept(live);
        Assert.True(feed.Resets.Count == 0, "the reset was cancelled when it ended");
        Assert.Empty(feed.Events);

        // the net tries again once the other recovery is done, with its backoff and window
        feed.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 2, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > after) == 61,
            "seconds to the net's next request: the window starts again when the recovery ends");
        Assert.True(feed.Calls.Count == after + 2, "a recovery for each producer");
    }

    [Fact]
    public void AnotherSessionsSnapshotCompleteOfTheLastRequestLetsALowPrioritySessionsResetGoAhead()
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
        // the last one's snapshot complete, seen by the high-priority session before the API answers: it
        // says the API took it, and the reset is made in that step, before the recovery ends
        feed.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        Assert.True(feed.Resets.SequenceEqual(new List<int> { 2 }), "the acceptance it proves lets the reset go ahead");
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "while session 2 is reset");
        feed.ResetDone();
        Assert.True(
            feed.Calls.Count == before + 4,
            "both asked for again in the step the reset is done: the one that ended, and the one still in flight");
        Assert.NotEqual(pre.RequestId, feed.LastSnapshot(Harness.Pre).RequestId);
        Assert.NotEqual(live.RequestId, feed.LastSnapshot(Harness.Live).RequestId);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Assert.False(feed.LastStatus(Harness.Live)!.Down);
        Assert.True(feed.Calls.Count == before + 4, "nothing more: the old recovery of prematch was given up");
    }

    /// <summary>
    /// The client disabled and enabled a producer after the net asked for its recoveries, and the actor handles the
    /// last acceptance before the facts of both changes: the enable opens the gap of the disabled time, which the
    /// recovery the net asked for does not cover, so the reset is not made and spent before it.
    /// </summary>
    [Fact]
    public void ADisableAndAnEnableNotHandledYetCancelTheResetAtTheLastAcceptance()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));

        feed.HoldChanges();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.True(feed.Resets.Count == 0, "not made");
        Assert.Equal(new List<string> { "producer state changed" }, feed.FailureReasons);

        feed.HandOverChanges();
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
    }

    [Fact]
    public void AProducerEnabledSinceTheNetAskedForItsRecoveriesCancelsTheResetAtTheLastAcceptance()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Producers.SetProducerState(Harness.Live, false);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before);
        Assert.True(feed.Calls.Count == before + 1, "the prematch producer only: live is disabled");

        // enabled again while the reset waits for the API: its backlog would go with the reset, unasked
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 2" }, feed.Events);
        Assert.Equal(new List<string> { "producer enabled since" }, feed.FailureReasons);
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
    }

    [Fact]
    public void AReportOfNoResetUnderWayChangesNothing()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        // while it still waits for the API, a report with the number it will have
        feed.Accept(pre);
        feed.Machine.ResetDone(1, 1, true);
        feed.Machine.ResetDone(1, 0, true);
        Assert.True(feed.Calls.Count == before + 2, "before the reset is made");
        feed.Accept(live);
        long number = feed.ResetNumbers[^1];
        feed.Machine.ResetDone(1, number + 1, true);
        feed.Machine.ResetDone(1, 0, true);
        Assert.True(feed.Calls.Count == before + 2, "reports of other resets");
        feed.Machine.ResetDone(1, number, true);
        Assert.True(feed.Calls.Count == before + 4, "its own report");
    }

    [Fact]
    public void AResetWithTheTransportWhenTheConnectionGoesStillCountsWhenItIsDone()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);

        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        Assert.True(feed.Calls.Count == before + 2, "nothing asked for while the old reset may still drop the new queue");
        feed.ResetDone();
        Assert.True(feed.Calls.Count == before + 4, "asked for once it is done");
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.Equal(StatusCause.ProcessingDelay, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void ARefusedRequestOfTheNetLeavesTheProducersRetriesWhole()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        feed.Refuse(feed.LastSnapshot(Harness.Live));
        // a real recovery after that is refused once: asked for again after the first pause
        feed.Unsubscribed(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        int asked = feed.Snapshots(Harness.Pre).Count;
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        Assert.True(feed.Snapshots(Harness.Pre).Count == asked + 1, "after 5 s");
        Assert.Equal(1, feed.Counters.Reissued());
    }

    [Fact]
    public void AgesAreCorrectedByEachProducersOwnClockOffset()
    {
        _preSkew = (long)TimeSpan.FromHours(1).TotalMilliseconds;
        _liveSkew = -(long)TimeSpan.FromMinutes(30).TotalMilliseconds;
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        AliveBoth(feed);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        int before = feed.Calls.Count;

        // an hour old by the SDK's clock, a second by the producer's
        long seconds = Stale(feed, 1, Fresh, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before);
        Assert.True(seconds == -1, "a request");
        Assert.Empty(feed.Events);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before);
        Assert.True(feed.Calls.Count == before + 2, "three minutes old by the producer's clock");
    }

    [Fact]
    public void TheNetIsOffForAProducerWhoseLastAliveIsOlderThanTwoIntervals()
    {
        var feed = new Harness(Harness.Settings(TimeSpan.FromMinutes(5)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        _alives = false;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before) == -1,
            "a request without alives");
        _alives = true;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before) == 71,
            "seconds to a request once alives resume: the first at 10 s, a sample taken then is not the"
            + " net's, and the window follows");
    }

    [Fact]
    public void SnapshotMessagesAreNoSamples()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        _requestId = feed.LastSnapshot(Harness.Pre).RequestId;
        Assert.True(Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before) == -1);
        Assert.Equal(checkpoint, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Fact]
    public void TheNetIsPausedOnEverySessionWhileARecoveryOfTheProducerIsInFlight()
    {
        var feed = new Harness();
        var recovery = RecoveringWithTwoSessions(feed);
        int before = feed.Calls.Count;
        // the recovery's snapshot is ahead of session 2's live messages, which come out old
        Assert.True(Stale(feed, 2, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before) == -1);

        feed.Complete(recovery, 1, 2);
        long seconds = Stale(feed, 2, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before);
        Assert.True(seconds == 61, "seconds from the completion to the net's request: the window starts again");
    }

    [Fact]
    public void ASampleTakenBeforeTheCompletionButHandledAfterItIsStillTheRecoverys()
    {
        var feed = new Harness();
        var recovery = RecoveringWithTwoSessions(feed);
        int before = feed.Calls.Count;
        feed.Complete(recovery, 1, 2);
        long completedAt = feed.Now();
        feed.Machine.Processed(
            2, Harness.Pre, completedAt - (long)Old.TotalMilliseconds - 1_000, Stamp.Of(completedAt - 1_000), 0);
        long seconds = Stale(feed, 2, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before);
        Assert.True(seconds == 61, "seconds from the completion to the net's request");
    }

    [Fact]
    public void ARequestTheApiDidNotAcceptMeansNoResetAndTheNetBacksOff()
    {
        Harness feed = UpWithNoDelayGap();
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(live);
        feed.Refuse(pre);
        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 1" }, feed.Events);
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
        Assert.True(
            !feed.Statuses.Any(change => change.Cause == StatusCause.SafetyNetReset),
            "the net took nothing down");
        feed.RunWithAlives(TimeSpan.FromSeconds(10));
        Assert.True(feed.Snapshots(Harness.Pre).Count == 2, "nothing missing, so nothing to ask for again");

        feed.Complete(live, 1);
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > after) == 61,
            "seconds to the next try: the window again, past the minute's backoff");
        Assert.True(feed.Calls.Count == after + 2, "a recovery for each producer");
    }

    [Fact]
    public void AProducerDisabledBetweenTheNetsSelectionAndItsRequestCancelsTheResetAndTheNetActsAgain()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        // the client disables live while the net's request for prematch goes out: live's turn comes after
        feed.OnRequest = call =>
        {
            if (call.ProducerId == Harness.Pre)
            {
                feed.Producers.SetProducerState(Harness.Live, false);
            }
        };
        int before = feed.Calls.Count;
        StaleBeforeTheTick(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.OnRequest = _ => { };

        // at once, by the message that made the request: no tick has run since
        Assert.Equal(new List<string> { "session 1 not reset for producer 2" }, feed.Events);
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
        feed.Machine.Tick();
        Assert.True(feed.Events.Count == 1, "none more from the tick");
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
        Assert.True(feed.Snapshots(Harness.Live).Count == 1, "live was never asked");
        Assert.Empty(feed.Resets);

        // the recovery that did go out ends, which pauses the net until then
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > after) > 0,
            "seconds to the net's next request: the net is not stuck on the disabled producer");
        Assert.True(feed.Calls.Count == after + 1, "for the one that is enabled");
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
    }

    [Fact]
    public void AProducerDisabledWhileTheResetWaitsForItsAcceptanceCancelsTheResetOnTheNextTick()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(pre);

        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new List<string> { "session 1 not reset for producer 2" }, feed.Events);
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
        feed.Accept(live);
        Assert.True(feed.Resets.Count == 0, "the late answer finds no reset to make");

        // enabled again, the net works on the session as before, once what live dropped while disabled is recovered
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Complete(pre, 1);
        feed.Complete(live, 1);
        var disabledPeriod = feed.LastSnapshot(Harness.Live);
        Assert.True(disabledPeriod.RequestId != live.RequestId, "asked for after the one in flight");
        feed.Complete(disabledPeriod, 1);
        int after = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > after);
        Assert.True(feed.Calls.Count == after + 2, "a recovery for each producer again");
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
    }

    [Fact]
    public void AResetWaitingOnlyForEnabledProducersIsLeftAloneByTheTicks()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(pre);

        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(feed.Events);
        Assert.Equal(0, feed.Counters.ResetRequestsFailed());
        feed.Accept(live);
        Assert.Equal(new List<int> { 1 }, feed.Resets);
    }

    [Fact]
    public void AProducerDisabledWhileItsRecoveryIsAcceptedMakesNoResetEvenBeforeATick()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(pre);

        // the last one the reset waits for is disabled, and its answer comes before any tick
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Accept(live);
        Assert.True(feed.Resets.Count == 0, "no reset for a producer that is disabled");
        Assert.Equal(new List<string> { "session 1 not reset for producer 2" }, feed.Events);
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
        feed.Machine.Tick();
        Assert.True(feed.Events.Count == 1, "none more from the tick");
    }

    [Fact]
    public void ASessionWhoseCheckpointLiesBeforeTheRecoveryWindowIsNotResetButLags()
    {
        // a one minute window: the checkpoint is the recoveries' end at the start, and the net acts a minute on
        var feed = new Harness(Harness.Settings(), false, 1);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => false);
        Assert.True(feed.Calls.Count == before, "nothing is asked for");
        Assert.Empty(feed.Resets);
        Assert.True(feed.Events.SequenceEqual(new List<string> { "session 1 lagging" }), "lagging, told once");
        Assert.True(feed.Machine.Lagging(1));
        Assert.True(
            !feed.Statuses.Any(change => change.Cause == StatusCause.SafetyNetReset),
            "no gap opened, so nothing taken down");

        // it stops lagging the usual way: messages that are on time
        Stale(feed, 1, Fresh, TimeSpan.FromSeconds(5), () => false);
        Assert.False(feed.Machine.Lagging(1));
        Assert.Equal(new List<string> { "session 1 lagging", "session 1 caught up" }, feed.Events);
    }

    /// <summary>
    /// A one minute window, so a margin of half a minute and an edge of a quarter, and producers on time; messages
    /// stale by more than ten seconds count. Session 1's backlog starts twenty seconds back when the net acts, where
    /// the producers' first recoveries left its checkpoints, inside the window and its margin. But the recoveries after
    /// the reset ask from the window's start and the edge, past where the backlog starts: the reset would drop what
    /// they skip, so the net does not reset, and the session lags.
    /// </summary>
    [Fact]
    public void ABacklogBetweenTheWindowsStartAndTheEdgesMarginIsNotReset()
    {
        var feed = new Harness(StaleAfter(TimeSpan.FromSeconds(10)), false, 1);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        long backlog = feed.Now();
        Quiet(feed, 9);
        int before = feed.Calls.Count;
        long seconds = Stale(
            feed,
            1,
            TimeSpan.FromSeconds(20),
            TimeSpan.FromMinutes(1),
            () => feed.Calls.Count > before || feed.Machine.Lagging(1));
        Assert.True(feed.Calls.Count == before, "nothing is asked for");
        Assert.Empty(feed.Resets);
        Assert.True(feed.Machine.Lagging(1));
        Assert.True(seconds == 11, "seconds to the net's decision: the stale window and one");
        Assert.Equal(20_000, feed.Now() - backlog);
        Assert.Equal(backlog, feed.Machine.Checkpoint(1, Harness.Pre));
        Assert.Equal(backlog, feed.Machine.Checkpoint(1, Harness.Live));
    }

    /// <summary>
    /// As above, with an alive of prematch stamped at the end of time among those of the minute, twenty seconds old
    /// when the net acts, and live's checkpoint inside the window and both margins. Prematch's clock read forward by
    /// that alive's offset is later than a long can say: the net reads it as late as can be, and does not reset, where
    /// the overflowing sum would put the window's start before the epoch and let the reset through.
    /// </summary>
    [Fact]
    public void AnAliveStampedAtTheEndOfTimeLetsTheNetResetNoBacklogBeyondTheWindow()
    {
        var feed = new Harness(StaleAfter(TimeSpan.FromSeconds(10)), false, 1);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        long backlog = feed.Now();
        feed.Machine.OffsetSeen(Harness.Pre, long.MaxValue, feed.FeedClock.Stamp());
        Quiet(feed, 9);
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        int before = feed.Calls.Count;
        long seconds = Stale(
            feed,
            1,
            TimeSpan.FromSeconds(20),
            TimeSpan.FromMinutes(1),
            () => feed.Calls.Count > before || feed.Machine.Lagging(1));
        Assert.True(feed.Calls.Count == before, "nothing is asked for");
        Assert.Empty(feed.Resets);
        Assert.True(feed.Machine.Lagging(1));
        Assert.True(seconds == 11, "seconds to the net's decision: the stale window and one");
        Assert.Equal(20_000, feed.Now() - backlog);
        Assert.Equal(11_000, feed.Now() - feed.Machine.Checkpoint(1, Harness.Live));
    }

    /// <summary>
    /// A three minute window, so a margin of a minute and a half and an edge of three quarters of a minute, and
    /// producers on time; messages stale by more than ten seconds count. Prematch's messages are stale and the net
    /// acts for them; prematch's checkpoint, twenty seconds back, is inside the window and both margins. Live's backlog
    /// in session 1 starts 59.9 seconds back, inside the window and its margin, but before the window's start and the
    /// edge, where the recoveries after the reset ask live from. The net does not reset, and the session lags.
    /// </summary>
    [Fact]
    public void ASiblingsBacklogBetweenTheWindowsStartAndTheEdgesMarginIsNotReset()
    {
        var feed = new Harness(StaleAfter(TimeSpan.FromSeconds(10)), false, 3);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        long backlog = feed.Now();
        Quiet(feed, 48);
        feed.Clock.Advance(TimeSpan.FromMilliseconds(900));
        int before = feed.Calls.Count;
        long seconds = Stale(
            feed,
            1,
            TimeSpan.FromSeconds(20),
            TimeSpan.FromMinutes(1),
            () => feed.Calls.Count > before || feed.Machine.Lagging(1));
        Assert.True(feed.Calls.Count == before, "nothing is asked for");
        Assert.Empty(feed.Resets);
        Assert.True(feed.Machine.Lagging(1));
        Assert.True(seconds == 11, "seconds to the net's decision: the stale window and one");
        Assert.Equal(59_900, feed.Now() - backlog);
        Assert.Equal(backlog, feed.Machine.Checkpoint(1, Harness.Live));
        Assert.Equal(20_000, feed.Now() - feed.Machine.Checkpoint(1, Harness.Pre));
    }

    /// <summary>
    /// A five minute window, so a margin of two and a half minutes and the edge's minute, and producers on time;
    /// messages stale by more than ten seconds count. Session 1 has taken nothing of prematch for four and a half
    /// minutes when the net acts, and an alive of prematch four minutes late in transit is among those of the
    /// minute. By the earliest clock of the minute, four minutes early, the checkpoint is inside the window and both
    /// margins; by the last alive's it is not. The recovery after the reset may be asked once the late alive no longer
    /// counts, from four minutes later than that early clock says: the net does not reset, and the session lags.
    /// </summary>
    [Fact]
    public void ALateAliveAmongThoseOfTheMinuteLetsTheNetResetNoSessionTheLastAliveShowsBeyondTheWindow()
    {
        var feed = new Harness(StaleAfter(TimeSpan.FromSeconds(10)), false, 5);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        Quiet(feed, 259);
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        feed.Machine.OffsetSeen(
            Harness.Pre, feed.Now() - (long)TimeSpan.FromMinutes(4).TotalMilliseconds, feed.FeedClock.Stamp());
        int before = feed.Calls.Count;
        long seconds = Stale(
            feed,
            1,
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(1),
            () => feed.Calls.Count > before || feed.Machine.Lagging(1));
        Assert.True(feed.Calls.Count == before, "nothing is asked for");
        Assert.Empty(feed.Resets);
        Assert.True(feed.Machine.Lagging(1));
        Assert.True(seconds == 11, "seconds to the net's decision: the stale window and one");
        Assert.Equal(checkpoint, feed.Machine.Checkpoint(1, Harness.Pre));
        Assert.Equal(270_000, feed.Now() - checkpoint);
    }

    /// <summary>
    /// As above, at the acceptance of the recoveries the net asked for: when the net acts, prematch's checkpoint,
    /// seventy-one seconds back, is inside the window and both margins by every clock. Twenty-five seconds later,
    /// when the recoveries are accepted, it is not by the last alive's clock, but an alive of prematch four minutes
    /// late in transit has come since, and by the earliest clock of the minute it is. The reset is not made.
    /// </summary>
    [Fact]
    public void ALateAliveAmongThoseOfTheMinuteLetsTheNetMakeNoResetTheLastAliveShowsBeyondTheWindowAtTheAcceptance()
    {
        var feed = new Harness(StaleAfter(TimeSpan.FromSeconds(10)), false, 5);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        Quiet(feed, 60);
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        int before = feed.Calls.Count;
        long seconds = Stale(
            feed,
            1,
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(1),
            () => feed.Calls.Count > before || feed.Machine.Lagging(1));
        Assert.True(seconds == 11, "seconds to the net's decision: the stale window and one");
        Assert.True(feed.Calls.Count == before + 2, "both asked for");
        Assert.Equal(71_000, feed.Now() - checkpoint);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);

        Quiet(feed, 25);
        feed.Machine.OffsetSeen(
            Harness.Pre, feed.Now() - (long)TimeSpan.FromMinutes(4).TotalMilliseconds, feed.FeedClock.Stamp());
        feed.Accept(pre);
        feed.Accept(live);

        Assert.True(feed.Resets.Count == 0, "no reset");
        Assert.Equal(new List<string> { "beyond the recovery window" }, feed.FailureReasons);
        Assert.Equal(checkpoint, feed.Machine.Checkpoint(1, Harness.Pre));
        Assert.Equal(96_000, feed.Now() - checkpoint);
    }

    /// <summary>
    /// A three minute window, so a margin of a minute and a half and an edge of three quarters of a minute; messages
    /// stale by more than ten seconds count. Prematch's alives are on time, but for the last, which was forty seconds
    /// in transit. Session 1 has taken nothing of prematch for seventy-five seconds when the net acts: by the last
    /// alive's clock, forty seconds early, the checkpoint is inside the window and both margins; by the latest clock
    /// of the minute, the producer's own, it is not. The recovery after the reset may be asked once that alive no
    /// longer counts: the net does not reset, and the session lags.
    /// </summary>
    [Fact]
    public void ALastAliveLateInTransitLetsTheNetResetNoSessionTheLatestClockOfTheMinuteShowsBeyondTheWindow()
    {
        var feed = new Harness(StaleAfter(TimeSpan.FromSeconds(10)), false, 3);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        Quiet(feed, 64);
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        int before = feed.Calls.Count;
        long seconds = -1;
        for (long second = 1; second <= 60 && seconds < 0; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            long now = feed.Now();
            if ((feed.Clock.GetUtcNow() - Harness.StartAt).Ticks / TimeSpan.TicksPerSecond % 10 == 0)
            {
                feed.Machine.Alive(Harness.Pre, now - 40_000, Stamp.Of(now), true);
                feed.Machine.Alive(Harness.Live, now, Stamp.Of(now), true);
            }

            feed.Machine.Processed(
                1, Harness.Pre, now - (long)TimeSpan.FromMinutes(5).TotalMilliseconds, Stamp.Of(now), 0);
            feed.Machine.Tick();
            if (feed.Calls.Count > before || feed.Machine.Lagging(1))
            {
                seconds = second;
            }
        }

        Assert.True(feed.Calls.Count == before, "nothing is asked for");
        Assert.Empty(feed.Resets);
        Assert.True(feed.Machine.Lagging(1));
        Assert.True(seconds == 11, "seconds to the net's decision: the stale window and one");
        Assert.Equal(checkpoint, feed.Machine.Checkpoint(1, Harness.Pre));
        Assert.Equal(75_000, feed.Now() - checkpoint);
    }

    [Fact]
    public void AProducerTheNetCannotAskForNowKeepsTheSessionWaitingEvenWhenItsCheckpointLiesBeforeItsWindow()
    {
        var feed = new Harness(Harness.Settings(), false, 1);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        // live is silent, so it cannot be asked for, and its checkpoint stays where its recovery put it;
        // prematch is stale, but its checkpoint moves with the messages
        _liveAlives = false;
        TakeStaleWithCheckpoints(feed, 120);
        Assert.True(feed.Calls.Count == before, "nothing is asked for");
        Assert.Empty(feed.Resets);
        Assert.True(feed.Events.Count == 0, "the window check comes after: no lagging yet");
        Assert.False(feed.Machine.Lagging(1));
    }

    [Fact]
    public void ACheckpointOfTheOtherProducerThatFellOutOfItsWindowWhileTheRecoveriesWereAcceptedCancelsTheReset()
    {
        // a five minute window, a margin of two and a half and the edge's minute: live's checkpoint, a minute back,
        // is inside them when the net asks
        var feed = new Harness(Harness.Settings(), false, 5);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        TakeStaleWithCheckpoints(feed, 61);
        Assert.True(feed.Calls.Count == before + 2, "both asked for");
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);

        // nothing is taken meanwhile: prematch's checkpoint, moved by its messages, stays inside the window;
        // live's, where its recovery left it, falls out of it, and live is producer 2
        for (int second = 1; second <= 70; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                AliveBoth(feed);
            }

            feed.Machine.Tick();
        }

        feed.Accept(pre);
        feed.Accept(live);
        Assert.True(feed.Resets.Count == 0, "a reset would drop live's backlog, which no recovery repeats");
        Assert.Equal(new List<string> { "session 1 not reset for producer 2" }, feed.Events);
        Assert.Equal(new List<string> { "beyond the recovery window" }, feed.FailureReasons);
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
    }

    [Fact]
    public void ASessionWhoseCheckpointIsInsideTheRecoveryWindowIsResetAsBefore()
    {
        // a five minute window, a margin of two and a half and the edge's minute: the checkpoint, a minute back, is
        // inside them
        var feed = new Harness(Harness.Settings(), false, 5);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        Assert.False(feed.Machine.Lagging(1));
    }

    [Fact]
    public void ACheckpointThatFellOutOfTheRecoveryWindowWhileTheRecoveriesWereAcceptedCancelsTheReset()
    {
        // a five minute window, a margin of two and a half and the edge's minute: the checkpoint, a minute back, is
        // clear of them when the net asks
        var feed = new Harness(Harness.Settings(), false, 5);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(pre);

        // the session takes nothing meanwhile, and the window moves on past its checkpoint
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

        feed.Accept(live);
        Assert.True(feed.Resets.Count == 0, "the recoveries no longer repeat what the reset would drop");
        Assert.Equal(new List<string> { "session 1 not reset for producer 1" }, feed.Events);
        Assert.Equal(new List<string> { "beyond the recovery window" }, feed.FailureReasons);
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
    }

    [Fact]
    public void AStaleWindowThatBeganBeforeARecoveryWithNoSampleOfTheLaneDoesNotCountItsTime()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(30), () => feed.Calls.Count > before);

        // a recovery of the producer starts and completes, and the session takes no message of it meanwhile
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        int asked = feed.Calls.Count;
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

        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        Assert.True(feed.Calls.Count == asked, "nothing more asked for");

        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > asked) == 61,
            "seconds from the recovery's end to the net's request: a window of its own");
    }

    [Fact]
    public void AStaleWindowOfALaneWhoseGapTheNetOpenedAndCancelledWithoutARecoveryDoesNotCarryOver()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        // the client disables live as the net's request for prematch goes out: live gets a gap and no request
        feed.OnRequest = call =>
        {
            if (call.ProducerId == Harness.Pre)
            {
                feed.Producers.SetProducerState(Harness.Live, false);
            }
        };
        int before = feed.Calls.Count;
        // live's messages are old for the first half minute only; the net acts on prematch's
        for (int second = 1; second <= 61; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            long now = feed.Now();
            if (second <= 30)
            {
                feed.Machine.Processed(1, Harness.Live, now - (long)Old.TotalMilliseconds, Stamp.Of(now), 0);
            }

            feed.Machine.Processed(1, Harness.Pre, now - (long)Old.TotalMilliseconds, Stamp.Of(now), 0);
            feed.Machine.Tick();
        }

        feed.OnRequest = _ => { };
        Assert.True(feed.Calls.Count == before + 1, "prematch asked for, live not");
        Assert.Equal(new List<string> { "session 1 not reset for producer 2" }, feed.Events);
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);

        // past the backoff, with no message of live, a stale one of live starts a window of its own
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
        Assert.True(feed.Calls.Count == asked, "not at once");
    }

    // ---- the backoff counts the resets within the cool-down only

    [Fact]
    public void TheBackoffAfterAResetCountsOnlyTheResetsWithinTheCooldown()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        TwoResetsThenAThirdThatOutlastsTheFirst(feed, true);
        feed.ResetDone();
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(6), () => feed.Calls.Count > after) == 120,
            "seconds to the next request: two resets within the cool-down, so two minutes");
    }

    [Fact]
    public void TheBackoffAfterAResetTheTransportCouldNotTakeCountsOnlyTheResetsWithinTheCooldown()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        TwoResetsThenAThirdThatOutlastsTheFirst(feed, true);
        feed.ResetRefused();
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(6), () => feed.Calls.Count > after) == 61,
            "seconds to the next request: one reset within the cool-down, so a minute's backoff, then the window");
    }

    [Fact]
    public void TheBackoffAfterACancelledResetCountsOnlyTheResetsWithinTheCooldown()
    {
        Harness feed = UpWithNoDelayGap();
        TwoResetsThenAThirdThatOutlastsTheFirst(feed, false);
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        int after = feed.Calls.Count;
        feed.RunWithAlives(TimeSpan.FromSeconds(10));
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(6), () => feed.Calls.Count > after) == 110,
            "seconds to the next request, counted from ten seconds after the cancel: a pause of two minutes");
    }

    // ---- another session's queue that is not bound

    [Fact]
    public void TheNetDoesNotResetWhileAnotherSessionsLostChannelHoldsBackAProducerOfThisOne()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.LiveMessagesOnly);
        feed.Start();
        feed.BothUp(1, 2);
        // session 2 has no queue, so live cannot be asked for, and a reset would drop session 1's live backlog
        feed.Machine.ChannelLost(2);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        Assert.True(feed.Calls.Count == before, "nothing is asked for");
        Assert.Empty(feed.Resets);
        Assert.True(feed.Events.Count == 0, "no lagging either: it waits");
        Assert.False(feed.Machine.Lagging(1));

        // session 2's queue is back, live is recovered, and the net acts on session 1
        feed.Machine.ChannelReopened(2);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Complete(live, 1, 2);
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > after) == 1,
            "seconds to the net's request once no queue is missing: stale all along");
    }

    [Fact]
    public void AnotherSessionsChannelLostWhileTheResetWaitsCancelsItWithoutABackoffEvenWhenItWaitedForNothing()
    {
        Harness feed = WithSlowBackoff();
        feed.Open(1, MessageInterest.HighPriorityMessages);
        // next to a high-priority session the low-priority one takes no snapshot completes, so its
        // channel's loss gives up none of session 1's recoveries
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        Assert.True(feed.Calls.Count == before + 2, "both asked for");
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);

        // session 2 waited for nothing, so nothing is given up: the loss itself cancels the reset of session 1,
        // whose producers it receives, with no failure to report
        feed.Machine.ChannelLost(2);
        Assert.True(feed.Events.Count == 0, "a loss is no failed request");
        feed.Accept(pre);
        feed.Accept(live);
        Assert.True(feed.Resets.Count == 0, "session 2 has no queue, so what a reset drops of it could not be asked for after");
        Assert.Empty(feed.Events);
        Assert.Equal(0, feed.Counters.ResetRequestsFailed());

        // its queue back, everything recovered: the net acts after the window, with no backoff on top
        feed.Machine.ChannelReopened(2);
        feed.Machine.SnapshotComplete(1, Harness.Pre, pre.RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > after) == 61,
            "seconds to the net's next request: the window again, no ten minutes' backoff");
    }

    // ---- the net starts only when every producer can be asked, and ends with any recovery it asked

    [Fact]
    public void AProducerWithAGapWhoseRetryIsDueAtTheStaleSampleIsRetriedFirstAndTheNetWaits()
    {
        Harness feed = WithSlowBackoff();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(59), () => false);
        // the live producer's recovery is refused just before the window is over: it is in its backoff
        feed.Unsubscribed(Harness.Live);
        feed.Refuse(feed.LastSnapshot(Harness.Live));
        int live = feed.Snapshots(Harness.Live).Count;
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(
            Stale(
                feed,
                1,
                Old,
                TimeSpan.FromSeconds(3),
                () => feed.Snapshots(Harness.Pre).Count > 1) == -1,
            "the net's request while live waits out its backoff");
        Assert.True(feed.Snapshots(Harness.Live).Count == live, "live is still waiting");
        Assert.True(feed.Events.Count == 0, "no lagging, no failed request");
        Assert.Equal(0, feed.Counters.ResetRequestsFailed());

        // its backoff over, live's gap is still open: its own retry goes out, the net's request does not
        Stale(feed, 1, Old, TimeSpan.FromSeconds(1), () => false);
        Assert.True(feed.Snapshots(Harness.Live).Count == live + 1, "only the ordinary retry");
        Assert.True(feed.Snapshots(Harness.Pre).Count == 1, "the net did not ask at the very sample the retry came due");
        Assert.Empty(feed.Events);
        var retry = feed.LastSnapshot(Harness.Live);
        feed.Accept(retry);
        Assert.True(feed.Resets.Count == 0, "no pending reset: nothing to make");
        feed.Machine.SnapshotComplete(1, Harness.Live, retry.RequestId);

        // the recovery done, nothing holds the net back, and it has started no backoff of its own
        Assert.True(
            Stale(
                feed,
                1,
                Old,
                TimeSpan.FromMinutes(1),
                () => feed.Snapshots(Harness.Pre).Count > 1) == 1,
            "seconds to the net's request once live's recovery is done");
        Assert.True(feed.Calls.Count == before + 2 + 2, "both producers asked for");
    }

    [Fact]
    public void AnotherSessionsResetUnderWayHoldsTheNetBackWithoutALaggingOrABackoff()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        // takes no snapshot completes, so session 1 alone completes the recovery its reset asked for
        feed.Open(new SessionInfo(2, MessageInterest.LiveMessagesOnly, false));
        feed.Start();
        feed.BothUp(1);
        int before = feed.Calls.Count;
        StaleOf(feed, 2, Harness.Live, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(live);
        Assert.Equal(new List<int> { 2 }, feed.Resets);
        // the recovery is done while session 2 is still being reset: only the reset holds live back
        feed.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Live));

        // session 1's prematch messages are stale: the net waits, with live not askable for the reset
        int calls = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > calls) == -1,
            "seconds to a request while session 2 is being reset");
        Assert.True(feed.Events.Count == 0, "it waits, with no lagging");
        Assert.False(feed.Machine.Lagging(1));

        // the reset done, live asked for again for session 2; once that is done, the net acts at once
        feed.ResetDone();
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        int after = feed.Calls.Count;
        Assert.True(
            Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > after) == 1,
            "seconds to the net's request: stale all along, with no backoff of its own");
        Assert.True(feed.Calls.Count == after + 2, "both producers asked for");
    }

    [Fact]
    public void AnEventRecoveryAskedForWhileAResetIsUnderWayGoesOutOnceItIsDone()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);

        var reply = feed.RecoverEvent(Harness.Live);
        Assert.True(feed.Calls.Count == before + 2, "its snapshot could go to either channel");
        feed.ResetDone();
        var eventCall = feed.Calls.OfType<IOutbox.Call.Event>().First();
        feed.Accept(eventCall);
        Assert.Equal(eventCall.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        feed.Machine.SnapshotComplete(1, Harness.Live, eventCall.RequestId);
        Assert.Equal(
            "event recovery " + eventCall.RequestId + " of " + Harness.Match + " completed",
            feed.Events[^1]);
    }

    [Fact]
    public void DeferredEventRecoveriesCountAgainstTheCap()
    {
        Harness feed = ResetUnderWay();
        int calls = feed.Calls.Count;
        for (int i = 0; i < 128; i++)
        {
            Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        }

        var over = feed.RecoverEvent(Harness.Live);
        Assert.True(over.Task.IsCompleted, "the 129th, refused");
        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(over));
        Assert.Equal(1, feed.Counters.EventRefused());
        Assert.True(feed.Calls.Count == calls, "all of them wait for the reset");
    }

    [Fact]
    public void DeferredEventRecoveriesCountAgainstTheCapOfTheirOwnProducer()
    {
        Harness feed = ResetUnderWay();
        int calls = feed.Calls.Count;
        for (int i = 0; i < 128; i++)
        {
            Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        }

        var pre = feed.RecoverEvent(Harness.Pre);
        Assert.False(pre.Task.IsCompleted, "the prematch producer has its own cap");
        Assert.Equal(0, feed.Counters.EventRefused());

        var over = feed.RecoverEvent(Harness.Live);
        Assert.True(over.Task.IsCompleted, "the 129th of the live producer, refused");
        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(over));
        Assert.Equal(1, feed.Counters.EventRefused());
        Assert.True(feed.Calls.Count == calls, "all of them wait for the reset");
    }

    [Fact]
    public void ADeferredEventRecoveryGoesOutWhenTheResettingSessionCloses()
    {
        Harness feed = ResetUnderWay();
        // a session that stays: with none left to receive it, the request would be refused instead
        feed.Open(2, MessageInterest.AllMessages);
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        feed.Close(1);
        Assert.IsType<IOutbox.Call.Event>(feed.Calls[^1]);
    }

    [Fact]
    public void ADeferredEventRecoveryIsRefusedWhenTheResettingSessionWasTheLastToReceiveIt()
    {
        Harness feed = ResetUnderWay();
        var reply = feed.RecoverEvent(Harness.Live);
        Assert.False(reply.Task.IsCompleted);
        int calls = feed.Calls.Count;

        feed.Close(1);

        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(reply));
        Assert.True(feed.Calls.Count == calls, "nothing sent");
        Assert.Equal(1, feed.Counters.EventRefused());
    }

    [Fact]
    public void ADeferredEventRecoveryGoesOutWhenTheResetIsTurnedAway()
    {
        Harness feed = ResetUnderWay();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        feed.ResetRefused();
        Assert.Single(feed.Calls.OfType<IOutbox.Call.Event>());
    }

    [Fact]
    public void ADeferredEventRecoveryExpiresAsOneAskedForWould()
    {
        Harness feed = ResetUnderWay();
        var reply = feed.RecoverEvent(Harness.Live);
        feed.Advance(TimeSpan.FromHours(6));
        Assert.False(reply.Task.IsCompleted, "at the maximum recovery time");
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(reply.Task.IsCompleted);
        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(reply));
        Assert.Equal(1, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
        feed.ResetDone();
        Assert.DoesNotContain(feed.Calls, call => call is IOutbox.Call.Event);
    }

    [Fact]
    public void ExpiredDeferredEventRecoveriesFreeTheirPlaces()
    {
        Harness feed = ResetUnderWay();
        for (int i = 0; i < 128; i++)
        {
            Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        }

        feed.Advance(TimeSpan.FromHours(6) + TimeSpan.FromSeconds(1));
        Assert.Equal(128, feed.Counters.EventExpired());
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        Assert.Equal(0, feed.Counters.EventRefused());
        feed.ResetDone();
        Assert.Single(feed.Calls.OfType<IOutbox.Call.Event>());
    }

    [Fact]
    public void ClosingAnswersADeferredEventRecoveryNull()
    {
        Harness feed = ResetUnderWay();
        var reply = feed.RecoverEvent(Harness.Live);
        feed.Machine.Close();
        var answer = Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(reply));
        Assert.Equal("the recovery actor is closed", answer.Reason);
    }

    /// <summary>
    /// The reset's report is among the facts the actor finishes as it closes, when no request goes out any more: the
    /// event recovery that waited for it is not begun, and its caller hears a refusal, not a failed recovery.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AResetReportedOnceTheOutboxClosedBeginsNoDeferredEventRecovery(bool made)
    {
        Harness feed = ResetUnderWay();
        var reply = feed.RecoverEvent(Harness.Live);
        feed.Machine.Closing();
        feed.OutboxClosed = true;
        if (made)
        {
            feed.ResetDone();
        }
        else
        {
            feed.ResetRefused();
        }

        Assert.DoesNotContain(feed.Calls, call => call is IOutbox.Call.Event);
        // counted when it is asked for, whether or not the request goes out
        Assert.Equal(1, feed.Counters.EventRequested());
        Assert.Equal(0, feed.RecoveryStatuses.Size());
        feed.Machine.Close();
        Assert.Equal(0, feed.RecoveryStatuses.Size());
        Assert.Single(feed.Replied);
        var answer = Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(reply));
        Assert.Equal("the recovery actor is closed", answer.Reason);
    }

    /// <summary>While the feed closes its sessions the actor still runs and sends: the one that waited goes out.</summary>
    [Fact]
    public void AResetReportedWhileTheClosingFeedsActorStillRunsSendsTheDeferredEventRecovery()
    {
        Harness feed = ResetUnderWay();
        var reply = feed.RecoverEvent(Harness.Live);
        feed.Machine.Closing();
        feed.ResetDone();
        Assert.Single(feed.Calls.OfType<IOutbox.Call.Event>());
        feed.Machine.Close();
        var answer = Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(reply));
        Assert.Equal(EventRecoveryStatuses.FeedClosed, answer.Reason);
    }

    /// <summary>
    /// A reset that replaced the session's queue, left unhandled at the close, needs nothing taken back for itself:
    /// the gaps of its lanes were opened from where the loss starts as the reset was made, and a session whose reset
    /// is under way takes no completion that could move its checkpoint on meanwhile. The point is no later than
    /// handling the reset makes it.
    /// </summary>
    [Fact]
    public void AReplacedResetLeftUnhandledAtTheCloseLeavesThePointNoLaterThanHandlingIt()
    {
        Harness handled = ResetUnderWay();
        handled.Machine.PublishResumePoints();
        handled.Machine.Closing();
        handled.ResetDone();
        Harness left = ResetUnderWay();
        left.Machine.PublishResumePoints();
        left.Machine.Closing();
        left.Machine.UnhandledAtClose(new Dictionary<long, long>());

        foreach (long producer in new[] { Harness.Pre, Harness.Live })
        {
            var handledPoint = handled.TimestampForRecovery(producer);
            // read as the actor leaves it: nothing publishes after the fallback
            var leftPoint = left.Producers.GetProducer(producer)!.GetTimestampForRecovery();
            Assert.NotNull(leftPoint);
            Assert.NotNull(handledPoint);
            Assert.True(leftPoint.Value <= handledPoint.Value);
        }
    }

    [Fact]
    public void AnAcceptanceHandledAfterTheFeedBeganToCloseMakesNoReset()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(pre);

        feed.Machine.Closing();
        feed.Accept(live);
        // a reset at shutdown drops what the shutdown settles
        Assert.Empty(feed.Resets);
        // the net waits, as after a refusal
        Assert.Equal(
            (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds,
            feed.Machine.ResetBackoffLeft(1));
        // no failed request to report
        Assert.Empty(feed.Events);
        Assert.Equal(0, feed.Counters.ResetRequestsFailed());
    }

    [Fact]
    public void AStaleSampleHandledAfterTheFeedBeganToCloseAsksForNothing()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(55), () => false);
        // the window is not over yet
        Assert.Equal(before, feed.Calls.Count);

        feed.Machine.Closing();
        // seconds to a request: none comes
        Assert.Equal(-1, Stale(feed, 1, Old, TimeSpan.FromMinutes(3), () => feed.Calls.Count > before));
        // a reset at shutdown drops what the shutdown settles
        Assert.Equal(before, feed.Calls.Count);
        Assert.Empty(feed.Resets);
        Assert.Empty(feed.Events);
        Assert.False(feed.Machine.Lagging(1));
    }

    [Fact]
    public void AProducerDownForAResetWithNothingLeftIsNotBroughtUpWhileTheFeedIsClosing()
    {
        Harness feed = LiveDownForAResetWithNothingLeftToWaitFor();
        feed.Machine.Closing();
        feed.Producers.SetProducerState(Harness.Live, true);
        // its first alive since it was enabled, which alone would let the tick bring it up
        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
    }
}
