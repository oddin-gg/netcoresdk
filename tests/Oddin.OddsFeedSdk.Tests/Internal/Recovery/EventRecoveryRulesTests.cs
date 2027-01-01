using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>The rules of an event recovery that the Java tests do not state on their own.</summary>
public class EventRecoveryRulesTests
{
    // ---- a. an event recovery's 401 or 429 holds no producer

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AnEventRecoverys401Or429HoldsNoProducer(bool ended, bool rateLimited)
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RecoverEvent(Harness.Pre);
        var eventCall = feed.Calls[^1];
        if (ended)
        {
            feed.Complete(eventCall, 1);
        }

        if (rateLimited)
        {
            feed.RateLimit(eventCall, 3_600_000);
        }
        else
        {
            feed.Refuse(eventCall, 401);
        }

        int before = feed.Snapshots(Harness.Pre).Count;
        feed.Unsubscribed(Harness.Pre);
        Assert.True(feed.Snapshots(Harness.Pre).Count == before + 1, "its next recovery goes out at once");
        Assert.False(feed.Machine.Refused(Harness.Pre));
    }

    // ---- b. an accepted answer with status 202 for a recovery no session awaits

    [Fact]
    public void AnAcceptedAnswerWithStatus202ForARecoveryNoSessionAwaitsTellsTheStatusAndFails()
    {
        var feed = new Harness();
        feed.Open(new SessionInfo(1, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Pre);
        var call = feed.Calls[^1];

        feed.Accept(call, 202);

        var accepted = Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply));
        Assert.Equal(call.RequestId, accepted.RequestId);
        Assert.Equal(202, accepted.HttpStatus);
        EventRecoveryStatus status = feed.RecoveryStatuses.Get(call.RequestId)!;
        Assert.Equal(EventRecoveryStatus.State.Failed, status.StateValue);
        Assert.Equal(EventRecoveryStatuses.NotAwaited, status.Reason);
        Assert.Empty(feed.Events);
    }

    // ---- c. refusals make no request, and ends of a request are Failed with the status's reason

    [Fact]
    public void EachRefusalIsRefusedAndMakesNoRequest()
    {
        var feed = new Harness();
        var unknown = Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(feed.RecoverEvent(99)));
        Assert.Equal("unknown producer 99", unknown.Reason);
        Assert.Equal(1, feed.Counters.UnknownProducers());
        Assert.Empty(feed.Calls);

        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Machine.Start();
        feed.Alive(Harness.Pre);
        int calls = feed.Calls.Count;
        var notConnected = Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(feed.RecoverEvent(Harness.Pre)));
        Assert.NotEmpty(notConnected.Reason);
        Assert.Equal(calls, feed.Calls.Count);

        feed = new Harness();
        feed.Open(1, MessageInterest.LiveMessagesOnly);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        var noReceiver = Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(feed.RecoverEvent(Harness.Pre)));
        Assert.NotEmpty(noReceiver.Reason);
        Assert.DoesNotContain(feed.Calls, call => call is IOutbox.Call.Event);

        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        for (int i = 0; i < 128; i++)
        {
            feed.RecoverEvent(Harness.Live);
        }

        calls = feed.Calls.Count;
        var overLimit = Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(feed.RecoverEvent(Harness.Live)));
        Assert.NotEmpty(overLimit.Reason);
        Assert.Equal(calls, feed.Calls.Count);

        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.CompletionCapacity = 0;
        calls = feed.Calls.Count;
        var overBound = Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(feed.RecoverEvent(Harness.Live)));
        Assert.Equal("too many completions are waiting to be told", overBound.Reason);
        Assert.Equal(calls, feed.Calls.Count);

        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelLost(1);
        var deferred = feed.RecoverEvent(Harness.Live);
        feed.Advance(TimeSpan.FromHours(6) + TimeSpan.FromSeconds(1));
        var expired = Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(deferred));
        Assert.Equal("waited for a session's channel longer than the maximum recovery time", expired.Reason);
        Assert.DoesNotContain(feed.Calls, call => call is IOutbox.Call.Event);
    }

    [Fact]
    public void EachEndOfARequestThatExistsIsFailedWithTheReasonOfItsStatus()
    {
        // the API refused it, without a status
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Live);
        var call = feed.Calls[^1];
        feed.Refuse(call);
        AssertEndedLikeStatus(feed, call, reply, EventRecoveryStatus.State.Failed, "the API did not accept it: 503", null);

        // the API refused it with a status, a 404 with its range answer, a 401, a 429 and a 500
        foreach ((int status, string message) in new[] { (404, "answered 404"), (401, "answered 401"), (429, "answered 429"), (500, "answered 500") })
        {
            feed = new Harness();
            feed.Open(1, MessageInterest.AllMessages);
            feed.Start();
            reply = feed.RecoverEvent(Harness.Live);
            call = feed.Calls[^1];
            if (status == 429)
            {
                feed.RateLimit(call, 1_000);
            }
            else
            {
                feed.Refuse(call, status);
            }

            AssertEndedLikeStatus(
                feed, call, reply, EventRecoveryStatus.State.Failed, "the API did not accept it: " + message, status);
        }

        // its snapshot went with the connection or a lost channel
        foreach (bool connection in new[] { true, false })
        {
            feed = new Harness();
            feed.Open(1, MessageInterest.AllMessages);
            feed.Start();
            reply = feed.RecoverEvent(Harness.Live);
            call = feed.Calls[^1];
            if (connection)
            {
                feed.Machine.ConnectionDown();
            }
            else
            {
                feed.Machine.ChannelLost(1);
            }

            AssertEndedLikeStatus(
                feed, call, reply, EventRecoveryStatus.State.Failed, "its snapshot went with a lost queue", null);
        }

        // the maximum recovery time passed, and the silence deadline passed after the acceptance
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        reply = feed.RecoverEvent(Harness.Live);
        call = feed.Calls[^1];
        feed.Advance(TimeSpan.FromHours(6) + TimeSpan.FromSeconds(1));
        AssertEndedLikeStatus(
            feed, call, reply, EventRecoveryStatus.State.TimedOut, "no snapshot complete within PT6H", null);

        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        reply = feed.RecoverEvent(Harness.Live);
        call = feed.Calls[^1];
        feed.Accept(call);
        Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply));
        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout + TimeSpan.FromSeconds(1));
        EventRecoveryStatus timedOut = feed.RecoveryStatuses.Get(call.RequestId)!;
        Assert.Equal(EventRecoveryStatus.State.TimedOut, timedOut.StateValue);
        Assert.Equal("no snapshot complete, nor anything of it heard, within PT5M", timedOut.Reason);

        // every session that could receive it closed before it was done
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        reply = feed.RecoverEvent(Harness.Live);
        call = feed.Calls[^1];
        feed.Close(1);
        AssertEndedLikeStatus(
            feed, call, reply, EventRecoveryStatus.State.Failed, EventRecoveryStatuses.ReceiversGone, null);
    }

    private static void AssertEndedLikeStatus(
        Harness feed,
        IOutbox.Call call,
        TaskCompletionSource<EventRecoveryReply> reply,
        EventRecoveryStatus.State state,
        string reason,
        int? httpStatus)
    {
        var failed = Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(reply));
        EventRecoveryStatus status = feed.RecoveryStatuses.Get(call.RequestId)!;
        Assert.Equal(state, status.StateValue);
        Assert.Equal(status.Reason, failed.Reason);
        Assert.Equal(reason, failed.Reason);
        Assert.Equal(httpStatus, failed.HttpStatus);
    }

    // ---- d. the order at an end

    [Fact]
    public void TheOrderAtAnEndIsStatusEndedAndCallCancelledBeforeTheReplyIsPosted()
    {
        Harness? feed = null;
        EventRecoveryStatus? statusAtReply = null;
        bool cancelledAtReply = false;
        long observedId = 0;
        feed = new Harness(inner => new ObservingOutbox(inner, (id, _) =>
        {
            observedId = id;
            statusAtReply = feed!.RecoveryStatuses.Get(id);
            cancelledAtReply = feed.Cancelled.Contains(id);
        }));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Live);
        var call = feed.Calls[^1];

        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);

        Assert.Equal(call.RequestId, observedId);
        Assert.Equal(EventRecoveryStatus.State.Completed, statusAtReply!.StateValue);
        Assert.True(cancelledAtReply, "the call is cancelled before the reply is posted");
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);

        var second = feed.RecoverEvent(Harness.Live);
        var secondCall = feed.Calls[^1];
        feed.Refuse(secondCall);
        Assert.Equal(secondCall.RequestId, observedId);
        Assert.Equal(EventRecoveryStatus.State.Failed, statusAtReply!.StateValue);
        Assert.True(cancelledAtReply, "the call is cancelled before the reply is posted");
        Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(second));
    }

    // ---- e. a reply is posted once

    [Fact]
    public void AReplyIsPostedOnceWhateverComesAfterIt()
    {
        // answer after marker
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Live);
        var call = feed.Calls[^1];
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        feed.Accept(call);
        Assert.Equal(1, feed.Replied.Count(one => ReferenceEquals(one, reply)));
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);

        // marker after answer
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        reply = feed.RecoverEvent(Harness.Live);
        call = feed.Calls[^1];
        feed.Accept(call);
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        feed.Machine.SnapshotComplete(2, Harness.Live, call.RequestId);
        Assert.Equal(1, feed.Replied.Count(one => ReferenceEquals(one, reply)));
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);

        // lost queue after the first marker
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        reply = feed.RecoverEvent(Harness.Live);
        call = feed.Calls[^1];
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        feed.Machine.ConnectionDown();
        Assert.Equal(1, feed.Replied.Count(one => ReferenceEquals(one, reply)));
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        Assert.Equal(EventRecoveryStatus.State.Failed, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);
    }

    // ---- f. the order recoveries that end together end in

    [Fact]
    public void RecoveriesThatEndTogetherEndInTheOrderSentAfterARemovalAndAdditions()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var sent = new List<TaskCompletionSource<EventRecoveryReply>>();
        for (int i = 0; i < 5; i++)
        {
            sent.Add(feed.RecoverEvent(Harness.Live));
        }

        // end the middle one
        feed.Refuse(feed.Calls[2]);
        feed.Replied.Clear();
        var added = new List<TaskCompletionSource<EventRecoveryReply>>();
        for (int i = 0; i < 2; i++)
        {
            added.Add(feed.RecoverEvent(Harness.Live));
        }

        feed.Replied.Clear();
        feed.Machine.ConnectionDown();

        Assert.Equal(
            new List<TaskCompletionSource<EventRecoveryReply>>
            {
                sent[0], sent[1], sent[3], sent[4], added[0], added[1]
            },
            feed.Replied);
    }

    // ---- g. a caller that left while deferred

    [Fact]
    public void ACallerThatLeftWhileDeferredIsNotSentCountedOnceAndFreesItsPlace()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.CompletionCapacity = 1;
        feed.Machine.ChannelLost(1);
        var left = feed.RecoverEvent(Harness.Live);
        Assert.False(left.Task.IsCompleted);
        left.TrySetCanceled(TestContext.Current.CancellationToken);

        var next = feed.RecoverEvent(Harness.Live);

        Assert.False(next.Task.IsCompleted, "its place is free at the next ask");
        Assert.Equal(1, feed.Counters.EventCallerGone());
        Assert.Equal(1, feed.Machine.PendingCompletions());
        feed.Machine.ChannelReopened(1);
        Assert.Single(feed.Calls.OfType<IOutbox.Call.Event>());
        Assert.Equal(1, feed.Counters.EventCallerGone());
        Assert.False(next.Task.IsCompleted);
    }

    [Fact]
    public void ACallerThatLeftWhileDeferredIsCountedOnceWhenAnAskBeforeItIsReleasedToo()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelLost(1);
        feed.RecoverEvent(Harness.Live);
        var left = feed.RecoverEvent(Harness.Live);
        left.TrySetCanceled(TestContext.Current.CancellationToken);

        feed.Machine.ChannelReopened(1);

        Assert.Single(feed.Calls.OfType<IOutbox.Call.Event>());
        Assert.Equal(1, feed.Counters.EventCallerGone());
        Assert.Equal(1, feed.Machine.PendingCompletions());
    }

    // ---- h. Abandon

    [Fact]
    public void AbandonMakesPendingReadFailedAndLeavesAnEndedOneAndALaterEndAsTheyAre()
    {
        var clock = new HarnessClock(false);
        var feedClock = FeedClock.Following(clock);
        var statuses = new EventRecoveryStatuses(feedClock, new RecoveryCounters());
        DateTimeOffset at = clock.GetUtcNow();
        statuses.Pending(1, Harness.Pre, Harness.Match, at);
        statuses.Pending(2, Harness.Pre, Harness.Match, at);
        statuses.Pending(3, Harness.Pre, Harness.Match, at);
        statuses.Ended(
            2, EventRecoveryStatus.State.Completed, at.AddSeconds(1), null, feedClock.MonoMillis());
        clock.Advance(TimeSpan.FromSeconds(1));
        DateTimeOffset abandonedAt = clock.GetUtcNow();

        statuses.Abandon();

        EventRecoveryStatus pending = statuses.Get(1)!;
        Assert.Equal(EventRecoveryStatus.State.Failed, pending.StateValue);
        Assert.Equal(EventRecoveryStatuses.FeedClosed, pending.Reason);
        Assert.Equal(abandonedAt, pending.EndedAt);
        EventRecoveryStatus endedBefore = statuses.Get(2)!;
        Assert.Equal(EventRecoveryStatus.State.Completed, endedBefore.StateValue);
        Assert.Null(endedBefore.Reason);
        Assert.Equal(at.AddSeconds(1), endedBefore.EndedAt);

        // an end after the abandon changes nothing a reader sees
        clock.Advance(TimeSpan.FromSeconds(1));
        statuses.Ended(1, EventRecoveryStatus.State.Completed, clock.GetUtcNow(), null, feedClock.MonoMillis());
        EventRecoveryStatus afterEnd = statuses.Get(1)!;
        Assert.Equal(EventRecoveryStatus.State.Failed, afterEnd.StateValue);
        Assert.Equal(EventRecoveryStatuses.FeedClosed, afterEnd.Reason);
        Assert.Equal(abandonedAt, afterEnd.EndedAt);

        // a second abandon changes nothing either
        clock.Advance(TimeSpan.FromSeconds(5));
        statuses.Abandon();
        Assert.Equal(abandonedAt, statuses.Get(1)!.EndedAt);
        Assert.Equal(abandonedAt, statuses.Get(3)!.EndedAt);
    }

    [Fact]
    public void TheFirstMarkerOfAnAwaitedSessionPutsOffTheSilenceDeadlineForTheOthers()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.RecoverEvent(Harness.Live);
        var call = feed.Calls[^1];
        feed.Accept(call);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout);
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void ASecondMarkerOfTheSameSessionDoesNotPutOffTheSilenceDeadlineAgain()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.RecoverEvent(Harness.Live);
        var call = feed.Calls[^1];
        feed.Accept(call);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        feed.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, feed.Counters.EventExpired());
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void AnEventRecoveryInFlightIsInFlight()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.RecoverEvent(Harness.Live);
        long id = feed.Calls[^1].RequestId;

        Assert.True(feed.Machine.InFlight(id));
        feed.Refuse(feed.Calls[^1]);
        Assert.False(feed.Machine.InFlight(id));
    }

    [Fact]
    public async Task TheActorSendsAnEventAnswerToEventAnswered()
    {
        await using var harness = new ActorHarness();
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.Actor.Barrier().OrHang("the start handled");
        harness.Requests.OnSend = (call, _) => Task.FromResult<RequestOutcome>(
            call is IOutbox.Call.Event ? new RequestOutcome.Accepted(202) : new RequestOutcome.Accepted(null));

        EventRecoveryReply reply = await harness.Actor
            .RecoverEvent(Harness.Pre, Harness.Match, false)
            .OrHang("the event reply");

        var accepted = Assert.IsType<EventRecoveryReply.Accepted>(reply);
        Assert.True(accepted.RequestId > 0);
        Assert.Equal(202, accepted.HttpStatus);
    }

    // ---- i. what a discard of another producer's session does to an event recovery

    [Fact]
    public void ADiscardOfOneProducersSessionToldForAnEventRecoveryOfAnotherProducerChangesNothingOfIt()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);

        // a marker still completes it: the discard counted for no session of it
        _ = feed.RecoverEvent(Harness.Pre);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.RecoveryDiscarded(1, Harness.Live, call.RequestId, true);
        feed.Machine.SnapshotComplete(1, Harness.Pre, call.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);

        // and its deadline is not put off
        _ = feed.RecoverEvent(Harness.Pre);
        IOutbox.Call secondCall = feed.Calls[^1];
        feed.Accept(secondCall);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.RecoveryDiscarded(1, Harness.Live, secondCall.RequestId, true);
        feed.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(EventRecoveryStatus.State.TimedOut, feed.RecoveryStatuses.Get(secondCall.RequestId)!.StateValue);
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(8, true)]
    public void OfNineEventRecoveriesThatEndWithoutCompletingTheLastEightAreRemembered(int which, bool remembered)
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        var ended = new List<long>();
        for (int i = 0; i < 9; i++)
        {
            _ = feed.RecoverEvent(Harness.Live);
            IOutbox.Call call = feed.Calls[^1];
            feed.Refuse(call);
            ended.Add(call.RequestId);
        }

        _ = feed.RecoverEvent(Harness.Live);
        IOutbox.Call later = feed.Calls[^1];
        feed.Accept(later);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), ended[which]);

        // what a remembered one sent puts the deadline off; what a forgotten one sent does not
        feed.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(
            remembered ? EventRecoveryStatus.State.Pending : EventRecoveryStatus.State.TimedOut,
            feed.RecoveryStatuses.Get(later.RequestId)!.StateValue);
        feed.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(EventRecoveryStatus.State.TimedOut, feed.RecoveryStatuses.Get(later.RequestId)!.StateValue);
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void AnEventRecoveryThatCompletedWithNoDiscardIsNotRemembered()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);

        _ = feed.RecoverEvent(Harness.Live);
        IOutbox.Call first = feed.Calls[^1];
        feed.Accept(first);
        feed.Machine.SnapshotComplete(1, Harness.Live, first.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, feed.RecoveryStatuses.Get(first.RequestId)!.StateValue);

        _ = feed.RecoverEvent(Harness.Live);
        IOutbox.Call later = feed.Calls[^1];
        feed.Accept(later);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), first.RequestId);
        feed.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(EventRecoveryStatus.State.TimedOut, feed.RecoveryStatuses.Get(later.RequestId)!.StateValue);
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void AMessageOfAnotherProducerDoesNotPutOffTheDeadlineOfAnEventRecovery()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        _ = feed.RecoverEvent(Harness.Pre);
        IOutbox.Call call = feed.Calls[^1];
        long askedAt = feed.Now();
        feed.Accept(call);
        feed.Advance(TimeSpan.FromMinutes(4));
        // a message of the other producer, generated before the request
        feed.Machine.Processed(1, Harness.Live, askedAt - 1, Stamp.Of(feed.Now()), 0);
        feed.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(EventRecoveryStatus.State.TimedOut, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void AMessageOfAnEventRecoveryTakenByASessionThatGaveItsMarkerDoesNotPutOffTheDeadlineForTheOthers()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        _ = feed.RecoverEvent(Harness.Live);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        feed.Advance(TimeSpan.FromMinutes(1));
        // session 1 already gave its marker; a message of the recovery it takes says nothing for session 2
        feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), call.RequestId);
        feed.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(1));
        Assert.Equal(EventRecoveryStatus.State.TimedOut, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void WhatAnEndedEventRecoveryAskedForLaterSentDoesNotPutOffTheDeadlineOfAnEarlierOne()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        _ = feed.RecoverEvent(Harness.Live);
        IOutbox.Call earlier = feed.Calls[^1];
        feed.Accept(earlier);
        _ = feed.RecoverEvent(Harness.Live);
        IOutbox.Call later = feed.Calls[^1];
        feed.Refuse(later);

        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), later.RequestId);
        feed.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(EventRecoveryStatus.State.TimedOut, feed.RecoveryStatuses.Get(earlier.RequestId)!.StateValue);
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void TheRestOfTheReplayOfASessionThatDiscardedAPartPutsOffTheDeadline()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        _ = feed.RecoverEvent(Harness.Live);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, call.RequestId, true);
        feed.Machine.SnapshotComplete(2, Harness.Live, call.RequestId);
        for (int i = 0; i < 3; i++)
        {
            feed.Advance(TimeSpan.FromMinutes(4));
            feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), call.RequestId);
        }

        Assert.Equal(EventRecoveryStatus.State.Pending, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);
        Assert.Equal(0, feed.Counters.EventExpired());
    }

    [Fact]
    public void TheMarkerOfASessionThatDiscardedAPartPutsOffTheDeadlineForTheOthers()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        _ = feed.RecoverEvent(Harness.Live);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        feed.Machine.RecoveryDiscarded(1, Harness.Live, call.RequestId, true);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);

        // five minutes from the marker, not from the discard
        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout);
        Assert.Equal(EventRecoveryStatus.State.Pending, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(EventRecoveryStatus.State.TimedOut, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void AnEventRecoveryOfAnotherProducerDoesNotCountAsAheadOfAnEventRecovery()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        _ = feed.RecoverEvent(Harness.Live);
        IOutbox.Call live = feed.Calls[^1];
        feed.Accept(live);
        _ = feed.RecoverEvent(Harness.Pre);
        IOutbox.Call pre = feed.Calls[^1];
        feed.Accept(pre);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.Processed(1, Harness.Live, feed.Now(), Stamp.Of(feed.Now()), live.RequestId);
        // a message of the prematch producer carrying the request id of the live producer's event recovery
        feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), live.RequestId);
        feed.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(EventRecoveryStatus.State.TimedOut, feed.RecoveryStatuses.Get(pre.RequestId)!.StateValue);
        Assert.Equal(EventRecoveryStatus.State.Pending, feed.RecoveryStatuses.Get(live.RequestId)!.StateValue);
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    [Fact]
    public void TheSnapshotOfACompletedProducerRecoveryPutsOffAnEventRecoveryAskedForAfterItOnly()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        var earlier = feed.LastSnapshot(Harness.Pre);
        _ = feed.RecoverEvent(Harness.Pre);
        IOutbox.Call eventAfter = feed.Calls[^1];
        feed.Accept(eventAfter);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), earlier.RequestId);
        feed.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(EventRecoveryStatus.State.Pending, feed.RecoveryStatuses.Get(eventAfter.RequestId)!.StateValue);
        feed.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(EventRecoveryStatus.State.TimedOut, feed.RecoveryStatuses.Get(eventAfter.RequestId)!.StateValue);

        // a producer recovery asked after an event recovery: its snapshot does not put the event recovery's deadline off
        _ = feed.RecoverEvent(Harness.Pre);
        IOutbox.Call eventBefore = feed.Calls[^1];
        feed.Accept(eventBefore);
        feed.Unsubscribed(Harness.Pre);
        var later = feed.LastSnapshot(Harness.Pre);
        feed.Accept(later);
        feed.Machine.SnapshotComplete(1, Harness.Pre, later.RequestId);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), later.RequestId);
        feed.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(EventRecoveryStatus.State.TimedOut, feed.RecoveryStatuses.Get(eventBefore.RequestId)!.StateValue);
    }

    [Fact]
    public void AnEventRecoveryOfAnotherProducerDoesNotCountAsAheadOfAProducerRecovery()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        _ = feed.RecoverEvent(Harness.Live);
        IOutbox.Call liveEvent = feed.Calls[^1];
        feed.Accept(liveEvent);
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        feed.RunWithAlives(TimeSpan.FromMinutes(4));
        // a message of the prematch producer carrying the request id of the live producer's event recovery
        feed.Machine.Processed(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), liveEvent.RequestId);
        feed.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(1, feed.Counters.TimedOut());
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
    }

    [Fact]
    public void ADiscardOfASessionThatIsNotAwaitedForAnEventRecoveryChangesNothingOfIt()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        feed.BothUp(1);

        // the deadline is not put off
        _ = feed.RecoverEvent(Harness.Pre);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, call.RequestId, true);
        feed.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(EventRecoveryStatus.State.TimedOut, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);

        // and it does not count as a session that discarded part of it
        _ = feed.RecoverEvent(Harness.Pre);
        IOutbox.Call second = feed.Calls[^1];
        feed.Accept(second);
        feed.Machine.RecoveryDiscarded(2, Harness.Pre, second.RequestId, true);
        feed.Close(1);
        EventRecoveryStatus status = feed.RecoveryStatuses.Get(second.RequestId)!;
        Assert.Equal(EventRecoveryStatus.State.Failed, status.StateValue);
        Assert.Equal(EventRecoveryStatuses.NotAwaited, status.Reason);
    }

    [Fact]
    public void ADiscardOfAnAwaitedSessionAfterItsMarkerChangesNothingOfTheEventRecovery()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        _ = feed.RecoverEvent(Harness.Live);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        feed.Advance(TimeSpan.FromMinutes(4));
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        feed.Advance(TimeSpan.FromMinutes(1));
        // the session gave its marker already: its discard says nothing and puts off nothing
        feed.Machine.RecoveryDiscarded(1, Harness.Live, call.RequestId, true);
        feed.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(1));
        Assert.Equal(EventRecoveryStatus.State.TimedOut, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);
        Assert.Equal(1, feed.Counters.EventExpired());
    }

    // ---- j. a snapshot complete of another producer with the same request id

    [Fact]
    public void ASnapshotCompleteOfAnotherProducerWithTheSameRequestIdCompletesNothing()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        var reply = feed.RecoverEvent(Harness.Live);
        IOutbox.Call call = feed.Calls[^1];
        long unknown = feed.Counters.UnknownCompletions();
        int told = feed.CompletionsTold;

        feed.Machine.SnapshotComplete(1, Harness.Pre, call.RequestId);

        Assert.Equal(EventRecoveryStatus.State.Pending, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);
        Assert.Equal(told, feed.CompletionsTold);
        Assert.False(reply.Task.IsCompleted);
        Assert.Equal(unknown + 1, feed.Counters.UnknownCompletions());

        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);

        Assert.Equal(EventRecoveryStatus.State.Completed, feed.RecoveryStatuses.Get(call.RequestId)!.StateValue);
        Assert.Equal(told + 1, feed.CompletionsTold);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
    }

    // ---- k. the throttled warnings

    [Fact]
    public void TheWarningOfTooManyPendingCompletionsIsLoggedAtTheFirstAndNotAtTheSecond()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.CompletionCapacity = 0;
        int before = feed.Log.Lines.Count;

        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(feed.RecoverEvent(Harness.Live)));
        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(feed.RecoverEvent(Harness.Live)));

        var lines = feed.Log.Lines.Skip(before)
            .Where(line => line.StartsWith("WARN ", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(
            new List<string>
            {
                "WARN Event recovery of " + Harness.Match
                + " not accepted: 0 completions are waiting to be told, 1 refused so far"
            },
            lines);
    }

    [Fact]
    public void TheWarningOfAnEventRequestNotAcceptedIsLoggedAtTheFirstAndNotAtTheSecond()
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        int before = feed.Log.Lines.Count;

        var first = feed.RecoverEvent(Harness.Live);
        IOutbox.Call firstCall = feed.Calls[^1];
        feed.Refuse(firstCall);
        var second = feed.RecoverEvent(Harness.Live);
        IOutbox.Call secondCall = feed.Calls[^1];
        feed.Refuse(secondCall);

        Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(first));
        Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(second));
        var lines = feed.Log.Lines.Skip(before)
            .Where(line => line.StartsWith("WARN ", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(
            new List<string>
            {
                "WARN Event recovery request " + firstCall.RequestId + " not accepted: 503, 1 so far"
            },
            lines);
    }

    /// <summary>An outbox that runs a test's step as a reply is posted, before the caller hears it.</summary>
    private sealed class ObservingOutbox : IOutbox
    {
        private readonly IOutbox _inner;
        private readonly Action<long, EventRecoveryReply> _onReply;
        private long _lastRequestId;

        internal ObservingOutbox(IOutbox inner, Action<long, EventRecoveryReply> onReply)
        {
            _inner = inner;
            _onReply = onReply;
        }

        public long LastSuccessAt => _inner.LastSuccessAt;

        public bool Request(IOutbox.Call call)
        {
            _lastRequestId = call.RequestId;
            return _inner.Request(call);
        }

        public void CheckCredentials() => _inner.CheckCredentials();

        public void Cancel(long requestId) => _inner.Cancel(requestId);

        public void Reset(int session, long number) => _inner.Reset(session, number);

        public void Reply(TaskCompletionSource<EventRecoveryReply> reply, EventRecoveryReply answer)
        {
            _onReply(_lastRequestId, answer);
            _inner.Reply(reply, answer);
        }
    }
}
