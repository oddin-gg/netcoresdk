using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// Refused credentials: after an answer that refuses them, no recovery request of the producer goes
/// out until a call of the REST API succeeds later than the refusal, whatever else happens to the
/// producer.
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
        Assert.DoesNotContain("asked for again in", failures[0]);
        Assert.StartsWith("DEBUG ", failures[1]);
        Assert.Contains("no other request until a call to the API succeeds", failures[1]);
        Assert.DoesNotContain("asked for again in", failures[1]);
        Assert.StartsWith("DEBUG ", failures[2]);
        Assert.DoesNotContain("asked for again in", failures[2]);
        Assert.StartsWith("WARN ", failures[3]);
        Assert.Contains("the producer stays down for", failures[3]);
        Assert.Contains("no other request until a call to the API succeeds", failures[3]);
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
}
