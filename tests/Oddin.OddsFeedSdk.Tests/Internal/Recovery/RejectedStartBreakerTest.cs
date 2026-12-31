using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// Tries to break the rule that a start the API rejected (it answers one outside its range with a 404) is not asked again, while any other failure keeps it:
/// the start is kept by more holders than the gaps' asked the rejection cleans.
/// </summary>
public class RejectedStartBreakerTest
{
    private static readonly TimeSpan EdgeTime = TimeSpan.FromMinutes(1);

    private static DateTimeOffset Edge(Harness harness)
        => DateTimeOffset.FromUnixTimeMilliseconds(
            harness.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds + (long)EdgeTime.TotalMilliseconds);

    /// <summary>A high priority session 1 and a low priority session 2 (no snapshot complete), a clamped recovery out.</summary>
    private static IOutbox.Call.Snapshot ClampedRecoveryLowPriorityMayHold(Harness split)
    {
        split.Open(1, MessageInterest.HighPriorityMessages);
        split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        split.Start();
        split.BothUp(1);
        for (int i = 0; i < 540; i++)
        {
            split.Advance(TimeSpan.FromSeconds(10));
            split.Alive(Harness.Pre);
            split.Alive(Harness.Live);
        }

        split.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        split.Machine.SessionAlive(1, Harness.Pre, split.Now(), Stamp.Of(split.Now()), false);
        split.Machine.ChannelLost(1);
        split.Machine.ChannelReopened(1);
        var clamped = split.LastSnapshot(Harness.Pre);
        // the window's start and the edge's minute
        Assert.Equal(Edge(split), clamped.After);
        return clamped;
    }

