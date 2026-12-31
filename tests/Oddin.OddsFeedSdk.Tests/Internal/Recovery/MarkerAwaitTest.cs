using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// A recovery's completion waits for the snapshot complete of every session that was awaited for it: a
/// high priority session and the low priority one beside it, each of which takes its own copy, queued
/// behind the replay of its own queue.
/// </summary>
public class MarkerAwaitTest
{
    private const int High = 1;
    private const int Low = 2;

    private readonly Harness _feed = new();

    /// <summary>A high priority session and a low priority one beside it, both taking the snapshot completes.</summary>
    private void Sessions()
    {
        _feed.Open(High, MessageInterest.HighPriorityMessages);
        _feed.Open(Low, MessageInterest.LowPriorityMessages);
        _feed.Start();
    }

    [Fact]
    public void TheProducerStaysDownAfterTheHighPriorityMarkerUntilTheLowPriorityOnesIsTaken()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Complete(recovery, High);

        Assert.True(_feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Empty(_feed.StatusesOf(Harness.Pre));

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, recovery.RequestId);

        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Single(_feed.StatusesOf(Harness.Pre));
        Assert.Equal(0, _feed.Counters.UnknownCompletions());
    }

    [Fact]
    public void ASessionThatClosesBeforeItsMarkerLeavesTheRecoveryToTheRest()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        _feed.Complete(_feed.LastSnapshot(Harness.Pre), High);
        Assert.True(_feed.Producers.IsProducerDown(Harness.Pre));

        _feed.Close(Low);

        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void AMarkerTakenTwiceBySessionsCountsOncePerSession()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Accept(recovery);

        _feed.Machine.SnapshotComplete(High, Harness.Pre, recovery.RequestId);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, recovery.RequestId);

        Assert.True(_feed.Producers.IsProducerDown(Harness.Pre));

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, recovery.RequestId);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, recovery.RequestId);

        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Single(_feed.StatusesOf(Harness.Pre));
    }

    [Fact]
    public void ASessionBoundToTheAlivesAloneIsNotAwaited()
    {
        _feed.Open(High, MessageInterest.HighPriorityMessages);
        _feed.Open(Low, MessageInterest.LowPriorityMessages);
        // a specified matches session with an event, which takes no snapshot complete, and the alives' own session
        _feed.Open(new SessionInfo(
            3,
            MessageInterest.SpecificEventsOnly(new[] { new URN("od:match:1") }),
            false));
        _feed.Open(4, MessageInterest.SystemAliveOnlyMessages);
        _feed.Start();
        _feed.Alive(Harness.Pre);

        _feed.Complete(_feed.LastSnapshot(Harness.Pre), High, Low);

        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
    }

    /// <summary>
    /// The deadline of a request is the one a recovery has always had: five minutes without a sign of it. A
    /// session's copy that never comes - the broker's queue length limit drops the oldest messages of a
    /// session that falls behind, its copy among them, and nothing says so - does not strand the request:
    /// it times out, and is asked for again.
    /// </summary>
    [Fact]
    public void ACopyThatNeverComesTimesTheRecoveryOutAndItIsAskedForAgain()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Complete(recovery, High);

        _feed.RunWithAlives(Harness.Settings().SnapshotCompleteTimeout + TimeSpan.FromMinutes(1));

        Assert.True(_feed.Snapshots(Harness.Pre).Count > 1);
        Assert.True(_feed.Producers.IsProducerDown(Harness.Pre));

        _feed.Complete(_feed.LastSnapshot(Harness.Pre), High, Low);

        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
    }

    /// <summary>
    /// The first marker of a session is a sign of life for the recovery, as an event recovery's is: a marker
    /// taken just before the deadline leaves the session whose copy is still on its way as long as the
    /// silence has always been allowed from there.
    /// </summary>
    [Fact]
    public void TheFirstMarkerOfASessionPutsOffTheDeadlineForTheOthers()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        TimeSpan almost = Harness.Settings().SnapshotCompleteTimeout - TimeSpan.FromSeconds(10);
        _feed.RunWithAlives(almost);
        _feed.Complete(recovery, High);
        _feed.RunWithAlives(almost);

        Assert.Single(_feed.Snapshots(Harness.Pre));

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, recovery.RequestId);

        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Single(_feed.Snapshots(Harness.Pre));
    }

    [Fact]
    public void TheFirstMarkerOfASessionPutsOffTheDeadlineAlsoWhenTheApiAcceptedTheRequestAtOnce()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Accept(recovery);
        TimeSpan almost = Harness.Settings().SnapshotCompleteTimeout - TimeSpan.FromSeconds(10);
        _feed.RunWithAlives(almost);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, recovery.RequestId);
        _feed.RunWithAlives(almost);

        Assert.Single(_feed.Snapshots(Harness.Pre));

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, recovery.RequestId);

        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Single(_feed.Snapshots(Harness.Pre));
    }

    [Fact]
    public void ALateAcceptanceAloneDoesNotPutOffTheDeadline()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        TimeSpan almost = Harness.Settings().SnapshotCompleteTimeout - TimeSpan.FromSeconds(10);
        _feed.RunWithAlives(almost);
        _feed.Accept(recovery);
        _feed.RunWithAlives(almost);

        Assert.Equal(2, _feed.Snapshots(Harness.Pre).Count);
    }

    /// <summary>A session's second marker is no sign of life for the sessions still awaited.</summary>
    [Fact]
    public void ASecondMarkerOfTheSameSessionDoesNotPutOffTheDeadline()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        TimeSpan almost = Harness.Settings().SnapshotCompleteTimeout - TimeSpan.FromSeconds(10);
        _feed.RunWithAlives(almost);
        _feed.Complete(recovery, High);
        _feed.RunWithAlives(almost);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, recovery.RequestId);
        _feed.RunWithAlives(TimeSpan.FromSeconds(30));

        Assert.Equal(2, _feed.Snapshots(Harness.Pre).Count);
    }

    /// <summary>A session that keeps taking messages of the request's producer is alive: its copy is on its way.</summary>
    [Fact]
    public void ASessionThatKeepsTakingMessagesPutsOffTheDeadlineForItsCopy()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Complete(recovery, High);
        // the low priority session takes what the recovery sent, a minute before the deadline each time
        for (int minute = 0; minute < 8; minute++)
        {
            _feed.Machine.Processed(Low, Harness.Pre, _feed.Now(), _feed.FeedClock.Stamp(), recovery.RequestId);
            _feed.RunWithAlives(TimeSpan.FromMinutes(1));
        }

        Assert.Single(_feed.Snapshots(Harness.Pre));

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, recovery.RequestId);

        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void ASnapshotRecoveryAwaitingASessionWhoseQueueIsLostIsGivenUpAndNotCompletedOnTheOthersMarker()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Complete(recovery, High);

        int snapshots = _feed.Snapshots(Harness.Pre).Count;

        long abandoned = _feed.Counters.Abandoned();
        long completed = _feed.Counters.Completed();

        _feed.Machine.ChannelLost(Low, 1);
        Assert.Equal(abandoned + 1, _feed.Counters.Abandoned());
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, recovery.RequestId);

        Assert.True(_feed.Producers.IsProducerDown(Harness.Pre));
        Assert.All(_feed.StatusesOf(Harness.Pre), change => Assert.True(change.Down));
        // the producer is down for the lost queue's gap whether or not the recovery was given up: that it was
        // shows in the recovery not completing on the marker, and in the new queue being asked for what it missed
        Assert.Equal(completed, _feed.Counters.Completed());
        _feed.Machine.ChannelReopened(Low, 2);
        _feed.Alive(Harness.Pre);
        Assert.True(_feed.Snapshots(Harness.Pre).Count > snapshots);
        Assert.NotEqual(recovery.RequestId, _feed.LastSnapshot(Harness.Pre).RequestId);
    }

    [Fact]
    public void TheMarkerOfARequestThatWasGivenUpCompletesNothingOfTheNextOne()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var first = _feed.LastSnapshot(Harness.Pre);
        // nothing of it comes: it times out and is asked for again
        _feed.RunWithAlives(Harness.Settings().SnapshotCompleteTimeout + TimeSpan.FromMinutes(1));
        var second = _feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);
        _feed.Accept(second);
        long unknown = _feed.Counters.UnknownCompletions();

        _feed.Machine.SnapshotComplete(High, Harness.Pre, first.RequestId);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, first.RequestId);

        Assert.True(_feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(unknown + 2, _feed.Counters.UnknownCompletions());

        _feed.Machine.SnapshotComplete(High, Harness.Pre, second.RequestId);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, second.RequestId);
        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void ASessionThatSawItsMarkerDoesNotPutOffTheDeadlineForTheOthers()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Complete(recovery, High);
        TimeSpan almost = Harness.Settings().SnapshotCompleteTimeout - TimeSpan.FromSeconds(10);
        _feed.RunWithAlives(almost);
        _feed.Machine.Processed(High, Harness.Pre, _feed.Now(), _feed.FeedClock.Stamp(), recovery.RequestId);
        Assert.Equal(0, _feed.Counters.TimedOut());

        _feed.RunWithAlives(TimeSpan.FromSeconds(11));

        Assert.Equal(1, _feed.Counters.TimedOut());
    }
}
