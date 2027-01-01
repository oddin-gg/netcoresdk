using System.Globalization;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// Edge cases of the invariant of the event recovery's receivers: it ends completed only on the snapshot complete of a
/// session that can receive the event; no session that cannot receive it holds it back, fails it, defers it or puts off
/// its deadline; with none that can, the caller hears it refused and nothing is sent; no status stays pending, and no future
/// stays open.
/// </summary>
public class EventReceiversEdgeTest
{
    private static readonly URN Other = new("od:match:2");
    private const int AllSession = 1;
    private const int OtherSession = 2;
    private const int MatchSession = 3;
    private const int High = 11;
    private const int Low = 12;

    private readonly Harness _feed = new();

    private static SessionInfo Specified(int id, params URN[] events)
        => new(id, MessageInterest.SpecificEventsOnly(events), true, events);

    private IOutbox.Call.Event LastEvent()
        => _feed.Calls.OfType<IOutbox.Call.Event>().Last();

    private int EventCalls() => _feed.Calls.OfType<IOutbox.Call.Event>().Count();

    private EventRecoveryStatus Status(IOutbox.Call call)
    {
        EventRecoveryStatus? status = _feed.RecoveryStatuses.Get(call.RequestId);
        Assert.NotNull(status);
        return status;
    }

    private void Ask(long producer, URN eventId)
    {
        _ = _feed.RecoverEvent(producer, eventId);
    }

    private int Replies(TaskCompletionSource<EventRecoveryReply> reply)
        => _feed.Replied.Count(one => ReferenceEquals(one, reply));

    private void AllAndOther()
    {
        _feed.Open(AllSession, MessageInterest.AllMessages);
        _feed.Open(Specified(OtherSession, Other));
        _feed.Start();
        _feed.BothUp(AllSession, OtherSession);
    }

    [Fact]
    public void TheFeedClosingFailsItOnceAndNoSessionClosingAfterwardsChangesIt()
    {
        AllAndOther();
        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);
        var call = LastEvent();
        _feed.Machine.Closing();

        _feed.Close(AllSession);
        _feed.Close(OtherSession);
        // no failure by the receivers at shutdown
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Machine.Close();

