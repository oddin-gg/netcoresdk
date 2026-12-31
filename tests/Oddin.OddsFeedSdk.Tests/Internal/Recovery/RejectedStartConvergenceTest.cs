using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// A start the API rejects (it answers one before its range of 3 days with a 404) is followed by a request that it can
/// take: a producer with no stateful window asks for a full snapshot after the first rejection, and a producer with a
/// window after the second, which asks from no start. Timeouts and 5xx answers say nothing of the start and leave the
/// steps alone.
/// </summary>
public class RejectedStartConvergenceTest
{
    private static readonly TimeSpan Range = TimeSpan.FromDays(3);

    /// <summary>The producer of window 0, its first recovery done and up, quiet for ten days; its alive then asks.</summary>
    private static Harness TenDaysQuiet(int windowMinutes)
    {
        var feed = new Harness(Harness.Settings(), false, windowMinutes);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        return feed;
    }

    /// <summary>What the API does: takes a start at or inside its range (exactly three days back included), else its 404.</summary>
    private static bool Takes(Harness feed, DateTimeOffset start)
        => start.ToUnixTimeMilliseconds() >= feed.Now() - (long)Range.TotalMilliseconds;

    private static void Api(Harness feed, IOutbox.Call.Snapshot call)
    {
        if (call.After != null && !Takes(feed, call.After.Value))
        {
            feed.Refuse(call, 404);
        }
        else
        {
            feed.Complete(call, 1);
        }
    }

    /// <summary>The producer's next request, asked for after the backoff of <paramref name="seconds"/>.</summary>
    private static IOutbox.Call.Snapshot Reissued(Harness feed, IOutbox.Call.Snapshot previous, int seconds)
    {
        feed.Advance(TimeSpan.FromSeconds(seconds));
        feed.Alive(Harness.Pre);
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(previous.RequestId, next.RequestId);
        return next;
    }

