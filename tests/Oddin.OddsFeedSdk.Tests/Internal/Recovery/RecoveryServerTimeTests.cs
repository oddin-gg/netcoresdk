using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The time the server allows after a rate-limited answer: no recovery request of the producer goes out
/// before it, whatever else happens to the producer.
/// </summary>
public class RecoveryServerTimeTests
{
    private readonly Harness feed = new();

    [Fact]
    public void TheServerTimeLaterThanTheBackoffHoldsTheRequestAndTheLogSaysTheRealWait()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.RateLimit(first, 7_000);

        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("asked for again in 7000 ms", StringComparison.Ordinal));
        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("no other request within 7000 ms", StringComparison.Ordinal));
        feed.Advance(TimeSpan.FromMilliseconds(6_999));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void TheServerTimeEarlierThanTheBackoffLeavesTheBackoffToDecide()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.RateLimit(first, 3_000);

        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("asked for again in 5000 ms", StringComparison.Ordinal));
        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("no other request within 3000 ms", StringComparison.Ordinal));
        feed.Advance(TimeSpan.FromMilliseconds(4_999));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Theory]
    [InlineData(-1_000)]
    [InlineData(0)]
    public void AServerTimeAlreadyPastLeavesTheBackoffToDecide(long fromNow)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.RateLimit(first, fromNow);

        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("asked for again in 5000 ms", StringComparison.Ordinal));
        Assert.DoesNotContain(
            feed.Log.Lines,
            line => line.Contains("no other request within", StringComparison.Ordinal));
        feed.Advance(TimeSpan.FromMilliseconds(4_999));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void TheServerTimeLaterThanTheCoolDownHoldsTheFourthFailurePastTheCoolDown()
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

        var fourth = feed.LastSnapshot(Harness.Pre);
        feed.RateLimit(fourth, 15 * 60_000);
        Assert.Equal(StatusCause.RecoveryFailed, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.Equal(4, feed.Counters.Failed());
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("no other request within 900000 ms", StringComparison.Ordinal));
        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("the producer stays down for", StringComparison.Ordinal));

        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(5, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void TheServerTimeSurvivesAnAliveAfterASilence()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.RateLimit(feed.LastSnapshot(Harness.Pre), 60_000);

        feed.Advance(TimeSpan.FromSeconds(21));
        feed.Alive(Harness.Pre);
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(38));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void TheServerTimeSurvivesALostConnectionAndItsReturn()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.RateLimit(feed.LastSnapshot(Harness.Pre), 60_000);

        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(54));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void TheServerTimeSurvivesALostChannel()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.RateLimit(feed.LastSnapshot(Harness.Pre), 60_000);

        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(54));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void TheServerTimeSurvivesASessionThatClosesAndOneThatOpens()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.RateLimit(feed.LastSnapshot(Harness.Pre), 60_000);

        feed.Close(1);
        feed.Open(2, MessageInterest.AllMessages);
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(59));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ASecondEarlierServerTimeDoesNotLowerTheFirst()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);

        feed.RateLimit(second, 60_000);
        feed.RunWithAlives(TimeSpan.FromSeconds(10));
        // a late answer of the request given up, with an earlier time
        feed.RateLimit(first, 20_000);
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(49));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ASecondLaterServerTimeExtendsTheFirst()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);

        feed.RateLimit(second, 60_000);
        feed.RunWithAlives(TimeSpan.FromSeconds(10));
        // a late answer of the request given up, with a later time while the first still stands
        feed.RateLimit(first, 120_000);
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(50));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(69));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
    }

    [Theory]
    [InlineData(3_600_000L)]
    [InlineData(-3_600_000L)]
    public void TheServerTimeCountsOnTheMonotonicClockWhateverTheWallClockStepped(long step)
    {
        var split = new Harness(Harness.Settings(TimeSpan.FromMinutes(5)), true);
        split.Open(1, MessageInterest.AllMessages);
        split.Start();
        split.Alive(Harness.Pre);
        split.RateLimit(split.LastSnapshot(Harness.Pre), 60_000);
        Assert.Contains(
            split.Log.Lines,
            line => line.Contains("no other request within 60000 ms", StringComparison.Ordinal));

        split.StepWall(TimeSpan.FromMilliseconds(step));
        Assert.Single(split.Snapshots(Harness.Pre));
        split.AdvanceMono(TimeSpan.FromMilliseconds(59_999));
        Assert.Single(split.Snapshots(Harness.Pre));
        split.AdvanceMono(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, split.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void TheServerTimeCountsByTheMonotonicClockWithASplitClockAndAStepOfTheWallClock()
    {
        var split = new Harness(Harness.Settings(TimeSpan.FromMinutes(5)), true);
        split.Open(1, MessageInterest.AllMessages);
        split.Start();
        split.Alive(Harness.Pre);
        split.RateLimit(split.LastSnapshot(Harness.Pre), 60_000);
        Assert.Contains(
            split.Log.Lines,
            line => line.Contains("asked for again in 60000 ms", StringComparison.Ordinal));
        Assert.Contains(
            split.Log.Lines,
            line => line.Contains("no other request within 60000 ms", StringComparison.Ordinal));

        split.StepWall(TimeSpan.FromHours(1));
        split.AdvanceMono(TimeSpan.FromMilliseconds(59_999));
        Assert.Single(split.Snapshots(Harness.Pre));
        split.AdvanceMono(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, split.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void TheCapSpentLineNamesTheLongerOfTheCoolDownAndTheServersTime()
    {
        long[] pauses = { 5, 10, 20 };
        var plain = new Harness();
        plain.Open(1, MessageInterest.AllMessages);
        plain.Start();
        plain.Alive(Harness.Pre);
        foreach (long pause in pauses)
        {
            plain.Refuse(plain.LastSnapshot(Harness.Pre));
            plain.RunWithAlives(TimeSpan.FromSeconds(pause));
        }

        plain.Refuse(plain.LastSnapshot(Harness.Pre));
        Assert.Contains(
            plain.Log.Lines,
            line => line.Contains("the producer stays down for PT10M", StringComparison.Ordinal));

        var limited = new Harness();
        limited.Open(1, MessageInterest.AllMessages);
        limited.Start();
        limited.Alive(Harness.Pre);
        foreach (long pause in pauses)
        {
            limited.Refuse(limited.LastSnapshot(Harness.Pre));
            limited.RunWithAlives(TimeSpan.FromSeconds(pause));
        }

        limited.RateLimit(limited.LastSnapshot(Harness.Pre), 15 * 60_000);
        Assert.Contains(
            limited.Log.Lines,
            line => line.Contains("the producer stays down for PT15M", StringComparison.Ordinal));

        var shorter = new Harness();
        shorter.Open(1, MessageInterest.AllMessages);
        shorter.Start();
        shorter.Alive(Harness.Pre);
        foreach (long pause in pauses)
        {
            shorter.Refuse(shorter.LastSnapshot(Harness.Pre));
            shorter.RunWithAlives(TimeSpan.FromSeconds(pause));
        }

        shorter.RateLimit(shorter.LastSnapshot(Harness.Pre), 60_000);
        Assert.Contains(
            shorter.Log.Lines,
            line => line.Contains("the producer stays down for PT10M", StringComparison.Ordinal));
    }

    [Fact]
    public void AnotherProducerIsNotHeld()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.RateLimit(feed.LastSnapshot(Harness.Pre), 60_000);

        feed.Alive(Harness.Live);
        Assert.Single(feed.Snapshots(Harness.Live));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(59));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ALateRateLimitedAnswerOfAnotherProducerDoesNotHoldThisOne()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Machine.ConnectionDown();
        feed.RateLimit(live, 60_000);
        feed.Machine.ConnectionUp();

        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        Assert.Single(feed.Snapshots(Harness.Live));
        feed.RunWithAlives(TimeSpan.FromSeconds(59));
        Assert.Single(feed.Snapshots(Harness.Live));
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Live).Count);
    }

    [Fact]
    public void TheSecondFailureLogsTheRealWaitToo()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        feed.RateLimit(feed.LastSnapshot(Harness.Pre), 12_000);

        Assert.Contains(
            feed.Log.Lines,
            line => line.StartsWith("DEBUG ", StringComparison.Ordinal)
                    && line.Contains("asked for again in 12000 ms", StringComparison.Ordinal));
        feed.RunWithAlives(TimeSpan.FromSeconds(11));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ARateLimitedAnswerCountsAsAFailureTowardsTheCap()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.RateLimit(feed.LastSnapshot(Harness.Pre), 1_000);
        Assert.Equal(1, feed.Counters.Failed());

        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(10));
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(20));
        feed.Refuse(feed.LastSnapshot(Harness.Pre));

        Assert.Equal(4, feed.Counters.Failed());
        Assert.Equal(3, feed.Counters.Reissued());
        Assert.Equal(StatusCause.RecoveryFailed, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ALateRateLimitedAnswerAfterTheRecoveryWasGivenUpSetsTheTimeWithoutAFailure()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ConnectionDown();
        Assert.Equal(1, feed.Counters.Abandoned());

        feed.RateLimit(first, 60_000);
        Assert.Equal(0, feed.Counters.Failed());
        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("answered after it was given up", StringComparison.Ordinal));
        feed.Machine.ConnectionUp();
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(59));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ALateRateLimitedAnswerOfACompletedRecoveryHoldsTheNextOne()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        Assert.Equal(1, feed.Counters.Completed());

        feed.RateLimit(recovery, 60_000);
        Assert.Equal(0, feed.Counters.Failed());
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        feed.Open(2, MessageInterest.AllMessages);
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(59));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ALateRateLimitedAnswerHoldsHoweverManyRecoveriesWereGivenUpSince()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        for (var lost = 0; lost < 20; lost++)
        {
            feed.Machine.ConnectionDown();
            feed.Machine.ConnectionUp();
        }

        Assert.Equal(21, feed.Snapshots(Harness.Pre).Count);
        feed.RateLimit(first, 60_000);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        Assert.Equal(21, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(60));
        Assert.Equal(22, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void AnOrdinaryFailureAfterTheLimitDoesNotShortenIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);

        feed.RateLimit(first, 60_000);
        Assert.Equal(0, feed.Counters.Failed());
        Assert.Equal(second.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.DoesNotContain(second.RequestId, feed.Cancelled);
        feed.Refuse(second);
        Assert.Equal(1, feed.Counters.Failed());
        feed.RunWithAlives(TimeSpan.FromSeconds(59));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void TheServersTimeStandsHoweverLateTheAnswerIsHandled()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        long at = feed.FeedClock.MonoMillis();
        var answer = new RequestOutcome.RateLimited(429, "answered 429", at + 30_000);
        feed.Clock.Advance(TimeSpan.FromSeconds(10));
        feed.Machine.Answered(first.ProducerId, first.RequestId, answer, at);
        feed.Alive(Harness.Pre);

        feed.RunWithAlives(TimeSpan.FromSeconds(19));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ARateLimitedAnswerWithNothingMissingKeepsTheTimeForTheNextGap()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Close(1);

        feed.RateLimit(recovery, 60_000);
        Assert.Equal(1, feed.Counters.Failed());
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        feed.Open(2, MessageInterest.AllMessages);
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(59));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ASnapshotCompleteFirstThenARateLimitedAnswerKeepsTheTimeAndTheRecoveryCompletes()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);

        feed.RateLimit(recovery, 60_000);
        Assert.Equal(0, feed.Counters.Failed());
        Assert.Equal(recovery.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("answered after a snapshot complete", StringComparison.Ordinal));
        feed.Machine.SnapshotComplete(2, Harness.Pre, recovery.RequestId);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(1, feed.Counters.Completed());

        feed.Open(3, MessageInterest.AllMessages);
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(59));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ALimitOfLongMaxValueOverflowsNothingInTheRetryLine()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        long now = feed.FeedClock.MonoMillis();
        feed.RateLimit(feed.LastSnapshot(Harness.Pre), long.MaxValue);
        long wait = long.MaxValue - now;

        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("asked for again in " + wait + " ms", StringComparison.Ordinal));
        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("no other request within " + wait + " ms", StringComparison.Ordinal));
        feed.RunWithAlives(TimeSpan.FromMinutes(1));
        Assert.Single(feed.Snapshots(Harness.Pre));
    }

    [Fact]
    public void ALimitOfLongMaxValueOverflowsNothingInTheCapSpentLine()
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

        long now = feed.FeedClock.MonoMillis();
        feed.RateLimit(feed.LastSnapshot(Harness.Pre), long.MaxValue);
        long wait = long.MaxValue - now;

        Assert.Equal(StatusCause.RecoveryFailed, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("no other request within " + wait + " ms", StringComparison.Ordinal));
        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public async Task TheActorAsksAgainAtTheServersTimeAndNotBefore()
    {
        var clock = new HarnessClock(false);
        RecoverySettings settings = Harness.Settings() with
        {
            Tick = TimeSpan.FromSeconds(1),
            MaxInactivity = TimeSpan.FromMinutes(5)
        };
        await using var harness = new ActorHarness(settings, clock: clock);
        harness.Open(1, MessageInterest.AllMessages);
        harness.Requests.OnSend = (_, _) =>
        {
            long notBefore = harness.FeedClock.MonoMillis() + 60_000;
            return Task.FromResult<RequestOutcome>(
                new RequestOutcome.RateLimited(429, "answered 429", notBefore));
        };
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered)
            {
                answered.TrySetResult();
            }
        };
        harness.StartUp();
        long start = harness.Now();
        harness.Actor.Alive(Harness.Pre, start, Stamp.Of(start), true);
        await harness.Requests.NextAsync().OrHang("the first request");
        await answered.Task.OrHang("the limit handled");
        await harness.Actor.Barrier().OrHang("the limit handled");
        Assert.Equal(1, harness.Requests.Count);
        Assert.Equal(1, harness.Actor.Counters().Requested());

        clock.Advance(TimeSpan.FromSeconds(59));
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("the tick before the time");
        Assert.Equal(1, harness.Requests.Count);
        Assert.Equal(1, harness.Actor.Counters().Requested());

        clock.Advance(TimeSpan.FromSeconds(1));
        harness.Actor.Wake();
        await harness.Requests.NextAsync().OrHang("the request at the time");
        Assert.Equal(2, harness.Requests.Count);
        Assert.Equal(2, harness.Actor.Counters().Requested());
    }
}
