using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The durations of the machine and the actor that run on the monotonic clock, each with the wall clock
/// stepped an hour forward and back: the step moves none of them, and the monotonic clock passing the
/// time does.
/// </summary>
public class RecoveryClockRulesTests
{
    [Fact]
    public void TheOffsetsOfTheMinuteAreMeasuredOnTheMonotonicClockWhateverTheWallClockStepped()
    {
        var feed = new Harness(Harness.Settings(), true, 60);
        long ahead = (long)TimeSpan.FromHours(2).TotalMilliseconds;
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(10));
        long producerNow = feed.Now();
        feed.Machine.Alive(Harness.Pre, producerNow + ahead, producerNow + ahead, feed.FeedClock.Stamp(), true);
        // the wall clock steps an hour on, the monotonic clock goes on
        feed.StepWall(TimeSpan.FromHours(1));
        feed.Advance(TimeSpan.FromSeconds(10));
        producerNow = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Machine.Alive(Harness.Pre, producerNow + ahead, producerNow + ahead, feed.FeedClock.Stamp(), true);
        // session 1 has handled an alive it took just now, which moves no checkpoint
        feed.Machine.SessionAlive(1, Harness.Pre, producerNow + ahead, feed.FeedClock.Stamp(), false);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);

        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(checkpoint),
            feed.LastSnapshot(Harness.Pre).After);
    }

    [Theory]
    [InlineData(3_600_000L)]
    [InlineData(-3_600_000L)]
    public void ADelayRecoverysIntervalIsMeasuredOnTheMonotonicClockWhateverTheWallClockStepped(long step)
    {
        var feed = new Harness(Harness.Settings(), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(25));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        // on time again: the delay recovery goes out and starts the interval
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        long askedAt = feed.FeedClock.MonoMillis();
        long intervalEnd = askedAt + (long)TimeSpan.FromSeconds(60).TotalMilliseconds;
        Assert.True(feed.Machine.DelayNotBefore(Harness.Pre) > askedAt, "the interval is running");
        feed.Refuse(recovery);
        int before = feed.Snapshots(Harness.Pre).Count;

        feed.StepWall(TimeSpan.FromMilliseconds(step));
        long producerNow = feed.Now() - step;
        // keep the lane on time and the producer alive, without reaching the interval
        while (intervalEnd - feed.FeedClock.MonoMillis() > 10_000)
        {
            feed.AdvanceMono(TimeSpan.FromSeconds(10));
            feed.Machine.Alive(Harness.Pre, producerNow, producerNow, feed.FeedClock.Stamp(), true);
            producerNow += 10_000;
            feed.Machine.Processed(
                1, Harness.Pre, producerNow - 1_000, producerNow - 1_000, feed.FeedClock.Stamp(), 0);
        }

        long remaining = intervalEnd - feed.FeedClock.MonoMillis();
        if (remaining > 1)
        {
            feed.AdvanceMono(TimeSpan.FromMilliseconds(remaining - 1));
            feed.Machine.Alive(Harness.Pre, producerNow, producerNow, feed.FeedClock.Stamp(), true);
            feed.Machine.Processed(
                1, Harness.Pre, producerNow - 1_000, producerNow - 1_000, feed.FeedClock.Stamp(), 0);
        }

        Assert.True(feed.Snapshots(Harness.Pre).Count == before, "no request inside the interval");
        feed.AdvanceMono(TimeSpan.FromMilliseconds(1));
        Assert.True(feed.Snapshots(Harness.Pre).Count == before + 1, "asked for again once the interval is over");
    }

    [Theory]
    [InlineData(3_600_000L)]
    [InlineData(-3_600_000L)]
    public void ASecondDelayGapWaitsForTheIntervalOnTheMonotonicClockWhateverTheWallClockStepped(long step)
    {
        var feed = new Harness(Harness.Settings(), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(25));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var first = feed.LastSnapshot(Harness.Pre);
        long askedAt = feed.FeedClock.MonoMillis();
        long intervalEnd = askedAt + (long)TimeSpan.FromSeconds(60).TotalMilliseconds;
        Assert.True(feed.Machine.DelayNotBefore(Harness.Pre) > askedAt, "the interval is running");
        feed.Refuse(first);

        // the lane is late again and on time again before the interval is over
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(25));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.StepWall(TimeSpan.FromMilliseconds(step));
        feed.Advance(TimeSpan.FromSeconds(1));
        long onTime = feed.Now() - step;
        feed.Machine.Processed(
            1, Harness.Pre, onTime - 1_000, onTime - 1_000, feed.FeedClock.Stamp(), 0);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(feed.Machine.Delayed(Harness.Pre), "judged on time again");
        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
        Assert.False(feed.Machine.DelayGapOnly(1, Harness.Pre));

        // once the interval is over, the lane on time again opens its gap and asks
        int before = feed.Snapshots(Harness.Pre).Count;
        long producerNow = feed.Now() - step;
        while (intervalEnd - feed.FeedClock.MonoMillis() > 10_000)
        {
            feed.AdvanceMono(TimeSpan.FromSeconds(10));
            feed.Machine.Alive(Harness.Pre, producerNow, producerNow, feed.FeedClock.Stamp(), true);
            producerNow += 10_000;
            feed.Machine.Processed(
                1, Harness.Pre, producerNow - 1_000, producerNow - 1_000, feed.FeedClock.Stamp(), 0);
        }

        long remaining = intervalEnd - feed.FeedClock.MonoMillis();
        if (remaining > 1)
        {
            feed.AdvanceMono(TimeSpan.FromMilliseconds(remaining - 1));
            feed.Machine.Alive(Harness.Pre, producerNow, producerNow, feed.FeedClock.Stamp(), true);
            feed.Machine.Processed(
                1, Harness.Pre, producerNow - 1_000, producerNow - 1_000, feed.FeedClock.Stamp(), 0);
        }

        Assert.True(feed.Snapshots(Harness.Pre).Count == before, "no gap inside the interval");
        feed.AdvanceMono(TimeSpan.FromMilliseconds(1));
        Assert.True(feed.Snapshots(Harness.Pre).Count == before + 1, "asked for again once the interval is over");
    }

    [Theory]
    [InlineData(3_600_000L)]
    [InlineData(-3_600_000L)]
    public async Task TheActorsTickCountsDeadlinesOnTheMonotonicClockWhateverTheWallClockStepped(long step)
    {
        var clock = new HarnessClock(true);
        RecoverySettings settings = Harness.Settings() with { Tick = TimeSpan.FromMilliseconds(10) };
        await using var harness = new ActorHarness(settings, clock: clock, split: true);
        harness.Open(1, MessageInterest.AllMessages, true);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered)
            {
                answered.TrySetResult();
            }
        };
        harness.StartUp();
        Stamp start = harness.FeedClock.Stamp();
        harness.Actor.Alive(Harness.Pre, start.Wall, start, true);
        await harness.Requests.NextForAsync(Harness.Pre).OrHang("the request");
        await answered.Task.OrHang("the answer");
        await harness.Actor.Barrier().OrHang("the answer handled");

        clock.StepWall(TimeSpan.FromMilliseconds(step));
        for (int i = 0; i < 30; i++)
        {
            clock.AdvanceMono(TimeSpan.FromSeconds(10));
            Stamp alive = harness.FeedClock.Stamp();
            harness.Actor.Alive(Harness.Pre, alive.Wall, alive, true);
            harness.Actor.Wake();
            await harness.Actor.Barrier().OrHang("a tick");
        }

        Assert.Equal(0, harness.Actor.Counters().TimedOut());
        clock.AdvanceMono(TimeSpan.FromMilliseconds(10));
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("the tick past the deadline");
        Assert.Equal(1, harness.Actor.Counters().TimedOut());
    }

    [Fact]
    public void ADeliveryIsOrderedAgainstACompletionByTheMonotonicClockWhateverItsWallReadingSays()
    {
        // taken before the completion on the monotonic clock, though its wall reading is after it
        var before = new Harness(Harness.Settings(), true);
        (long mono, long wall, long checkpoint, long moved) = CompleteMovingCheckpoint(before);
        Stamp early = new(wall + 5_000, mono - 1_000);
        before.Machine.Processed(1, Harness.Pre, wall - 30_000, wall - 30_000, early, 0);
        Assert.Equal<long?>(checkpoint, before.Machine.LateFrom(1, Harness.Pre));

        // taken after the completion on the monotonic clock, though its wall reading is before it
        var after = new Harness(Harness.Settings(), true);
        (mono, wall, checkpoint, moved) = CompleteMovingCheckpoint(after);
        Stamp late = new(wall - 5_000, mono + 1_000);
        after.Machine.Processed(1, Harness.Pre, wall - 30_000, wall - 30_000, late, 0);
        Assert.Equal<long?>(moved, after.Machine.LateFrom(1, Harness.Pre));
    }

    private static (long Mono, long Wall, long Checkpoint, long Moved) CompleteMovingCheckpoint(Harness feed)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        long completedMono = feed.FeedClock.MonoMillis();
        long completedWall = feed.Now();
        feed.Complete(recovery, 1);
        long moved = feed.Machine.Checkpoint(1, Harness.Pre);
        Assert.True(moved > checkpoint, "the completion moved the checkpoint");
        return (completedMono, completedWall, checkpoint, moved);
    }

    [Theory]
    [InlineData(3_600_000L)]
    [InlineData(-3_600_000L)]
    public void WhatACompletedRecoveryOwesIsCountedOnTheMonotonicClockWhateverTheWallClockStepped(long step)
    {
        var feed = new Harness(Harness.Settings(), true);
        feed.Open(1, MessageInterest.PrematchMessagesOnly);
        feed.Open(new SessionInfo(2, MessageInterest.PrematchMessagesOnly, false));
        feed.Open(new SessionInfo(3, MessageInterest.PrematchMessagesOnly, false));
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.LiveMessage(3, Harness.Pre, TimeSpan.Zero);
        long lostAt = feed.Machine.Checkpoint(2, Harness.Pre);
        Assert.Equal(lostAt, feed.Machine.Checkpoint(3, Harness.Pre));
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lostAt), recovery.After);
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.LiveMessage(3, Harness.Pre, TimeSpan.Zero);
        long moved = feed.Machine.Checkpoint(2, Harness.Pre);
        Assert.True(moved > lostAt);
        Assert.Equal(moved, feed.Machine.Checkpoint(3, Harness.Pre));

        // the wall clock steps an hour either way, and the recovery completes without sessions 2 and 3's snapshot complete
        feed.StepWall(TimeSpan.FromMilliseconds(step));
        long producerNow = feed.Now() - step;
        feed.Machine.Alive(Harness.Pre, producerNow, producerNow, feed.FeedClock.Stamp(), true);
        feed.Complete(recovery, 1);

        // session 2 takes a late delivery before what is owed is passed: its start is the recovery's
        Stamp before = feed.FeedClock.Stamp();
        feed.Machine.Processed(2, Harness.Pre, producerNow - 25_000, producerNow - 25_000, before, 0);
        Assert.Equal<long?>(lostAt, feed.Machine.LateFrom(2, Harness.Pre));

        // twenty-one seconds on, session 3 takes a message past what is owed: its start is its own checkpoint
        feed.Clock.Advance(TimeSpan.FromSeconds(21));
        long producerLater = producerNow + 21_000;
        feed.Machine.Alive(Harness.Pre, producerLater, producerLater, feed.FeedClock.Stamp(), true);
        feed.Machine.Processed(3, Harness.Pre, producerLater, producerLater, feed.FeedClock.Stamp(), 0);
        long own = feed.Machine.Checkpoint(3, Harness.Pre);
        Assert.True(own >= moved);
        Stamp after = feed.FeedClock.Stamp();
        feed.Machine.Processed(3, Harness.Pre, producerLater - 25_000, producerLater - 25_000, after, 0);
        Assert.Equal<long?>(own, feed.Machine.LateFrom(3, Harness.Pre));
    }

    [Theory]
    [InlineData(3_600_000L)]
    [InlineData(-3_600_000L)]
    public void TheDeadlineRefreshedByASnapshotCompleteCountsOnTheMonotonicClockWhateverTheWallClockStepped(long step)
    {
        var feed = new Harness(Harness.Settings(), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        // a hundred seconds in, session 1 has it: the five minutes count anew for session 2
        for (int i = 0; i < 10; i++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
        }

        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        feed.StepWall(TimeSpan.FromMilliseconds(step));
        long producerNow = feed.Now() - step;
        for (int i = 0; i < 30; i++)
        {
            feed.AdvanceMono(TimeSpan.FromSeconds(10));
            feed.Machine.Alive(Harness.Pre, producerNow, producerNow, feed.FeedClock.Stamp(), true);
            producerNow += 10_000;
        }

        Assert.Equal(0, feed.Counters.TimedOut());
        feed.AdvanceMono(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, feed.Counters.TimedOut());
    }

    [Theory]
    [InlineData(3_600_000L)]
    [InlineData(-3_600_000L)]
    public void ALateDeliveryIsJudgedOnTheMonotonicClockWhateverTheWallClockStepped(long step)
    {
        var feed = new Harness(Harness.Settings(), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.StepWall(TimeSpan.FromMilliseconds(step));
        long producerNow = feed.Now() - step;
        feed.Machine.Alive(Harness.Pre, producerNow, producerNow, feed.FeedClock.Stamp(), true);
        feed.Machine.Processed(
            1, Harness.Pre, producerNow - 25_000, producerNow - 25_000, feed.FeedClock.Stamp(), 0);
        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
    }

    [Fact]
    public void TheCheckpointIsTakenFromTheWallClockWhateverTheMonotonicOneSays()
    {
        var feed = new Harness(Harness.Settings(), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.StepWall(TimeSpan.FromHours(1));
        feed.Advance(TimeSpan.FromSeconds(10));
        long producerNow = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Machine.Alive(Harness.Pre, producerNow, producerNow, feed.FeedClock.Stamp(), true);
        feed.Machine.Processed(1, Harness.Pre, producerNow, producerNow, feed.FeedClock.Stamp(), 0);
        Assert.Equal(producerNow, feed.Machine.Checkpoint(1, Harness.Pre));

        // a mark ahead of the wall clock counts up to it only
        feed.Machine.Processed(1, Harness.Pre, producerNow, feed.Now() + 5_000, feed.FeedClock.Stamp(), 0);
        Assert.Equal(feed.Now(), feed.Machine.Checkpoint(1, Harness.Pre));
    }

    /// <summary>A stamp of 0 or less is no time: whatever its mark, it moves no checkpoint and says nothing of lateness.</summary>
    [Theory]
    [InlineData(0L)]
    [InlineData(-3_600_000L)]
    public void AMessageStampedNoPositiveTimeMovesNoCheckpointAndIsNoSample(long generatedAt)
    {
        var feed = new Harness(Harness.Settings(), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));

        feed.Machine.Processed(1, Harness.Pre, generatedAt, feed.Now(), feed.FeedClock.Stamp(), 0);
        feed.Machine.Tick();
        Assert.Equal(checkpoint, feed.Machine.Checkpoint(1, Harness.Pre));
        Assert.Null(feed.Machine.LateFrom(1, Harness.Pre));
        Assert.False(feed.Machine.Delayed(Harness.Pre));

        // one with a time, as late as it takes, does both
        feed.Machine.Processed(1, Harness.Pre, feed.Now() - 25_000, feed.Now(), feed.FeedClock.Stamp(), 0);
        feed.Machine.Tick();
        Assert.Equal(feed.Now(), feed.Machine.Checkpoint(1, Harness.Pre));
        Assert.Equal<long?>(checkpoint, feed.Machine.LateFrom(1, Harness.Pre));
        Assert.True(feed.Machine.Delayed(Harness.Pre));
    }

    [Theory]
    [InlineData(3_600_000L)]
    [InlineData(-3_600_000L)]
    public void TheTimeSpentOnReplayedMessagesIsMeasuredOnTheMonotonicClockWhateverTheWallClockStepped(long step)
    {
        var feed = new Harness(Harness.Settings(), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        // ten seconds of replay on the session, each message handled for a second
        for (int second = 0; second < 10; second++)
        {
            Stamp taken = feed.FeedClock.Stamp();
            long generated = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
            feed.Machine.Processed(
                1, Harness.Live, generated, generated, taken, RecoveryMachine.NewestQueue, 1, taken.Mono + 1_000);
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        feed.Alive(Harness.Pre);
        long producerNow = feed.Now();
        feed.StepWall(TimeSpan.FromMilliseconds(step));
        feed.Machine.Alive(Harness.Pre, producerNow, producerNow, feed.FeedClock.Stamp(), true);
        // 25 s late, 10 s of it excused by the replay: 15 s, within the 20 s limit
        Stamp late = feed.FeedClock.Stamp();
        feed.Machine.Processed(1, Harness.Pre, producerNow - 25_000, producerNow - 25_000, late, 0);
        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
        Assert.False(feed.Machine.GenuinelyLate(1, Harness.Pre));
    }

    [Theory]
    [InlineData(3_600_000L)]
    [InlineData(-3_600_000L)]
    public void AQuietSpellsGenuineTimeIsMeasuredOnTheMonotonicClockWhateverTheWallClockStepped(long step)
    {
        var feed = new Harness(Harness.Settings(), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        // ten seconds of replay on the session, which excuse ten seconds of the silence
        for (int second = 0; second < 10; second++)
        {
            Stamp taken = feed.FeedClock.Stamp();
            long generated = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
            feed.Machine.Processed(
                1, Harness.Live, generated, generated, taken, RecoveryMachine.NewestQueue, 1, taken.Mono + 1_000);
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        long producerNow = feed.Now();
        feed.StepWall(TimeSpan.FromMilliseconds(step));
        feed.Machine.Alive(Harness.Pre, producerNow, producerNow, feed.FeedClock.Stamp(), true);
        // 25 s of silence on the monotonic clock, 10 s excused: 15 s, within the 20 s limit
        feed.AdvanceMono(TimeSpan.FromSeconds(15));
        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
        Assert.False(feed.Machine.GenuinelyLate(1, Harness.Pre));
    }

    [Theory]
    [InlineData(3_600_000L)]
    [InlineData(-3_600_000L)]
    public void TheSilenceSinceAnEnableIsMeasuredOnTheMonotonicClockWhateverTheWallClockStepped(long step)
    {
        var feed = new Harness(Harness.Settings(), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.StepWall(TimeSpan.FromMilliseconds(step));
        feed.AdvanceMono(TimeSpan.FromSeconds(20));
        Assert.DoesNotContain(
            feed.StatusesOf(Harness.Pre), change => change.Cause == StatusCause.AliveIntervalViolation);
        feed.AdvanceMono(TimeSpan.FromSeconds(1));
        Assert.Contains(
            feed.StatusesOf(Harness.Pre), change => change.Cause == StatusCause.AliveIntervalViolation);
    }

    [Fact]
    public void TheSilenceSinceAnEnableCountsFromWhenTheClientMadeItOnTheMonotonicClock()
    {
        var feed = new Harness(Harness.Settings(), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        Stamp made = feed.FeedClock.Stamp();
        // the actor handles the enable ten seconds later
        feed.HoldChanges();
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Clock.AdvanceMono(TimeSpan.FromSeconds(10));
        feed.Machine.ProducerEnabled(Harness.Pre, feed.Producers.EnableEpoch(Harness.Pre), made);
        feed.StepWall(TimeSpan.FromHours(1));
        feed.AdvanceMono(TimeSpan.FromSeconds(10));
        Assert.DoesNotContain(
            feed.StatusesOf(Harness.Pre), change => change.Cause == StatusCause.AliveIntervalViolation);
        feed.AdvanceMono(TimeSpan.FromSeconds(1));
        Assert.Contains(
            feed.StatusesOf(Harness.Pre), change => change.Cause == StatusCause.AliveIntervalViolation);
    }

    [Theory]
    [InlineData(3_600_000L)]
    [InlineData(-3_600_000L)]
    public void ASampleTakenBeforeADisableIsForgottenByTheMonotonicClockWhateverTheWallClockStepped(long step)
    {
        var feed = new Harness(Harness.Settings(), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        Stamp beforeDisable = feed.FeedClock.Stamp();
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.StepWall(TimeSpan.FromMilliseconds(step));
        feed.Clock.AdvanceMono(TimeSpan.FromMilliseconds(10));
        long producerNow = feed.Now() - step;
        feed.Producers.SetProducerState(Harness.Pre, true);
        // a late sample taken before the disable, handled after the enable: its age is not recorded
        feed.Machine.Processed(1, Harness.Pre, producerNow - 25_000, producerNow - 25_000, beforeDisable, 0);
        feed.Machine.Tick();
        Assert.False(feed.Machine.Delayed(Harness.Pre));
        // a late sample taken after the disable is what the lane is now
        feed.Clock.AdvanceMono(TimeSpan.FromMilliseconds(10));
        Stamp afterDisable = feed.FeedClock.Stamp();
        feed.Machine.Processed(1, Harness.Pre, producerNow - 25_000, producerNow - 25_000, afterDisable, 0);
        feed.Machine.Tick();
        Assert.True(feed.Machine.Delayed(Harness.Pre));
    }
}