    private static DateTimeOffset At(Harness feed, TimeSpan from)
        => DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()) - from;

    [Fact]
    public void ARejectedStartOfAProducerWithNoWindowIsFollowedByAFullSnapshot()
    {
        var feed = TenDaysQuiet(0);
        var first = feed.LastSnapshot(Harness.Pre);
        Api(feed, first);
        var second = Reissued(feed, first, 5);
        // a full snapshot, from no start
        Assert.Null(second.After);
        Api(feed, second);

        // up
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        // first, rejected, taken
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        // nothing is missing
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ARejectedStartOfAProducerWithNoWindowIsFollowedByAFullSnapshotFromNoStart()
    {
        var feed = TenDaysQuiet(0);
        var first = feed.LastSnapshot(Harness.Pre);
        Api(feed, first);
        var second = Reissued(feed, first, 5);
        // a full snapshot, from no start
        Assert.Null(second.After);
        Api(feed, second);
        // up
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        // first, rejected, full snapshot taken
        Assert.Equal(3, feed.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void AFullSnapshotThatIsRejectedToIsAskedForAtTheCapAndCoolDown()
    {
        var feed = TenDaysQuiet(0);
        var request = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(request, 404);
        var backoff = 5;
        for (int i = 0; i < 3; i++)
        {
            request = Reissued(feed, request, backoff);
            feed.Refuse(request, 404);
            backoff *= 2;
        }

        // the last of them a full snapshot
        Assert.Null(request.After);
        // the first, and four
        Assert.Equal(5, feed.Snapshots(Harness.Pre).Count);
        // the cap is spent
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));

        long spent = feed.Now();
        var last = request;
        while (feed.Now() - spent < (long)TimeSpan.FromMinutes(10).TotalMilliseconds
               && feed.Snapshots(Harness.Pre).Count == 5)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
        }

        // not before the cool-down
        Assert.True(feed.Now() - spent >= (long)TimeSpan.FromMinutes(10).TotalMilliseconds);
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(last.RequestId, again.RequestId);
        // one request after it
        Assert.Equal(6, feed.Snapshots(Harness.Pre).Count);
        // the steps go on: a full snapshot again
        Assert.Null(again.After);
    }

    [Fact]
    public void AFailureWithNoAnswerLeavesTheStartAsItIs()
    {
        var feed = TenDaysQuiet(0);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first);

        var second = Reissued(feed, first, 5);
        // from where it asked
        Assert.Equal(first.After, second.After);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    public void AFiveHundredBeforeARejectionDoesNotMoveTheStepsOn(int status)
    {
        var feed = TenDaysQuiet(0);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, status);
        var second = Reissued(feed, first, 5);
        // the start is kept
        Assert.Equal(first.After, second.After);
        feed.Refuse(second, 404);

        var third = Reissued(feed, second, 10);
        // the first rejection: a full snapshot
        Assert.Null(third.After);
        feed.Refuse(third, status);
        var fourth = Reissued(feed, third, 20);
        // a full snapshot again: the 5xx is no rejection
        Assert.Null(fourth.After);
    }

    [Fact]
    public void AStepBackOfTheProducersClockNeitherAsksFromItsFutureNorResetsTheSteps()
    {
        var feed = TenDaysQuiet(0);
        var first = feed.LastSnapshot(Harness.Pre);
        long behind = (long)TimeSpan.FromHours(2).TotalMilliseconds;
        // the alives that show the clock before the step fall out of the last minute, which the start counts from
        for (int i = 0; i < 7; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Machine.Alive(Harness.Pre, feed.Now() - behind, feed.FeedClock.Stamp(), true);
        }

        feed.Refuse(first, 404);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Machine.Alive(Harness.Pre, feed.Now() - behind, feed.FeedClock.Stamp(), true);
        var second = feed.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(first.RequestId, second.RequestId);
        // a full snapshot, from no start, not from the producer's future
        Assert.Null(second.After);
        feed.Refuse(second, 404);

        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Machine.Alive(Harness.Pre, feed.Now() - behind, feed.FeedClock.Stamp(), true);
        var third = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(second.RequestId, third.RequestId);
        // the steps went on: a full snapshot again
        Assert.Null(third.After);
    }

    [Fact]
    public void ACompletedRecoveryClearsTheSteps()
    {
        var feed = TenDaysQuiet(0);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        var second = Reissued(feed, first, 5);
        feed.Complete(second, 1);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);

        // the clock moves with no tick, and the queue is lost at once: a tick after the completion would clear the
        // steps of a producer with nothing missing on its own, and the test would pass without the completion's clear
        feed.Clock.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(second.RequestId, next.RequestId);
        // from where the lane's queue was lost, not from the API's range
        Assert.True(next.After!.Value < At(feed, Range));
    }

    [Fact]
    public void ASingleRejectionOfAProducerWithAWindowIsFollowedByAStart()
    {
        var feed = LostAfter(5, 1);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        var second = Reissued(feed, first, 5);
        // a start
        Assert.NotNull(second.After);
        Assert.True(second.After!.Value > first.After!.Value);
        feed.Complete(second, 1);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);

        var requests = feed.Snapshots(Harness.Pre);
        // nothing asked for after it
        Assert.Equal(second.RequestId, requests[^1].RequestId);
    }

    [Fact]
    public void ASecondRejectionOfAProducerWithAWindowIsFollowedByAFullSnapshot()
    {
        var feed = LostAfter(5, 1);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        var second = Reissued(feed, first, 5);
        // a millisecond past
        Assert.Equal(first.After!.Value.AddMilliseconds(1), second.After);
        feed.Refuse(second, 404);

        var third = Reissued(feed, second, 10);
        // a full snapshot
        Assert.Null(third.After);
        feed.Complete(third, 1);
        // up
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void AReissueOfAProducerWithNoWindowIsAFullSnapshotWhateverTheClocksShow()
    {
        var feed = TenDaysQuiet(0);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        feed.Machine.Alive(
            Harness.Pre,
            feed.Now() - (long)TimeSpan.FromSeconds(30).TotalMilliseconds,
            feed.FeedClock.Stamp(),
            true);

        var second = Reissued(feed, first, 5);
        // a full snapshot, from no start
        Assert.Null(second.After);
    }

    [Fact]
    public void TheResumePointAfterAFullSnapshotOfARejectedStartLiesInTheApisRange()
    {
        var feed = TenDaysQuiet(0);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        var second = Reissued(feed, first, 5);
        // a full snapshot
        Assert.Null(second.After);
        feed.Complete(second, 1);

        var point = feed.TimestampForRecovery(Harness.Pre);
        // not the start of a gap the API cannot recover
        Assert.NotNull(point);
        Assert.True(point.Value >= At(feed, Range));
    }

    [Fact]
    public void AFullSnapshotThatCompletedClearsTheSteps()
    {
        var feed = TenDaysQuiet(0);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        var second = Reissued(feed, first, 5);
        feed.Refuse(second, 404);
        var third = Reissued(feed, second, 10);
        // a full snapshot
        Assert.Null(third.After);
        feed.Complete(third, 1);

        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var next = feed.LastSnapshot(Harness.Pre);
        // asked for the lost queue
        Assert.NotEqual(third.RequestId, next.RequestId);
        // from where the lane's queue was lost
        Assert.NotNull(next.After);
    }

    [Fact]
    public void AStreakThatEndsWithNothingMissingClearsTheSteps()
    {
        var feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var first = feed.LastSnapshot(Harness.Pre);
        // a start
        Assert.NotNull(first.After);
        feed.Refuse(first, 404);
        var second = Reissued(feed, first, 5);
        feed.Close(1);
        feed.Refuse(second, 404);
        int requests = feed.Snapshots(Harness.Pre).Count;

        feed.Open(2, MessageInterest.AllMessages);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        // asked for again
        Assert.True(feed.Snapshots(Harness.Pre).Count > requests);
        // from a start
        Assert.NotNull(feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void ASessionClosingAfterTwoRejectionsClearsTheStepsWithNoTick()
    {
        var feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first, 404);
        var second = Reissued(feed, first, 5);
        feed.Refuse(second, 404);
        feed.Close(1);
        int requests = feed.Snapshots(Harness.Pre).Count;

        feed.Open(2, MessageInterest.AllMessages);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        // asked for again
        Assert.True(feed.Snapshots(Harness.Pre).Count > requests);
        // from a start
        Assert.NotNull(feed.LastSnapshot(Harness.Pre).After);
    }

    /// <summary>
    /// A refusal of the credentials and a 429 between two rejections: the count neither moves nor clears. The refusal
    /// holds the next request, its backoff long over, until a call succeeds, and each request asks from the same
    /// millisecond past the rejected start.
    /// </summary>
    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public void ARefusalOfTheCredentialsAndA429BetweenTwoRejectionsNeitherMoveNorClearTheCount(int refusal)
    {
        var feed = new Harness(Harness.Settings(), false, 60);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var first = feed.LastSnapshot(Harness.Pre);
        Assert.NotNull(first.After);
        long rejected = first.After!.Value.ToUnixTimeMilliseconds();

        // the first rejection
        feed.Refuse(first, 404);
        feed.Advance(TimeSpan.FromSeconds(5));
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.Equal(rejected + 1, second.After!.Value.ToUnixTimeMilliseconds());

        // no request goes out until a call to the API succeeds, however long that takes
        feed.Refuse(second, refusal);
        for (int i = 0; i < 6; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
        }

        Assert.Equal(second.RequestId, feed.LastSnapshot(Harness.Pre).RequestId);
        feed.LastSuccessAt = feed.FeedClock.MonoMillis();
        feed.Advance(TimeSpan.FromSeconds(1));
        var third = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(second.RequestId, third.RequestId);
        Assert.Equal(rejected + 1, third.After!.Value.ToUnixTimeMilliseconds());

        // a 429 says nothing of the start either
        feed.RateLimit(third, 30_000);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(third.RequestId, feed.LastSnapshot(Harness.Pre).RequestId);
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
        }

        var fourth = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(third.RequestId, fourth.RequestId);
        Assert.Equal(rejected + 1, fourth.After!.Value.ToUnixTimeMilliseconds());

        // the second rejection in a row asks for a full snapshot: neither the refusal nor the 429 moved or cleared the count
        feed.Refuse(fourth, 404);
        int before = feed.Snapshots(Harness.Pre).Count;
        for (int i = 0; i < 100 && feed.Snapshots(Harness.Pre).Count == before; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
        }

        var fifth = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(fourth.RequestId, fifth.RequestId);
        Assert.Null(fifth.After);
    }

    /// <summary>A rejection that arrives after the request was given up changes neither the start nor the count.</summary>
    [Fact]
    public void ARejectionAfterTheRequestWasGivenUpChangesNeitherTheStartNorTheCount()
    {
        var feed = new Harness(Harness.Settings(), false, 60);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var first = feed.LastSnapshot(Harness.Pre);
        Assert.NotNull(first.After);

        // the connection goes down with the request in flight, and the request is given up
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.Equal(first.After, second.After);

        // the rejection of the given-up request arrives late: it changes neither the start nor the count
        feed.Refuse(first, 404);
        Assert.Equal(first.After, feed.LastSnapshot(Harness.Pre).After);
        Assert.False(feed.Machine.Refused(Harness.Pre));

        // the next rejection of the request in flight is the first of the streak: the reissue asks from a start
        feed.Refuse(second, 404);
        feed.Advance(TimeSpan.FromSeconds(5));
        var third = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(second.RequestId, third.RequestId);
        Assert.NotNull(third.After);
        Assert.True(third.After!.Value > first.After!.Value);
    }

    /// <summary>
    /// A rejection of a start the producer's clock stepped back behind keeps the later mark: the second rejection is of
    /// a start before the first, and once the clock is back on time a later gap between the two asks from past the
    /// later one.
    /// </summary>
    [Fact]
    public void ARejectionOfAStartBeforeTheLastRejectedOneKeepsTheLaterMark()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        split.Open(1, MessageInterest.HighPriorityMessages);
        split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, true));
        split.Start();
        split.BothUp(1, 2);
        for (int i = 0; i < 540; i++)
        {
            split.Advance(TimeSpan.FromSeconds(10));
            split.Alive(Harness.Pre);
            split.Alive(Harness.Live);
        }

        long t0 = split.Now();
        long gap = t0 - (long)TimeSpan.FromMinutes(65).TotalMilliseconds;
        // session 2's checkpoint lies between the start the clock will step back to and the one the first request asks
        // from; the delivery is of a queue the machine knows gone, so it moves the checkpoint but is no sample and sets
        // no late start
        split.Machine.Processed(2, Harness.Pre, gap, gap, Stamp.Of(t0), 0, 0);
        split.Machine.SessionAlive(1, Harness.Pre, t0, Stamp.Of(t0), false);
        split.Machine.ChannelLost(1);
        split.Machine.ChannelReopened(1);
        var first = split.LastSnapshot(Harness.Pre);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(t0 - (long)TimeSpan.FromHours(1).TotalMilliseconds + 60_000),
            first.After);
        long rejected = first.After!.Value.ToUnixTimeMilliseconds();
        split.Refuse(first, 404);

        long behind = (long)TimeSpan.FromMinutes(70).TotalMilliseconds;
        split.Machine.Alive(Harness.Pre, split.Now() - behind, split.FeedClock.Stamp(), true);
        split.Advance(TimeSpan.FromSeconds(5));
        var second = split.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.True(second.After!.Value.ToUnixTimeMilliseconds() < rejected);
        split.Refuse(second, 404);

        // the only session with a gap closes; nothing is missing, so the steps are cleared without a completion
        split.Close(1);
        split.Advance(TimeSpan.FromSeconds(10));
        split.Alive(Harness.Pre);
        // session 2's queue is lost: its gap starts between the start the clock stepped back to and the first rejected one
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        var third = split.LastSnapshot(Harness.Pre);
        Assert.NotEqual(second.RequestId, third.RequestId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(rejected + 1), third.After);
    }

    /// <summary>
    /// A producer with no window still holds the floor of a start the API rejected once the steps are cleared: a later
    /// gap that began before it asks from a millisecond past it.
    /// </summary>
    [Fact]
    public void ARejectedStartStillHoldsTheFloorOfAProducerWithNoWindowAfterTheStepsCleared()
    {
        var feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var first = feed.LastSnapshot(Harness.Pre);
        Assert.NotNull(first.After);
        feed.Refuse(first, 404);
        feed.Advance(TimeSpan.FromSeconds(5));
        var full = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, full.RequestId);
        Assert.Null(full.After);
        feed.Close(1);
        feed.Refuse(full, 404);
        // a new session opens: its gap begins at the producer's last subscribed alive, before the rejected start
        feed.Open(2, MessageInterest.AllMessages);
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(full.RequestId, next.RequestId);
        Assert.Equal(first.After!.Value.AddMilliseconds(1), next.After);
    }

    /// <summary>
    /// A streak that ends with nothing missing clears the steps at the failure, also when the producer never completed
    /// a recovery and so is not brought up, which would clear them too.
    /// </summary>
    [Fact]
    public void AStreakThatEndsWithNothingMissingClearsTheStepsBeforeTheFirstRecoveryCompleted()
    {
        var feed = new Harness(Harness.Settings(), false, 60);
        long start = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, start);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(start), first.After);
        feed.Refuse(first, 404);
        feed.Advance(TimeSpan.FromSeconds(5));
        var second = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);
        feed.Close(1);
        feed.Refuse(second, 404);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Advance(TimeSpan.FromSeconds(10));
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(second.RequestId, next.RequestId);
        // the steps were cleared, so the new lane's gap asks from a start, not for a full snapshot
        Assert.NotNull(next.After);
    }

    /// <summary>
    /// A streak that ends with nothing missing clears the steps at the tick when the producer is not brought up for it:
    /// the producer never completed a recovery.
    /// </summary>
    [Fact]
    public void AStreakThatEndsWithNothingMissingClearsTheStepsAtTheTickWhenTheProducerNeverRecovered()
    {
        var feed = new Harness(Harness.Settings(), false, 60);
        long start = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, start);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        long aliveAt = feed.Now();
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(start), first.After);
        feed.Refuse(first, 404);
        feed.Advance(TimeSpan.FromSeconds(5));
        var second = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(second, 404);
        feed.Close(1);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Open(2, MessageInterest.AllMessages);
        feed.Advance(TimeSpan.FromSeconds(9));
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(second.RequestId, next.RequestId);
        // the steps were cleared at the tick, so the new lane's gap asks from a start, not for a full snapshot
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(aliveAt), next.After);
    }

    /// <summary>
    /// A refusal of the credentials between two rejections of the same lost start counts neither as a rejection nor as
    /// one that clears the count: the queue is lost so that its gap is numbered anew, a call succeeds, and the API
    /// rejects the start again; the second rejection then asks for a full snapshot.
    /// </summary>
    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public void ACredentialsRefusalBetweenTwoRejectionsOfTheSameLostStartKeepsTheCount(int refusal)
    {
        var feed = LostAfter(5, 1);
        var first = feed.LastSnapshot(Harness.Pre);
        Assert.NotNull(first.After);
        // the first rejection
        feed.Refuse(first, 404);
        var second = Reissued(feed, first, 5);
        // a millisecond past the rejected start
        Assert.Equal(first.After!.Value.AddMilliseconds(1), second.After);

        // the credentials are refused: neither a rejection nor one that clears the count
        feed.Refuse(second, refusal);
        // the producer's queue is lost, so its gap is numbered anew
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.LastSuccessAt = feed.FeedClock.MonoMillis() + 1;
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        var third = feed.LastSnapshot(Harness.Pre);
        // asked for again, from the same lost start
        Assert.NotEqual(second.RequestId, third.RequestId);
        Assert.Equal(second.After, third.After);

        // the second rejection of the same lost start asks for a full snapshot
        feed.Refuse(third, 404);
        feed.Advance(TimeSpan.FromSeconds(20));
        feed.Alive(Harness.Pre);
        var fourth = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(third.RequestId, fourth.RequestId);
        Assert.Null(fourth.After);
    }

    /// <summary>The producer of <paramref name="minutes"/> window, in the state the first test of the breaker's class leaves it.</summary>
    private static Harness LostAfter(int tens, int minutes)
    {
        var feed = new Harness(Harness.Settings(), false, minutes);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        for (int i = 1; i <= tens; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
            feed.Alive(Harness.Live);
        }

        feed.Machine.SessionAlive(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), true);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        return feed;
    }
}