        Assert.Equal(EventRecoveryStatus.State.Failed, Status(call).StateValue);
        Assert.Equal(EventRecoveryStatuses.FeedClosed, Status(call).Reason);
        var answer = Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(reply));
        Assert.Equal(EventRecoveryStatuses.FeedClosed, answer.Reason);
        Assert.Null(answer.HttpStatus);
        Assert.Equal(1, Replies(reply));
        Assert.Empty(_feed.Events);
    }

    private void AssertNothingTracked()
    {
        // nothing tracked
        Assert.Equal(0, _feed.Machine.PendingCompletions());
        // no status entry
        Assert.Equal(0, _feed.RecoveryStatuses.Size());
    }

    // ---- URN equality

    [Fact]
    public void AnotherFormOfTheUrnIsNoMembership()
    {
        _feed.Open(Specified(OtherSession, new URN("OD:MATCH:1"), new URN("od:tournament:1")));
        _feed.Start();
        int calls = _feed.Calls.Count;

        // the broker's topic words are case sensitive, and a tournament is not a match of the same number
        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(_feed.RecoverEvent(Harness.Pre, Harness.Match)));
        Assert.IsType<EventRecoveryReply.Refused>(
            Harness.Done(_feed.RecoverEvent(Harness.Pre, new URN("od:sport_event:1"))));
        Assert.IsType<EventRecoveryReply.Refused>(
            Harness.Done(_feed.RecoverEvent(Harness.Pre, new URN("od:match:2"))));
        Assert.Equal(calls, _feed.Calls.Count);
        Assert.Equal(3, _feed.Counters.EventRefused());
        AssertNothingTracked();
    }

    [Fact]
    public void ASessionGivenOnlyAnAliasIsNoReceiverAndTheRequestIsRefused()
    {
        _feed.Open(Specified(OtherSession, new URN("xx:competitor:7")));
        _feed.Start();
        int calls = _feed.Calls.Count;

        Assert.IsType<EventRecoveryReply.Refused>(
            Harness.Done(_feed.RecoverEvent(Harness.Pre, new URN("od:tournament:7"))));
        Assert.IsType<EventRecoveryReply.Refused>(
            Harness.Done(_feed.RecoverEvent(Harness.Pre, new URN("xx:competitor:7"))));
        Assert.Equal(calls, _feed.Calls.Count);
        Assert.Equal(2, _feed.Counters.EventRefused());
        AssertNothingTracked();
    }

    [Fact]
    public void ASessionGivenOnlyTheCompetitorTypeIsNoReceiverAndTheRequestIsRefused()
    {
        _feed.Open(Specified(OtherSession, new URN("od:competitor:7")));
        _feed.Start();
        int calls = _feed.Calls.Count;

        Assert.IsType<EventRecoveryReply.Refused>(
            Harness.Done(_feed.RecoverEvent(Harness.Pre, new URN("od:tournament:7"))));
        Assert.IsType<EventRecoveryReply.Refused>(
            Harness.Done(_feed.RecoverEvent(Harness.Pre, new URN("od:competitor:7"))));
        Assert.Equal(calls, _feed.Calls.Count);
        Assert.Equal(2, _feed.Counters.EventRefused());
        AssertNothingTracked();
    }

    [Fact]
    public void TheSameUrnWrittenWithALeadingZeroIsTheSameEvent()
    {
        _feed.Open(Specified(OtherSession, new URN("od:match:01")));
        _feed.Start();
        _feed.BothUp(OtherSession);

        Assert.False(_feed.RecoverEvent(Harness.Pre, Harness.Match).Task.IsCompleted);
        Assert.Equal(1, EventCalls());
    }

    // ---- the interests

    [Fact]
    public void ASessionOfAlivesOnlyIsNeverAReceiver()
    {
        _feed.Open(1, MessageInterest.SystemAliveOnlyMessages);
        _feed.Start();

        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(_feed.RecoverEvent(Harness.Pre, Harness.Match)));
        Assert.Equal(0, EventCalls());
    }

    [Fact]
    public void AHighPairNextToALowOneOnlyTheOnesThatReceiveItAreAwaited()
    {
        _feed.Open(High, MessageInterest.HighPriorityMessages);
        _feed.Open(Low, MessageInterest.LowPriorityMessages);
        _feed.Open(Specified(OtherSession, Other));
        _feed.Start();
        _feed.BothUp(High, Low, OtherSession);

        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        _feed.Machine.SnapshotComplete(OtherSession, Harness.Pre, call.RequestId);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, call.RequestId);
        // the low one is a receiver too
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, call.RequestId);

        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
        Assert.Single(_feed.Events, e => e.Contains(call.RequestId.ToString(CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void TheLastReceiverAmongAHighPairClosingFailsItWhileTheOtherSessionsStayUp()
    {
        _feed.Open(High, MessageInterest.HighPriorityMessages);
        _feed.Open(Low, MessageInterest.LowPriorityMessages);
        _feed.Open(Specified(OtherSession, Other));
        _feed.Start();
        _feed.BothUp(High, Low, OtherSession);
        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);

        _feed.Close(High);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Close(Low);

        Assert.Equal(EventRecoveryStatus.State.Failed, Status(call).StateValue);
        Assert.Equal(EventRecoveryStatuses.ReceiversGone, Status(call).Reason);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        Assert.Empty(_feed.Events);
    }

    // ---- receivers at the request against the deferral

    [Fact]
    public void ADeferredRequestWhoseOnlyReceiverClosesIsRefusedAndItsCallerHearsNull()
    {
        AllAndOther();
        _feed.Machine.ChannelLost(AllSession);
        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);
        Assert.False(reply.Task.IsCompleted);
        Assert.Equal(1, _feed.Machine.PendingCompletions());
        int before = EventCalls();
        long refused = _feed.Counters.EventRefused();

        _feed.Close(AllSession);

        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(reply));
        Assert.Equal(1, Replies(reply));
        // nothing is sent
        Assert.Equal(before, EventCalls());
        Assert.Equal(refused + 1, _feed.Counters.EventRefused());
        AssertNothingTracked();
        // and no later release asks for it
        _feed.Machine.ChannelReopened(OtherSession);
        _feed.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(before, EventCalls());
    }

    [Fact]
    public void ADeferredRequestIsSentToTheReceiversThatRemainWhenTheOneItWaitedForCloses()
    {
        AllAndOther();
        _feed.Open(Specified(MatchSession, Harness.Match));
        _feed.Machine.ChannelLost(AllSession);
        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);
        int before = EventCalls();
        Assert.False(reply.Task.IsCompleted);

        _feed.Close(AllSession);

        Assert.Equal(before + 1, EventCalls());
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);
        _feed.Machine.SnapshotComplete(OtherSession, Harness.Pre, call.RequestId);
        // neither is awaited
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Machine.SnapshotComplete(MatchSession, Harness.Pre, call.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
    }

    [Fact]
    public void ASessionThatOpensWhileARequestIsDeferredIsAwaitedWhenItIsReleased()
    {
        AllAndOther();
        _feed.Machine.ChannelLost(AllSession);
        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);
        int before = EventCalls();
        _feed.Open(Specified(MatchSession, Harness.Match));
        Assert.False(reply.Task.IsCompleted);

        _feed.Machine.ChannelReopened(AllSession);

        Assert.Equal(before + 1, EventCalls());
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);
        // the new receiver is awaited too
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Machine.SnapshotComplete(MatchSession, Harness.Pre, call.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
    }

    [Fact]
    public void ASessionThatOpensAfterTheRequestWentOutIsNotAwaitedAndItsMarkerSaysNothing()
    {
        AllAndOther();
        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Open(Specified(MatchSession, Harness.Match));

        _feed.Machine.SnapshotComplete(MatchSession, Harness.Pre, call.RequestId);

        // not a receiver of this request
        Assert.False(reply.Task.IsCompleted);
        _feed.Accept(call);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
    }

    [Fact]
    public void ASessionOpeningWhileTheOnlyReceiverIsBeingResetHoldsTheRequestUntilBoth()
    {
        _feed.Open(AllSession, MessageInterest.AllMessages);
        _feed.Start();
        _feed.BothUp(AllSession);
        _feed.Machine.ChannelLost(AllSession);
        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);
        _feed.Open(Specified(OtherSession, Other));
        _feed.Machine.ChannelLost(OtherSession);
        int before = EventCalls();

        _feed.Machine.ChannelReopened(AllSession);

        Assert.False(reply.Task.IsCompleted);
        // the other session cannot receive it, so it is sent
        Assert.Equal(before + 1, EventCalls());
    }

    [Fact]
    public void TheLostChannelsOfTwoReceiversHoldTheRequestUntilBothReopen()
    {
        _feed.Open(AllSession, MessageInterest.AllMessages);
        _feed.Open(OtherSession, MessageInterest.AllMessages);
        _feed.Start();
        _feed.BothUp(AllSession, OtherSession);
        _feed.Machine.ChannelLost(AllSession);
        _feed.Machine.ChannelLost(OtherSession);
        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);
        int before = EventCalls();
        Assert.False(reply.Task.IsCompleted);

        _feed.Machine.ChannelReopened(AllSession);

        Assert.False(reply.Task.IsCompleted);
        Assert.Equal(before, EventCalls());

        _feed.Machine.ChannelReopened(OtherSession);

        Assert.Equal(before + 1, EventCalls());
        Assert.False(reply.Task.IsCompleted);
    }

    // ---- a member closing against the API's answer

    [Fact]
    public void AMemberClosingBeforeTheApiAnswersWhileAnotherRemainsKeepsTheRequestAndAnErrorEndsItAsRefused()
    {
        AllAndOther();
        _feed.Open(Specified(MatchSession, Harness.Match));
        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();

        _feed.Close(AllSession);
        Assert.False(reply.Task.IsCompleted);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Refuse(call);

        Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(reply));
        Assert.Equal(1, Replies(reply));
        Assert.Equal(EventRecoveryStatus.State.Failed, Status(call).StateValue);
        Assert.StartsWith("the API did not accept it", Status(call).Reason);
        _feed.Machine.SnapshotComplete(MatchSession, Harness.Pre, call.RequestId);
        // a marker after it ended changes nothing
        Assert.Equal(EventRecoveryStatus.State.Failed, Status(call).StateValue);
        Assert.Empty(_feed.Events);
    }

    [Fact]
    public void TheApiAnsweringWithAnErrorAfterTheLastReceiverLeftChangesNothingAndCompletesNothingTwice()
    {
        AllAndOther();
        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Close(AllSession);
        Assert.Equal(EventRecoveryStatuses.ReceiversGone, Status(call).Reason);
        long abandoned = _feed.Counters.EventAbandoned();

        _feed.Refuse(call);
        _feed.Accept(call);

        Assert.Equal(EventRecoveryStatus.State.Failed, Status(call).StateValue);
        Assert.Equal(EventRecoveryStatuses.ReceiversGone, Status(call).Reason);
        Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(reply));
        Assert.Equal(1, Replies(reply));
        Assert.Equal(abandoned, _feed.Counters.EventAbandoned());
        Assert.Equal(0, _feed.Machine.PendingCompletions());
    }

    [Fact]
    public void TheLastReceiverClosingAfterTheSessionsThatCannotReceiveItClosedStillFailsIt()
    {
        AllAndOther();
        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        _feed.Close(OtherSession);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);

        _feed.Close(AllSession);

        Assert.Equal(EventRecoveryStatuses.ReceiversGone, Status(call).Reason);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
    }

    [Fact]
    public void AReceiverThatClosesAfterItsMarkerKeepsTheCompletionWhileAnotherStillCouldReceive()
    {
        _feed.Open(AllSession, MessageInterest.AllMessages);
        _feed.Open(Specified(MatchSession, Harness.Match));
        _feed.Start();
        _feed.BothUp(AllSession, MatchSession);
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);

        _feed.Close(AllSession);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Close(MatchSession);

        // the one marker taken is the one that decides: the event completed, not failed
        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
        Assert.Single(_feed.Events);
    }

    [Fact]
    public void AMemberThatDiscardedItsPartAndTheLastReceiverClosingEndsFailedNotCompleted()
    {
        AllAndOther();
        _feed.Open(Specified(MatchSession, Harness.Match));
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        _feed.Machine.RecoveryDiscarded(AllSession, Harness.Pre, call.RequestId, true);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);

        _feed.Close(MatchSession);

        Assert.Equal(EventRecoveryStatus.State.Failed, Status(call).StateValue);
        Assert.Empty(_feed.Events);
    }

    // ---- markers

    [Fact]
    public void TheNonMembersMarkerFirstThenTheMembersCompletesOnceAndTheSameMarkerTwiceIsNoSecondCompletion()
    {
        AllAndOther();
        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();

        _feed.Machine.SnapshotComplete(OtherSession, Harness.Pre, call.RequestId);
        _feed.Machine.SnapshotComplete(OtherSession, Harness.Pre, call.RequestId);
        Assert.False(reply.Task.IsCompleted);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);
        _feed.Machine.SnapshotComplete(OtherSession, Harness.Pre, call.RequestId);

        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        Assert.Equal(1, Replies(reply));
        Assert.Single(_feed.Events);
    }

    [Fact]
    public void AMarkerOfAMemberAfterTheRequestTimedOutOrFailedCompletesNothing()
    {
        AllAndOther();
        _feed.Open(Specified(MatchSession, Harness.Match));
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call timedOut = LastEvent();
        _feed.Accept(timedOut);
        _feed.Advance(_feed.ConfiguredSettings.SnapshotCompleteTimeout + TimeSpan.FromSeconds(1));
        Assert.Equal(EventRecoveryStatus.State.TimedOut, Status(timedOut).StateValue);

        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, timedOut.RequestId);
        _feed.Machine.SnapshotComplete(MatchSession, Harness.Pre, timedOut.RequestId);

        Assert.Equal(EventRecoveryStatus.State.TimedOut, Status(timedOut).StateValue);
        Assert.Empty(_feed.Events);

        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call failed = LastEvent();
        _feed.Accept(failed);
        _feed.Machine.ChannelLost(MatchSession);
        Assert.Equal(EventRecoveryStatus.State.Failed, Status(failed).StateValue);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, failed.RequestId);
        _feed.Machine.SnapshotComplete(MatchSession, Harness.Pre, failed.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Failed, Status(failed).StateValue);
        Assert.Empty(_feed.Events);
    }

    [Fact]
    public void AMarkerOfANonMemberForAnEndedRequestIsCountedAsUnknownAndChangesNothing()
    {
        AllAndOther();
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);

        _feed.Machine.SnapshotComplete(OtherSession, Harness.Pre, call.RequestId);

        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
        Assert.Single(_feed.Events);
    }

    [Fact]
    public void TheWarnIsFirstThenOneInAThousandNamingThatEventAndEveryRefusalIsCounted()
    {
        _feed.Open(Specified(OtherSession, Other));
        _feed.Start();
        int before = _feed.Log.Lines.Count;
        for (int i = 1; i <= 2001; i++)
        {
            Ask(Harness.Pre, new URN(string.Create(CultureInfo.InvariantCulture, $"od:match:{100 + i}")));
        }

        var lines = _feed.Log.Lines.Skip(before)
            .Where(line => line.StartsWith("WARN ", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(3, lines.Count);
        Assert.Contains("od:match:101", lines[0]);
        Assert.Contains("1 refused so far", lines[0]);
        Assert.Contains("od:match:1100", lines[1]);
        Assert.Contains("1000 refused so far", lines[1]);
        Assert.Contains("od:match:2100", lines[2]);
        Assert.Contains("2000 refused so far", lines[2]);
        Assert.Equal(2001, _feed.Counters.EventRefused());
    }

    [Fact]
    public void TheRefusalsOfNoReceiverAndOfTheLimitDoNotShareAThrottle()
    {
        _feed.Open(Specified(OtherSession, Other));
        _feed.Start();
        _feed.BothUp(OtherSession);
        int before = _feed.Log.Lines.Count;
        Ask(Harness.Pre, Harness.Match);
        Ask(Harness.Pre, Harness.Match);

        var lines = _feed.Log.Lines.Skip(before)
            .Where(line => line.StartsWith("WARN ", StringComparison.Ordinal))
            .ToList();
        Assert.Single(lines);

        int beforeLimit = _feed.Log.Lines.Count;
        _feed.Machine.CompletionCapacity = 0;
        Ask(Harness.Pre, Other);
        Ask(Harness.Pre, Other);

        var limitLines = _feed.Log.Lines.Skip(beforeLimit)
            .Where(line => line.StartsWith("WARN ", StringComparison.Ordinal))
            .ToList();
        Assert.Single(limitLines);
        Assert.Contains("completions are waiting to be told", limitLines[0]);
        Assert.DoesNotContain("no session can receive", limitLines[0]);
    }

    // ---- the deadline

    [Fact]
    public void WhatANonMemberTakesDoesNotPutOffTheDeadlineButWhatAMemberTakesDoes()
    {
        AllAndOther();
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        TimeSpan timeout = _feed.ConfiguredSettings.SnapshotCompleteTimeout;

        _feed.Advance(timeout - TimeSpan.FromSeconds(30));
        // a message generated before the request, taken by the session that cannot receive the event
        _feed.LiveMessage(OtherSession, Harness.Pre, timeout + TimeSpan.FromSeconds(60));
        _feed.SessionAlive(OtherSession, Harness.Pre);
        _feed.Advance(TimeSpan.FromSeconds(31));

        Assert.Equal(EventRecoveryStatus.State.TimedOut, Status(call).StateValue);
    }

    [Fact]
    public void TheControlAMemberTakingTheSameMessageDoesPutItOff()
    {
        AllAndOther();
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        TimeSpan timeout = _feed.ConfiguredSettings.SnapshotCompleteTimeout;

        _feed.Advance(timeout - TimeSpan.FromSeconds(30));
        _feed.LiveMessage(AllSession, Harness.Pre, timeout + TimeSpan.FromSeconds(60));
        _feed.Advance(TimeSpan.FromSeconds(31));

        // the member's traffic is progress
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
    }

    [Fact]
    public void ANonMembersMarkerOfThePreviousRequestAheadOfThisOneDoesNotPutOffItsDeadline()
    {
        AllAndOther();
        _feed.Open(Specified(MatchSession, Harness.Match));
        Ask(Harness.Pre, Other);
        IOutbox.Call ahead = LastEvent();
        _feed.Accept(ahead);
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        TimeSpan timeout = _feed.ConfiguredSettings.SnapshotCompleteTimeout;

        _feed.Advance(timeout - TimeSpan.FromSeconds(30));
        // a snapshot message of the earlier request, which the session of OTHER does take
        _feed.Machine.Processed(OtherSession, Harness.Pre, _feed.Now() - 1_000, _feed.FeedClock.Stamp(), ahead.RequestId);
        _feed.Advance(TimeSpan.FromSeconds(31));

        Assert.Equal(EventRecoveryStatus.State.TimedOut, Status(call).StateValue);
    }

    [Fact]
    public void TheMaximumRecoveryTimeStillEndsARequestWhoseMemberKeepsTheOthersBusy()
    {
        AllAndOther();
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);

        for (int minute = 0; minute <= 361; minute++)
        {
            _feed.Advance(TimeSpan.FromMinutes(1));
            _feed.Machine.SnapshotComplete(OtherSession, Harness.Pre, call.RequestId);
            _feed.LiveMessage(OtherSession, Harness.Pre, TimeSpan.FromHours(7));
            if (Status(call).StateValue != EventRecoveryStatus.State.Pending)
            {
                break;
            }
        }

        Assert.Equal(EventRecoveryStatus.State.TimedOut, Status(call).StateValue);
    }

    // ---- a refusal reaches no tracked state

    [Fact]
    public void ARefusedRequestLeavesNoIdAndTheNextOneIsNumberedAsIfItNeverHappened()
    {
        _feed.Open(Specified(OtherSession, Other));
        _feed.Start();
        _feed.BothUp(OtherSession);
        Ask(Harness.Pre, Other);
        IOutbox.Call first = LastEvent();
        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(_feed.RecoverEvent(Harness.Pre, Harness.Match)));
        Ask(Harness.Pre, Other);
        IOutbox.Call second = LastEvent();

        Assert.True(second.RequestId > first.RequestId);
        Assert.Equal(first.RequestId + 1, second.RequestId);
        Assert.Equal(2, _feed.Machine.PendingCompletions());
    }
}
