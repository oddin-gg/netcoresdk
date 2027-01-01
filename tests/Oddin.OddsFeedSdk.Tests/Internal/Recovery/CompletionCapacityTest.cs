using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The event recoveries whose completion the client has not heard are bounded: from the request until the callback has
/// been taken from the events queue, an event recovery in flight, one waiting for a session's marker included, counts.
/// A request past the bound is refused as one past the in-flight limit is, so that no accepted completion is dropped
/// and a client whose callbacks stall cannot make the SDK queue them without end. The tests lower the bound to two,
/// and count a completion as delivered when they say so, as the events thread does.
/// </summary>
public class CompletionCapacityTest
{
    private readonly Harness feed = new();

    /// <summary>Producer 1 up, a high priority session and a low priority one beside it, and room for <paramref name="capacity"/>.</summary>
    private void UpWithRoomFor(int capacity)
    {
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(2, MessageInterest.LowPriorityMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        feed.Machine.CompletionCapacity = capacity;
    }

    /// <summary>Producer 2 up as well, with the room <see cref="UpWithRoomFor"/> gave.</summary>
    private void LiveUp()
    {
        feed.Alive(Harness.Live);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        Assert.False(feed.Producers.IsProducerDown(Harness.Live));
    }

    /// <summary>An event recovery that session 1's marker has reached: its completion waits for session 2's.</summary>
    private long WaitingEventRecovery() => WaitingEventRecovery(Harness.Pre);

    private long WaitingEventRecovery(long producer)
    {
        var reply = feed.RecoverEvent(producer);
        var call = feed.Calls[^1];
        feed.Complete(call, 1);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        Assert.DoesNotContain(Completed(call), feed.Events);
        return call.RequestId;
    }

    private static string Completed(IOutbox.Call call)
        => "event recovery " + call.RequestId + " of " + Harness.Match + " completed";

    private static EventRecoveryReply Refused(TaskCompletionSource<EventRecoveryReply> reply)
    {
        Assert.True(reply.Task.IsCompleted, "answered");
        return Harness.Done(reply);
    }

    [Fact]
    public void AnEventRecoveryIsRefusedWhenTheCompletionsWaitingFillTheBound()
    {
        UpWithRoomFor(2);
        WaitingEventRecovery();
        WaitingEventRecovery();
        int requests = feed.Calls.Count;
        long refusedBefore = feed.Counters.EventRefused();

        var third = feed.RecoverEvent(Harness.Pre);

        Assert.IsType<EventRecoveryReply.Refused>(Refused(third));
        Assert.True(feed.Calls.Count == requests, "no request went out");
        Assert.Equal(refusedBefore + 1, feed.Counters.EventRefused());
        Assert.Equal(2, feed.Machine.PendingCompletions());
    }

    /// <summary>
    /// The bound of a machine as it is built is 1024, the number the integration guide promises: with 1023 completions
    /// told and not delivered there is room for one request, and the next is refused.
    /// </summary>
    [Fact]
    public void TheBoundOfADefaultMachineIs1024()
    {
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(2, MessageInterest.LowPriorityMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.CompletionsTold = 1023;

        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted, "the 1024th is admitted");
        Assert.IsType<EventRecoveryReply.Refused>(Refused(feed.RecoverEvent(Harness.Pre)));
        Assert.Equal(1024, feed.Machine.PendingCompletions());
    }

    /// <summary>The bound is the feed's, not a producer's: the other producer's completions fill it too.</summary>
    [Fact]
    public void TheBoundIsSharedByTheProducersAndTheRoomOfOneIsFreeForTheOther()
    {
        UpWithRoomFor(2);
        LiveUp();
        long pre = WaitingEventRecovery(Harness.Pre);
        WaitingEventRecovery(Harness.Live);
        int requests = feed.Calls.Count;
        long refusedBefore = feed.Counters.EventRefused();

        Assert.IsType<EventRecoveryReply.Refused>(Refused(feed.RecoverEvent(Harness.Pre)));
        Assert.IsType<EventRecoveryReply.Refused>(Refused(feed.RecoverEvent(Harness.Live)));

        Assert.True(feed.Calls.Count == requests, "no request went out");
        Assert.Equal(refusedBefore + 2, feed.Counters.EventRefused());
        Assert.Equal(2, feed.Machine.PendingCompletions());

        // PRE's completion is told and delivered: its room is LIVE's to take
        feed.Machine.SnapshotComplete(2, Harness.Pre, pre);
        feed.CompletionsDelivered = 1;
        var admitted = feed.RecoverEvent(Harness.Live);

        Assert.False(admitted.Task.IsCompleted, "admitted into the room PRE's completion left");
        Assert.True(feed.Calls.Count == requests + 1, "and sent");
        Assert.Equal(2, feed.Machine.PendingCompletions());
    }

    [Fact]
    public void TheWaitingCompletionsAreToldAllTheSameWhenTheLastMarkerComes()
    {
        UpWithRoomFor(2);
        long first = WaitingEventRecovery();
        long second = WaitingEventRecovery();
        Assert.IsType<EventRecoveryReply.Refused>(Refused(feed.RecoverEvent(Harness.Pre)));

        feed.Machine.SnapshotComplete(2, Harness.Pre, first);
        feed.Machine.SnapshotComplete(2, Harness.Pre, second);

        Assert.Equal(2, feed.Events.Count);
    }

    [Fact]
    public void ARequestIsAdmittedAgainOnceACompletionIsDelivered()
    {
        UpWithRoomFor(2);
        long first = WaitingEventRecovery();
        long second = WaitingEventRecovery();
        feed.Machine.SnapshotComplete(2, Harness.Pre, first);
        feed.Machine.SnapshotComplete(2, Harness.Pre, second);
        Assert.Equal(2, feed.Events.Count);
        Assert.Equal(2, feed.Machine.PendingCompletions());
        Assert.IsType<EventRecoveryReply.Refused>(Refused(feed.RecoverEvent(Harness.Pre)));

        feed.CompletionsDelivered = 1;
        var admitted = feed.RecoverEvent(Harness.Pre);

        Assert.False(admitted.Task.IsCompleted, "one is delivered, so there is room for one");
        Assert.Equal(2, feed.Machine.PendingCompletions());

        feed.CompletionsDelivered = 2;
        Assert.Equal(1, feed.Machine.PendingCompletions());
    }

    [Fact]
    public void AnEventRecoveryWaitingForASessionsChannelCountsAndTheBoundRefusesAtIt()
    {
        UpWithRoomFor(2);
        // the session's channel is lost: a snapshot asked for now could go to the old channel, or to none
        feed.Machine.ChannelLost(2, 1);
        var first = feed.RecoverEvent(Harness.Pre);
        var second = feed.RecoverEvent(Harness.Pre);
        int requests = feed.Calls.Count;
        Assert.False(first.Task.IsCompleted, "deferred, not answered");
        Assert.False(second.Task.IsCompleted);
        Assert.Equal(2, feed.Machine.PendingCompletions());

        var third = feed.RecoverEvent(Harness.Pre);

        Assert.IsType<EventRecoveryReply.Refused>(Refused(third));
        Assert.True(feed.Calls.Count == requests, "no request went out for it");
        Assert.Equal(2, feed.Machine.PendingCompletions());
    }

    [Fact]
    public void TheRoomOfAnEventRecoveryTheApiRefusedIsFree()
    {
        UpWithRoomFor(1);
        var reply = feed.RecoverEvent(Harness.Pre);
        Assert.Equal(1, feed.Machine.PendingCompletions());
        Assert.IsType<EventRecoveryReply.Refused>(Refused(feed.RecoverEvent(Harness.Pre)));

        feed.Refuse(feed.Calls[^1]);

        Assert.IsType<EventRecoveryReply.Failed>(Refused(reply));
        Assert.Equal(0, feed.Machine.PendingCompletions());
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted, "room again");
    }

