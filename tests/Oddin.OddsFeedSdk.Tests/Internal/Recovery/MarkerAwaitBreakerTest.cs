using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// Cases that try to make a recovery complete, or the producer come up, before every session awaited
/// for the request has run what it took of the replay: the markers in every order, duplicates among
/// them.
/// </summary>
public class MarkerAwaitBreakerTest
{
    private const int High = 1;
    private const int Low = 2;
    private const int Matches = 3;

    private readonly Harness _feed = new();

    private void Sessions()
    {
        _feed.Open(High, MessageInterest.HighPriorityMessages);
        _feed.Open(Low, MessageInterest.LowPriorityMessages);
        _feed.Start();
    }

    private void ProducerUp()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        _feed.Complete(_feed.LastSnapshot(Harness.Pre), High, Low);
        _feed.RunWithAlives(TimeSpan.FromSeconds(30));
        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
    }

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

    private int ToldCompleted(long requestId) => _feed.Events.Count(e => e == Completed(requestId));

    private List<IOutbox.Call.Event> EventCalls() => _feed.Calls.OfType<IOutbox.Call.Event>().ToList();

    private static int Session(char name) => name switch
    {
        'H' => High,
        'L' => Low,
        _ => throw new ArgumentException(name.ToString())
    };

    /// <summary>The sessions' markers, one letter each: H for the high priority session, L for the low priority one.</summary>
    [Theory]
    [InlineData("HL")]
    [InlineData("LH")]
    [InlineData("HHL")]
    [InlineData("LLH")]
    [InlineData("HLH")]
    [InlineData("LHL")]
    [InlineData("HHHLL")]
    [InlineData("LHHL")]
    [InlineData("LLLLH")]
    public void ASnapshotRecoveryCompletesOnTheMarkerThatMakesBothSessionsSeen(string order)
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Accept(recovery);
        bool high = false;
        bool low = false;
        for (int index = 0; index < order.Length; index++)
        {
            char name = order[index];
            _feed.Machine.SnapshotComplete(Session(name), Harness.Pre, recovery.RequestId);
            high |= name == 'H';
            low |= name == 'L';
            Assert.Equal(!(high && low), _feed.Producers.IsProducerDown(Harness.Pre));
        }

        Assert.Single(_feed.StatusesOf(Harness.Pre));
    }

    /// <summary>
    /// The low priority session discards a message of the recovery, the producer is enabled again, the rest of the
    /// replay is delivered after the high priority session's marker. The producer is not up on the recovery that the
    /// low priority session has not finished.
    /// </summary>
    [Fact]
    public void AProducerIsNotUpOnARecoveryWhoseReplayASessionTakenOutByADiscardStillRuns()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Accept(recovery);
        _feed.Producers.SetProducerState(Harness.Pre, false);
        _feed.Machine.RecoveryDiscarded(Low, Harness.Pre, recovery.RequestId, false);
        _feed.Producers.SetProducerState(Harness.Pre, true);

        _feed.Machine.SnapshotComplete(High, Harness.Pre, recovery.RequestId);
        // a message of the replay the low priority session took after the enable
        _feed.Machine.Processed(Low, Harness.Pre, _feed.Now(), _feed.FeedClock.Stamp(), recovery.RequestId);

        // no up on the recovery the low priority session has not run to its marker
        Assert.DoesNotContain(_feed.StatusesOf(Harness.Pre), change => !change.Down);
    }

    [Fact]
    public void AMarkerTheDispatcherTakesAfterADiscardNamingTheSameRequestCompletesNothingForTheDiscardingSession()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Accept(recovery);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, recovery.RequestId);
        _feed.Producers.SetProducerState(Harness.Pre, false);

        // as the dispatcher tells a marker of a disabled producer: the discard, then the marker
        _feed.Machine.RecoveryDiscarded(Low, Harness.Pre, recovery.RequestId);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, recovery.RequestId);
        _feed.Producers.SetProducerState(Harness.Pre, true);

        // no up on a recovery the session discarded
        Assert.All(_feed.StatusesOf(Harness.Pre), change => Assert.True(change.Down));
        Assert.True(_feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Theory]
    [InlineData("HL")]
    [InlineData("LH")]
    [InlineData("HHL")]
    [InlineData("LLH")]
    [InlineData("HLH")]
    [InlineData("LHL")]
    [InlineData("HHHLL")]
    [InlineData("LHHL")]
    [InlineData("LLLLH")]
    public void AnEventRecoveryCompletesOnTheMarkerThatMakesBothSessionsSeen(string order)
    {
        ProducerUp();
        long request = EventRecovery();
        bool high = false;
        bool low = false;
        for (int index = 0; index < order.Length; index++)
        {
            char name = order[index];
            _feed.Machine.SnapshotComplete(Session(name), Harness.Pre, request);
            high |= name == 'H';
            low |= name == 'L';
            Assert.Equal(high && low ? 1 : 0, ToldCompleted(request));
        }

        // a marker after the completion is no second one
        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, request);
        Assert.Equal(1, ToldCompleted(request));
    }

    [Fact]
    public void EventRecoveriesCompleteEachOnItsOwnMarkersOfBothSessions()
    {
        ProducerUp();
        long first = EventRecovery();
        long second = EventRecovery();

        _feed.Machine.SnapshotComplete(High, Harness.Pre, first);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, second);
        Assert.Equal(0, ToldCompleted(first));
        Assert.Equal(0, ToldCompleted(second));

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, first);
        Assert.Equal(1, ToldCompleted(first));
        // its own copy on the low priority queue is behind
        Assert.Equal(0, ToldCompleted(second));

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, second);
        Assert.Equal(1, ToldCompleted(second));
    }

    [Fact]
    public void TheMarkersOfAnEventRecoveryAreNoMarkersOfTheOneAskedForAfterIt()
    {
        ProducerUp();
        long first = EventRecovery();
        _feed.Machine.SnapshotComplete(High, Harness.Pre, first);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, first);
        long second = EventRecovery();

        _feed.Machine.SnapshotComplete(High, Harness.Pre, first);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, first);

        Assert.Equal(0, ToldCompleted(second));
        Assert.Equal(1, ToldCompleted(first));
        _feed.Machine.SnapshotComplete(High, Harness.Pre, second);
        Assert.Equal(0, ToldCompleted(second));
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, second);
        Assert.Equal(1, ToldCompleted(second));
    }

    [Fact]
    public void ASnapshotRecoveryAndAnEventRecoveryCompleteOnTheirOwnMarkers()
    {
        ProducerUp();
        long eventId = EventRecovery();
        _feed.Machine.SnapshotComplete(High, Harness.Pre, eventId);
        // the producer is taken down by a lost channel of the low priority session, which gives the event recovery
        // up, and a snapshot recovery is asked for
        _feed.Machine.ChannelLost(Low, 1);
        _feed.Machine.ChannelReopened(Low, 2);
        _feed.Alive(Harness.Pre);
        IOutbox.Call.Snapshot snapshot = _feed.LastSnapshot(Harness.Pre);
        _feed.Accept(snapshot);

        // the stale marker of the event recovery of the lost queue, and the marker of the snapshot recovery
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, eventId);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, snapshot.RequestId);
        Assert.Equal(0, ToldCompleted(eventId));
        Assert.True(_feed.Producers.IsProducerDown(Harness.Pre));

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, snapshot.RequestId);
        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(0, ToldCompleted(eventId));
    }

    // ---- a producer disabled and enabled between the replay and the marker

    /// <summary>
    /// The client disables the producer while the low priority session holds the replay of an event recovery, enables it
    /// again before the session has run the rest of it: the message of the replay it took while the producer was
    /// disabled is discarded, which takes the session out of the request, and the rest of the replay reaches the
    /// client. The high priority session's marker must not tell the recovery completed while that session is running
    /// what it took after the enable.
    /// </summary>
    [Fact]
    public void AnEventRecoveryIsNotToldWhileASessionTakenOutByADiscardMayStillRunTheRestOfItsReplay()
    {
        ProducerUp();
        long request = EventRecovery();
        _feed.Producers.SetProducerState(Harness.Pre, false);
        _feed.Machine.RecoveryDiscarded(Low, Harness.Pre, request, true);
        _feed.Producers.SetProducerState(Harness.Pre, true);

        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);

        // the low priority session's marker, behind the rest of its replay, is not taken yet
        Assert.Equal(0, ToldCompleted(request));

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, request);

        Assert.Equal(1, ToldCompleted(request));
    }

    [Fact]
    public void AnEventRecoveryAskedWhileTheLowPrioritySessionHasNoChannelAwaitsItsMarkerOnTheNewQueue()
    {
        ProducerUp();
        _feed.Machine.ChannelLost(Low, 1);
        var reply = _feed.RecoverEvent(Harness.Pre);
        // deferred until the channel is back
        Assert.False(reply.Task.IsCompleted);
        // nothing asked for before
        Assert.Empty(EventCalls());
        _feed.Machine.ChannelReopened(Low, 2);
        _feed.Alive(Harness.Pre);
        IOutbox.Call.Snapshot snapshot = _feed.LastSnapshot(Harness.Pre);
        _feed.Accept(snapshot);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, snapshot.RequestId);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, snapshot.RequestId);
        _feed.RunWithAlives(TimeSpan.FromSeconds(30));
        // asked for once the channel is back
        List<IOutbox.Call.Event> events = EventCalls();
        Assert.Single(events);
        IOutbox.Call call = events[0];
        _feed.Accept(call);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);

        _feed.Machine.SnapshotComplete(High, Harness.Pre, call.RequestId);
        // low priority's marker on the new queue is awaited
        Assert.Equal(0, ToldCompleted(call.RequestId));
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, call.RequestId);
        Assert.Equal(1, ToldCompleted(call.RequestId));
    }

    [Fact]
    public void ASessionOfSpecifiedMatchesGivenOtherEventsIsNotAwaitedForTheMarkerOfAnEventRecovery()
    {
        var other = new URN("od:match:2");
        _feed.Open(High, MessageInterest.HighPriorityMessages);
        _feed.Open(new SessionInfo(Matches, MessageInterest.SpecificEventsOnly(new[] { other }), true, new[] { other }));
        _feed.Start();
        _feed.Alive(Harness.Pre);
        _feed.Complete(_feed.LastSnapshot(Harness.Pre), High, Matches);
        _feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long request = EventRecovery();

        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);

        // the session holds no replay of the event: its copy of the marker says nothing of it
        Assert.Equal(1, ToldCompleted(request));
    }

    [Fact]
    public void ASessionOfSpecifiedMatchesGivenTheEventIsAwaitedForItsMarker()
    {
        _feed.Open(High, MessageInterest.HighPriorityMessages);
        _feed.Open(new SessionInfo(
            Matches,
            MessageInterest.SpecificEventsOnly(new[] { Harness.Match }),
            true,
            new[] { Harness.Match }));
        _feed.Start();
        _feed.Alive(Harness.Pre);
        _feed.Complete(_feed.LastSnapshot(Harness.Pre), High, Matches);
        _feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long request = EventRecovery();

        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);
        Assert.Equal(0, ToldCompleted(request));
        _feed.Machine.SnapshotComplete(Matches, Harness.Pre, request);

        // its own copy of the marker is all it holds
        Assert.Equal(1, ToldCompleted(request));
    }

    [Fact]
    public void ASessionNobodyTakesTheMarkerOfIsGivenUpAfterTheDeadlineAndTheNextRequestStillCompletes()
    {
        ProducerUp();
        long first = EventRecovery();
        _feed.Machine.SnapshotComplete(High, Harness.Pre, first);
        _feed.RunWithAlives(_feed.ConfiguredSettings.SnapshotCompleteTimeout + TimeSpan.FromMinutes(1));
        Assert.Equal(0, ToldCompleted(first));

        long second = EventRecovery();
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, first);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, second);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, second);

        // the one that timed out stays so
        Assert.Equal(0, ToldCompleted(first));
        Assert.Equal(1, ToldCompleted(second));
    }

    [Fact]
    public void ASessionClosedBeforeAnyMarkerOfAnUnansweredEventRecoveryDoesNotCompleteIt()
    {
        ProducerUp();
        var reply = _feed.RecoverEvent(Harness.Pre);
        IOutbox.Call call = _feed.Calls[^1];

        _feed.Close(Low);
        _feed.Close(High);

        // no session is left to receive it, and the API has not answered
        Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(reply));
        EventRecoveryStatus? status = _feed.RecoveryStatuses.Get(call.RequestId);
        Assert.NotNull(status);
        Assert.Equal(EventRecoveryStatus.State.Failed, status.StateValue);
        // nothing says the replay reached anyone
        Assert.Equal(0, ToldCompleted(call.RequestId));
    }

    [Fact]
    public void ASessionOpenedAfterTheRequestIsNoOneTheLaterRequestsWaitFor()
    {
        ProducerUp();
        long first = EventRecovery();
        _feed.Open(Matches, MessageInterest.AllMessages);
        long second = EventRecovery();

        _feed.Machine.SnapshotComplete(High, Harness.Pre, first);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, first);
        // the session opened later holds nothing of it
        Assert.Equal(1, ToldCompleted(first));

        _feed.Machine.SnapshotComplete(High, Harness.Pre, second);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, second);
        // it holds the replay of the later one, and its marker
        Assert.Equal(0, ToldCompleted(second));
        _feed.Machine.SnapshotComplete(Matches, Harness.Pre, second);
        Assert.Equal(1, ToldCompleted(second));
    }

    [Fact]
    public void TheCompletionsToldAreOnePerRequestWhateverTheOrderOfTheClosesAndTheMarkers()
    {
        ProducerUp();
        long request = EventRecovery();
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, request);
        _feed.Close(Low);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);

        Assert.Equal(1, ToldCompleted(request));
        Assert.Single(_feed.Events, e => e.Contains("completed", StringComparison.Ordinal));
    }

    [Fact]
    public void AMarkerTakenAfterTheFeedBeganToCloseCompletesNothingAndNothingIsToldAtClose()
    {
        ProducerUp();
        long request = EventRecovery();
        _feed.Machine.SnapshotComplete(High, Harness.Pre, request);

        _feed.Machine.Closing();
        _feed.Close(Low);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, request);
        _feed.Machine.Close();

        // no completion once the feed closes
        Assert.Equal(0, ToldCompleted(request));
        var status = _feed.RecoveryStatuses.Get(request);
        Assert.NotNull(status);
        Assert.NotEqual(EventRecoveryStatus.State.Completed, status.StateValue);
    }
}
