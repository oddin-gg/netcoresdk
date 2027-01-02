using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Managers.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// What a producer missed while the client had it disabled: at the disable each session remembers where it had got
/// to, its disabled start, and at the enable each gets a gap from there, the producer is down for it with the cause
/// <see cref="StatusCause.EnabledAgain"/>, and a recovery from the earliest is asked for through the usual path. The
/// dispatchers drop the producer's messages meanwhile and tell the machine nothing of a live one, so the tests here
/// tell it nothing either.
/// </summary>
public class DisabledPeriodTest
{
    private readonly Harness feed = new();

    /// <summary>One session, both producers up, and a live message of the live producer taken two seconds later.</summary>
    private long UpWithACheckpoint()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        return feed.Machine.Checkpoint(1, Harness.Live);
    }

    [Fact]
    public void AShortDisableIsRecoveredFromTheCheckpointAtTheDisableAndTheProducerIsDownUntilThatCompletes()
    {
        long atDisable = UpWithACheckpoint();
        int before = feed.Snapshots(Harness.Live).Count;
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(3));
        // nothing asked while disabled
        Assert.Equal(before, feed.Snapshots(Harness.Live).Count);

        feed.Producers.SetProducerState(Harness.Live, true);
        // asked for at the enable
        Assert.Equal(before + 1, feed.Snapshots(Harness.Live).Count);
        var recovery = feed.LastSnapshot(Harness.Live);
        // from the checkpoint at the disable
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(atDisable), recovery.After);
        var down = feed.LastStatus(Harness.Live)!;
        Assert.True(down.Down);
        Assert.Equal(StatusCause.EnabledAgain, down.Cause);
        Assert.Equal(ProducerStatusReason.DownOther, down.Reason());

        feed.Advance(TimeSpan.FromSeconds(1));
        // until the recovery completes
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        // one recovery
        Assert.Equal(before + 1, feed.Snapshots(Harness.Live).Count);
        feed.Complete(recovery, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.RecoveryCompleted, feed.LastStatus(Harness.Live)!.Cause);
        // the other producer is not touched
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void TheResumePointMovesPastTheDisabledStartOnceTheDisabledTimeIsRecovered()
    {
        long atDisable = UpWithACheckpoint();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(3));
        feed.Producers.SetProducerState(Harness.Live, true);
        // held at the disabled start until it is recovered
        Assert.True(feed.TimestampForRecovery(Harness.Live) <= DateTimeOffset.FromUnixTimeMilliseconds(atDisable));

        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        feed.RunWithAlives(TimeSpan.FromMinutes(1));
        // past the disabled start once the disabled time is recovered
        Assert.True(feed.TimestampForRecovery(Harness.Live) > DateTimeOffset.FromUnixTimeMilliseconds(atDisable));
    }

    [Fact]
    public void ADisableLongerThanTheInactivityLimitIsRecoveredFromTheCheckpointAtTheDisableNotFromTheLastAlive()
    {
        long atDisable = UpWithACheckpoint();
        long lastAlive = Harness.StartAt.ToUnixTimeMilliseconds();
        // the checkpoint is later than the last alive
        Assert.True(atDisable > lastAlive);
        int before = feed.Snapshots(Harness.Live).Count;
        feed.Producers.SetProducerState(Harness.Live, false);
        for (int second = 1; second <= 60; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                // the alive channel still hears the producer; the machine ignores it while it is disabled
                feed.Alive(Harness.Live);
            }

            feed.Machine.Tick();
        }

        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        // not down for no alive: the producer was disabled, not silent
        Assert.DoesNotContain(feed.StatusesOf(Harness.Live), change => change.Cause == StatusCause.AliveIntervalViolation);
        Assert.Equal(StatusCause.EnabledAgain, feed.StatusesOf(Harness.Live)[^1].Cause);
        // not before an alive says the producer is there
        Assert.Equal(before, feed.Snapshots(Harness.Live).Count);

        feed.Alive(Harness.Live);
        Assert.Equal(before + 1, feed.Snapshots(Harness.Live).Count);
        var recovery = feed.LastSnapshot(Harness.Live);
        // from the checkpoint at the disable, not from the last alive
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(atDisable), recovery.After);
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        feed.Complete(recovery, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.RecoveryCompleted, feed.LastStatus(Harness.Live)!.Cause);
    }

    /// <summary>
    /// The first alive's clock correction numbers the producer's own gap anew while a clamped recovery that covers it
    /// is in flight: the client's start is 55 minutes old, the producer is disabled before its first alive and enabled
    /// seventy minutes on, the first alive is unsubscribed (the producer's gap opens at it), and the recovery that goes
    /// out is clamped to the window. A second alive shows the producer's clock ten seconds behind the first's placing,
    /// which takes the disable back. Session 1 closes then, and with it the lane's gap, which would carry where the
    /// recovery asked as well; session 2, which opens after the recovery was asked, has a gap that does not. The
    /// producer's gap alone carries it, and the API's refusal (a 503) asks for the recovery again from no later than the
    /// clamped one.
    /// </summary>
    [Fact]
    public void AFirstAliveClockCorrectionWhileAClampedRecoveryIsInFlightKeepsWhereItAsked()
    {
        var hourWindow = new Harness(Harness.Settings(), false, 60);
        hourWindow.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre, hourWindow.Now() - (long)TimeSpan.FromMinutes(55).TotalMilliseconds);
        hourWindow.Open(1, MessageInterest.AllMessages);
        hourWindow.Machine.Start();
        hourWindow.Machine.ConnectionUp();
        hourWindow.Advance(TimeSpan.FromSeconds(2));
        hourWindow.Producers.SetProducerState(Harness.Pre, false);
        hourWindow.Advance(TimeSpan.FromMinutes(70));
        hourWindow.Producers.SetProducerState(Harness.Pre, true);
        hourWindow.Advance(TimeSpan.FromSeconds(1));
        hourWindow.Unsubscribed(Harness.Pre);
        var snapshots = hourWindow.Snapshots(Harness.Pre);
        // a recovery asked for after the first alive
        Assert.NotEmpty(snapshots);
        var clamped = snapshots[^1];
        // clamped to the window
        Assert.NotNull(clamped.After);
        long behind = (long)TimeSpan.FromSeconds(10).TotalMilliseconds;
        hourWindow.Advance(TimeSpan.FromSeconds(1));
        hourWindow.Machine.Alive(
            Harness.Pre, hourWindow.Now() - behind, hourWindow.Now() - behind, hourWindow.FeedClock.Stamp(), true);
        // still in flight
        Assert.Equal(clamped.RequestId, hourWindow.Machine.InFlightRecovery(Harness.Pre));

        hourWindow.Close(1);
        hourWindow.Open(2, MessageInterest.AllMessages);
        // the new session's gap is the recovery's start or later: it holds nothing the clamped one asked
        Assert.True(
            hourWindow.Machine.GapFrom(2, Harness.Pre) > clamped.After!.Value.ToUnixTimeMilliseconds());
        hourWindow.Refuse(clamped, 503);
        hourWindow.Advance(TimeSpan.FromSeconds(5));
        hourWindow.Machine.Alive(
            Harness.Pre, hourWindow.Now() - behind, hourWindow.Now() - behind, hourWindow.FeedClock.Stamp(), true);

        var again = hourWindow.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // no later than where the first asked
        Assert.True(again.After <= clamped.After);
    }

    [Fact]
    public void ADisableLongerThanTheStatefulRecoveryWindowIsClampedToTheWindowAsAnyGapThatOld()
    {
        var hourWindow = new Harness(Harness.Settings(), false, 60);
        hourWindow.Open(1, MessageInterest.AllMessages);
        hourWindow.Start();
        hourWindow.BothUp(1);
        hourWindow.Clock.Advance(TimeSpan.FromSeconds(2));
        hourWindow.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        long atDisable = hourWindow.Machine.Checkpoint(1, Harness.Live);
        hourWindow.Producers.SetProducerState(Harness.Live, false);
        hourWindow.Advance(TimeSpan.FromHours(2));

        hourWindow.Producers.SetProducerState(Harness.Live, true);
        // the gap starts where the session had got to
        Assert.Equal(atDisable, hourWindow.Machine.GapFrom(1, Harness.Live));
        hourWindow.Alive(Harness.Live);
        // from a minute past the window's start, as the clamp asks for any gap older than the window
        Assert.Equal(
            hourWindow.Clock.GetUtcNow().AddHours(-1).Add(RecoveryMachine.WindowEdgeMargin),
            hourWindow.LastSnapshot(Harness.Live).After);
        Assert.Equal(StatusCause.EnabledAgain, hourWindow.LastStatus(Harness.Live)!.Cause);
    }

    [Fact]
    public void ADisableAndAnEnableWithNoTickNorMessageBetweenAskForOneRecoveryAnyway()
    {
        long atDisable = UpWithACheckpoint();
        int before = feed.Snapshots(Harness.Live).Count;
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Advance(TimeSpan.FromSeconds(1));

        // one, and only one
        Assert.Equal(before + 1, feed.Snapshots(Harness.Live).Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(atDisable), feed.LastSnapshot(Harness.Live).After);
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
    }

    [Fact]
    public void AnEnableWhileARecoveryWhoseMessagesWereNotDroppedIsInFlightKeepsTheProducerDownUntilOneAfterTheGapCompletes()
    {
        long atDisable = UpWithACheckpoint();
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var inFlight = feed.LastSnapshot(Harness.Live);
        feed.Accept(inFlight);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);

        // the new gap joins it
        Assert.Equal(inFlight.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        // its snapshot and marker came after the enable, so the session got them
        feed.Machine.SnapshotComplete(1, Harness.Live, inFlight.RequestId);
        // asked for before the disable, it does not cover what was dropped since
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        var after = feed.LastSnapshot(Harness.Live);
        Assert.NotEqual(inFlight.RequestId, after.RequestId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(atDisable), after.After);

        feed.Complete(after, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    [Fact]
    public void AnEnableWhileARecoveryWhoseMessagesOneSessionDroppedIsInFlightAsksOnceForBothGaps()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        feed.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        feed.Machine.ConnectionDown();
        feed.Machine.ConnectionUp();
        var inFlight = feed.LastSnapshot(Harness.Live);
        feed.Accept(inFlight);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, false);
        // session 2's dispatcher dropped its messages; session 1 had taken them before the disable
        feed.Machine.RecoveryDiscarded(2, Harness.Live, inFlight.RequestId);
        feed.Producers.SetProducerState(Harness.Live, true);

        // session 1 is still awaited
        Assert.Equal(inFlight.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        int before = feed.Snapshots(Harness.Live).Count;
        feed.Machine.SnapshotComplete(1, Harness.Live, inFlight.RequestId);

        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        // one more, for both gaps
        Assert.Equal(before + 1, feed.Snapshots(Harness.Live).Count);
        var after = feed.LastSnapshot(Harness.Live);
        // from where the dropped recovery began, the earlier of the two
        Assert.Equal(inFlight.After, after.After);
        feed.Advance(TimeSpan.FromSeconds(1));
        // the cause stays
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        feed.Complete(after, 1, 2);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    /// <summary>
    /// The session's checkpoint is past where the recovery in flight began, as it has taken a live message since. What
    /// its dispatcher drops of that recovery, a message or only its marker, it tells the machine, so the one recovery
    /// after the enable asks from where the first did, not from the checkpoint, whatever the first was asked for.
    /// </summary>
    [Theory]
    [InlineData(AskedFor.Silent, false)]
    [InlineData(AskedFor.Silent, true)]
    [InlineData(AskedFor.Unsubscribed, false)]
    [InlineData(AskedFor.Unsubscribed, true)]
    [InlineData(AskedFor.ConnectionLost, false)]
    [InlineData(AskedFor.ConnectionLost, true)]
    public void ARecoveryDroppedByADisableIsAskedAgainOnceFromWhereItBeganNotFromTheCheckpoint(
        AskedFor cause, bool markerDropped)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        switch (cause)
        {
            case AskedFor.Silent:
                feed.Advance(TimeSpan.FromSeconds(25));
                feed.Alive(Harness.Live);
                // the session takes it too: on time, with no late start of its own that reaches back
                feed.SessionAlive(1, Harness.Live);
                break;
            case AskedFor.Unsubscribed:
                feed.Unsubscribed(Harness.Live);
                break;
            case AskedFor.ConnectionLost:
                feed.Machine.ConnectionDown();
                feed.Advance(TimeSpan.FromSeconds(3));
                feed.Machine.ConnectionUp();
                feed.Alive(Harness.Live);
                break;
        }

        var first = feed.LastSnapshot(Harness.Live);
        Assert.Equal(first.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        feed.Accept(first);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Live);
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        Assert.True(
            feed.Machine.Checkpoint(1, Harness.Live) > first.After!.Value.ToUnixTimeMilliseconds(),
            "the checkpoint is past where the recovery began");
        int before = feed.Snapshots(Harness.Live).Count;

        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, first.RequestId);
        if (markerDropped)
        {
            feed.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);
        }

        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Live);
        if (!markerDropped)
        {
            feed.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);
        }

        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "the dropped recovery brings nothing up");
        Assert.True(feed.Snapshots(Harness.Live).Count == before + 1, "one recovery more");
        var again = feed.LastSnapshot(Harness.Live);
        Assert.True(again.After == first.After, "from where the dropped one began");

        feed.Complete(again, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        feed.RunWithAlives(TimeSpan.FromMinutes(5));
        Assert.True(feed.Snapshots(Harness.Live).Count == before + 1, "and no other");
    }

    /// <summary>What the recovery in flight at the disable was asked for.</summary>
    public enum AskedFor
    {
        Silent,
        Unsubscribed,
        ConnectionLost
    }

    [Fact]
    public void EachSessionGetsAGapFromItsOwnDisabledStartAndTheRecoveryAsksFromTheEarliest()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        feed.Clock.Advance(TimeSpan.FromSeconds(3));
        feed.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        long first = feed.Machine.Checkpoint(1, Harness.Live);
        long second = feed.Machine.Checkpoint(2, Harness.Live);
        Assert.True(second > first);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);

        Assert.Equal(first, feed.Machine.GapFrom(1, Harness.Live));
        Assert.Equal(second, feed.Machine.GapFrom(2, Harness.Live));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(first), feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void AnEarlierGapOpenAtTheDisableKeepsItsStart()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        long lost = feed.Machine.Checkpoint(1, Harness.Live);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        // refused: the gap stays open, and its retry waits for the backoff
        feed.Refuse(feed.LastSnapshot(Harness.Live));
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        Assert.True(feed.Machine.Checkpoint(1, Harness.Live) > lost);
        int before = feed.Snapshots(Harness.Live).Count;

        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Producers.SetProducerState(Harness.Live, true);
        // the earlier start
        Assert.Equal(lost, feed.Machine.GapFrom(1, Harness.Live));
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        // the backoff still holds the retry back
        Assert.Equal(before, feed.Snapshots(Harness.Live).Count);
        feed.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(before + 1, feed.Snapshots(Harness.Live).Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lost), feed.LastSnapshot(Harness.Live).After);
    }

    /// <summary>
    /// The client has enabled the producer, and the actor has not handled that fact yet: the machine reads the
    /// producer enabled already. Its ticks do not take it for silent, and a recovery that completes then does not
    /// bring it up past its disabled start.
    /// </summary>
    [Fact]
    public void BetweenTheEnableAndItsFactTheProducerNeitherGoesSilentNorComesUp()
    {
        long atDisable = UpWithACheckpoint();
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var inFlight = feed.LastSnapshot(Harness.Live);
        feed.Accept(inFlight);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.HoldChanges();
        feed.Producers.SetProducerState(Harness.Live, true);
        for (int second = 1; second <= 30; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.DoesNotContain(
            feed.StatusesOf(Harness.Live), change => change.Cause == StatusCause.AliveIntervalViolation);
        feed.Machine.SnapshotComplete(1, Harness.Live, inFlight.RequestId);
        // its disabled start keeps it down
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));

        feed.HandOverChanges();
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        Assert.Equal(atDisable, feed.Machine.GapFrom(1, Harness.Live));
    }

    [Fact]
    public void TheProducersOwnGapOpenAtTheEnableKeepsItsCauseAndTheDisabledTimeIsRecoveredAfterIt()
    {
        long atDisable = UpWithACheckpoint();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Unsubscribed(Harness.Live);
        var inFlight = feed.LastSnapshot(Harness.Live);
        Assert.Equal(StatusCause.Unsubscribed, feed.LastStatus(Harness.Live)!.Cause);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);

        // the stronger cause of the gap the producer opened itself
        Assert.Equal(StatusCause.Unsubscribed, feed.LastStatus(Harness.Live)!.Cause);
        feed.Complete(inFlight, 1);
        // the disabled time is not covered yet
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        var after = feed.LastSnapshot(Harness.Live);
        Assert.NotEqual(inFlight.RequestId, after.RequestId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(atDisable), after.After);
        feed.Complete(after, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        Assert.DoesNotContain(
            feed.StatusesOf(Harness.Live), change => change.Cause == StatusCause.EnabledAgain);
    }

    [Fact]
    public void ASecondDisableKeepsTheFirstStartAndASecondEnableDoesNothingNew()
    {
        long atDisable = UpWithACheckpoint();
        feed.Producers.SetProducerState(Harness.Live, false);
        // a message the dispatcher took before the disable, told after it
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        feed.Machine.ProducerDisabled(Harness.Live);
        int before = feed.Snapshots(Harness.Live).Count;
        feed.Producers.SetProducerState(Harness.Live, true);
        int statuses = feed.StatusesOf(Harness.Live).Count;
        feed.Machine.ProducerEnabled(Harness.Live);

        // one recovery
        Assert.Equal(before + 1, feed.Snapshots(Harness.Live).Count);
        // the first disable's start
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(atDisable), feed.LastSnapshot(Harness.Live).After);
        // nothing told again
        Assert.Equal(statuses, feed.StatusesOf(Harness.Live).Count);
    }

    [Fact]
    public void AProducerDisabledBeforeTheFeedStartsHasNoDisabledStartAndIsRecoveredFromTheStartWhenEnabled()
    {
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Live);
        Assert.Empty(feed.Snapshots(Harness.Live));

        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Alive(Harness.Live);
        Assert.Single(feed.Snapshots(Harness.Live));
        // the start's full snapshot
        Assert.Null(feed.LastSnapshot(Harness.Live).After);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.Equal(StatusCause.FirstRecoveryCompleted, feed.LastStatus(Harness.Live)!.Cause);
    }

    [Fact]
    public void ASessionOpenedWhileTheProducerIsDisabledStartsAtTheDisabledStartAndTheEnableTakesTheProducerDown()
    {
        long atDisable = UpWithACheckpoint();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Open(2, MessageInterest.AllMessages);
        Assert.Equal(atDisable, feed.Machine.GapFrom(2, Harness.Live));
        // disabled: not told
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));

        feed.Producers.SetProducerState(Harness.Live, true);
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(atDisable), feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void AProducerDisabledBeforeTheFeedStartsIsNotSilentForTheTimeItWasDisabledOnceEnabled()
    {
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        for (int second = 1; second <= 60; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
            }

            feed.Machine.Tick();
        }

        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        // its alives were dropped while it was disabled: its silence counts from the enable
        Assert.DoesNotContain(
            feed.StatusesOf(Harness.Live), change => change.Cause == StatusCause.AliveIntervalViolation);
        feed.Alive(Harness.Live);
        // asked for at its first alive
        Assert.Single(feed.Snapshots(Harness.Live));
    }

    /// <summary>
    /// The session's snapshot complete was queued before the client disabled the producer, dropped a message and
    /// enabled it again; the actor handles it before the facts of both changes. The producer must not be told up
    /// then: what was dropped is missing, and the changes' facts would take it down again.
    /// </summary>
    [Fact]
    public void ACompletionHandledAfterADisableAndAnEnableButBeforeTheirFactsBringsNothingUp()
    {
        long atDisable = UpWithACheckpoint();
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var inFlight = feed.LastSnapshot(Harness.Live);
        feed.Accept(inFlight);
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        int told = feed.StatusesOf(Harness.Live).Count;

        feed.HoldChanges();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Machine.SnapshotComplete(1, Harness.Live, inFlight.RequestId);
        feed.Advance(TimeSpan.FromSeconds(1));
        // not up before the changes are handled
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        // nothing told
        Assert.Equal(told, feed.StatusesOf(Harness.Live).Count);

        feed.HandOverChanges();
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        var after = feed.LastSnapshot(Harness.Live);
        Assert.NotEqual(inFlight.RequestId, after.RequestId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(atDisable), after.After);
        feed.Complete(after, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        // down for the enable, then up once its recovery completed
        Assert.Collection(
            feed.StatusesOf(Harness.Live).Skip(told),
            first => Assert.True(first.Down),
            second => Assert.False(second.Down));
    }

    /// <summary>
    /// The client disables and enables the producer while the machine reads, for a recovery that completes, whether the
    /// producer is enabled as heard: the epoch and the state come from one reading, so the producer is not told up
    /// before the facts of both changes are handled, and the enable puts it down for what it dropped.
    /// </summary>
    [Fact]
    public void ADisableAndAnEnableWhileACompletionReadsTheStateBringNothingUp()
    {
        long atDisable = UpWithACheckpoint();
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var inFlight = feed.LastSnapshot(Harness.Live);
        feed.Accept(inFlight);
        int told = feed.StatusesOf(Harness.Live).Count;

        feed.HoldChanges();
        int reads = 0;
        feed.Machine.EnabledView = id =>
        {
            if (id == Harness.Live)
            {
                reads++;
                if (reads == 1)
                {
                    // the bring-up's read: the completion has ended the recovery and the producer is still down
                    Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Live));
                    Assert.True(feed.Producers.IsProducerDown(Harness.Live));
                    Assert.True(feed.Producers.IsProducerEnabled(Harness.Live));
                    long epoch = feed.Producers.EnableEpoch(Harness.Live);
                    feed.Producers.SetProducerState(Harness.Live, false);
                    feed.Producers.SetProducerState(Harness.Live, true);
                    // enabled before and after the read, with the epoch raised by the change
                    Assert.True(feed.Producers.IsProducerEnabled(Harness.Live));
                    Assert.True(feed.Producers.EnableEpoch(Harness.Live) > epoch);
                }
            }

            return feed.Producers.IsProducerEnabled(id);
        };
        feed.Machine.SnapshotComplete(1, Harness.Live, inFlight.RequestId);
        // changed as the bring-up read the state
        Assert.Equal(1, reads);
        // not up before the changes are handled
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        // nothing told
        Assert.Equal(told, feed.StatusesOf(Harness.Live).Count);

        feed.HandOverChanges();
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(atDisable), feed.LastSnapshot(Harness.Live).After);
    }

    /// <summary>
    /// The session's channel goes and comes back after the client disabled and enabled the producer, before the actor
    /// has handled the facts of both changes. No recovery goes out then: it would cover none of the disabled time, and
    /// one more would follow it. The one asked once the changes are handled covers both gaps.
    /// </summary>
    [Fact]
    public void ARecoveryIsNotAskedForAfterADisableAndAnEnableBeforeTheirFacts()
    {
        long atDisable = UpWithACheckpoint();
        int before = feed.Snapshots(Harness.Live).Count;
        int told = feed.StatusesOf(Harness.Live).Count;

        feed.HoldChanges();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Advance(TimeSpan.FromSeconds(1));
        // nothing asked before the changes are handled
        Assert.Equal(before, feed.Snapshots(Harness.Live).Count);
        // nothing told before the changes are handled
        Assert.Equal(told, feed.StatusesOf(Harness.Live).Count);

        feed.HandOverChanges();
        // down for the enable first
        Assert.Equal(StatusCause.EnabledAgain, feed.StatusesOf(Harness.Live)[told].Cause);
        // one recovery
        Assert.Equal(before + 1, feed.Snapshots(Harness.Live).Count);
        var recovery = feed.LastSnapshot(Harness.Live);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(atDisable), recovery.After);
        feed.Complete(recovery, 1);
        // up: it covered the disabled time
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        feed.Advance(TimeSpan.FromSeconds(1));
        // and no other
        Assert.Equal(before + 1, feed.Snapshots(Harness.Live).Count);
    }

    /// <summary>
    /// The client disabled the producer for longer than the inactivity limit and enabled it again, and the actor has
    /// handled neither fact: a tick then does not take the producer for silent on the alives from before the disable.
    /// </summary>
    [Fact]
    public void ATickAfterADisableAndAnEnableBeforeTheirFactsDoesNotTakeTheProducerForSilent()
    {
        long atDisable = UpWithACheckpoint();
        feed.HoldChanges();
        feed.Producers.SetProducerState(Harness.Live, false);
        for (int second = 1; second <= 60; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
            }

            feed.Machine.Tick();
        }

        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(
            feed.StatusesOf(Harness.Live), change => change.Cause == StatusCause.AliveIntervalViolation);

        feed.HandOverChanges();
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        feed.Alive(Harness.Live);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(atDisable), feed.LastSnapshot(Harness.Live).After);
    }

    /// <summary>
    /// An unsubscribed alive the alive channel received while the producer was disabled, which the actor handles
    /// after the client enabled the producer again but before the enable's fact: it is dropped, as every alive of
    /// the disabled time, so it gives up no recovery the producer accepted before the disable.
    /// </summary>
    [Fact]
    public void AnUnsubscribedAliveReceivedWhileTheProducerWasDisabledGivesUpNoRecoveryWhenHandledAfterTheEnable()
    {
        UpWithACheckpoint();
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var inFlight = feed.LastSnapshot(Harness.Live);
        feed.Accept(inFlight);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long epoch = feed.Producers.EnableEpoch(Harness.Live);
        long generated = feed.Now();
        Stamp received = feed.FeedClock.Stamp();

        feed.HoldChanges();
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Machine.Alive(Harness.Live, generated, generated, received, false, epoch);
        feed.HandOverChanges();

        // the recovery is not given up
        Assert.Equal(inFlight.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.DoesNotContain(
            feed.StatusesOf(Harness.Live), change => change.Cause == StatusCause.Unsubscribed);
    }

    /// <summary>
    /// A subscribed alive the alive channel received while the producer was disabled, longer than the inactivity
    /// limit, which the actor handles after the client enabled the producer again but before the enable's fact: it
    /// is dropped, so no recovery is asked for at the enable before an alive received since says the producer is
    /// there.
    /// </summary>
    [Fact]
    public void ASubscribedAliveReceivedWhileTheProducerWasDisabledAsksForNothingAtTheEnable()
    {
        long atDisable = UpWithACheckpoint();
        int before = feed.Snapshots(Harness.Live).Count;
        feed.Producers.SetProducerState(Harness.Live, false);
        for (int second = 1; second <= 60; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
            }

            feed.Machine.Tick();
        }

        long epoch = feed.Producers.EnableEpoch(Harness.Live);
        long generated = feed.Now();
        Stamp received = feed.FeedClock.Stamp();

        feed.HoldChanges();
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Machine.Alive(Harness.Live, generated, generated, received, true, epoch);
        feed.HandOverChanges();
        feed.Advance(TimeSpan.FromSeconds(1));
        // not before an alive received since the enable
        Assert.Equal(before, feed.Snapshots(Harness.Live).Count);

        feed.Alive(Harness.Live);
        Assert.Equal(before + 1, feed.Snapshots(Harness.Live).Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(atDisable), feed.LastSnapshot(Harness.Live).After);
    }

    /// <summary>
    /// The client's start lies ahead of the producer's clock, and the producer is disabled before its first alive:
    /// the sessions' starts are capped at the producer's clock only at that alive, which comes after the enable. The
    /// disable is placed on the producer's clock then, so the recovery still asks for what was dropped meanwhile.
    /// </summary>
    [Fact]
    public void AStartAheadOfTheProducersClockSkipsNothingDroppedWhileItWasDisabledBeforeItsFirstAlive()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        long disabledAt = feed.Now();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(30));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));

        feed.Alive(Harness.Live);
        // from no later than the disable
        Assert.True(feed.LastSnapshot(Harness.Live).After <= DateTimeOffset.FromUnixTimeMilliseconds(disabledAt));
    }

    /// <summary>The same with the producer disabled before the feed starts: what it sent from the start is not skipped.</summary>
    [Fact]
    public void AStartAheadOfTheProducersClockSkipsNothingDroppedWhileItWasDisabledFromBeforeTheFeedStarted()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Open(1, MessageInterest.AllMessages);
        long startedAt = feed.Now();
        feed.Start();
        feed.Advance(TimeSpan.FromSeconds(30));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));

        feed.Alive(Harness.Live);
        // from no later than the start
        Assert.True(feed.LastSnapshot(Harness.Live).After <= DateTimeOffset.FromUnixTimeMilliseconds(startedAt));
    }

    /// <summary>
    /// The same with the actor late: it handles the disable half a minute after the client made it, after the enable.
    /// The disable is placed where the client made it, so what was dropped from there is not skipped.
    /// </summary>
    [Fact]
    public void AStartAheadOfTheProducersClockSkipsNothingDroppedWhileItWasDisabledWhenTheDisableIsHandledLate()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        long disabledAt = feed.Now();
        feed.HoldChanges();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(30));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.HandOverChanges();

        feed.Alive(Harness.Live);
        // from no later than the disable the client made
        Assert.True(feed.LastSnapshot(Harness.Live).After <= DateTimeOffset.FromUnixTimeMilliseconds(disabledAt));
    }

    /// <summary>
    /// The same with the producer's first alive, received after the enable, handled before the facts of both changes:
    /// it caps the sessions' starts at its own receipt, after the disable, which is placed where the client made it
    /// on the producer's clock that alive showed.
    /// </summary>
    [Fact]
    public void AStartAheadSkipsNothingDroppedWhileDisabledWhenTheFirstAliveIsHandledBeforeTheDisable()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        long disabledAt = feed.Now();
        feed.HoldChanges();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(30));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Alive(Harness.Live);
        feed.HandOverChanges();

        // from no later than the disable the client made
        Assert.True(feed.LastSnapshot(Harness.Live).After <= DateTimeOffset.FromUnixTimeMilliseconds(disabledAt));
    }

    /// <summary>
    /// The cold start of a producer disabled before its first alive counts the initial snapshot interval back from the
    /// start's stamp, not from the clock when the actor handles the start, half a minute later: the point published
    /// for a restart is the start the cold start asked from.
    /// </summary>
    [Fact]
    public void TheColdStartIsCountedBackFromTheStampOfTheStartNotFromWhenItIsHandled()
    {
        var withInterval = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(5)));
        withInterval.Open(1, MessageInterest.AllMessages);
        Stamp stamped = withInterval.FeedClock.Stamp();
        withInterval.Advance(TimeSpan.FromSeconds(30));
        withInterval.Producers.SetProducerState(Harness.Live, false);

        withInterval.Machine.Start(stamped);

        // the interval back from the start's stamp
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(stamped.Wall - (long)TimeSpan.FromMinutes(5).TotalMilliseconds),
            withInterval.TimestampForRecovery(Harness.Live));
    }

    /// <summary>
    /// Until the first alive places the disable on the producer's clock, nothing says what was dropped: with no initial
    /// snapshot interval a full snapshot is published for a restart, not the start the client set.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADisableBeforeTheFirstAlivePublishesAFullSnapshotWithNoInitialInterval(bool beforeTheStart)
    {
        long from = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Live, from);
        feed.Open(1, MessageInterest.AllMessages);
        if (beforeTheStart)
        {
            feed.Producers.SetProducerState(Harness.Live, false);
            feed.Start();
        }
        else
        {
            feed.Start();
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(from), feed.TimestampForRecovery(Harness.Live));
            feed.Producers.SetProducerState(Harness.Live, false);
        }

        Assert.Null(feed.TimestampForRecovery(Harness.Live));
    }

    /// <summary>
    /// An unsubscribed alive is delivered while the producer is enabled and handled only after the client has disabled
    /// and enabled it: the producer stopped sending after its last subscribed alive, and a session took a message of
    /// the producer's after that, so the checkpoint at the disable lies past the gap the alive tells of. The recovery
    /// of the disabled time asks from that checkpoint, and nothing asks from the last subscribed alive.
    /// </summary>
    [Fact]
    public void AnUnsubscribedAliveDeliveredBeforeADisableAndAnEnableStillOpensTheGapFromTheLastSubscribedAlive()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        long lastSubscribed = feed.Now();
        int before = feed.Snapshots(Harness.Live).Count;
        feed.Advance(TimeSpan.FromSeconds(3));
        long epoch = feed.Producers.EnableEpoch(Harness.Live);
        long generated = feed.Now();
        Stamp delivered = feed.FeedClock.Stamp();
        feed.Advance(TimeSpan.FromSeconds(3));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromSeconds(3));
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Machine.Alive(Harness.Live, generated, generated, delivered, false, epoch);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);

        // a recovery from the last subscribed alive, which the unsubscribed alive says the producer missed
        Assert.Contains(
            feed.Snapshots(Harness.Live).Skip(before),
            call => call.After == null || call.After <= DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed));
    }

    /// <summary>
    /// As above, with the producer disabled and enabled twice before the alive is handled: three changes since the
    /// alive was delivered are more than the producer remembers, so it is not known whether it was enabled then. The
    /// alive opens the gap all the same, which costs a repeat at worst; one not opened skips what the producer sent
    /// after its last subscribed alive.
    /// </summary>
    [Fact]
    public void AnUnsubscribedAliveDeliveredBeforeSeveralDisablesAndEnablesStillOpensTheGapFromTheLastSubscribedAlive()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        long lastSubscribed = feed.Now();
        int before = feed.Snapshots(Harness.Live).Count;
        feed.Advance(TimeSpan.FromSeconds(3));
        long epoch = feed.Producers.EnableEpoch(Harness.Live);
        long generated = feed.Now();
        Stamp delivered = feed.FeedClock.Stamp();
        feed.Advance(TimeSpan.FromSeconds(3));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromSeconds(3));
        for (int i = 0; i < 2; i++)
        {
            feed.Producers.SetProducerState(Harness.Live, false);
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Producers.SetProducerState(Harness.Live, true);
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        feed.Machine.Alive(Harness.Live, generated, generated, delivered, false, epoch);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);

        // a recovery from the last subscribed alive, which the unsubscribed alive says the producer missed
        Assert.Contains(
            feed.Snapshots(Harness.Live).Skip(before),
            call => call.After == null || call.After <= DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed));
    }

    /// <summary>
    /// The producer's clock runs ten seconds behind the SDK's, and it is disabled and enabled before its first alive,
    /// which is stamped far ahead and so says nothing of the clock; the session's channel is lost, so nothing is asked
    /// for. An accurate alive then shows the clock, and the channel returns: the recovery starts at the disable on the
    /// producer's clock, ten seconds before the SDK's time of it, as with the first alive showing the clock.
    /// </summary>
    [Fact]
    public void AnAccurateAliveAfterAFirstAliveStampedAheadPlacesTheDisableOnTheProducersClock()
    {
        long behind = (long)TimeSpan.FromSeconds(10).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelLost(1);
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        long disabledAt = feed.Now();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Machine.Alive(
            Harness.Live,
            feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds,
            feed.Now(),
            feed.FeedClock.Stamp(),
            true);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.Alive(Harness.Live, feed.Now() - behind, feed.Now() - behind, feed.FeedClock.Stamp(), true);
        feed.Machine.ChannelReopened(1);

        // from the disable on the producer's clock
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(disabledAt - behind),
            feed.LastSnapshot(Harness.Live).After);
    }

    /// <summary>
    /// As above, with the session's channel up: the first alive, stamped ahead, places the disable at the SDK's clock
    /// and the recovery goes out at once, asking from there. The accurate alive that follows shows the clock, which
    /// puts the disable ten seconds earlier, and what lies between is no part of the request in flight: once it
    /// completes, one more asks from the disable on the producer's clock.
    /// </summary>
    [Fact]
    public void AnAccurateAliveAfterARequestWentOutOnAFirstAliveStampedAheadAsksForTheDisableOnTheProducersClock()
    {
        long behind = (long)TimeSpan.FromSeconds(10).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        long disabledAt = feed.Now();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Machine.Alive(
            Harness.Live,
            feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds,
            feed.Now(),
            feed.FeedClock.Stamp(),
            true);
        var first = feed.LastSnapshot(Harness.Live);
        // the request in flight asks from the disable at the SDK's clock
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(disabledAt), first.After);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.Alive(Harness.Live, feed.Now() - behind, feed.Now() - behind, feed.FeedClock.Stamp(), true);

        feed.Complete(first, 1);

        var more = feed.LastSnapshot(Harness.Live);
        // one more
        Assert.NotEqual(first.RequestId, more.RequestId);
        // from the disable on the producer's clock
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(disabledAt - behind), more.After);
    }

    /// <summary>
    /// The client's start lies ahead of the producer's clock, and the producer is disabled and enabled twice before its
    /// first alive: the first disable's start is kept, and the first recovery asks from no later than it, not from the
    /// second disable, which would skip what the producer sent between the two.
    /// </summary>
    [Fact]
    public void ASecondDisableBeforeTheFirstAliveKeepsTheFirstDisablesStart()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        long firstDisabledAt = feed.Now();
        for (int i = 0; i < 2; i++)
        {
            feed.Producers.SetProducerState(Harness.Live, false);
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Producers.SetProducerState(Harness.Live, true);
            feed.Advance(TimeSpan.FromSeconds(1));
        }

        feed.Alive(Harness.Live);

        // from the first disable
        Assert.True(feed.LastSnapshot(Harness.Live).After <= DateTimeOffset.FromUnixTimeMilliseconds(firstDisabledAt));
    }

    /// <summary>
    /// A producer disabled before its first alive holds its published point at the cold start until that alive places
    /// the disable on its clock. Once the alive has come and the recovery completed, the point moves on with the
    /// sessions, past the disable, instead of staying at the cold start for the life of the feed.
    /// </summary>
    [Fact]
    public void ThePublishedPointOfAProducerDisabledBeforeItsFirstAliveMovesOnOnceItHasAnAlive()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        long disabledAt = feed.Now();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromMinutes(1));

        // past the disable
        Assert.NotNull(feed.TimestampForRecovery(Harness.Live));
        Assert.True(feed.TimestampForRecovery(Harness.Live) > DateTimeOffset.FromUnixTimeMilliseconds(disabledAt));
    }

    /// <summary>
    /// As above, with the client's start where the corrected disable lies, ten seconds before the disable by the SDK's
    /// clock: the request in flight asks from there, so the correction leaves nothing between, and no request follows
    /// the one in flight.
    /// </summary>
    [Fact]
    public void AnAccurateAliveAfterARequestWentOutFromWhereTheCorrectedDisableLiesAsksForNothingMore()
    {
        long behind = (long)TimeSpan.FromSeconds(10).TotalMilliseconds;
        long disabledAt = feed.Now() + (long)TimeSpan.FromSeconds(2).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Live, disabledAt - behind);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Machine.Alive(
            Harness.Live,
            feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds,
            feed.Now(),
            feed.FeedClock.Stamp(),
            true);
        var first = feed.LastSnapshot(Harness.Live);
        // the request in flight asks from the client's start
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(disabledAt - behind), first.After);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.Alive(Harness.Live, feed.Now() - behind, feed.Now() - behind, feed.FeedClock.Stamp(), true);
        int asked = feed.Snapshots(Harness.Live).Count;

        feed.Complete(first, 1);

        // nothing more asked for
        Assert.Equal(asked, feed.Snapshots(Harness.Live).Count);
        // up
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    /// <summary>
    /// The client's start lies ahead of the producer's clock, which runs ten seconds behind the SDK's, and the
    /// producer is disabled for half a minute before its first alive: that alive places the disable on the producer's
    /// clock, ten seconds before the SDK's time of it, whether the machine handles it after the disable's fact or,
    /// with the actor behind, before it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheFirstAliveOfAProducerBehindTheSdksClockPlacesTheDisableOnItsClock(bool aliveBeforeTheFacts)
    {
        long behind = (long)TimeSpan.FromSeconds(10).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        long disabledAt = feed.Now();
        if (aliveBeforeTheFacts)
        {
            feed.HoldChanges();
        }

        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(30));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.Alive(Harness.Live, feed.Now() - behind, feed.FeedClock.Stamp(), true);
        if (aliveBeforeTheFacts)
        {
            feed.HandOverChanges();
        }

        // from the disable on the producer's clock
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(disabledAt - behind),
            feed.LastSnapshot(Harness.Live).After);
    }

    /// <summary>
    /// The client enabled the producer, and the actor handled that a quarter of a minute later: the producer's silence
    /// counts from the enable the client made, not from when the actor handled it.
    /// </summary>
    [Fact]
    public void TheSilenceAfterAnEnableHandledLateCountsFromWhenTheClientMadeIt()
    {
        UpWithACheckpoint();
        feed.HoldChanges();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(15));
        feed.HandOverChanges();
        Assert.DoesNotContain(
            feed.StatusesOf(Harness.Live), change => change.Cause == StatusCause.AliveIntervalViolation);

        feed.Advance(TimeSpan.FromSeconds(6));
        // no alive for longer than the maximum inactivity since the enable
        Assert.Contains(feed.StatusesOf(Harness.Live), change => change.Cause == StatusCause.AliveIntervalViolation);
    }

    /// <summary>
    /// A session that takes no snapshot completes may still hold what a completed recovery sent: its disabled start
    /// goes back to where that recovery began, not to its later checkpoint.
    /// </summary>
    [Fact]
    public void ASessionThatMayStillHoldACompletedRecoveryHasItsDisabledStartWhereThatRecoveryBegan()
    {
        Harness split = SplitFeedWithLiveUnsubscribed();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        Assert.Equal(0, split.Machine.InFlightRecovery(Harness.Live));

        split.Producers.SetProducerState(Harness.Live, false);
        split.Producers.SetProducerState(Harness.Live, true);
        // where the recovery it may still hold began
        Assert.Equal(
            recovery.After!.Value.ToUnixTimeMilliseconds(),
            split.Machine.GapFrom(2, Harness.Live));
    }

    /// <summary>
    /// A recovery is in flight that a session which takes no snapshot completes is not awaited for: the session may
    /// hold what it has sent so far, so its disabled start goes back to where the recovery began.
    /// </summary>
    [Fact]
    public void ASessionTheRecoveryInFlightDoesNotAwaitHasItsDisabledStartAtOrBeforeWhereThatRecoveryBegan()
    {
        Harness split = SplitFeedWithLiveUnsubscribed();
        var recovery = split.LastSnapshot(Harness.Live);
        Assert.Equal(recovery.RequestId, split.Machine.InFlightRecovery(Harness.Live));

        split.Producers.SetProducerState(Harness.Live, false);
        split.Producers.SetProducerState(Harness.Live, true);
        // at or before where the recovery in flight began
        Assert.True(
            split.Machine.GapFrom(2, Harness.Live) <= recovery.After!.Value.ToUnixTimeMilliseconds());
    }

    /// <summary>
    /// An unsubscribed alive of the live producer that came before a disable and an enable, both handled before the
    /// actor hands its slot over, with a recovery the producer accepted in flight: its offset is kept for the window's
    /// start, as the producer's clock runs whatever the client's state of it, but the machine ignores it as an alive,
    /// so it gives up no recovery and tells no one the producer is unsubscribed.
    /// </summary>
    [Fact]
    public void AnAliveFromBeforeADisableAndAnEnableKeepsItsOffsetButIsNoAlive()
    {
        UpWithACheckpoint();
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var inFlight = feed.LastSnapshot(Harness.Live);
        feed.Accept(inFlight);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long before = feed.Producers.EnableEpoch(Harness.Live);
        long generated = feed.Now();
        Stamp received = feed.FeedClock.Stamp();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Producers.SetProducerState(Harness.Live, true);
        long kept = feed.Machine.OffsetsKept(Harness.Live);

        feed.Machine.OffsetSeen(Harness.Live, generated, received);
        feed.Machine.Alive(Harness.Live, generated, generated, received, false, before);

        // its offset kept: the producer's clock
        Assert.Equal(kept + 1, feed.Machine.OffsetsKept(Harness.Live));
        // no alive: the recovery is not given up
        Assert.Equal(inFlight.RequestId, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.DoesNotContain(
            feed.StatusesOf(Harness.Live), change => change.Cause == StatusCause.Unsubscribed);
    }

    /// <summary>
    /// An alive of the live producer, which has sent none yet, that came before a disable and an enable both handled
    /// before the actor hands its slot over: the machine ignores it, so the producer's clock it shows caps no
    /// session's start either.
    /// </summary>
    [Fact]
    public void AnAliveFromBeforeADisableAndAnEnableCapsNoStartBeforeTheFirstAlive()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, feed.Now() - (long)TimeSpan.FromMinutes(5).TotalMilliseconds);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Live);
        long before = feed.Producers.EnableEpoch(Harness.Live);
        long earlier = checkpoint - (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        Stamp received = feed.FeedClock.Stamp();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Producers.SetProducerState(Harness.Live, true);

        feed.Machine.ClockSeen(Harness.Live, earlier, earlier, received, before);
        // from before the disable
        Assert.Equal(checkpoint, feed.Machine.Checkpoint(1, Harness.Live));

        feed.Machine.ClockSeen(Harness.Live, earlier, earlier, received, feed.Producers.EnableEpoch(Harness.Live));
        // in the epoch the producer has
        Assert.True(feed.Machine.Checkpoint(1, Harness.Live) < checkpoint);
    }

    /// <summary>
    /// A high priority session 1 and a low priority session 2, which takes no snapshot completes, up; session 2 has
    /// taken a live message after live's last subscribed alive, then live says unsubscribed, and the API accepts its
    /// recovery, which session 2's checkpoint is past the start of.
    /// </summary>
    private static Harness SplitFeedWithLiveUnsubscribed()
    {
        var split = new Harness();
        split.Open(1, MessageInterest.HighPriorityMessages);
        split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        split.Start();
        split.BothUp(1);
        split.RunWithAlives(TimeSpan.FromSeconds(40));
        split.Clock.Advance(TimeSpan.FromSeconds(5));
        split.LiveMessage(2, Harness.Live, TimeSpan.Zero);
        split.Unsubscribed(Harness.Live);
        var recovery = split.LastSnapshot(Harness.Live);
        split.Accept(recovery);
        // session 2's checkpoint is past where the recovery began
        Assert.True(split.Machine.Checkpoint(2, Harness.Live) > recovery.After!.Value.ToUnixTimeMilliseconds());
        // no gap of its own
        Assert.Equal(-1, split.Machine.GapFrom(2, Harness.Live));
        return split;
    }

    // ---- rules of the disabled period that the Java tests of this class do not reach

    [Fact]
    public void ASessionOpenedWhileDisabledBeforeTheFirstAliveStartsAtTheDisableOnTheSdksClock()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Open(1, MessageInterest.AllMessages);
        long startedAt = feed.Now();
        feed.Start();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Open(2, MessageInterest.AllMessages);
        Assert.Equal(startedAt, feed.Machine.GapFrom(2, Harness.Live));
    }

    [Fact]
    public void ASessionOpenedWhileDisabledStartsAtTheDisabledStartNotTheLaterCheckpoint()
    {
        long atDisable = UpWithACheckpoint();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        // a message the dispatcher took before the disable, told after it
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        Assert.True(feed.Machine.Checkpoint(1, Harness.Live) > atDisable);
        feed.Open(2, MessageInterest.AllMessages);
        Assert.Equal(atDisable, feed.Machine.GapFrom(2, Harness.Live));
    }

    [Fact]
    public void ALateUnsubscribedAliveOpensTheProducersGapAndAsksForIt()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        long lastSubscribed = feed.Now();
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        long epoch = feed.Producers.EnableEpoch(Harness.Live);
        long generated = feed.Now();
        Stamp delivered = feed.FeedClock.Stamp();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        int asked = feed.Snapshots(Harness.Live).Count;

        feed.Machine.Alive(Harness.Live, generated, generated, delivered, false, epoch);

        Assert.Equal(asked + 1, feed.Snapshots(Harness.Live).Count);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed),
            feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ClockSeenOfADisabledProducerCapsNoStart()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, feed.Now() - (long)TimeSpan.FromMinutes(5).TotalMilliseconds);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Live);
        long earlier = checkpoint - (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        Stamp received = feed.FeedClock.Stamp();
        feed.Producers.SetProducerState(Harness.Live, false);

        feed.Machine.ClockSeen(Harness.Live, earlier, earlier, received, 0);

        Assert.Equal(checkpoint, feed.Machine.Checkpoint(1, Harness.Live));
    }

    [Fact]
    public void AnEnableWithNoDisableRememberedTellsNoEnabledAgain()
    {
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Producers.SetProducerState(Harness.Live, true);
        Assert.Empty(feed.StatusesOf(Harness.Live));
    }

    [Fact]
    public void AnUnsubscribedAliveHandledWhileDisabledLeavesTheEnableToTakeTheProducerDown()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        long epoch = feed.Producers.EnableEpoch(Harness.Live);
        long generated = feed.Now();
        Stamp received = feed.FeedClock.Stamp();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.Alive(Harness.Live, generated, generated, received, false, epoch);
        feed.Producers.SetProducerState(Harness.Live, true);

        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
    }

    [Fact]
    public void AFullSnapshotOwedAtTheDisableIsAskedForAgainAfterTheEnable()
    {
        long from = feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(Harness.Live, from);
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.Alive(Harness.Live);
        feed.Refuse(feed.LastSnapshot(Harness.Live), 404);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Refuse(feed.LastSnapshot(Harness.Live), 404);
        feed.Advance(TimeSpan.FromSeconds(10));
        var full = feed.LastSnapshot(Harness.Live);
        Assert.Null(full.After);
        feed.Accept(full);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.SnapshotComplete(1, Harness.Live, full.RequestId);
        feed.Producers.SetProducerState(Harness.Live, true);

        Assert.NotEqual(full.RequestId, feed.LastSnapshot(Harness.Live).RequestId);
        Assert.Null(feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ADisabledProducerIsNotEnabledAsHeardEvenWhenTheListStillReadsEnabled()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        int snapshots = feed.Snapshots(Harness.Pre).Count;
        int statuses = feed.StatusesOf(Harness.Pre).Count;
        feed.Machine.ProducerDisabled(
            Harness.Pre, feed.Producers.EnableEpoch(Harness.Pre), feed.FeedClock.Stamp());
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);

        Assert.Equal(snapshots, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(statuses, feed.StatusesOf(Harness.Pre).Count);
    }

    [Fact]
    public void ASubscribedAliveDeliveredBeforeADisableIsNoAliveOnceDisabled()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        long lastSubscribed = feed.Now();
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        long epoch = feed.Producers.EnableEpoch(Harness.Live);
        long stamp = feed.Now();
        Stamp received = feed.FeedClock.Stamp();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.Alive(Harness.Live, stamp, stamp, received, true, epoch);
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        feed.Unsubscribed(Harness.Live);

        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed),
            feed.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ADisabledStartKeepsAnEarlierOpenGapStartEvenAfterThatGapCompletes()
    {
        long atDisable = UpWithACheckpoint();
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var recovery = feed.LastSnapshot(Harness.Live);
        feed.Accept(recovery);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        Assert.True(feed.Machine.Checkpoint(1, Harness.Live) > atDisable);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        feed.Producers.SetProducerState(Harness.Live, true);

        Assert.Equal(atDisable, feed.Machine.GapFrom(1, Harness.Live));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(atDisable), feed.LastSnapshot(Harness.Live).After);
    }

    /// <summary>
    /// An unsubscribed alive that came while the producer was disabled says nothing of the time before the disable: it
    /// opens no gap of the producer's, so the recovery starts at the checkpoint at the disable, not at the last alive.
    /// </summary>
    [Fact]
    public void AnUnsubscribedAliveReceivedWhileTheProducerIsDisabledOpensNoGapOfTheProducers()
    {
        long atDisable = UpWithACheckpoint();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Unsubscribed(Harness.Live);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Live, true);

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(atDisable), feed.LastSnapshot(Harness.Live).After);
    }

    /// <summary>
    /// After a disable longer than the inactivity limit the session has taken nothing of the producer since before
    /// it, and the alives say the producer sends: its silence counts from the enable, so it is not late for what it
    /// dropped, and the recovery of the disabled time brings the producer up, not down for a processing delay.
    /// </summary>
    [Fact]
    public void ASessionIsNotLateForWhatItDroppedWhileTheProducerWasDisabled()
    {
        UpWithACheckpoint();
        feed.Producers.SetProducerState(Harness.Live, false);
        for (int second = 1; second <= 60; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.SessionAlive(1, Harness.Pre);
            }

            feed.Machine.Tick();
        }

        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Alive(Harness.Live);
        var recovery = feed.LastSnapshot(Harness.Live);
        feed.Advance(TimeSpan.FromSeconds(1));

        feed.Complete(recovery, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
        Assert.DoesNotContain(feed.StatusesOf(Harness.Live), change => change.Cause == StatusCause.ProcessingDelay);
    }

    [Fact]
    public void AFeedClosedWhileAProducerIsDisabledPublishesAResumePointAtOrBeforeTheDisabledStartAndARestartRecoversFromIt()
    {
        long atDisable = UpWithACheckpoint();
        // the actor publishes the points after every fact
        feed.TimestampForRecovery(Harness.Live);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.TimestampForRecovery(Harness.Live);
        // a message the dispatcher took before the disable, told after it: it moves the checkpoint, not the point
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        Assert.True(feed.Machine.Checkpoint(1, Harness.Live) > atDisable);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(atDisable), feed.TimestampForRecovery(Harness.Live));
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.TimestampForRecovery(Harness.Live);
        feed.Machine.Closing();
        feed.Close(1);
        var point = feed.TimestampForRecovery(Harness.Live);
        Assert.NotNull(point);
        Assert.True(point.Value <= DateTimeOffset.FromUnixTimeMilliseconds(atDisable));

        var restart = new Harness();
        restart.Clock.Advance(TimeSpan.FromSeconds(30));
        restart.Producers.SetProducerRecoveryFromTimestamp(Harness.Live, point.Value.ToUnixTimeMilliseconds());
        restart.Open(1, MessageInterest.AllMessages);
        restart.Start();
        restart.Alive(Harness.Live);
        // the disabled period is asked for
        Assert.Equal(point, restart.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void AFeedClosedAfterTheEnableBeforeTheRecoveryCompletesKeepsTheResumePointAtTheDisabledStart()
    {
        long atDisable = UpWithACheckpoint();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Accept(feed.LastSnapshot(Harness.Live));
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        // taken after the enable: it says nothing of what was dropped before
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        Assert.True(feed.Machine.Checkpoint(1, Harness.Live) > atDisable);
        Assert.True(feed.TimestampForRecovery(Harness.Live) <= DateTimeOffset.FromUnixTimeMilliseconds(atDisable));

        feed.Machine.Closing();
        feed.Close(1);
        Assert.True(feed.TimestampForRecovery(Harness.Live) <= DateTimeOffset.FromUnixTimeMilliseconds(atDisable));
    }

    /// <summary>
    /// The client's start lies ahead of the producer's clock, and the producer is disabled before its first alive: the
    /// published resume point moves no further than the disable while the producer's clock is unknown, and stays
    /// there as the feed closes, so a restart from it skips nothing that was dropped. The disable is placed by the
    /// SDK's clock then, which says nothing of the producer's, so the point is a full snapshot.
    /// </summary>
    [Fact]
    public void AStartAheadOfTheProducersClockMovesNoResumePointPastADisableBeforeTheFirstAlive()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.Producers.SetProducerState(Harness.Live, false);
        for (int second = 1; second <= 30; second++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            // while disabled: a full snapshot
            Assert.Null(feed.TimestampForRecovery(Harness.Live));
        }

        feed.Machine.Closing();
        feed.Close(1);
        // at the close: a full snapshot
        Assert.Null(feed.TimestampForRecovery(Harness.Live));
    }

    /// <summary>
    /// The same with the producer's clock a minute behind the SDK's: what it sends after the disable is stamped up to
    /// a minute before the SDK's time of the disable. The feed closes while the producer is disabled, before its first
    /// alive, and a restart from the point it published, five minutes later, skips nothing that was dropped.
    /// </summary>
    [Fact]
    public void AFeedClosedWhileDisabledBeforeTheFirstAliveOfAProducerBehindTheSdksClockLetsARestartSkipNothingDropped()
    {
        long behind = (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, feed.Now() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        // the producer's clock at the disable: what it sends from here on is dropped
        long droppedFrom = feed.Now() - behind;
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(30));
        // the actor publishes the points after every fact
        feed.TimestampForRecovery(Harness.Live);
        feed.Machine.Closing();
        feed.Close(1);
        var point = feed.TimestampForRecovery(Harness.Live);

        var restart = new Harness();
        restart.Clock.Advance(TimeSpan.FromMinutes(5));
        restart.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, point == null ? 0 : point.Value.ToUnixTimeMilliseconds());
        restart.Open(1, MessageInterest.AllMessages);
        restart.Start();
        restart.Machine.Alive(Harness.Live, restart.Now() - behind, restart.FeedClock.Stamp(), true);
        var after = restart.LastSnapshot(Harness.Live).After;
        Assert.True(
            after == null || !(after > DateTimeOffset.FromUnixTimeMilliseconds(droppedFrom)),
            "the restart's recovery from " + after + ", the published point " + point
            + ": nothing after " + DateTimeOffset.FromUnixTimeMilliseconds(droppedFrom) + " skipped");
    }

    /// <summary>
    /// The same with the client's start a few seconds before the SDK's time of the disable, not ahead of it: by the
    /// producer's clock, a minute behind, that start still lies after what the producer sent once disabled, and the
    /// SDK cannot tell the two clocks apart before the producer's first alive. The point published while the producer
    /// is disabled, and at the close, is a full snapshot, and a restart from it skips nothing that was dropped.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(30)]
    public void AStartBeforeTheDisableOfAProducerBehindTheSdksClockLetsARestartSkipNothingDroppedBeforeTheFirstAlive(
        long secondsBeforeTheDisable)
    {
        long behind = (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        long disabledAt = feed.Now() + (long)TimeSpan.FromSeconds(2).TotalMilliseconds;
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, disabledAt - (long)TimeSpan.FromSeconds(secondsBeforeTheDisable).TotalMilliseconds);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        // the producer's clock at the disable: what it sends from here on is dropped
        long droppedFrom = feed.Now() - behind;
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(30));
        // while disabled: a full snapshot
        Assert.Null(feed.TimestampForRecovery(Harness.Live));
        feed.Machine.Closing();
        feed.Close(1);
        var point = feed.TimestampForRecovery(Harness.Live);
        // at the close: a full snapshot
        Assert.Null(point);

        var restart = new Harness();
        restart.Clock.Advance(TimeSpan.FromMinutes(5));
        restart.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, point == null ? 0 : point.Value.ToUnixTimeMilliseconds());
        restart.Open(1, MessageInterest.AllMessages);
        restart.Start();
        restart.Machine.Alive(Harness.Live, restart.Now() - behind, restart.FeedClock.Stamp(), true);
        var after = restart.LastSnapshot(Harness.Live).After;
        Assert.True(
            after == null || !(after > DateTimeOffset.FromUnixTimeMilliseconds(droppedFrom)),
            "the restart's recovery from " + after + ", the published point " + point
            + ": nothing after " + DateTimeOffset.FromUnixTimeMilliseconds(droppedFrom) + " skipped");
    }

    /// <summary>
    /// A producer disabled before its first alive, with an initial snapshot interval of five minutes: a point published
    /// for a restart that is a full snapshot, 0, is read by the restart as a cold start, which asks only the interval
    /// back, so a restart ten minutes after the disable would skip what the producer sent in the first five. The
    /// point published is the start the cold start asked from.
    /// </summary>
    [Fact]
    public void ARestartFromThePointPublishedForADisableBeforeTheFirstAliveSkipsNothingWithAnInitialSnapshotInterval()
    {
        var withInterval = Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(5));
        var first = new Harness(withInterval);
        first.Open(1, MessageInterest.AllMessages);
        first.Start();
        first.Clock.Advance(TimeSpan.FromSeconds(2));
        long droppedFrom = first.Now();
        first.Producers.SetProducerState(Harness.Live, false);
        first.Advance(TimeSpan.FromSeconds(30));
        // the actor publishes after every fact
        first.Machine.PublishResumePoints();
        first.Machine.Closing();
        first.Close(1);
        var point = first.TimestampForRecovery(Harness.Live);

        var restart = new Harness(withInterval);
        restart.Clock.Advance(TimeSpan.FromMinutes(10));
        restart.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Live, point == null ? 0 : point.Value.ToUnixTimeMilliseconds());
        restart.Open(1, MessageInterest.AllMessages);
        restart.Start();
        restart.Machine.Alive(Harness.Live, restart.Now(), restart.FeedClock.Stamp(), true);
        var after = restart.LastSnapshot(Harness.Live).After;
        Assert.True(
            after == null || !(after > DateTimeOffset.FromUnixTimeMilliseconds(droppedFrom)),
            "the restart's recovery from " + after + ", the published point " + point
            + ": nothing after " + DateTimeOffset.FromUnixTimeMilliseconds(droppedFrom) + " skipped");
    }
}
