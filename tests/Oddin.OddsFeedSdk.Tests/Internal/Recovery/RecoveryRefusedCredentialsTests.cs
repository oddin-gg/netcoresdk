using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// Refused credentials: after an answer that refuses them, no recovery request of the producer goes
/// out until a call of the REST API succeeds later than the refusal, whatever else happens to the
/// producer. Meanwhile the SDK checks the credentials once per cool-down.
/// </summary>
public class RecoveryRefusedCredentialsTests
{
    private readonly Harness feed = new();

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public void ARefusalHoldsTheRequestUntilASuccessLaterThanIt(int status)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre), status);

        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Single(feed.Snapshots(Harness.Pre));

        feed.LastSuccessAt = feed.FeedClock.MonoMillis();
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ASuccessBeforeTheRefusalOrAtTheSameMillisecondReleasesNothingAndOneLaterDoes()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        long refusedAt = feed.FeedClock.MonoMillis();
        feed.Refuse(first, 401);

        feed.LastSuccessAt = refusedAt - 1;
        feed.RunWithAlives(TimeSpan.FromSeconds(6));
        Assert.Single(feed.Snapshots(Harness.Pre));

        feed.LastSuccessAt = refusedAt;
        feed.RunWithAlives(TimeSpan.FromSeconds(10));
        Assert.Single(feed.Snapshots(Harness.Pre));

        feed.LastSuccessAt = refusedAt + 1;
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void AfterASuccessTheBackoffStillHoldsTheRequest()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
        feed.LastSuccessAt = feed.FeedClock.MonoMillis() + 1;

        feed.Advance(TimeSpan.FromMilliseconds(4_999));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void AfterASuccessTheCoolDownStillHoldsTheRequest()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        long[] pauses = { 5, 10, 20 };
        foreach (long pause in pauses)
        {
            feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
            feed.LastSuccessAt = feed.FeedClock.MonoMillis() + 1;
            feed.RunWithAlives(TimeSpan.FromSeconds(pause));
        }

        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(StatusCause.RecoveryFailed, feed.LastStatus(Harness.Pre)!.Cause);
        feed.LastSuccessAt = feed.FeedClock.MonoMillis() + 1;

        feed.RunWithAlives(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(5, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void AfterASuccessTheServersTimeStillHoldsTheRequest()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);

        // a late rate-limited answer of the first, with the server's time 60 s ahead
        feed.RateLimit(first, 60_000);
        feed.Refuse(second, 401);
        feed.LastSuccessAt = feed.FeedClock.MonoMillis() + 1;

        feed.RunWithAlives(TimeSpan.FromSeconds(59));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromSeconds(1));
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
    }

    // ---- the hold survives

    [Fact]
    public void TheHoldSurvivesAnAliveAfterASilence()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);

        feed.Advance(TimeSpan.FromSeconds(21));
        feed.Alive(Harness.Pre);
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Single(feed.Snapshots(Harness.Pre));
    }

    [Fact]
    public void TheHoldSurvivesALostConnectionAndItsReturn()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);

        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Single(feed.Snapshots(Harness.Pre));
    }

    [Fact]
    public void TheHoldSurvivesALostChannel()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);

        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Single(feed.Snapshots(Harness.Pre));
    }

    [Fact]
    public void TheHoldSurvivesASessionThatClosesAndOneThatOpens()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);

        feed.Close(1);
        feed.Open(2, MessageInterest.AllMessages);
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Single(feed.Snapshots(Harness.Pre));
    }

    [Fact]
    public void TheHoldSurvivesAnOlderRecoverysLateSnapshotComplete()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);

        feed.Refuse(second, 401);
        feed.Machine.SnapshotComplete(1, Harness.Pre, first.RequestId);
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    // ---- more refusals and other producers

    [Fact]
    public void ASecondRefusalAfterASuccessHoldsAgain()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
        feed.LastSuccessAt = feed.FeedClock.MonoMillis() + 1;
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);

        feed.Refuse(second, 401);
        feed.RunWithAlives(TimeSpan.FromSeconds(10));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.LastSuccessAt = feed.FeedClock.MonoMillis() + 1;
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void AnOlderRefusalArrivingLateDoesNotLowerTheTime()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        long firstRefusedAt = feed.FeedClock.MonoMillis();
        feed.Refuse(first, 401);
        feed.LastSuccessAt = firstRefusedAt + 1;
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        long secondRefusedAt = feed.FeedClock.MonoMillis();
        feed.Refuse(second, 401);
        Assert.True(secondRefusedAt > firstRefusedAt);

        // a late refusal of the first request, with its earlier time, does not lower the refusal that stands
        feed.Machine.Answered(
            Harness.Pre,
            first.RequestId,
            new RequestOutcome.CredentialsRejected(401, "answered 401", firstRefusedAt),
            firstRefusedAt);
        feed.LastSuccessAt = firstRefusedAt + 1;
        feed.RunWithAlives(TimeSpan.FromSeconds(10));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.LastSuccessAt = secondRefusedAt + 1;
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void AnotherProducerWhoseRequestsWereNotRefusedIsNotHeld()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);

        feed.Alive(Harness.Live);
        Assert.Single(feed.Snapshots(Harness.Live));
        feed.RunWithAlives(TimeSpan.FromSeconds(10));
        Assert.Single(feed.Snapshots(Harness.Live));
        Assert.Single(feed.Snapshots(Harness.Pre));
    }

    // ---- the failure it is

    [Fact]
    public void ARefusalCountsFromTheAnswersTimeNotFromWhenItIsHandled()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        long answeredAt = feed.FeedClock.MonoMillis();
        feed.LastSuccessAt = answeredAt + 1_000;
        feed.Advance(TimeSpan.FromSeconds(10));

        feed.Machine.Answered(
            first.ProducerId,
            first.RequestId,
            new RequestOutcome.CredentialsRejected(401, "answered 401", answeredAt),
            answeredAt);

        Assert.DoesNotContain(
            feed.Log.Lines,
            line => line.Contains("no other request until a call to the API succeeds", StringComparison.Ordinal));
        feed.Advance(TimeSpan.FromMilliseconds(4_999));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ARefusalIsComparedByItsOwnTimeNotByTheAnswersTime()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        long refusedAt = feed.FeedClock.MonoMillis();
        feed.LastSuccessAt = refusedAt + 1;
        feed.Advance(TimeSpan.FromSeconds(10));

        feed.Machine.Answered(
            first.ProducerId,
            first.RequestId,
            new RequestOutcome.CredentialsRejected(401, "answered 401", refusedAt),
            refusedAt + 2);

        Assert.DoesNotContain(
            feed.Log.Lines,
            line => line.Contains("no other request until a call to the API succeeds", StringComparison.Ordinal));
        feed.Advance(TimeSpan.FromMilliseconds(4_999));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ARefusalCountsAsAFailureTowardsTheCapAndTellsNoStatusAtTheFirst()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        long[] pauses = { 5, 10, 20 };
        for (int attempt = 0; attempt < 3; attempt++)
        {
            feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
            Assert.Equal(attempt + 1, feed.Counters.Failed());
            Assert.Empty(feed.StatusesOf(Harness.Pre));
            feed.LastSuccessAt = feed.FeedClock.MonoMillis() + 1;
            feed.RunWithAlives(TimeSpan.FromSeconds(pauses[attempt]));
        }

        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
        Assert.Equal(4, feed.Counters.Failed());
        Assert.Equal(3, feed.Counters.Reissued());
        Assert.Equal(StatusCause.RecoveryFailed, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void TheCapSpentByTheFourthRefusalHoldsPastTheCoolDownUntilASuccess()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        long[] pauses = { 5, 10, 20 };
        for (int attempt = 0; attempt < 3; attempt++)
        {
            feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
            feed.LastSuccessAt = feed.FeedClock.MonoMillis() + 1;
            feed.RunWithAlives(TimeSpan.FromSeconds(pauses[attempt]));
        }

        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(StatusCause.RecoveryFailed, feed.LastStatus(Harness.Pre)!.Cause);

        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Equal(4, feed.Snapshots(Harness.Pre).Count);

        feed.LastSuccessAt = feed.FeedClock.MonoMillis();
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(5, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ALateRefusalOfARecoveryGivenUpHoldsAndCountsAsNoFailure()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ConnectionDown();
        Assert.Equal(1, feed.Counters.Abandoned());

        feed.Refuse(first, 401);
        Assert.Equal(0, feed.Counters.Failed());
        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("answered after it was given up", StringComparison.Ordinal));
        feed.Machine.ConnectionUp();
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.LastSuccessAt = feed.FeedClock.MonoMillis();
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ALateRefusalHoldsTheNextRequestAfterA503()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);

        feed.Refuse(first, 401);
        feed.Refuse(second);

        var failure = feed.Log.Lines.Single(
            line => line.Contains(
                "Recovery " + second.RequestId + " of producer " + Harness.Pre + " failed, ",
                StringComparison.Ordinal));
        Assert.Contains("no other request until a call to the API succeeds", failure);
        Assert.DoesNotContain("asked for again in", failure);

        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.LastSuccessAt = feed.FeedClock.MonoMillis();
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ALateRefusalHoldsTheNextRequestAfterATimeout()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);

        feed.Refuse(first, 401);
        feed.RunWithAlives(feed.ConfiguredSettings.SnapshotCompleteTimeout + TimeSpan.FromSeconds(1));

        var failure = feed.Log.Lines.Single(
            line => line.Contains(
                "Recovery " + second.RequestId + " of producer " + Harness.Pre + " failed, ",
                StringComparison.Ordinal));
        Assert.Contains("no other request until a call to the API succeeds", failure);
        Assert.DoesNotContain("asked for again in", failure);
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);

        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.LastSuccessAt = feed.FeedClock.MonoMillis();
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ARateLimitedAnswerDuringTheHoldLogsTheServersTimeThenTheHold()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var second = feed.LastSnapshot(Harness.Pre);

        feed.Refuse(first, 401);
        feed.RateLimit(second, 60_000);

        var failure = feed.Log.Lines.Single(
            line => line.Contains(
                "Recovery " + second.RequestId + " of producer " + Harness.Pre + " failed, ",
                StringComparison.Ordinal));
        Assert.Contains("no other request within 60000 ms", failure);
        Assert.Contains("no other request until a call to the API succeeds", failure);
        Assert.True(
            failure.IndexOf("no other request within", StringComparison.Ordinal)
            < failure.IndexOf("no other request until a call to the API succeeds", StringComparison.Ordinal));
        Assert.DoesNotContain("asked for again in", failure);
    }

    [Fact]
    public void ARefusalThatFindsNothingMissingHoldsTheNextGap()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Close(1);

        feed.Refuse(recovery, 401);
        Assert.Equal(1, feed.Counters.Failed());
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        feed.Open(2, MessageInterest.AllMessages);
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        feed.LastSuccessAt = feed.FeedClock.MonoMillis();
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ASnapshotCompleteFirstThenARefusalLetsTheRecoveryCompleteAndHoldsTheNext()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);

        feed.Refuse(recovery, 401);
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
        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Single(feed.Snapshots(Harness.Pre));
        feed.LastSuccessAt = feed.FeedClock.MonoMillis();
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    // ---- the check of the credentials

    [Theory]
    [InlineData(3_600_000L)]
    [InlineData(-3_600_000L)]
    public void TheCheckCountsOnTheMonotonicClockWhateverTheWallClockStepped(long step)
    {
        var split = new Harness(Harness.Settings(), true);
        split.Open(1, MessageInterest.AllMessages);
        split.Start();
        split.Alive(Harness.Pre);
        long refusedAt = split.FeedClock.MonoMillis();
        split.Refuse(split.LastSnapshot(Harness.Pre), 401);

        split.StepWall(TimeSpan.FromMilliseconds(step));
        Assert.Equal(0, split.Checks);
        for (int i = 0; i < 59; i++)
        {
            split.AdvanceMono(TimeSpan.FromSeconds(10));
            split.Alive(Harness.Pre);
        }

        split.AdvanceMono(TimeSpan.FromMilliseconds(9_999));
        Assert.Equal(0, split.Checks);
        split.AdvanceMono(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, split.Checks);
        Assert.Equal(new[] { refusedAt + 600_000 }, split.CheckTimes);

        for (int i = 0; i < 59; i++)
        {
            split.AdvanceMono(TimeSpan.FromSeconds(10));
            split.Alive(Harness.Pre);
        }

        split.AdvanceMono(TimeSpan.FromMilliseconds(9_999));
        Assert.Equal(1, split.Checks);
        split.AdvanceMono(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, split.Checks);
        Assert.Equal(new[] { refusedAt + 600_000, refusedAt + 1_200_000 }, split.CheckTimes);
    }

    [Fact]
    public void TheCheckRunsOneCoolDownAfterTheRefusalAndThenOncePerCoolDown()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        long refusedAt = feed.FeedClock.MonoMillis();
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);

        feed.RunWithAlives(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(0, feed.Checks);
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, feed.Checks);
        Assert.Equal(new[] { refusedAt + 600_000 }, feed.CheckTimes);

        feed.RunWithAlives(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(1, feed.Checks);
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Checks);
        Assert.Equal(new[] { refusedAt + 600_000, refusedAt + 1_200_000 }, feed.CheckTimes);
    }

    [Fact]
    public void NoCheckRunsBeforeTheFeedStarts()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Machine.ConnectionUp();
        feed.Alive(Harness.Pre);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        long refusedAt = feed.FeedClock.MonoMillis();
        feed.Machine.Answered(
            Harness.Pre,
            1,
            new RequestOutcome.CredentialsRejected(401, "answered 401", refusedAt),
            refusedAt);

        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Equal(0, feed.Checks);

        feed.Start();
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, feed.Checks);
    }

    [Fact]
    public void TheCheckCountsItsNextCoolDownFromWhenItRanNotFromTheTicksOwnTime()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        long refusedAt = feed.FeedClock.MonoMillis();
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);

        // the clock is past the cool-down, the tick judges by a time exactly at it
        feed.RunWithAlives(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        feed.Clock.Advance(TimeSpan.FromSeconds(6));
        feed.Alive(Harness.Pre);
        feed.Machine.Tick(refusedAt + 600_000);
        Assert.Equal(1, feed.Checks);
        Assert.Equal(new[] { refusedAt + 605_000 }, feed.CheckTimes);

        // the next check is a cool-down after it ran, not after the tick's own time
        feed.Clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.Machine.Tick(refusedAt + 1_200_000);
        Assert.Equal(1, feed.Checks);
        feed.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(2, feed.Checks);
    }

    [Theory]
    [InlineData(Harness.Pre)]
    [InlineData(Harness.Live)]
    public void OneCheckCoversTwoRefusedProducersCountedFromTheOlder(long first)
    {
        long second = first == Harness.Pre ? Harness.Live : Harness.Pre;
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(first);
        long firstRefusedAt = feed.FeedClock.MonoMillis();
        feed.Refuse(feed.LastSnapshot(first), 401);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(second);
        long secondRefusedAt = feed.FeedClock.MonoMillis();
        feed.Refuse(feed.LastSnapshot(second), 401);
        Assert.True(secondRefusedAt > firstRefusedAt);

        feed.RunWithAlives(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(2));
        feed.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(0, feed.Checks);
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, feed.Checks);
        Assert.Equal(new[] { firstRefusedAt + 600_000 }, feed.CheckTimes);

        feed.RunWithAlives(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(1, feed.Checks);
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Checks);
        Assert.Equal(new[] { firstRefusedAt + 600_000, firstRefusedAt + 1_200_000 }, feed.CheckTimes);
    }

    [Fact]
    public void NoCheckRunsAfterASuccess()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
        feed.LastSuccessAt = feed.FeedClock.MonoMillis() + 1;

        feed.RunWithAlives(TimeSpan.FromMinutes(25));
        Assert.Equal(0, feed.Checks);
    }

    [Fact]
    public void NoCheckRunsForAFailureThatIsNoRefusal()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre));

        feed.RunWithAlives(TimeSpan.FromMinutes(25));
        Assert.Equal(0, feed.Checks);
    }

    [Fact]
    public void NoCheckRunsForARefusedProducerDisabledInTheList()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
        feed.HoldChanges();
        feed.Producers.SetProducerState(Harness.Pre, false);

        feed.RunWithAlives(TimeSpan.FromMinutes(25));
        Assert.Equal(0, feed.Checks);
    }

    [Fact]
    public void NoCheckRunsWhileTheProducerIsDisabledAndAfterTheEnableOnePerCoolDown()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);

        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.RunWithAlives(TimeSpan.FromMinutes(25));
        Assert.Equal(0, feed.Checks);

        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, feed.Checks);

        feed.RunWithAlives(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(1, feed.Checks);
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Checks);
    }

    [Fact]
    public void NoCheckRunsWhileTheFeedIsDisconnectedAndOneRunsOnceItIsBack()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
        feed.Machine.ConnectionDown();

        feed.RunWithAlives(TimeSpan.FromMinutes(25));
        Assert.Equal(0, feed.Checks);

        feed.Machine.ConnectionUp();
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Checks);
        Assert.Single(feed.Snapshots(Harness.Pre));

        feed.LastSuccessAt = feed.FeedClock.MonoMillis();
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void NoCheckRunsForARefusedProducerThatIsSilent()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);

        feed.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(0, feed.Checks);
        feed.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(0, feed.Checks);
    }

    [Fact]
    public void NoCheckRunsForARefusedProducerThatMissesNothing()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);

        feed.Refuse(recovery, 401);
        feed.Machine.SnapshotComplete(2, Harness.Pre, recovery.RequestId);
        Assert.Equal(1, feed.Counters.Completed());

        feed.RunWithAlives(TimeSpan.FromMinutes(25));
        Assert.Equal(0, feed.Checks);

        feed.Open(3, MessageInterest.AllMessages);
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, feed.Checks);
        Assert.Single(feed.Snapshots(Harness.Pre));
    }

    [Fact]
    public void NoCheckRunsBeforeTheTimeTheServerAllows()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);

        // a late rate-limited answer of the first, with the server's time 20 minutes ahead
        feed.RateLimit(first, 1_200_000);
        long refusedAt = feed.FeedClock.MonoMillis();
        feed.Refuse(second, 401);

        feed.RunWithAlives(TimeSpan.FromMinutes(20) - TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(0, feed.Checks);
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, feed.Checks);
        Assert.Equal(new[] { refusedAt + 1_200_000 }, feed.CheckTimes);
    }

    [Fact]
    public void NoCheckRunsWhileARecoveryIsInFlight()
    {
        var inFlight = new Harness(Harness.Settings(TimeSpan.FromMinutes(360), TimeSpan.FromMinutes(30)));
        inFlight.Open(1, MessageInterest.AllMessages);
        inFlight.Open(2, MessageInterest.AllMessages);
        inFlight.Start();
        inFlight.Alive(Harness.Pre);
        var recovery = inFlight.LastSnapshot(Harness.Pre);
        inFlight.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        inFlight.Refuse(recovery, 401);
        Assert.Equal(recovery.RequestId, inFlight.Machine.InFlightRecovery(Harness.Pre));

        inFlight.RunWithAlives(TimeSpan.FromMinutes(25));
        Assert.Equal(0, inFlight.Checks);
    }

    [Fact]
    public void NoCheckRunsOnceASuccessReleasedTheRefusal()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var second = feed.LastSnapshot(Harness.Pre);

        // the server's time holds the request until the cool-down, the success releases the refusal
        feed.RateLimit(first, 600_000);
        long refusedAt = feed.FeedClock.MonoMillis();
        feed.Refuse(second, 401);
        feed.LastSuccessAt = refusedAt + 1;

        feed.RunWithAlives(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(0, feed.Checks);

        // the producer reads disabled in the tick's pass and enabled at the check of the credentials
        int reads = 0;
        feed.Machine.EnabledView = id => id != Harness.Pre || ++reads > 1;
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(0, feed.Checks);
    }

    [Fact]
    public void AfterACheckThatBroughtASuccessANewRefusalStartsANewFullCoolDown()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        long firstRefusedAt = feed.FeedClock.MonoMillis();
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
        feed.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Equal(1, feed.Checks);
        Assert.Equal(new[] { firstRefusedAt + 600_000 }, feed.CheckTimes);

        // the check succeeded: the next tick asks again
        feed.LastSuccessAt = feed.FeedClock.MonoMillis();
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Snapshots(Harness.Pre).Count);
        long secondRefusedAt = feed.FeedClock.MonoMillis();
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
        Assert.True(secondRefusedAt > firstRefusedAt + 600_000);

        feed.RunWithAlives(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(1, feed.Checks);
        feed.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, feed.Checks);
        Assert.Equal(new[] { firstRefusedAt + 600_000, secondRefusedAt + 600_000 }, feed.CheckTimes);
    }

    [Fact]
    public void NoCheckRunsWhileADelayGapWaitsForTheInterval()
    {
        var slow = new Harness(Harness.Settings() with { MaxInactivity = TimeSpan.FromMinutes(5) });
        slow.Open(1, MessageInterest.AllMessages);
        slow.Start();
        slow.BothUp(1);
        slow.RunWithAlives(TimeSpan.FromSeconds(30));
        slow.LiveMessage(1, Harness.Pre, TimeSpan.FromMinutes(6));
        slow.Advance(TimeSpan.FromMilliseconds(10));
        slow.Advance(TimeSpan.FromSeconds(1));
        slow.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        slow.Advance(TimeSpan.FromMilliseconds(10));
        slow.Refuse(slow.LastSnapshot(Harness.Pre), 401);
        Assert.True(slow.Machine.DelayGapOnly(1, Harness.Pre));
        Assert.Equal(
            slow.FeedClock.MonoMillis() + (long)TimeSpan.FromMinutes(15).TotalMilliseconds,
            slow.Machine.DelayNotBefore(Harness.Pre));

        // the cool-down ends before the interval: the only gap is the delay gap waiting for it
        slow.RunWithAlives(TimeSpan.FromMinutes(10));
        Assert.Equal(0, slow.Checks);

        slow.RunWithAlives(TimeSpan.FromMinutes(5));
        Assert.Equal(1, slow.Checks);
    }

    [Fact]
    public void NoCheckRunsWhileALaneIsStillLateBesideADelayGap()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(25));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(25));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
        Assert.True(feed.Machine.DelayGapOnly(1, Harness.Pre));

        // session 2 turns late again: the delay gap waits for it past the interval
        feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(25));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        for (int second = 0; second < 600; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 9)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(1));
            feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(25));
            feed.Machine.Tick();
        }

        Assert.Equal(0, feed.Checks);

        // session 2 is on time again: the delay gap no longer waits, and the check runs
        feed.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(1, feed.Checks);
    }

    // ---- the log

    [Fact]
    public void ARefusalLogsWithoutATimeToAskAgainAndTheCapLineKeepsTheLongerReason()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        long[] pauses = { 5, 10, 20 };
        for (int attempt = 0; attempt < 3; attempt++)
        {
            feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
            feed.LastSuccessAt = feed.FeedClock.MonoMillis() + 1;
            feed.RunWithAlives(TimeSpan.FromSeconds(pauses[attempt]));
        }

        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);

        var failures = feed.Log.Lines
            .Where(line => line.Contains("Recovery ", StringComparison.Ordinal)
                           && line.Contains(" failed, ", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(4, failures.Count);
        Assert.StartsWith("WARN ", failures[0]);
        Assert.Contains("no other request until a call to the API succeeds", failures[0]);
        Assert.Equal(1, CountOccurrences(failures[0], "no other request until a call to the API succeeds"));
        Assert.DoesNotContain("asked for again in", failures[0]);
        Assert.StartsWith("DEBUG ", failures[1]);
        Assert.Contains("no other request until a call to the API succeeds", failures[1]);
        Assert.Equal(1, CountOccurrences(failures[1], "no other request until a call to the API succeeds"));
        Assert.DoesNotContain("asked for again in", failures[1]);
        Assert.StartsWith("DEBUG ", failures[2]);
        Assert.Equal(1, CountOccurrences(failures[2], "no other request until a call to the API succeeds"));
        Assert.DoesNotContain("asked for again in", failures[2]);
        Assert.StartsWith("WARN ", failures[3]);
        Assert.Contains("the producer stays down for", failures[3]);
        Assert.Contains("no other request until a call to the API succeeds", failures[3]);
        Assert.Equal(1, CountOccurrences(failures[3], "no other request until a call to the API succeeds"));
        Assert.Empty(HoldLines(feed));
    }

    [Fact]
    public void ASuccessBetweenTwoReadsDoesNotLogBothTheHoldAndATimeToAskAgain()
    {
        long refusedAt = 0;
        long later = 0;
        var feed = new Harness(inner => new SuccessBetweenReadsOutbox(inner, () => refusedAt - 1, () => later));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        refusedAt = feed.FeedClock.MonoMillis();
        later = refusedAt + 1;

        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);

        var failure = feed.Log.Lines.Single(
            line => line.Contains(" failed, ", StringComparison.Ordinal));
        Assert.Contains("no other request until a call to the API succeeds", failure);
        Assert.DoesNotContain("asked for again in", failure);
    }

    [Fact]
    public void ALateRefusalOfARecoveryGivenUpLogsTheHoldOnce()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ConnectionDown();

        feed.Refuse(first, 401);

        Assert.Equal(new[] { HoldLine(first.RequestId) }, HoldLines(feed));
        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("answered after it was given up", StringComparison.Ordinal));
    }

    [Fact]
    public void ALateRefusalAfterASnapshotCompleteLogsTheHoldOnce()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);

        feed.Refuse(recovery, 401);

        Assert.Equal(0, feed.Counters.Failed());
        Assert.Equal(new[] { HoldLine(recovery.RequestId) }, HoldLines(feed));
        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("answered after a snapshot complete", StringComparison.Ordinal));
    }

    [Fact]
    public void ALateRefusalThatFindsNothingMissingLogsTheHoldOnce()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Close(1);

        feed.Refuse(recovery, 401);

        Assert.Equal(1, feed.Counters.Failed());
        Assert.Equal(new[] { HoldLine(recovery.RequestId) }, HoldLines(feed));
    }

    [Fact]
    public void ALateRefusalOlderThanTheLastSuccessLogsNoHold()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Machine.ConnectionDown();
        feed.LastSuccessAt = feed.FeedClock.MonoMillis() + 1;

        feed.Refuse(first, 401);

        Assert.Empty(HoldLines(feed));
        Assert.Contains(
            feed.Log.Lines,
            line => line.Contains("answered after it was given up", StringComparison.Ordinal));
    }

    [Fact]
    public void ALateRefusalThatDoesNotRaiseTheRefusalThatStandsLogsNoHold()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        long firstRefusedAt = feed.FeedClock.MonoMillis();
        feed.Refuse(first, 401);
        feed.LastSuccessAt = firstRefusedAt + 1;
        feed.RunWithAlives(TimeSpan.FromSeconds(5));
        var second = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(second, 401);
        Assert.Empty(HoldLines(feed));

        feed.Machine.Answered(
            Harness.Pre,
            first.RequestId,
            new RequestOutcome.CredentialsRejected(401, "answered 401", firstRefusedAt),
            firstRefusedAt);

        Assert.Empty(HoldLines(feed));
    }

    private static int CountOccurrences(string line, string text)
    {
        int count = 0;
        int index = 0;
        while ((index = line.IndexOf(text, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += text.Length;
        }

        return count;
    }

    private static List<string> HoldLines(Harness harness)
        => harness.Log.Lines
            .Where(line => line.Contains("The credentials were refused for recovery ", StringComparison.Ordinal))
            .ToList();

    private static string HoldLine(long requestId)
        => "DEBUG The credentials were refused for recovery " + requestId + " of producer " + Harness.Pre
           + ": no other request until a call to the API succeeds";

    /// <summary>An outbox whose last success is one value at the first read and another afterwards.</summary>
    private sealed class SuccessBetweenReadsOutbox : IOutbox
    {
        private readonly IOutbox _inner;
        private readonly Func<long> _first;
        private readonly Func<long> _after;
        private int _reads;

        internal SuccessBetweenReadsOutbox(IOutbox inner, Func<long> first, Func<long> after)
        {
            _inner = inner;
            _first = first;
            _after = after;
        }

        public long LastSuccessAt
        {
            get
            {
                if (Interlocked.Increment(ref _reads) == 1)
                {
                    return _first();
                }

                return _after();
            }
        }

        public bool Request(IOutbox.Call call) => _inner.Request(call);

        public void CheckCredentials() => _inner.CheckCredentials();

        public void Cancel(long requestId) => _inner.Cancel(requestId);

        public void Reset(int session, long number) => _inner.Reset(session, number);

        public void Reply(TaskCompletionSource<EventRecoveryReply> reply, EventRecoveryReply answer)
            => _inner.Reply(reply, answer);
    }

    // ---- through the actor

    private static RecoverySettings ActorSettings()
        => Harness.Settings() with
        {
            Tick = TimeSpan.FromSeconds(1),
            MaxInactivity = TimeSpan.FromMinutes(5),
            Cooldown = TimeSpan.FromSeconds(30)
        };

    private static async Task RefusedByTheActorAsync(ActorHarness harness)
    {
        harness.Open(1, MessageInterest.AllMessages);
        harness.Requests.OnSend = (_, _) => Task.FromResult<RequestOutcome>(
            new RequestOutcome.CredentialsRejected(401, "answered 401", harness.FeedClock.MonoMillis()));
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
        await answered.Task.OrHang("the refusal handled");
        await harness.Actor.Barrier().OrHang("the refusal handled");
        Assert.Equal(1, harness.Requests.Count);
        Assert.Equal(1, harness.Actor.Counters().Requested());
    }

    [Fact]
    public async Task TheActorAsksAgainOnlyOnceTheApiHasAnsweredWithSuccess()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(ActorSettings(), clock: clock);
        await RefusedByTheActorAsync(harness);

        clock.Advance(TimeSpan.FromSeconds(30));
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("the tick while refused");
        Assert.Equal(1, harness.Actor.Counters().Requested());

        harness.Requests.LastSuccessAt = harness.FeedClock.MonoMillis();
        clock.Advance(TimeSpan.FromSeconds(1));
        harness.Actor.Wake();
        await harness.Requests.NextAsync().OrHang("the request after the success");
        Assert.Equal(2, harness.Actor.Counters().Requested());
    }

    [Fact]
    public async Task TheActorChecksTheCredentialsAtTheCoolDownOnAWorkerAndAsksAgainOnceItSucceeds()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(ActorSettings(), clock: clock);
        await RefusedByTheActorAsync(harness);

        string? checkThread = null;
        var checkedDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnCheck = _ =>
        {
            checkThread = Thread.CurrentThread.Name;
            harness.Requests.LastSuccessAt = harness.FeedClock.MonoMillis();
            checkedDone.TrySetResult();
            return Task.CompletedTask;
        };
        clock.Advance(TimeSpan.FromSeconds(29));
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("the tick before the cool-down");
        Assert.Equal(0, harness.Requests.CheckCount);
        Assert.Equal(1, harness.Actor.Counters().Requested());

        clock.Advance(TimeSpan.FromSeconds(1));
        harness.Actor.Wake();
        await harness.Requests.NextCheckAsync().OrHang("the check at the cool-down");
        await checkedDone.Task.OrHang("the check done");
        Assert.NotEqual("oddsfeed-recovery", checkThread);
        Assert.Equal(1, harness.Requests.CheckCount);
        Assert.Equal(1, harness.Requests.Count);
        Assert.Equal(1, harness.Actor.Counters().Requested());

        clock.Advance(TimeSpan.FromSeconds(1));
        harness.Actor.Wake();
        await harness.Requests.NextAsync().OrHang("the request after the success");
        Assert.Equal(2, harness.Requests.Count);
        Assert.Equal(2, harness.Actor.Counters().Requested());
        await harness.Actor.Close().OrHang("the actor's close");
        Assert.Equal(1, harness.Requests.CheckCount);
    }

    [Fact]
    public async Task ACheckThatThrowsDoesNotStopTheActorAndTheNextComesACoolDownLater()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(ActorSettings(), clock: clock);
        await RefusedByTheActorAsync(harness);

        var logged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Log.OnLine = line =>
        {
            if (line.Contains("The check of the credentials failed", StringComparison.Ordinal))
            {
                logged.TrySetResult();
            }
        };
        harness.Requests.OnCheck = _ => throw new InvalidOperationException("synchronous");
        clock.Advance(TimeSpan.FromSeconds(30));
        harness.Actor.Wake();
        await harness.Requests.NextCheckAsync().OrHang("the check that throws synchronously");
        await logged.Task.OrHang("the synchronous failure logged");
        Assert.True(harness.Actor.Running());
        Assert.Null(harness.Actor.EndedBy());
        Assert.Equal(1, harness.Requests.CheckCount);
        Assert.Contains(
            harness.Log.Lines,
            line => line.StartsWith("DEBUG ", StringComparison.Ordinal)
                    && line.Contains("The check of the credentials failed", StringComparison.Ordinal));

        clock.Advance(TimeSpan.FromSeconds(29));
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("the tick before the next cool-down");
        Assert.Equal(1, harness.Requests.CheckCount);
        Assert.Equal(1, harness.Actor.Counters().Requested());

        var loggedAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Log.OnLine = line =>
        {
            if (line.Contains("The check of the credentials failed", StringComparison.Ordinal))
            {
                loggedAgain.TrySetResult();
            }
        };
        harness.Requests.OnCheck = async _ =>
        {
            await Task.Yield();
            throw new InvalidOperationException("asynchronous");
        };
        clock.Advance(TimeSpan.FromSeconds(1));
        harness.Actor.Wake();
        await harness.Requests.NextCheckAsync().OrHang("the check that throws asynchronously");
        await loggedAgain.Task.OrHang("the asynchronous failure logged");
        Assert.Equal(2, harness.Requests.CheckCount);
        Assert.True(harness.Actor.Running());
        Assert.Null(harness.Actor.EndedBy());

        // a cancellation of the call's own, with the actor's token not cancelled, is a failure too
        var loggedForeign = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Log.OnLine = line =>
        {
            if (line.Contains("The check of the credentials failed", StringComparison.Ordinal))
            {
                loggedForeign.TrySetResult();
            }
        };
        harness.Requests.OnCheck = _ => throw new OperationCanceledException("not cancelled");
        clock.Advance(TimeSpan.FromSeconds(30));
        harness.Actor.Wake();
        await harness.Requests.NextCheckAsync().OrHang("the check that throws a cancellation of its own");
        await loggedForeign.Task.OrHang("the foreign cancellation logged");
        Assert.Equal(3, harness.Requests.CheckCount);
        Assert.True(harness.Actor.Running());
        await harness.Actor.Close().OrHang("the actor's close");
        Assert.Equal(3, harness.Requests.CheckCount);
        Assert.Equal(1, harness.Actor.Counters().Requested());
    }

    [Fact]
    public async Task ACheckStillRunningWhenTheNextIsDueIsNotStartedAgain()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(ActorSettings(), clock: clock);
        await RefusedByTheActorAsync(harness);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        harness.Requests.OnCheck = _ =>
            Interlocked.Increment(ref calls) == 1 ? release.Task : secondRelease.Task;
        clock.Advance(TimeSpan.FromSeconds(30));
        harness.Actor.Wake();
        await harness.Requests.NextCheckAsync().OrHang("the first check");
        Assert.Equal(1, harness.Requests.CheckCount);

        clock.Advance(TimeSpan.FromSeconds(30));
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("the tick at the next cool-down");
        Assert.Equal(1, harness.Requests.CheckCount);
        release.TrySetResult();

        Task<CancellationToken> second = harness.Requests.NextCheckAsync();
        bool stop = false;
        async Task WaitForTheSecondCheckAsync()
        {
            while (!stop && !second.IsCompleted)
            {
                clock.Advance(TimeSpan.FromSeconds(30));
                long now = harness.Now();
                harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
                harness.Actor.Wake();
                await harness.Actor.Barrier();
            }
        }

        try
        {
            await WaitForTheSecondCheckAsync().OrHang("the second check");
        }
        finally
        {
            stop = true;
        }

        Assert.Equal(2, harness.Requests.CheckCount);
        secondRelease.TrySetResult();
        await harness.Actor.Close().OrHang("the actor's close");
        Assert.Equal(2, harness.Requests.CheckCount);
        Assert.Equal(1, harness.Actor.Counters().Requested());
    }

    [Fact]
    public async Task ACheckStillRunningWhenTheNextIsDueIsNotStartedAgainAsTheActorCloses()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(ActorSettings(), clock: clock);
        await RefusedByTheActorAsync(harness);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnCheck = _ => release.Task;
        clock.Advance(TimeSpan.FromSeconds(30));
        harness.Actor.Wake();
        await harness.Requests.NextCheckAsync().OrHang("the first check");
        Assert.Equal(1, harness.Requests.CheckCount);

        try
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            harness.Actor.Wake();
            await harness.Actor.Barrier().OrHang("the tick at the next cool-down");

            Task closing = harness.Actor.Close();
            release.TrySetResult();
            await closing.OrHang("the actor's close");
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(1, harness.Requests.CheckCount);
        Assert.Equal(1, harness.Actor.Counters().Requested());
    }

    [Fact]
    public async Task ACheckDueAsTheActorClosesIsNotStarted()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(ActorSettings(), clock: clock);
        await RefusedByTheActorAsync(harness);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Tick)
            {
                entered.TrySetResult();
                release.Wait(cancellation);
            }
        };
        clock.Advance(TimeSpan.FromSeconds(30));
        harness.Actor.Wake();
        await entered.Task.OrHang("the tick held");
        Task closing = harness.Actor.Close();
        release.Set();
        await closing.OrHang("the actor's close");
        Assert.Equal(0, harness.Requests.CheckCount);
        Assert.Equal(1, harness.Actor.Counters().Requested());
    }

    [Fact]
    public async Task ClosingTheActorCancelsARunningCheckAndWaitsForItsEnd()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(ActorSettings(), clock: clock);
        await RefusedByTheActorAsync(harness);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnCheck = async cancellation =>
        {
            started.TrySetResult();
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellation.Register(() => tcs.TrySetCanceled(cancellation));
            try
            {
                await tcs.Task;
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                await end.Task;
                throw;
            }
        };
        clock.Advance(TimeSpan.FromSeconds(30));
        harness.Actor.Wake();
        await harness.Requests.NextCheckAsync().OrHang("the check");
        await started.Task.OrHang("the check started");

        try
        {
            Task closing = harness.Actor.Close();
            await cancelled.Task.OrHang("the check cancelled");
            await harness.Actor.Barrier().OrHang("the loop's end");
            Assert.False(closing.IsCompleted, "closed with a check under way");
            end.TrySetResult();
            await closing.OrHang("the actor's close");
        }
        finally
        {
            end.TrySetResult();
        }

        Assert.False(harness.Actor.Running());
        Assert.Equal(1, harness.Actor.Counters().Requested());
        Assert.DoesNotContain(
            harness.Log.Lines,
            line => line.Contains("The check of the credentials failed", StringComparison.Ordinal));
    }
}
