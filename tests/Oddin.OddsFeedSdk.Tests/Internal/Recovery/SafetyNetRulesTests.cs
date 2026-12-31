using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>Rules of the safety net's reset that no test of the Java SDK notices when they are broken.</summary>
public class SafetyNetRulesTests
{
    private const long OldMillis = 180_000;

    /// <summary>Session 1 takes old messages until the net has asked both producers for a recovery.</summary>
    /// <returns>the seconds that took</returns>
    private static int AskedFor(Harness feed, long queueEpoch)
    {
        int before = feed.Calls.Count;
        int second = 0;
        while (second < 600 && feed.Calls.Count == before)
        {
            second++;
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            Late(feed, queueEpoch);
            feed.Machine.Tick();
        }

        Assert.Equal(before + 2, feed.Calls.Count);
        return second;
    }

    private static void ResetOrdered(Harness feed, long queueEpoch)
    {
        AskedFor(feed, queueEpoch);
        int resets = feed.Resets.Count;
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(resets + 1, feed.Resets.Count);
    }

    /// <summary>Session 1 has handled a prematch message three minutes old, taken now from the queue of the epoch.</summary>
    private static void Late(Harness feed, long queueEpoch)
    {
        long now = feed.Now();
        feed.Machine.Processed(
            1, Harness.Pre, now - OldMillis, now - OldMillis, feed.FeedClock.Stamp(), queueEpoch, 0, feed.FeedClock.MonoMillis());
    }

    [Fact]
    public void ALateDeliveryOfTheQueueTheResetClosedSaysNothingOfTheNewOne()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        ResetOrdered(feed, 1);
        feed.Machine.ResetDone(1, feed.ResetNumbers[^1], true, 1, 2);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));

        Late(feed, 1);
        Assert.Null(feed.Machine.LateFrom(1, Harness.Pre));
        Late(feed, 2);
        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
    }

    [Fact]
    public void TheQueueAResetReportsIsTheOneTheNextResetReplaces()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        ResetOrdered(feed, 1);
        feed.Machine.ResetDone(1, feed.ResetNumbers[^1], true, 1, 2);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        ResetOrdered(feed, 2);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));

        // of the queue being replaced, though later than the one the first reset closed
        Late(feed, 2);
        Assert.Null(feed.Machine.LateFrom(1, Harness.Pre));
        Late(feed, 3);
        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
    }

    [Fact]
    public void AnAnswerTheMachineHandlesLateIsJudgedByTheClockOfThatMoment()
    {
        // a minute's maximum inactivity: an alive is recent for a minute, its offset fresh for two intervals
        var feed = new Harness(Harness.Settings(TimeSpan.FromSeconds(60)));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        AskedFor(feed, 1);

        long answeredAt = feed.FeedClock.MonoMillis();
        feed.Clock.Advance(TimeSpan.FromSeconds(30));
        foreach (long producer in new long[] { Harness.Pre, Harness.Live })
        {
            feed.Machine.Answered(
                producer, feed.LastSnapshot(producer).RequestId, new RequestOutcome.Accepted(null), answeredAt);
        }

        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "producer offset stale" }, feed.FailureReasons);
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
    }

    [Fact]
    public void AResetNotMadeForADisabledProducerWaitsTheWholeBackoffFromALateAnswer()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        AskedFor(feed, 1);

        long answeredAt = feed.FeedClock.MonoMillis();
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.Answered(
            Harness.Pre, feed.LastSnapshot(Harness.Pre).RequestId, new RequestOutcome.Accepted(null), answeredAt);

        Assert.Empty(feed.Resets);
        Assert.Equal(
            new List<long> { (long)feed.ConfiguredSettings.FirstResetBackoff.TotalMilliseconds },
            feed.FailureBackoffs);
    }

    [Fact]
    public void AResetIsReportedWithTheAgeItWasDecidedWith()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        ResetOrdered(feed, 1);
        feed.Clock.Advance(TimeSpan.FromSeconds(7));
        feed.Machine.ResetDone(1, feed.ResetNumbers[^1], true, 1, 2);

        Assert.Equal(new List<long> { OldMillis }, feed.ResetAges);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3_600_000)]
    public void MessagesWithoutAPositiveTimestampNeverMakeTheNetAsk(long timestamp)
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        // well past the window after the limit
        for (int second = 1; second <= 300; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.Machine.Processed(1, Harness.Pre, timestamp, feed.FeedClock.Stamp(), 0);
            feed.Machine.Tick();
        }

        Assert.Equal(before, feed.Calls.Count);
    }

    [Fact]
    public void AStaleSampleTakenBeforeOneOnTimeStartsNoWindowWhateverItsWallReadingSays()
    {
        var feed = new Harness(Harness.Settings(), true);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long now = feed.Now();
        long mono = feed.FeedClock.MonoMillis();
        feed.Machine.Processed(1, Harness.Pre, now, feed.FeedClock.Stamp(), 0);

        // taken five hundred millis before the one on time, though its wall reading says after, and handled last
        feed.Machine.Processed(1, Harness.Pre, now - OldMillis, new Stamp(now + 500, mono - 500), 0);

        Assert.Equal(61, AskedFor(feed, 1));
    }
}
