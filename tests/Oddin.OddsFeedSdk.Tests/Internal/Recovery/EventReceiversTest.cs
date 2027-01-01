using System.Globalization;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// An event recovery waits only for the sessions that can receive the event: a session of specified matches only
/// receives the events it was given, and a snapshot complete of the others says nothing of the event. Where no
/// session can receive it, the request is refused before the API is asked.
/// </summary>
public class EventReceiversTest
{
    private static readonly URN Other = new("od:match:2");
    private const int AllSession = 1;

    /// <summary>A session of specified matches, given only <see cref="Other"/>.</summary>
    private const int OtherSession = 2;

    /// <summary>A session of specified matches, given <see cref="Harness.Match"/>.</summary>
    private const int MatchSession = 3;

    private readonly Harness _feed = new();

    private static SessionInfo Specified(int id, params URN[] events)
        => new(id, MessageInterest.SpecificEventsOnly(events), true, events);

    private IOutbox.Call.Event LastEvent()
        => _feed.Calls.OfType<IOutbox.Call.Event>().Last();

    /// <summary>Asks for the event's recovery, and leaves the reply to the status and the calls.</summary>
    private void Ask(long producer, URN eventId)
    {
        _ = _feed.RecoverEvent(producer, eventId);
    }

    private void Ask(long producer) => Ask(producer, Harness.Match);

    private int EventCalls() => _feed.Calls.OfType<IOutbox.Call.Event>().Count();

    private EventRecoveryStatus Status(IOutbox.Call call)
    {
        EventRecoveryStatus? status = _feed.RecoveryStatuses.Get(call.RequestId);
        Assert.NotNull(status);
        return status;
    }