    /// <summary>
    /// A window of <paramref name="minutes"/>, one session, both producers up: <paramref name="tens"/> times ten seconds
    /// of alives, a live message of LIVE's before the last, and a session alive of PRE's at the end, subscribed or not.
    /// The session's channel is lost and reopened: both ask for a recovery. PRE's start is the feed's start when its
    /// session alive was not subscribed, and the end when it was, so that LIVE's start lies ten seconds before it,
    /// inside a window of a minute.
    /// </summary>
    private static Harness LostAfter(int tens, int minutes, bool subscribed)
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
            if (i == tens - 1)
            {
                feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
            }
        }

        feed.Machine.SessionAlive(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), subscribed);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        return feed;
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void AStartInsideTheWindowThatTheApiRejectedIsNotAskedAgain(int tens)
    {
        var shortWindow = LostAfter(tens, 1, false);
        var first = shortWindow.LastSnapshot(Harness.Pre);

        shortWindow.Refuse(first, 404);
        shortWindow.Advance(TimeSpan.FromSeconds(5));
        shortWindow.Alive(Harness.Pre);

        var again = shortWindow.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(first.RequestId, again.RequestId);
        if (tens == 4)
        {
            // the first millisecond past the start the API rejected, which is the edge
            Assert.Equal(RequireStart(first).AddMilliseconds(1), again.After);
        }
        else
        {
            // the edge, which lies past the start the API rejected
            Assert.Equal(
                DateTimeOffset.FromUnixTimeMilliseconds(
                    shortWindow.Now() - (long)TimeSpan.FromSeconds(45).TotalMilliseconds),
                again.After);
        }
    }

    [Fact]
    public void TwoRejectionsInARowAreFollowedByAFullSnapshot()
    {
        var shortWindow = LostAfter(5, 1, true);
        var first = shortWindow.LastSnapshot(Harness.Pre);
        shortWindow.Refuse(first, 404);
        shortWindow.Advance(TimeSpan.FromSeconds(5));
        shortWindow.Alive(Harness.Pre);
        var second = shortWindow.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.Equal(RequireStart(first).AddMilliseconds(1), second.After);

        shortWindow.Refuse(second, 404);
        shortWindow.Advance(TimeSpan.FromSeconds(10));
        shortWindow.Alive(Harness.Pre);

        var third = shortWindow.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(second.RequestId, third.RequestId);
        // a full snapshot, from no start
        Assert.Null(third.After);
    }

    [Fact]
    public void AStartTheApiRejectedForOneProducerIsNotTheMarkOfAnother()
    {
        var shortWindow = LostAfter(4, 1, true);
        var pre = shortWindow.LastSnapshot(Harness.Pre);
        var live = shortWindow.LastSnapshot(Harness.Live);
        // live's start lies before prematch's
        Assert.True(RequireStart(live) < RequireStart(pre));

        shortWindow.Refuse(pre, 404);
        shortWindow.Refuse(live, 503);
        shortWindow.Advance(TimeSpan.FromSeconds(5));
        shortWindow.Alive(Harness.Pre);
        shortWindow.Alive(Harness.Live);

        var again = shortWindow.LastSnapshot(Harness.Live);
        // asked for again
        Assert.NotEqual(live.RequestId, again.RequestId);
        // from live's own start
        Assert.Equal(live.After, again.After);
        // prematch past its rejected one
        Assert.Equal(RequireStart(pre).AddMilliseconds(1), shortWindow.LastSnapshot(Harness.Pre).After);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStartTheApiRejectedIsOnlyOneItAnsweredWithItsRangeAnswer(bool range)
    {
        var shortWindow = LostAfter(5, 1, true);
        var first = shortWindow.LastSnapshot(Harness.Pre);

        shortWindow.Refuse(first, 404, range);
        shortWindow.Advance(TimeSpan.FromSeconds(5));
        shortWindow.Alive(Harness.Pre);

        var again = shortWindow.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(first.RequestId, again.RequestId);
        if (range)
        {
            Assert.Equal(RequireStart(first).AddMilliseconds(1), again.After);
        }
        else
        {
            // from where it asked
            Assert.Equal(first.After, again.After);
        }
    }

    [Fact]
    public void AStartTheApiRejectedIsNotAskedAgainOfAProducerWithNoStatefulWindow()
    {
        var noWindow = LostAfter(5, 0, true);
        var first = noWindow.LastSnapshot(Harness.Pre);

        noWindow.Refuse(first, 404);
        noWindow.Advance(TimeSpan.FromSeconds(5));
        noWindow.Alive(Harness.Pre);

        var again = noWindow.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(first.RequestId, again.RequestId);
        // a full snapshot, from no start
        Assert.Null(again.After);
    }

    [Fact]
    public void AStartTheApiAnsweredWith503IsAskedAgainOfAProducerWithNoStatefulWindow()
    {
        var noWindow = LostAfter(5, 0, true);
        var first = noWindow.LastSnapshot(Harness.Pre);

        noWindow.Refuse(first, 503);
        noWindow.Advance(TimeSpan.FromSeconds(5));
        noWindow.Alive(Harness.Pre);

        var again = noWindow.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.Equal(first.After, again.After);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(70)]
    public void AStepBackOfTheProducersClockCapsTheStartPastTheRejectedOneAtItsNow(int minutesBehind)
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        split.Refuse(clamped, 404);
        var behind = TimeSpan.FromMinutes(minutesBehind);
        split.Machine.Alive(
            Harness.Pre,
            split.Now() - (long)behind.TotalMilliseconds,
            split.FeedClock.Stamp(),
            true);
        split.Advance(TimeSpan.FromSeconds(5));

        var again = split.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        if (minutesBehind == 30)
        {
            // past the producer's now is no start, but the mark plus a millisecond lies before it
            Assert.Equal(RequireStart(clamped).AddMilliseconds(1), again.After);
        }
        else
        {
            // the producer's now, which lies before the mark: the cap wins
            Assert.Equal(
                DateTimeOffset.FromUnixTimeMilliseconds(split.Now() - (long)behind.TotalMilliseconds),
                again.After);
        }
    }

    [Fact]
    public void AStartTheApiRejectedIsNotAskedAgainFromWhatALaneStillOwes()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        split.Complete(clamped, 1);
        split.Advance(TimeSpan.FromSeconds(2));
        split.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        var second = split.LastSnapshot(Harness.Pre);
        // session 2's loss asked again
        Assert.NotEqual(clamped.RequestId, second.RequestId);
        // from where the completed one asked
        Assert.Equal(clamped.After, second.After);

        split.Refuse(second, 404);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        split.Advance(TimeSpan.FromSeconds(10));
        split.Alive(Harness.Pre);

        var third = split.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(second.RequestId, third.RequestId);
        // not from the rejected start
        Assert.True(third.After!.Value > RequireStart(second));
    }

    [Fact]
    public void ControlAStartTheApiRejectedIsNotAskedAgainWhenALaneOwedItAndNoSecondLossCame()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        split.Complete(clamped, 1);
        split.Advance(TimeSpan.FromSeconds(2));
        split.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        var second = split.LastSnapshot(Harness.Pre);

        split.Refuse(second, 404);
        split.Advance(TimeSpan.FromSeconds(10));
        split.Alive(Harness.Pre);

        var third = split.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(second.RequestId, third.RequestId);
        // not from the rejected start
        Assert.True(third.After!.Value > RequireStart(second));
    }

    /// <summary>
    /// Session 2, which takes no snapshot complete, is disabled-for with the clamped recovery in flight: the disabled
    /// start keeps the recovery's start, which the gap takes at the enable. The API rejects the request (404) while
    /// the producer is disabled: the reissue after the enable must not ask from that start.
    /// </summary>
    [Theory]
    [InlineData(404)]
    public void AStartTheApiRejectedIsNotAskedAgainFromADisabledStartThatKeptIt(int status)
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        split.Advance(TimeSpan.FromSeconds(2));
        split.Producers.SetProducerState(Harness.Pre, false);

        split.Refuse(clamped, status);
        split.Advance(TimeSpan.FromSeconds(5));
        split.Producers.SetProducerState(Harness.Pre, true);
        split.Advance(TimeSpan.FromSeconds(1));
        split.Alive(Harness.Pre);

        var again = split.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // the reissue goes out at the enable, a second before the alive: the edge of that moment, past the rejected
        // start
        // from the edge as it is then, not the rejected start
        Assert.True(again.After!.Value > RequireStart(clamped));
        Assert.InRange(again.After!.Value, Edge(split).AddSeconds(-1), Edge(split));
    }

    /// <summary>
    /// A rejection, the retry completed, and then the producer is disabled for three hours, longer than the window (an
    /// hour): the request after the enable asks from the window's edge as it is then, not from the mark plus a
    /// millisecond, which lies two hours before the window's start and which the API would reject again.
    /// </summary>
    [Fact]
    public void AMarkBeforeTheWindowsStartDoesNotLowerTheStartOfALaterRecovery()
    {
        var hourWindow = new Harness(Harness.Settings(), false, 60);
        hourWindow.Open(1, MessageInterest.AllMessages);
        hourWindow.Start();
        hourWindow.BothUp(1);
        hourWindow.Advance(TimeSpan.FromMinutes(70));
        hourWindow.Alive(Harness.Pre);
        var clamped = hourWindow.LastSnapshot(Harness.Pre);
        hourWindow.Refuse(clamped, 404);
        hourWindow.Advance(TimeSpan.FromSeconds(5));
        hourWindow.Alive(Harness.Pre);
        var retry = hourWindow.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, retry.RequestId);
        hourWindow.Complete(retry, 1);
        hourWindow.Advance(TimeSpan.FromSeconds(1));
        hourWindow.LiveMessage(1, Harness.Pre, TimeSpan.Zero);

        hourWindow.Producers.SetProducerState(Harness.Pre, false);
        hourWindow.Advance(TimeSpan.FromHours(3));
        hourWindow.Producers.SetProducerState(Harness.Pre, true);
        hourWindow.Alive(Harness.Pre);

        var after = hourWindow.LastSnapshot(Harness.Pre);
        // asked for after the enable
        Assert.NotEqual(retry.RequestId, after.RequestId);
        // the window's start and the edge's minute, not the mark
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(
                hourWindow.Now() - 3_600_000 + (long)EdgeTime.TotalMilliseconds),
            after.After);
    }

    /// <summary>
    /// As above, and session 2's lane, which still owes the rejected start, is found late while the request from it is
    /// out: the lane keeps the start as part of its late start, which the lane's gap takes when it is on time again.
    /// The API rejects the request (404) before that: the reissue must not ask from it.
    /// </summary>
    [Fact]
    public void AStartTheApiRejectedIsNotAskedAgainFromTheLateStartOfALaneThatOwedIt()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        split.Complete(clamped, 1);
        split.Advance(TimeSpan.FromSeconds(2));
        split.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        var second = split.LastSnapshot(Harness.Pre);
        // from where the completed one asked
        Assert.Equal(clamped.After, second.After);
        split.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(25));
        split.Advance(TimeSpan.FromMilliseconds(10));
        // session 2's lane is late
        Assert.NotNull(split.Machine.LateFrom(2, Harness.Pre));

        split.Refuse(second, 404);
        split.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        split.Advance(TimeSpan.FromSeconds(10));
        split.Alive(Harness.Pre);

        var third = split.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(second.RequestId, third.RequestId);
        // not from the rejected start
        Assert.True(third.After!.Value > RequireStart(second));
    }

    private static DateTimeOffset RequireStart(IOutbox.Call.Snapshot call)
    {
        Assert.NotNull(call.After);
        return call.After!.Value;
    }
}
