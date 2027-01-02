using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// Durations run on the monotonic clock, what is published on the wall one. The machine here has a
/// wall clock and a monotonic one the test moves apart, the two starting at different numbers: a
/// step of the wall clock, forward or back, must neither fire a deadline nor hold one back, and
/// the monotonic clock moving past a limit, the wall one standing still, must fire it.
/// </summary>
public partial class RecoveryClockTest
{
    private static readonly TimeSpan LateBy = TimeSpan.FromSeconds(25);

    private readonly Harness feed = new(Harness.Settings(), true);

    /// <summary>The monotonic seconds <see cref="MonoSecond()"/> has moved, for the alives' pace.</summary>
    private long _seconds;

    // ---- inactivity

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void AStepOfTheWallClockMovesNoProducerDownAndTheMonotonicOneDoes(long step)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int statuses = feed.Statuses.Count;
        int asked = feed.Calls.Count;

        feed.StepWall(TimeSpan.FromSeconds(step));
        Assert.True(feed.Statuses.Count == statuses, "status changes after the step");
        Assert.True(feed.Calls.Count == asked, "requests after the step");
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));

        feed.AdvanceMono(TimeSpan.FromSeconds(20));
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre), "at the maximum inactivity");
        feed.AdvanceMono(TimeSpan.FromSeconds(1));
        Assert.Equal(StatusCause.AliveIntervalViolation, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void TheInactivityOfAProducerThatNeverSentAnAliveCountsFromTheStartOnTheMonotonicClock(long step)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();

        feed.StepWall(TimeSpan.FromSeconds(step));
        Assert.Empty(feed.Statuses);
        feed.AdvanceMono(TimeSpan.FromSeconds(20));
        Assert.Empty(feed.Statuses);
        feed.AdvanceMono(TimeSpan.FromSeconds(1));
        Assert.Equal(
            new[] { StatusCause.AliveIntervalViolation, StatusCause.AliveIntervalViolation },
            feed.Statuses.Select(change => change.Cause));
    }

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void ASessionsQuietIsMeasuredOnTheMonotonicClock(long step)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);

        feed.StepWall(TimeSpan.FromSeconds(step));
        Assert.NotEqual(StatusCause.ProcessingDelay, feed.LastStatus(Harness.Pre)!.Cause);
        for (int second = 0; second < 20; second++)
        {
            MonoSecond();
        }

        Assert.False(feed.Producers.IsProducerDown(Harness.Pre), "20 seconds after the last message");
        MonoSecond();
        Assert.Equal(StatusCause.ProcessingDelay, feed.LastStatus(Harness.Pre)!.Cause);
    }

    [Theory]
    [InlineData(-30L, 18L, true)]
    [InlineData(30L, 25L, false)]
    public void AStepOfTheWallClockBetweenTwoAlivesLeavesTheAliveIntervalTheOffsetsFreshnessCountsOn(
        long step, long probe, bool delayed)
    {
        var feed = new Harness(Harness.Settings(TimeSpan.FromSeconds(60)), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        // ten seconds between the alives on the monotonic clock, whatever the wall one says
        feed.AdvanceMono(TimeSpan.FromSeconds(10));
        feed.StepWall(TimeSpan.FromSeconds(step));
        feed.Alive(Harness.Pre);
        feed.AdvanceMono(TimeSpan.FromSeconds(probe));
        // 90 s old by the producer's clock, over the maximum inactivity, when its offset is fresh: it is
        // fresh for two alive intervals, which stay the 10 s that were measured
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(90));
        feed.Machine.Tick();
        Assert.True(
            feed.Producers.IsProducerDown(Harness.Pre) == delayed,
            "down for the session's delay, " + probe + " s after the alive");
    }

    // ---- a step after the offset was measured

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void AMessageTakenAfterAStepOfTheWallClockIsNotAgedByTheStepBeforeTheNextAliveMeasuresTheOffset(long step)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);

        feed.StepWall(TimeSpan.FromSeconds(step));
        // the producer's clock did not move: its message, taken now, is as old as it was sent. A session's
        // copy of an alive is handled before the alive channel's copy measures the offset anew
        long producerNow = feed.Now() - TimeSpan.FromSeconds(step).Ticks / TimeSpan.TicksPerMillisecond;
        feed.Machine.SessionAlive(1, Harness.Pre, producerNow, feed.FeedClock.Stamp(), true);
        feed.Machine.Processed(1, Harness.Live, producerNow, feed.FeedClock.Stamp(), 0);
        feed.Machine.Tick();

        Assert.False(feed.Producers.IsProducerDown(Harness.Pre), "producer 1 after an alive");
        Assert.False(feed.Producers.IsProducerDown(Harness.Live), "producer 2 after a message");
        Assert.DoesNotContain(feed.Statuses, change => change.Cause == StatusCause.ProcessingDelay);
    }

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void AMessageThatIsReallyLateIsLateAfterAStepOfTheWallClockToo(long step)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);

        feed.StepWall(TimeSpan.FromSeconds(step));
        long producerNow = feed.Now() - TimeSpan.FromSeconds(step).Ticks / TimeSpan.TicksPerMillisecond;
        feed.Machine.Processed(
            1,
            Harness.Pre,
            producerNow - TimeSpan.FromSeconds(25).Ticks / TimeSpan.TicksPerMillisecond,
            feed.FeedClock.Stamp(),
            0);
        feed.Machine.Tick();

        Assert.True(feed.Producers.IsProducerDown(Harness.Pre), "25 s old, over the 20 s limit");
        Assert.Equal(StatusCause.ProcessingDelay, feed.LastStatus(Harness.Pre)!.Cause);
    }

    [Theory]
    [InlineData(900L, true)]
    [InlineData(1100L, false)]
    public void AMovementOfTheWallClockUnderASecondIsNotAStepAndOneOverItIs(long millis, bool delayed)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);

        feed.StepWall(TimeSpan.FromMilliseconds(millis));
        // 19.5 s old by the producer's clock: 20.4 s as the unmoved offset reads it, over the limit
        long producerNow = feed.Now() - millis;
        feed.Machine.Processed(1, Harness.Pre, producerNow - 19_500, feed.FeedClock.Stamp(), 0);
        feed.Machine.Tick();

        Assert.Equal(delayed, feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void AResumePointIsCappedAtTheProducersNowWhateverTheWallClockStepped(long step)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);

        feed.StepWall(TimeSpan.FromSeconds(step));
        long producerNow = feed.Now() - TimeSpan.FromSeconds(step).Ticks / TimeSpan.TicksPerMillisecond;
        feed.Machine.Processed(
            1,
            Harness.Pre,
            producerNow + TimeSpan.FromSeconds(10).Ticks / TimeSpan.TicksPerMillisecond,
            feed.FeedClock.Stamp(),
            0);
        feed.Machine.Processed(
            1,
            Harness.Live,
            producerNow + TimeSpan.FromSeconds(10).Ticks / TimeSpan.TicksPerMillisecond,
            feed.FeedClock.Stamp(),
            0);

        // no later than the SDK's clock either: a wall clock stepped back reads a producer ahead of it
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(Math.Min(producerNow, feed.Now())),
            feed.TimestampForRecovery(Harness.Pre));
    }

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void ARecoveryAskedForAfterAStepOfTheWallClockStartsAWindowBackFromTheProducersNow(long step)
    {
        long window = (long)TimeSpan.FromDays(3).TotalMilliseconds;
        // the client's start is inside the producer's stateful window by two seconds, and outside it by the time
        // the second request goes out five seconds on
        long edge = (long)RecoveryMachine.WindowEdgeMargin.TotalMilliseconds;
        long from = feed.Now() - window + 2_000;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        IOutbox.Call.Snapshot first = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), first.After);
        feed.Refuse(first);
        int asked = feed.Snapshots(Harness.Pre).Count;

        // the step, and the backoff of the second request on both clocks, with no alive to measure the
        // offset anew: the producer's clock has not stepped, so its now is the SDK's less the step
        feed.StepWall(TimeSpan.FromSeconds(step));
        feed.Advance(TimeSpan.FromSeconds(5));

        Assert.True(feed.Snapshots(Harness.Pre).Count == asked + 1, "asked for again");
        long producerNow = feed.Now() - TimeSpan.FromSeconds(step).Ticks / TimeSpan.TicksPerMillisecond;
        Assert.True(
            feed.LastSnapshot(Harness.Pre).After == DateTimeOffset.FromUnixTimeMilliseconds(producerNow - window + edge),
            "the start of the window, and the edge's margin");
    }

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void TheInitialSnapshotIntervalCountsBackFromTheWallClockWhateverTheMonotonicOneSays(long minutes)
    {
        var feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(10)), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.StepWall(TimeSpan.FromMinutes(minutes));
        feed.Start();
        long boundary = feed.Now() - (long)TimeSpan.FromMinutes(10).TotalMilliseconds;

        feed.Alive(Harness.Pre);

        Assert.True(
            feed.LastSnapshot(Harness.Pre).After == DateTimeOffset.FromUnixTimeMilliseconds(boundary),
            "the interval before the start, by the wall clock");
    }

    // ---- the deadlines of a recovery

    [Theory]
    [InlineData(600L)]
    [InlineData(-600L)]
    public void TheDeadlineForASnapshotCompleteCountsOnTheMonotonicClock(long step)
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        IOutbox.Call.Snapshot recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);

        feed.StepWall(TimeSpan.FromSeconds(step));
        Assert.Equal(0, feed.Counters.TimedOut());
        Assert.Equal(recovery.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        MonoSeconds(300);
        Assert.Equal(0, feed.Counters.TimedOut());
        MonoSecond();
        Assert.Equal(1, feed.Counters.TimedOut());
        Assert.True(feed.Snapshots(Harness.Pre).Count == 1, "not asked for again before its backoff");
    }

    [Theory]
    [InlineData(600L)]
    [InlineData(-600L)]
    public void WhatAHeardSnapshotPutsOffIsCountedOnTheMonotonicClock(long step)
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        IOutbox.Call.Snapshot recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        MonoSeconds(240);
        feed.Machine.Processed(1, Harness.Pre, feed.Now(), feed.FeedClock.Stamp(), recovery.RequestId);

        feed.StepWall(TimeSpan.FromSeconds(step));
        MonoSeconds(300);
        Assert.Equal(0, feed.Counters.TimedOut());
        MonoSecond();
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    [Theory]
    [InlineData(600L)]
    [InlineData(-600L)]
    public void TheMaximumRecoveryTimeCountsOnTheMonotonicClock(long step)
    {
        var feed = new Harness(Harness.Settings(TimeSpan.FromMinutes(10), TimeSpan.FromHours(1)), true);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        IOutbox.Call.Snapshot recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);

        feed.StepWall(TimeSpan.FromSeconds(step));
        Assert.Equal(0, feed.Counters.TimedOut());
        for (int second = 1; second <= 600; second++)
        {
            MonoSecond(feed);
        }

        Assert.Equal(0, feed.Counters.TimedOut());
        MonoSecond(feed);
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void AFailedRecoveryIsAskedForAgainAfterItsBackoffOnTheMonotonicClock(long step)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        int asked = feed.Snapshots(Harness.Pre).Count;

        feed.StepWall(TimeSpan.FromSeconds(step));
        Assert.True(feed.Snapshots(Harness.Pre).Count == asked, "after the step");
        feed.AdvanceMono(TimeSpan.FromSeconds(4));
        Assert.True(feed.Snapshots(Harness.Pre).Count == asked, "before the first backoff of 5 s");
        feed.AdvanceMono(TimeSpan.FromSeconds(1));
        Assert.True(feed.Snapshots(Harness.Pre).Count == asked + 1, "after it");
    }

    [Theory]
    [InlineData(660L)]
    [InlineData(-660L)]
    public void ASpentCapIsReArmedAfterTheCooldownOnTheMonotonicClock(long step)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        foreach (long pause in new long[] { 5, 10, 20 })
        {
            feed.Refuse(feed.LastSnapshot(Harness.Pre));
            feed.RunWithAlives(TimeSpan.FromSeconds(pause));
        }

        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        Assert.Equal(StatusCause.RecoveryFailed, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);

        feed.StepWall(TimeSpan.FromSeconds(step));
        Assert.True(feed.Snapshots(Harness.Pre).Count == 4, "after the step");
        feed.RunWithAlives(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        Assert.True(feed.Snapshots(Harness.Pre).Count == 4, "during the cool-down");
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.True(feed.Snapshots(Harness.Pre).Count == 5, "re-armed by the cool-down");
    }

    // ---- event recoveries

    [Theory]
    [InlineData(600L)]
    [InlineData(-600L)]
    public void TheSilenceDeadlineOfAnEventRecoveryCountsOnTheMonotonicClock(long step)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        feed.Accept(feed.Calls[^1]);

        feed.StepWall(TimeSpan.FromSeconds(step));
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.AdvanceMono(feed.ConfiguredSettings.SnapshotCompleteTimeout);
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.AdvanceMono(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Theory]
    [InlineData(7_200L)]
    [InlineData(-7_200L)]
    public void TheMaximumRecoveryTimeOfAnEventRecoveryCountsOnTheMonotonicClock(long step)
    {
        var feed = new Harness(Harness.Settings(TimeSpan.FromMinutes(10), TimeSpan.FromHours(1)), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Live);

        feed.StepWall(TimeSpan.FromSeconds(step));
        Assert.False(reply.Task.IsCompleted);
        feed.AdvanceMono(TimeSpan.FromMinutes(10));
        Assert.False(reply.Task.IsCompleted);
        feed.AdvanceMono(TimeSpan.FromSeconds(1));
        Assert.True(reply.Task.IsCompleted);
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Theory]
    [InlineData(7_200L)]
    [InlineData(-7_200L)]
    public void ADeferredEventRecoveryExpiresOnTheMonotonicClock(long step)
    {
        var feed = new Harness(Harness.Settings(TimeSpan.FromMinutes(10), TimeSpan.FromHours(1)), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelLost(1);
        var reply = feed.RecoverEvent(Harness.Live);
        Assert.False(reply.Task.IsCompleted);

        feed.StepWall(TimeSpan.FromSeconds(step));
        Assert.False(reply.Task.IsCompleted);
        feed.AdvanceMono(TimeSpan.FromMinutes(10));
        Assert.False(reply.Task.IsCompleted);
        feed.AdvanceMono(TimeSpan.FromSeconds(1));
        Assert.True(reply.Task.IsCompleted);
        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(reply));
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void TheSnapshotOfAnEventRecoveryAskedForEarlierIsAheadOfOneAskedForAfterItWhateverTheWallClockDid()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call earlier = feed.Calls[^1];
        feed.Accept(earlier);
        feed.AdvanceMono(TimeSpan.FromSeconds(1));
        // the wall clock stepped back between the two: the later one is stamped earlier on it
        feed.StepWall(TimeSpan.FromSeconds(-30));
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call later = feed.Calls[^1];
        feed.Accept(later);
        feed.AdvanceMono(TimeSpan.FromMinutes(4));
        feed.Machine.Processed(1, Harness.Live, feed.Now(), feed.FeedClock.Stamp(), earlier.RequestId);
        feed.AdvanceMono(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        // five minutes after the later one was accepted: it is behind the snapshot that came
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.AdvanceMono(TimeSpan.FromMinutes(4));
        // five minutes after it
        Assert.Equal(2, feed.Counters.EventExpired());
    }

    // ---- what is heard against a request

    /// <summary>What a request is, for the message that is heard against it.</summary>
    public enum Request
    {
        /// <summary>A recovery of the producer, asked for again after its backoff.</summary>
        Snapshot,

        Event
    }

    public static IEnumerable<object[]> EveryRequestStepAndMessage()
    {
        foreach (Request request in Enum.GetValues<Request>())
        {
            foreach (long step in new[] { 30L, -30L })
            {
                foreach (bool before in new[] { true, false })
                {
                    foreach (bool live in new[] { true, false })
                    {
                        yield return new object[] { request, step, before, live };
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(EveryRequestStepAndMessage))]
    public void AMessageGeneratedBeforeARequestPutsOffItsDeadlineAndOneGeneratedWithItDoesNotWhateverTheWallClockStepped(
        Request request, long step, bool before, bool live)
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        // asked for after the step, with no alive since to measure the offset anew
        long requestedAt = Ask(request, step);
        Func<bool> expired =
            () => (request == Request.Snapshot ? feed.Counters.TimedOut() : feed.Counters.EventExpired()) > 0;

        MonoSeconds(10);
        long generatedAt = before ? requestedAt - 1 : requestedAt;
        if (live)
        {
            feed.Machine.Processed(1, Harness.Pre, generatedAt, feed.FeedClock.Stamp(), 0);
        }
        else
        {
            feed.Machine.SessionAlive(1, Harness.Pre, generatedAt, feed.FeedClock.Stamp(), true);
        }

        MonoSeconds(290);
        // at the deadline of its request
        Assert.False(expired());
        MonoSeconds(5);
        // five seconds past it: put off by a message generated before the request, not by one with it
        Assert.Equal(!before, expired());
        if (before)
        {
            MonoSeconds(6);
            // past the put-off deadline
            Assert.True(expired());
        }
    }

    /// <summary>
    /// The request, accepted, after a step of the wall clock by <paramref name="step"/> seconds, with nothing
    /// to measure the producer's offset since the step.
    /// </summary>
    /// <returns>the producer's now by its clock, as the request is stamped with</returns>
    private long Ask(Request request, long step)
    {
        switch (request)
        {
            case Request.Snapshot:
                var first = feed.LastSnapshot(Harness.Pre);
                feed.Refuse(first);
                feed.StepWall(TimeSpan.FromSeconds(step));
                feed.Advance(TimeSpan.FromSeconds(5));
                var again = feed.LastSnapshot(Harness.Pre);
                // asked for again
                Assert.NotEqual(first.RequestId, again.RequestId);
                feed.Accept(again);
                break;
            case Request.Event:
                feed.StepWall(TimeSpan.FromSeconds(step));
                Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
                feed.Accept(feed.Calls[^1]);
                break;
        }

        return feed.Now() - (long)TimeSpan.FromSeconds(step).TotalMilliseconds;
    }

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void ARecoveryAskedForAfterAStepOfTheWallClockMovesTheCheckpointToTheProducersNowAtTheRequest(long step)
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first);
        feed.StepWall(TimeSpan.FromSeconds(step));
        feed.Advance(TimeSpan.FromSeconds(5));
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, again.RequestId);
        feed.Accept(again);
        long requestedAt = feed.Now() - (long)TimeSpan.FromSeconds(step).TotalMilliseconds;
        // the point a request is placed at is no later than the SDK's clock as it goes out either
        long pointAt = Math.Min(requestedAt, feed.Now());
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) < pointAt, "before");

        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);

        Assert.Equal(pointAt, feed.Machine.Checkpoint(1, Harness.Pre));
    }

    [Theory]
    [InlineData(30L, true)]
    [InlineData(30L, false)]
    [InlineData(-30L, true)]
    [InlineData(-30L, false)]
    public void BeforeTheFirstAliveTheProducersNowIsTheSdksWallClockWhateverItStepped(long step, bool before)
    {
        var feed = new Harness(Harness.Settings(TimeSpan.FromHours(6), TimeSpan.FromSeconds(10)), true);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.StepWall(TimeSpan.FromSeconds(step));
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        feed.Accept(feed.Calls[^1]);
        // no alive has measured an offset, so there is none to correct: the producer's clock reads as the SDK's
        long requestedAt = feed.Now();

        feed.Advance(TimeSpan.FromSeconds(4));
        feed.Machine.Processed(1, Harness.Pre, before ? requestedAt - 1 : requestedAt, feed.FeedClock.Stamp(), 0);
        feed.Advance(TimeSpan.FromSeconds(6));
        // at the deadline
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromSeconds(2));
        // two seconds past it: put off by a message generated before the request, not by one with it
        Assert.Equal(before ? 0 : 1, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromSeconds(3));
        // past the put-off deadline
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARecoveryAndAnEventRecoveryAreOrderedByWhenTheyWereAskedForOnTheMonotonicClockWhateverTheWallClockStepped(
        bool recoveryFirst)
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        long earlier;
        if (recoveryFirst)
        {
            feed.Alive(Harness.Pre);
            earlier = feed.LastSnapshot(Harness.Pre).RequestId;
            feed.Accept(feed.LastSnapshot(Harness.Pre));
        }
        else
        {
            Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
            earlier = feed.Calls[^1].RequestId;
            feed.Accept(feed.Calls[^1]);
        }

        MonoSecond();
        // the wall clock stepped back between the two: the later one is stamped earlier on it
        feed.StepWall(TimeSpan.FromSeconds(-30));
        if (recoveryFirst)
        {
            Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
            feed.Accept(feed.Calls[^1]);
        }
        else
        {
            feed.Alive(Harness.Pre);
            feed.Accept(feed.LastSnapshot(Harness.Pre));
        }

        Func<bool> later = () => (recoveryFirst ? feed.Counters.EventExpired() : feed.Counters.TimedOut()) > 0;

        MonoSeconds(239);
        feed.Machine.Processed(1, Harness.Pre, feed.Now(), feed.FeedClock.Stamp(), earlier);
        MonoSeconds(65);
        // five minutes after the later one was asked for: it is behind the snapshot that came
        Assert.False(later());
        MonoSeconds(240);
        // five minutes after that snapshot
        Assert.True(later());
    }

    // ---- the order of a message and of the facts about a recovery

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnAliveIsJoinedOrGivesTheRecoveryUpByWhenItWasReceivedOnTheMonotonicClock(bool receivedBeforeTheAnswer)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Unsubscribed(Harness.Pre);
        IOutbox.Call.Snapshot recovery = feed.LastSnapshot(Harness.Pre);
        long wall = feed.Now();
        long mono = feed.FeedClock.MonoMillis();
        feed.AdvanceMono(TimeSpan.FromSeconds(2));
        feed.Accept(recovery);

        // its wall reading says the opposite of its monotonic one
        var received = receivedBeforeTheAnswer
            ? new Stamp(wall + 60_000, mono + 1_000)
            : new Stamp(wall - 60_000, mono + 3_000);
        feed.Machine.Alive(Harness.Pre, feed.Now(), received, false);
        if (receivedBeforeTheAnswer)
        {
            Assert.True(
                feed.Machine.InFlightRecovery(Harness.Pre) == recovery.RequestId,
                "joined, not given up");
            Assert.Equal(0, feed.Counters.Abandoned());
        }
        else
        {
            Assert.Equal(1, feed.Counters.Abandoned());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnAliveIsJoinedOrGivesTheRetryOfARecoveryUpByWhenItWasReceivedOnTheMonotonicClock(
        bool receivedBeforeTheAnswer)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Unsubscribed(Harness.Pre);
        IOutbox.Call.Snapshot first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first);
        feed.AdvanceMono(TimeSpan.FromSeconds(5));
        IOutbox.Call.Snapshot recovery = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, recovery.RequestId);
        long wall = feed.Now();
        long mono = feed.FeedClock.MonoMillis();
        feed.AdvanceMono(TimeSpan.FromSeconds(2));
        feed.Accept(recovery);

        // its wall reading says the opposite of its monotonic one
        var received = receivedBeforeTheAnswer
            ? new Stamp(wall + 60_000, mono + 1_000)
            : new Stamp(wall - 60_000, mono + 3_000);
        feed.Machine.Alive(Harness.Pre, feed.Now(), received, false);
        if (receivedBeforeTheAnswer)
        {
            Assert.True(
                feed.Machine.InFlightRecovery(Harness.Pre) == recovery.RequestId,
                "joined, not given up");
            Assert.Equal(0, feed.Counters.Abandoned());
            // what the alive told of comes after the retry: one more recovery covers it
            int asked = feed.Snapshots(Harness.Pre).Count;
            feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
            Assert.Equal(asked + 1, feed.Snapshots(Harness.Pre).Count);
            IOutbox.Call.Snapshot next = feed.LastSnapshot(Harness.Pre);
            Assert.NotEqual(recovery.RequestId, next.RequestId);
            Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
            feed.Complete(next, 1);
            Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
            Assert.Equal(asked + 1, feed.Snapshots(Harness.Pre).Count);
        }
        else
        {
            Assert.Equal(1, feed.Counters.Abandoned());
        }
    }

    // ---- what is published

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void WhatIsPublishedFollowsTheWallClockWhateverTheMonotonicOneDoes(long step)
    {
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Start();
        feed.StepWall(TimeSpan.FromSeconds(step));
        long wall = feed.Now();
        feed.Alive(Harness.Pre);
        ProducerView pre = feed.Producers.GetProducer(Harness.Pre)!;
        Assert.True(pre.GetLastMessageTimestamp() == wall, "the last message's timestamp");
        IOutbox.Call.Snapshot recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        Assert.True(pre.GetRecoveryInfo()!.Timestamp == wall, "when the recovery was asked for");
        feed.Complete(recovery, 1);
        Assert.True(feed.LastStatus(Harness.Pre)!.Timestamp == wall, "when the producer came up");

        // on from there the wall clock only moves forward: a producer's last message timestamp never goes back
        feed.StepWall(TimeSpan.FromSeconds(Math.Abs(step)));
        long later = feed.Now();
        // the producer's clock did not step with the SDK's: its now is where the step left it
        long producerNow = later - TimeSpan.FromSeconds(Math.Abs(step)).Ticks / TimeSpan.TicksPerMillisecond;
        feed.Machine.Processed(1, Harness.Pre, producerNow, feed.FeedClock.Stamp(), 0);
        Assert.Equal(later, pre.GetLastMessageTimestamp());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(producerNow), feed.TimestampForRecovery(Harness.Pre));

        feed.StepWall(TimeSpan.FromSeconds(Math.Abs(step)));
        feed.Unsubscribed(Harness.Pre);
        IOutbox.Call.Snapshot again = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(wall), again.After);
        feed.Accept(again);
        Assert.Equal(wall, pre.GetRecoveryInfo()!.After);
        Assert.Equal(feed.Now(), pre.GetRecoveryInfo()!.Timestamp);
        Assert.True(feed.LastStatus(Harness.Pre)!.Timestamp == feed.Now(), "when it went down");
    }

    // ---- a producer clock that steps back, known limits

    /// <summary>The producer's clock steps back 30 s behind the SDK's wall clock: its alives say so.</summary>
    private static void Behind(Harness feed)
    {
        long at = feed.Now() - TimeSpan.FromSeconds(30).Ticks / TimeSpan.TicksPerMillisecond;
        feed.Machine.Alive(Harness.Pre, at, at, feed.FeedClock.Stamp(), true);
    }

    /// <summary>
    /// The producer's clock steps back behind the session's checkpoint, so the recovery of a lost queue asks from the
    /// producer's now, before the checkpoint. This is a known limit when the producer's clock
    /// steps back: the assertions record what the code does, not a wish. Given up or timed out, the retry asks from
    /// no later than the checkpoint, and from later than the first request did by at most the time between the two.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARecoveryCappedAtTheProducersClockIsAskedAgainFromNoLaterThanTheCheckpoint(bool timeout)
    {
        var feed = new Harness(Harness.Settings(), false, 60);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(10));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));
        Behind(feed);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        Behind(feed);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        IOutbox.Call.Snapshot capped = feed.LastSnapshot(Harness.Pre);
        long cappedAfter = capped.After!.Value.ToUnixTimeMilliseconds();
        Assert.True(cappedAfter < checkpoint, "setup: the producer's now, before the checkpoint");
        feed.Accept(capped);
        long askedAt = feed.Now();
        if (!timeout)
        {
            feed.Machine.ChannelLost(1);
            feed.Advance(TimeSpan.FromSeconds(1));
            Behind(feed);
            feed.Machine.ChannelReopened(1);
        }

        int before = feed.Snapshots(Harness.Pre).Count;
        for (int second = 0; second < 1500 && feed.Snapshots(Harness.Pre).Count == before; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            Behind(feed);
        }

        IOutbox.Call.Snapshot retry = feed.LastSnapshot(Harness.Pre);
        Assert.True(retry.RequestId != capped.RequestId, "asked again");
        long retryAfter = retry.After!.Value.ToUnixTimeMilliseconds();
        Assert.True(retryAfter <= checkpoint, "no later than the checkpoint");
        Assert.True(retryAfter > cappedAfter, "later than the first request did");
        Assert.True(retryAfter - cappedAfter <= feed.Now() - askedAt, "by at most the time between the two requests");
    }

    /// <summary>
    /// The producer's clock steps back behind the session's checkpoint, the recovery of a lost queue asks from the
    /// producer's now, and completes while the session is late: the next recovery asks from the lane's gap start, the
    /// checkpoint, not from the earlier start. This is a known limit when the producer's clock
    /// steps back: the assertion records what the code does, not a wish.
    /// </summary>
    [Fact]
    public void ACappedRecoveryThatCompletesWhileTheSessionIsLateIsRepeatedFromTheCheckpoint()
    {
        var feed = new Harness(Harness.Settings(), false, 60);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(10));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));
        Behind(feed);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        Behind(feed);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        IOutbox.Call.Snapshot capped = feed.LastSnapshot(Harness.Pre);
        long cappedAfter = capped.After!.Value.ToUnixTimeMilliseconds();
        Assert.True(cappedAfter < checkpoint, "setup: the producer's now, before the checkpoint");
        feed.Accept(capped);
        // the session is late by the producer's clock, and the recovery completes while it is
        long generated = feed.Now() - TimeSpan.FromSeconds(30).Ticks / TimeSpan.TicksPerMillisecond
            - LateBy.Ticks / TimeSpan.TicksPerMillisecond;
        feed.Machine.Processed(1, Harness.Pre, generated, generated, feed.FeedClock.Stamp(), 0);
        feed.Complete(capped, 1);
        Assert.Equal<long?>(checkpoint, feed.Machine.LateRepeat(1, Harness.Pre));

        // the producer's clock catches up past the checkpoint, the lane still late
        for (int second = 0; second < 40; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            Behind(feed);
        }

        // on time again: the next recovery asks from the lane's gap start, the checkpoint
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.Tick();
        IOutbox.Call.Snapshot next = feed.LastSnapshot(Harness.Pre);
        Assert.True(next.RequestId != capped.RequestId, "asked again");
        long nextAfter = next.After!.Value.ToUnixTimeMilliseconds();
        Assert.True(nextAfter == checkpoint, "the lane's gap start, not the earlier start");
        Assert.True(nextAfter != cappedAfter);
    }

    // ---- helpers

    private void MonoSecond() => MonoSecond(feed);

    /// <summary>
    /// The producers' clock now: the wall clock's reading and what steps of it moved, and the seconds
    /// the monotonic clock has moved since, which the wall clock, standing still here, does not show.
    /// </summary>
    private long ProducerTime(Harness feed) => feed.Now() + _seconds * 1_000;

    /// <summary>One second of the monotonic clock alone, ticked, with both producers' alives every ten.</summary>
    private void MonoSecond(Harness feed)
    {
        feed.AdvanceMono(TimeSpan.FromSeconds(1));
        if (++_seconds % 10 == 0)
        {
            feed.Machine.Alive(Harness.Pre, ProducerTime(feed), feed.FeedClock.Stamp(), true);
            feed.Machine.Alive(Harness.Live, ProducerTime(feed), feed.FeedClock.Stamp(), true);
        }
    }

    private void MonoSeconds(int count)
    {
        for (int second = 0; second < count; second++)
        {
            MonoSecond();
        }
    }

}