    [Fact]
    public void TheRoomOfAnEventRecoveryThatTimedOutIsFree()
    {
        UpWithRoomFor(1);
        _ = feed.RecoverEvent(Harness.Pre);
        var call = feed.Calls[^1];
        feed.Accept(call);
        Assert.IsType<EventRecoveryReply.Refused>(Refused(feed.RecoverEvent(Harness.Pre)));

        feed.Advance(Harness.Settings().SnapshotCompleteTimeout + TimeSpan.FromSeconds(1));

        Assert.Equal(EventRecoveryStatus.State.TimedOut, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);
        Assert.Equal(0, feed.Machine.PendingCompletions());
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted, "room again");
    }

    [Fact]
    public void ACallerThatLeavesAfterItsRequestWasSentKeepsItsPlaceUntilTheRequestEnds()
    {
        UpWithRoomFor(1);
        var reply = feed.RecoverEvent(Harness.Pre);
        IOutbox.Call call = feed.Calls[^1];
        Assert.Equal(1, feed.Machine.PendingCompletions());

        // the caller leaves after its request was sent
        Assert.True(reply.TrySetCanceled(TestContext.Current.CancellationToken));

        // its place is still taken: the next ask is refused
        Assert.IsType<EventRecoveryReply.Refused>(Refused(feed.RecoverEvent(Harness.Pre)));
        // the REST call is not cancelled
        Assert.DoesNotContain(call.RequestId, feed.Cancelled);

        feed.Accept(call);
        Assert.Equal(EventRecoveryStatus.State.Pending, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);
        Assert.Equal(1, feed.Machine.PendingCompletions());
        Assert.DoesNotContain(call.RequestId, feed.Cancelled);

        // the marker ends it as completed, once
        feed.Machine.SnapshotComplete(1, Harness.Pre, call.RequestId);
        feed.Machine.SnapshotComplete(2, Harness.Pre, call.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);
        Assert.Single(feed.Events);
        // its completion still holds the place until the events thread delivers it
        Assert.Equal(1, feed.Machine.PendingCompletions());
        feed.CompletionsDelivered = 1;
        Assert.Equal(0, feed.Machine.PendingCompletions());

        // and only then is its place free
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted, "room again");
    }

    [Fact]
    public void TheRoomOfAnEventRecoveryWaitingForASessionsMarkerIsFreeOnceTheFeedHasClosed()
    {
        UpWithRoomFor(2);
        WaitingEventRecovery();
        var inFlight = feed.RecoverEvent(Harness.Pre);
        Assert.False(inFlight.Task.IsCompleted);
        Assert.Equal(2, feed.Machine.PendingCompletions());

        feed.Machine.Closing();
        feed.Machine.Close();

        // both have failed, none is told
        Assert.Equal(0, feed.Machine.PendingCompletions());
        Assert.IsType<EventRecoveryReply.Failed>(Refused(inFlight));
    }
}