    /// <summary>A request that ended holds nothing: no room in flight, and a late marker of a session left changes nothing.</summary>
    private void AssertReleased(IOutbox.Call call)
    {
        Assert.Equal(0, _feed.Machine.PendingCompletions());
        EventRecoveryStatus status = Status(call);
        Assert.NotEqual(EventRecoveryStatus.State.Pending, status.StateValue);
        EventRecoveryStatus.State state = status.StateValue;
        _feed.Machine.SnapshotComplete(OtherSession, Harness.Pre, call.RequestId);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);
        Assert.Equal(state, Status(call).StateValue);
        Assert.Empty(_feed.Events);
    }

    /// <summary>An ALL session and a specified matches session given another event, up and with nothing in flight.</summary>
    private void AllAndOther()
    {
        _feed.Open(AllSession, MessageInterest.AllMessages);
        _feed.Open(Specified(OtherSession, Other));
        _feed.Start();
        _feed.BothUp(AllSession, OtherSession);
    }

    // ---- the request: no session can receive the event

    [Fact]
    public void NoSessionThatCanReceiveTheEventRefusesItBeforeTheApiIsAsked()
    {
        _feed.Open(Specified(OtherSession, Other));
        _feed.Start();
        _feed.BothUp(OtherSession);
        int calls = _feed.Calls.Count;
        long requested = _feed.Counters.EventRequested();

        var reply = _feed.RecoverEvent(Harness.Pre);

        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(reply));
        // no request to the API
        Assert.Equal(calls, _feed.Calls.Count);
        Assert.Equal(1, _feed.Counters.EventRefused());
        Assert.Equal(requested, _feed.Counters.EventRequested());
        // no status entry
        Assert.Equal(0, _feed.RecoveryStatuses.Size());
        // nothing tracked
        Assert.Equal(0, _feed.Machine.PendingCompletions());
    }

    [Fact]
    public void ASessionOfSpecifiedMatchesWithNoEventsIsNoReceiver()
    {
        _feed.Open(new SessionInfo(
            OtherSession,
            MessageInterest.SpecificEventsOnly(new[] { Other }),
            false,
            Array.Empty<URN>()));
        _feed.Start();

        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(_feed.RecoverEvent(Harness.Pre)));
        Assert.Equal(0, EventCalls());
    }

    [Fact]
    public void NoSessionThatReceivesTheProducerRefusesItToo()
    {
        _feed.Open(1, MessageInterest.LiveMessagesOnly);
        _feed.Start();

        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(_feed.RecoverEvent(Harness.Pre)));
        Assert.Equal(1, _feed.Counters.EventRefused());
        Assert.Equal(0, EventCalls());
    }

    [Fact]
    public void ARefusalIsWarnedOfAtTheFirstAndThenOneInAThousand()
    {
        _feed.Open(Specified(OtherSession, Other));
        _feed.Start();
        int before = _feed.Log.Lines.Count;
        Ask(Harness.Pre);
        Ask(Harness.Pre);
        Ask(Harness.Pre);

        var lines = _feed.Log.Lines.Skip(before)
            .Where(line => line.StartsWith("WARN ", StringComparison.Ordinal))
            .ToList();
        Assert.Single(lines);
        Assert.StartsWith("WARN ", lines[0]);
        Assert.Contains(Harness.Match.ToString(), lines[0]);
        Assert.Contains("no session can receive", lines[0]);
        Assert.Equal(3, _feed.Counters.EventRefused());
    }

    [Fact]
    public void ARefusalTakesNoRoomOfTheOnesInFlightAndOneThatCanBeReceivedIsStillAsked()
    {
        var events = new List<URN>();
        for (int i = 1; i <= 129; i++)
        {
            events.Add(new URN(string.Create(CultureInfo.InvariantCulture, $"od:match:{1000 + i}")));
        }

        _feed.Open(new SessionInfo(MatchSession, MessageInterest.SpecificEventsOnly(events), true, events));
        _feed.Start();
        _feed.BothUp(MatchSession);
        for (int i = 1; i <= 127; i++)
        {
            Assert.False(
                _feed.RecoverEvent(Harness.Pre, new URN(string.Create(CultureInfo.InvariantCulture, $"od:match:{1000 + i}")))
                    .Task.IsCompleted,
                "request " + i);
        }

        // refusals of events nobody receives hold no room, so the 128th that can be received is still taken
        for (int i = 0; i < 200; i++)
        {
            Assert.IsType<EventRecoveryReply.Refused>(
                Harness.Done(_feed.RecoverEvent(
                    Harness.Pre,
                    new URN(string.Create(CultureInfo.InvariantCulture, $"od:match:{5000 + i}")))));
        }

        Assert.Equal(127, _feed.Machine.PendingCompletions());
        Assert.False(_feed.RecoverEvent(Harness.Pre, new URN("od:match:1128")).Task.IsCompleted);
        Assert.Equal(128, _feed.Machine.PendingCompletions());
        Assert.Equal(200, _feed.Counters.EventRefused());
    }

    [Fact]
    public void TheRefusalForNoReceiverComesBeforeTheLimitOfTheOnesInFlight()
    {
        var events = new List<URN>();
        for (int i = 1; i <= 128; i++)
        {
            events.Add(new URN(string.Create(CultureInfo.InvariantCulture, $"od:match:{1000 + i}")));
        }

        _feed.Open(new SessionInfo(MatchSession, MessageInterest.SpecificEventsOnly(events), true, events));
        _feed.Start();
        _feed.BothUp(MatchSession);
        for (int i = 1; i <= 128; i++)
        {
            Assert.False(
                _feed.RecoverEvent(Harness.Pre, new URN(string.Create(CultureInfo.InvariantCulture, $"od:match:{1000 + i}")))
                    .Task.IsCompleted,
                "request " + i);
        }

        int before = _feed.Log.Lines.Count;
        Assert.IsType<EventRecoveryReply.Refused>(
            Harness.Done(_feed.RecoverEvent(Harness.Pre, new URN("od:match:5000"))));

        // at the limit the operator still hears which event nobody receives, not only that 128 are in flight
        var lines = _feed.Log.Lines.Skip(before)
            .Where(line => line.StartsWith("WARN ", StringComparison.Ordinal))
            .ToList();
        Assert.Single(lines);
        Assert.Contains("od:match:5000", lines[0]);
        Assert.Contains("no session can receive", lines[0]);
        Assert.Equal(1, _feed.Counters.EventRefused());
    }

    [Fact]
    public void ASessionGivenTheEventReceivesIt()
    {
        _feed.Open(Specified(MatchSession, Harness.Match));
        _feed.Start();
        _feed.BothUp(MatchSession);

        Assert.False(_feed.RecoverEvent(Harness.Pre, Harness.Match).Task.IsCompleted);
        Assert.Equal(1, EventCalls());
    }

    [Fact]
    public void TheEventsCountForSpecifiedMatchesOnlyAndAnotherInterestReceivesTheProducerWhole()
    {
        // a session whose interest was set over the events it was given: they are kept, and ignored
        _feed.Open(new SessionInfo(1, MessageInterest.LiveMessagesOnly, true, new[] { Other }));
        _feed.Start();
        _feed.Alive(Harness.Live);
        _feed.Complete(_feed.LastSnapshot(Harness.Live), 1);

        var reply = _feed.RecoverEvent(Harness.Live, Harness.Match);
        Assert.False(reply.Task.IsCompleted);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        _feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);

        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
    }

    [Fact]
    public void TheMembershipIsDecidedBySessionInfo()
    {
        Assert.True(Specified(1, Other).Receives(Other));
        Assert.False(Specified(1, Other).Receives(Harness.Match));
        Assert.False(
            new SessionInfo(1, MessageInterest.SpecificEventsOnly(new[] { Other }), false).Receives(Harness.Match));
        foreach (MessageInterest interest in new[]
                 {
                     MessageInterest.AllMessages,
                     MessageInterest.LiveMessagesOnly,
                     MessageInterest.PrematchMessagesOnly,
                     MessageInterest.HighPriorityMessages,
                     MessageInterest.LowPriorityMessages
                 })
        {
            Assert.True(
                new SessionInfo(1, interest, true, new[] { Other }).Receives(Harness.Match),
                interest.ToString());
        }
    }

    [Fact]
    public void TheEventIsMatchedByItsCanonicalReplayKeyAndTheSessionsEventsLiterally()
    {
        var tournament = new SessionInfo(
            1,
            MessageInterest.SpecificEventsOnly(new[] { new URN("od:tournament:7") }),
            true,
            new[] { new URN("od:tournament:7") });
        // the request is resolved to the canonical replay key: prefix od, competitor read as tournament
        foreach (string form in new[] { "od:tournament:7", "OD:tournament:7", "xx:tournament:07", "od:competitor:7" })
        {
            Assert.True(tournament.Receives(new URN(form)), form);
        }

        // the type is compared as written, a number is another event, a match is no tournament
        foreach (string form in new[] { "od:match:7", "od:tournament:8", "od:TOURNAMENT:7", "od:sport_event:7" })
        {
            Assert.False(tournament.Receives(new URN(form)), form);
        }

        // a session given the competitor binds a key the replay is not published under
        var competitor = new SessionInfo(
            1,
            MessageInterest.SpecificEventsOnly(new[] { new URN("OD:competitor:7") }),
            true,
            new[] { new URN("OD:competitor:7") });
        Assert.False(competitor.Receives(new URN("od:tournament:7")));
        Assert.False(competitor.Receives(new URN("od:competitor:7")));
        Assert.False(competitor.Receives(new URN("od:match:7")));
    }

    [Fact]
    public void ASessionGivenTheCompetitorTypeOnlyDoesNotReceiveTheEventUnderAnyRequestSpelling()
    {
        var competitor = new SessionInfo(
            1,
            MessageInterest.SpecificEventsOnly(new[] { new URN("od:competitor:7") }),
            true,
            new[] { new URN("od:competitor:7") });
        Assert.False(competitor.Receives(new URN("od:tournament:7")));
        Assert.False(competitor.Receives(new URN("od:competitor:7")));
    }

    [Fact]
    public void ASessionGivenAnAliasOnlyDoesNotReceiveTheEventUnderAnyRequestSpelling()
    {
        var alias = new SessionInfo(
            1,
            MessageInterest.SpecificEventsOnly(new[] { new URN("xx:competitor:7") }),
            true,
            new[] { new URN("xx:competitor:7") });
        Assert.False(alias.Receives(new URN("od:tournament:7")));
        Assert.False(alias.Receives(new URN("xx:competitor:7")));
        Assert.False(alias.Receives(new URN("od:competitor:7")));
    }

    [Fact]
    public void ASessionGivenAnotherPrefixDoesNotReceiveTheCanonicalEvent()
    {
        var otherPrefix = new SessionInfo(
            1,
            MessageInterest.SpecificEventsOnly(new[] { new URN("xx:tournament:7") }),
            true,
            new[] { new URN("xx:tournament:7") });
        Assert.False(otherPrefix.Receives(new URN("od:tournament:7")));
        Assert.False(otherPrefix.Receives(new URN("xx:tournament:7")));
    }

    [Fact]
    public void ASessionGivenTheCanonicalEventReceivesEveryRequestSpellingOfIt()
    {
        var tournament = new SessionInfo(
            1,
            MessageInterest.SpecificEventsOnly(new[] { new URN("od:tournament:7") }),
            true,
            new[] { new URN("od:tournament:7") });
        foreach (string form in new[] { "xx:competitor:7", "od:competitor:7", "xx:tournament:7", "od:tournament:7" })
        {
            Assert.True(tournament.Receives(new URN(form)), form);
        }
    }

    [Fact]
    public void AMatchReceivesItself()
    {
        var match = new SessionInfo(
            1,
            MessageInterest.SpecificEventsOnly(new[] { new URN("od:match:5") }),
            true,
            new[] { new URN("od:match:5") });
        Assert.True(match.Receives(new URN("od:match:5")));
    }

    [Theory]
    [InlineData("OD:tournament:7")]
    [InlineData("od:competitor:7")]
    [InlineData("xx:competitor:07")]
    public void ACallForAnotherSpellingOfAGivenEventIsAskedForAndAwaitsTheSessionOfIt(string spelling)
    {
        var tournament = new URN("od:tournament:7");
        _feed.Open(AllSession, MessageInterest.AllMessages);
        _feed.Open(Specified(MatchSession, tournament));
        _feed.Start();
        _feed.BothUp(AllSession, MatchSession);

        Assert.False(_feed.RecoverEvent(Harness.Pre, new URN(spelling)).Task.IsCompleted);

        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);
        // the session that was given the event is counted
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Machine.SnapshotComplete(MatchSession, Harness.Pre, call.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
    }

    [Fact]
    public void ASessionGivenOnlyThatEventIsNotRefusedForAnotherSpellingOfIt()
    {
        _feed.Open(Specified(MatchSession, new URN("od:tournament:7")));
        _feed.Start();
        _feed.BothUp(MatchSession);

        Assert.False(_feed.RecoverEvent(Harness.Pre, new URN("od:competitor:7")).Task.IsCompleted);
        Assert.Equal(1, EventCalls());
        Assert.Equal(0, _feed.Counters.EventRefused());
    }

    // ---- the sessions it waits for

    [Fact]
    public void TheMarkersOfTheSessionsThatReceiveItCompleteItWithoutTheOnesOfTheOthers()
    {
        AllAndOther();
        _feed.Open(Specified(MatchSession, Harness.Match));

        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);
        // one of two that receive it
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Machine.SnapshotComplete(MatchSession, Harness.Pre, call.RequestId);

        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
        Assert.Single(_feed.Events, e => e.Contains(call.RequestId.ToString(CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void TheMarkerOfASessionThatCannotReceiveItNeitherCompletesItNorAcceptsIt()
    {
        AllAndOther();

        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Machine.SnapshotComplete(OtherSession, Harness.Pre, call.RequestId);

        // the API has not answered, and the marker says nothing
        Assert.False(reply.Task.IsCompleted);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Accept(call);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Machine.SnapshotComplete(OtherSession, Harness.Pre, call.RequestId);
        // after the API accepted it
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
    }

    [Fact]
    public void TheMarkerOfASessionThatCannotReceiveItDoesNotPutOffItsDeadline()
    {
        AllAndOther();
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);

        _feed.Advance(_feed.ConfiguredSettings.SnapshotCompleteTimeout - TimeSpan.FromSeconds(30));
        _feed.Machine.SnapshotComplete(OtherSession, Harness.Pre, call.RequestId);
        _feed.Advance(TimeSpan.FromSeconds(31));

        Assert.Equal(EventRecoveryStatus.State.TimedOut, Status(call).StateValue);
    }

    [Fact]
    public void AMissingMarkerOfASessionThatCannotReceiveItDelaysNothing()
    {
        AllAndOther();
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);

        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);

        // the other session's marker is not waited for
        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
    }

    [Fact]
    public void AMissingMarkerOfASessionThatReceivesItStillTimesItOut()
    {
        AllAndOther();
        _feed.Open(Specified(MatchSession, Harness.Match));
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);

        _feed.Advance(_feed.ConfiguredSettings.SnapshotCompleteTimeout + TimeSpan.FromSeconds(1));

        Assert.Equal(EventRecoveryStatus.State.TimedOut, Status(call).StateValue);
    }

    [Fact]
    public void ALostQueueOfASessionThatCannotReceiveItFailsNothingAndOneOfASessionThatDoesStillFailsIt()
    {
        AllAndOther();
        _feed.Open(Specified(MatchSession, Harness.Match));
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);

        _feed.Machine.ChannelLost(OtherSession);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Machine.ChannelReopened(OtherSession);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);

        _feed.Machine.ChannelLost(MatchSession);
        Assert.Equal(EventRecoveryStatus.State.Failed, Status(call).StateValue);
        Assert.Equal("its snapshot went with a lost queue", Status(call).Reason);
    }

    [Fact]
    public void ASessionThatCannotReceiveItClosingChangesNothing()
    {
        AllAndOther();
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);

        _feed.Close(OtherSession);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);

        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
    }

    /// <summary>The plan's low-priority session takes snapshot completes: its marker is waited for, beside a high-priority one.</summary>
    [Fact]
    public void ALowPrioritySessionNextToAHighOneIsAwaitedAsThePlanBuildsIt()
    {
        _feed.Open(1, MessageInterest.HighPriorityMessages);
        _feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, true));
        _feed.Start();
        _feed.BothUp(1, 2);

        Ask(Harness.Pre);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        _feed.Machine.SnapshotComplete(1, Harness.Pre, call.RequestId);
        // the low-priority session has not seen its marker
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Machine.SnapshotComplete(2, Harness.Pre, call.RequestId);

        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
    }

    /// <summary>What the machine does with a receiver the plan marked as taking no completes; the plan makes none for events.</summary>
    [Fact]
    public void AReceiverThatTheInfoSaysTakesNoCompletesIsNotAwaited()
    {
        _feed.Open(1, MessageInterest.HighPriorityMessages);
        _feed.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        _feed.Start();
        _feed.BothUp(1);

        Ask(Harness.Pre);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        _feed.Machine.SnapshotComplete(1, Harness.Pre, call.RequestId);

        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
    }

    /// <summary>The machine's own rule for a receiver the info says takes no completes; the plan builds none for events.</summary>
    [Fact]
    public void OneThatReceivesItButNoneAwaitsEndsAsItDidOnceTheApiAcceptedIt()
    {
        _feed.Open(new SessionInfo(1, MessageInterest.LowPriorityMessages, false));
        _feed.Open(Specified(OtherSession, Other));
        _feed.Start();

        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);

        Assert.Equal(EventRecoveryStatus.State.Failed, Status(call).StateValue);
        Assert.Equal(EventRecoveryStatuses.NotAwaited, Status(call).Reason);
    }

    // ---- a session that closes while it is in flight

    [Fact]
    public void TheLastSessionThatCouldReceiveItClosingAfterTheApiAcceptedItFailsIt()
    {
        AllAndOther();
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);

        _feed.Close(AllSession);

        Assert.Equal(EventRecoveryStatus.State.Failed, Status(call).StateValue);
        Assert.Equal(EventRecoveryStatuses.ReceiversGone, Status(call).Reason);
        // counted as abandoned
        Assert.Equal(1, _feed.Counters.EventAbandoned());
        // no completion
        Assert.Empty(_feed.Events);
        AssertReleased(call);
    }

    [Fact]
    public void TheLastSessionThatCouldReceiveItClosingBeforeTheApiAnswersFailsItAndTheCallerHearsNull()
    {
        AllAndOther();
        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();

        _feed.Close(AllSession);

        Assert.Equal(EventRecoveryStatus.State.Failed, Status(call).StateValue);
        Assert.Equal(EventRecoveryStatuses.ReceiversGone, Status(call).Reason);
        Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(reply));
        // counted as abandoned
        Assert.Equal(1, _feed.Counters.EventAbandoned());
        _feed.Accept(call);
        // a late answer changes nothing
        Assert.Equal(EventRecoveryStatus.State.Failed, Status(call).StateValue);
        Assert.Empty(_feed.Events);
        AssertReleased(call);
    }

    [Fact]
    public void AReceiverThatTakesNoMarkersBeingTheLastToCloseAlsoFailsIt()
    {
        _feed.Open(new SessionInfo(1, MessageInterest.LowPriorityMessages, false));
        _feed.Open(Specified(OtherSession, Other));
        _feed.Start();
        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();

        _feed.Close(1);

        Assert.Equal(EventRecoveryStatuses.ReceiversGone, Status(call).Reason);
        Assert.IsType<EventRecoveryReply.Failed>(Harness.Done(reply));
        AssertReleased(call);
    }

    [Fact]
    public void OneThatReceiversRemainForStaysInFlightWhenAnotherCloses()
    {
        AllAndOther();
        _feed.Open(Specified(MatchSession, Harness.Match));
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);

        _feed.Close(AllSession);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        _feed.Machine.SnapshotComplete(MatchSession, Harness.Pre, call.RequestId);

        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
    }

    [Fact]
    public void OneAMemberTookBeforeItClosedStillCompletesWhenTheRestHaveLeft()
    {
        _feed.Open(AllSession, MessageInterest.AllMessages);
        _feed.Open(MatchSession, MessageInterest.AllMessages);
        _feed.Start();
        _feed.BothUp(AllSession, MatchSession);
        Ask(Harness.Pre, Harness.Match);
        IOutbox.Call call = LastEvent();
        _feed.Accept(call);
        _feed.Machine.SnapshotComplete(AllSession, Harness.Pre, call.RequestId);

        _feed.Close(AllSession);
        _feed.Close(MatchSession);

        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
    }

    // ---- a session whose channel is lost

    [Fact]
    public void ASessionThatReceivesItHavingLostItsChannelHoldsTheRequestBackUntilItIsBack()
    {
        AllAndOther();
        _feed.Machine.ChannelLost(AllSession);
        int before = EventCalls();

        var reply = _feed.RecoverEvent(Harness.Pre, Harness.Match);

        Assert.False(reply.Task.IsCompleted);
        // held back
        Assert.Equal(before, EventCalls());
        _feed.Machine.ChannelReopened(AllSession);
        Assert.Equal(before + 1, EventCalls());
    }

    [Fact]
    public void ASessionThatCannotReceiveItHavingLostItsChannelHoldsNothingBack()
    {
        AllAndOther();
        _feed.Machine.ChannelLost(OtherSession);
        int before = EventCalls();

        Assert.False(_feed.RecoverEvent(Harness.Pre, Harness.Match).Task.IsCompleted);

        // asked at once
        Assert.Equal(before + 1, EventCalls());
    }

    [Fact]
    public void ASessionThatCannotReceiveItKeepsNothingBackOnceTheOnesThatDoAreBack()
    {
        AllAndOther();
        _feed.Machine.ChannelLost(AllSession);
        _feed.Machine.ChannelLost(OtherSession);
        int before = EventCalls();
        Ask(Harness.Pre, Harness.Match);

        _feed.Machine.ChannelReopened(AllSession);

        // the other session's channel is still lost
        Assert.Equal(before + 1, EventCalls());
    }

    // ---- the producer's own recovery

    [Fact]
    public void ARecoveryOfTheProducerStillWaitsForEverySessionThatTakesItsCompletes()
    {
        _feed.Open(AllSession, MessageInterest.AllMessages);
        _feed.Open(Specified(OtherSession, Other));
        _feed.Start();
        _feed.Alive(Harness.Pre);
        IOutbox.Call.Snapshot snapshot = _feed.LastSnapshot(Harness.Pre);
        _feed.Complete(snapshot, AllSession);

        Assert.True(_feed.Producers.IsProducerDown(Harness.Pre));
        _feed.Machine.SnapshotComplete(OtherSession, Harness.Pre, snapshot.RequestId);
        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
    }
}
