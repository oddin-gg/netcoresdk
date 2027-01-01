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

    /// <summary>Producer 1 up after its first recovery, which both sessions saw.</summary>
    private void ProducerUp()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        _feed.Complete(_feed.LastSnapshot(Harness.Pre), High, Low);
        _feed.RunWithAlives(TimeSpan.FromSeconds(30));
        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
    }

    /// <summary>An event recovery the API accepted, whose id is returned.</summary>
    private long EventRecovery()
    {
        var reply = _feed.RecoverEvent(Harness.Pre);
        IOutbox.Call call = _feed.Calls[^1];
        _feed.Accept(call);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        return call.RequestId;
    }

    private static string Completed(long requestId)
        => $"event recovery {requestId} of {Harness.Match} completed";

    private EventRecoveryStatus.State State(long requestId)
    {
        EventRecoveryStatus? status = _feed.RecoveryStatuses.Get(requestId);
        Assert.NotNull(status);
        return status.StateValue;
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

    /// <summary>
    /// The first marker of a session is a sign of life for an event recovery too: a marker taken just before the
    /// deadline leaves the session whose copy is still on its way as long as the silence has always been allowed from
    /// there. The producer's recovery's counterpart is <see cref="TheFirstMarkerOfASessionPutsOffTheDeadlineForTheOthers"/>.
    /// </summary>
    [Fact]
    public void TheFirstMarkerOfASessionPutsOffTheDeadlineOfAnEventRecoveryForTheOthers()
    {
        ProducerUp();
        long request = EventRecovery();
        TimeSpan almost = Harness.Settings().SnapshotCompleteTimeout - TimeSpan.FromSeconds(10);
        _feed.RunWithAlives(almost);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);
        _feed.RunWithAlives(almost);

        // not timed out: the deadline began at the marker
        Assert.Equal(EventRecoveryStatus.State.Pending, State(request));

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, request);

        Assert.Equal(EventRecoveryStatus.State.Completed, State(request));
        Assert.Single(_feed.Events, e => e == Completed(request));
    }

    /// <summary>A session's second marker is no sign of life for an event recovery's other sessions either.</summary>
    [Fact]
    public void ASecondMarkerOfTheSameSessionDoesNotPutOffTheDeadlineOfAnEventRecovery()
    {
        ProducerUp();
        long request = EventRecovery();
        TimeSpan almost = Harness.Settings().SnapshotCompleteTimeout - TimeSpan.FromSeconds(10);
        _feed.RunWithAlives(almost);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);
        _feed.RunWithAlives(almost);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);
        _feed.RunWithAlives(TimeSpan.FromSeconds(30));

        Assert.Equal(EventRecoveryStatus.State.TimedOut, State(request));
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

    [Fact]
    public void AnEventRecoveryIsNeitherCompletedNorToldAfterTheHighPriorityMarkerUntilTheLowPriorityOnesIsTaken()
    {
        ProducerUp();
        long request = EventRecovery();

        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);

        // the status does not read completed either
        Assert.Equal(EventRecoveryStatus.State.Pending, State(request));
        // no completion told
        Assert.DoesNotContain(Completed(request), _feed.Events);

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, request);

        Assert.Equal(EventRecoveryStatus.State.Completed, State(request));
        Assert.Single(_feed.Events, e => e == Completed(request));
    }

    [Fact]
    public void TheLowPriorityMarkerMayComeBeforeTheHighPriorityOne()
    {
        ProducerUp();
        long request = EventRecovery();

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, request);
        Assert.DoesNotContain(Completed(request), _feed.Events);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);

        Assert.Single(_feed.Events, e => e == Completed(request));
    }

    [Fact]
    public void ACopyThatNeverComesTimesTheEventRecoveryOutAndNothingIsTold()
    {
        ProducerUp();
        long request = EventRecovery();
        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);

        _feed.RunWithAlives(_feed.ConfiguredSettings.SnapshotCompleteTimeout + TimeSpan.FromMinutes(1));

        Assert.Equal(EventRecoveryStatus.State.TimedOut, State(request));
        Assert.DoesNotContain(Completed(request), _feed.Events);
    }

    [Fact]
    public void ASessionThatClosesBeforeItsMarkerLeavesTheEventRecoveryToTheRest()
    {
        ProducerUp();
        long request = EventRecovery();
        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);
        Assert.DoesNotContain(Completed(request), _feed.Events);

        _feed.Close(Low);

        Assert.Equal(EventRecoveryStatus.State.Completed, State(request));
        Assert.Single(_feed.Events, e => e == Completed(request));
    }

    [Fact]
    public void ASessionWhoseQueueIsLostBeforeItsMarkerGivesTheRecoveriesUpAndTheNewQueueIsAskedAgain()
    {
        ProducerUp();
        long request = EventRecovery();
        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);
        _feed.Alive(Harness.Pre);
        int snapshots = _feed.Snapshots(Harness.Pre).Count;

        _feed.Machine.ChannelLost(Low, 1);

        // its copy went with the queue
        Assert.Equal(EventRecoveryStatus.State.Failed, State(request));
        // nothing told
        Assert.DoesNotContain(Completed(request), _feed.Events);

        _feed.Machine.ChannelReopened(Low, 2);
        // the gap is covered by a recovery
        Assert.True(_feed.Snapshots(Harness.Pre).Count > snapshots);
    }

    [Fact]
    public void AMarkerTakenTwiceBySessionsCountsOncePerSessionForAnEventRecovery()
    {
        ProducerUp();
        long request = EventRecovery();

        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);
        Assert.DoesNotContain(Completed(request), _feed.Events);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, request);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, request);

        Assert.Single(_feed.Events, e => e == Completed(request));
    }

    [Fact]
    public void AnEventRecoveryWaitingForTheLowPrioritySessionIsToldWhenThatSessionTakesItsMarkerWhileTheProducerIsDisabled()
    {
        ProducerUp();
        long request = EventRecovery();
        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);
        // the client disables the producer: what the low priority session takes of the replay from now on is dropped,
        // and its dispatcher says so with the first of it, after the callback it was running returned; the marker
        // is taken in its place in the queue, dropped as well, and told as a marker
        _feed.Producers.SetProducerState(Harness.Pre, false);
        // the session may still be running a callback
        Assert.DoesNotContain(Completed(request), _feed.Events);

        _feed.Machine.RecoveryDiscarded(Low, Harness.Pre, request, true);

        // the discard takes the session out of nothing: its marker is still to come
        Assert.DoesNotContain(Completed(request), _feed.Events);

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, request);

        // what it had queued is run or dropped
        Assert.Single(_feed.Events, e => e == Completed(request));
    }

    /// <summary>
    /// A session that dropped a message of the replay while the producer was disabled is alive for the request: its
    /// discard puts off the deadline like a message it delivered, so a marker that comes later than five minutes after
    /// the other session's is still taken.
    /// </summary>
    [Fact]
    public void TheFirstDiscardOfAnAwaitedSessionPutsOffTheDeadlineOfTheEventRecovery()
    {
        ProducerUp();
        long request = EventRecovery();
        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);
        _feed.Producers.SetProducerState(Harness.Pre, false);
        _feed.RunWithAlives(TimeSpan.FromMinutes(4));
        Assert.Equal(EventRecoveryStatus.State.Pending, State(request));

        _feed.Machine.RecoveryDiscarded(Low, Harness.Pre, request, true);
        _feed.RunWithAlives(TimeSpan.FromMinutes(2));

        // six minutes after the first marker, two after the discard
        Assert.Equal(EventRecoveryStatus.State.Pending, State(request));

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, request);

        Assert.Equal(EventRecoveryStatus.State.Completed, State(request));
        Assert.Single(_feed.Events, e => e == Completed(request));
    }

    /// <summary>What a session tells again of a discard says nothing new: it does not hold the request any longer.</summary>
    [Fact]
    public void ADiscardToldAgainDoesNotPutOffTheDeadlineOfTheEventRecoveryAgain()
    {
        ProducerUp();
        long request = EventRecovery();
        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);
        _feed.Producers.SetProducerState(Harness.Pre, false);
        _feed.Machine.RecoveryDiscarded(Low, Harness.Pre, request, true);
        _feed.RunWithAlives(TimeSpan.FromMinutes(4));

        _feed.Machine.RecoveryDiscarded(Low, Harness.Pre, request, true);
        _feed.RunWithAlives(TimeSpan.FromMinutes(2));

        // six minutes after the first discard, two after the second
        Assert.Equal(EventRecoveryStatus.State.TimedOut, State(request));
    }

    [Fact]
    public void ASessionOpenedAfterTheRequestIsNotAwaitedForIt()
    {
        _feed.Open(High, MessageInterest.HighPriorityMessages);
        _feed.Start();
        _feed.Alive(Harness.Pre);
        _feed.Complete(_feed.LastSnapshot(Harness.Pre), High);
        _feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long request = EventRecovery();
        _feed.Open(Low, MessageInterest.LowPriorityMessages);

        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);

        // the session opened later holds no replay of it
        Assert.Single(_feed.Events, e => e == Completed(request));
    }

    [Fact]
    public void AnEventRecoveryDoesNotAwaitASessionBoundToTheAlivesAlone()
    {
        _feed.Open(High, MessageInterest.HighPriorityMessages);
        _feed.Open(Low, MessageInterest.LowPriorityMessages);
        _feed.Open(new SessionInfo(3, MessageInterest.SpecificEventsOnly(new[] { new URN("od:match:1") }), false));
        _feed.Start();
        _feed.Alive(Harness.Pre);
        _feed.Complete(_feed.LastSnapshot(Harness.Pre), High, Low);
        _feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long request = EventRecovery();

        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, request);

        Assert.Single(_feed.Events, e => e == Completed(request));
    }

    [Fact]
    public void AMarkerTakenAfterTheFeedBeganToCloseCompletesNoRecoveryOfTheProducer()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Accept(recovery);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, recovery.RequestId);

        _feed.Machine.Closing();
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, recovery.RequestId);

        // no recovery completes at shutdown
        Assert.Equal(0, _feed.Counters.Completed());
        Assert.True(_feed.Producers.IsProducerDown(Harness.Pre));
    }
}
