using System.Collections.Immutable;
using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;
using SessionRules = Oddin.OddsFeedSdk.Internal.Session.Sessions;

namespace Oddin.OddsFeedSdk.Tests.Internal.Session;

/// <summary>
///     Checks what the plan tells the recovery about the events of a session: that <see cref="SessionInfo.Receives"/>
///     agrees with what the session's queue is bound to for an event spelled as the session was given it, that it
///     matches the others as the recovery API resolves them, and that what the session was told stays fixed.
/// </summary>
public class SessionReceiversTest
{
    private static readonly IReadOnlyDictionary<long, ImmutableHashSet<ProducerScope>> Producers =
        new Dictionary<long, ImmutableHashSet<ProducerScope>>
        {
            [1] = ImmutableHashSet.Create(ProducerScope.Prematch),
            [2] = ImmutableHashSet.Create(ProducerScope.Live),
        };

    private static readonly FakeFeed Feed = new();
    private static readonly bool[] TrueTrueFalse = [true, true, false];
    private static readonly bool[] TrueTrueTrue = [true, true, true];

    private static OddsFeedSession Spec(int id, MessageInterest interest, params URN[] events)
    {
        if (events.Length > 0 && interest.MessageInterestType == MessageInterestType.SpecificEvents)
            interest = MessageInterest.SpecificEventsOnly(events);
        return new OddsFeedSession(id, interest, Feed, NullLogger.Instance);
    }

    private static bool Bound(IReadOnlyList<string> keys, URN eventId)
        => keys.Contains(string.Create(
            CultureInfo.InvariantCulture,
            $"#.{eventId.Prefix}:{eventId.Type}.{eventId.Id}.#"));

    [Fact]
    public void ReceivesAgreesWithTheBindingForEveryFormOfTheEventThatIsSpelledAsTheSessionWasGiven()
    {
        var given = new[] { new URN("od:match:1"), new URN("od:tournament:7") };
        var plan = SessionRules.Plan(new[] { Spec(1, MessageInterest.SpecificEventsOnly(given)) }, Producers, null);
        var session = plan.Sessions[0];

        foreach (string form in new[]
                 {
                     "od:match:1",
                     "od:match:01",
                     "od:MATCH:1",
                     "od:tournament:1",
                     "od:match:7",
                     "od:tournament:7",
                     "od:sport_event:1",
                     "od:match:2",
                 })
        {
            var eventId = new URN(form);
            Assert.Equal(Bound(session.RoutingKeys, eventId), session.Info.Receives(eventId));
        }
    }

    /// <summary>
    ///     The recovery API resolves a requested event to its canonical replay key (prefix <c>od</c>, a competitor read
    ///     as a tournament), while the session's queue is bound to the event as it was given. A session given the
    ///     canonical event receives the recovery whatever the request's spelling, and its queue is bound to the key the
    ///     replay is published under.
    /// </summary>
    [Fact]
    public void ReceivesMatchesAsTheApiResolvesTheEventWhereTheBindingIsOnlyAsTheSessionWasGiven()
    {
        var given = new[] { new URN("od:tournament:7") };
        var plan = SessionRules.Plan(new[] { Spec(1, MessageInterest.SpecificEventsOnly(given)) }, Producers, null);
        var session = plan.Sessions[0];

        foreach (string form in new[] { "OD:tournament:7", "xx:tournament:7", "od:competitor:7", "OD:competitor:07" })
        {
            var eventId = new URN(form);
            Assert.True(session.Info.Receives(eventId), form);
            Assert.False(Bound(session.RoutingKeys, eventId), form + " is bound");
        }

        Assert.True(Bound(session.RoutingKeys, new URN("od:tournament:7")), "the canonical replay key is bound");
    }

    [Fact]
    public void ReceivesAgreesWithTheBindingWithANodeId()
    {
        var plan = SessionRules.Plan(
            new[] { Spec(1, MessageInterest.SpecificEventsOnly(new[] { new URN("od:match:1") })) },
            Producers,
            4);
        var session = plan.Sessions[0];

        Assert.Contains("#.od:match.1.4.#", session.RoutingKeys);
        Assert.Contains("#.od:match.1.-.#", session.RoutingKeys);
        Assert.True(session.Info.Receives(new URN("od:match:1")));
        Assert.False(session.Info.Receives(new URN("od:match:4")));
    }

    [Fact]
    public void TheEventsAFeedHandedOverAreCopiedSoALaterChangeOfTheirSetChangesNothing()
    {
        var given = new List<URN> { new("od:match:1") };
        var plan = SessionRules.Plan(new[] { Spec(1, MessageInterest.SpecificEventsOnly(given)) }, Producers, null);
        var info = plan.Sessions[0].Info;

        given.Add(new URN("od:match:2"));
        given.Remove(new URN("od:match:1"));

        Assert.True(info.Receives(new URN("od:match:1")));
        Assert.False(info.Receives(new URN("od:match:2")));
    }

    [Fact]
    public void TheEventsOfAnInfoCannotBeChangedThroughIt()
    {
        var info = new SessionInfo(
            1,
            MessageInterest.SpecificEventsOnly(new[] { new URN("od:match:1") }),
            true,
            new[] { new URN("od:match:1") });

        Assert.Throws<NotSupportedException>(
            () => ((ICollection<URN>)info.Events()).Add(new URN("od:match:2")));
    }

    [Fact]
    public void AnInfoWithANullEventSetOrANullEventIsRefusedAtOnce()
    {
        Assert.Throws<ArgumentNullException>(
            () => new SessionInfo(
                1,
                MessageInterest.SpecificEventsOnly(new[] { new URN("od:match:1") }),
                true,
                null!));
        var withNull = new List<URN> { new("od:match:1"), null! };
        Assert.Throws<ArgumentNullException>(
            () => new SessionInfo(
                1,
                MessageInterest.SpecificEventsOnly(new[] { new URN("od:match:1") }),
                true,
                withNull));
    }

    [Fact]
    public void ASessionOfEventsNextToAPriorityPairTakesNoPartOfTheirReceivers()
    {
        var plan = SessionRules.Plan(
            new[]
            {
                Spec(1, MessageInterest.HighPriorityMessages),
                Spec(2, MessageInterest.LowPriorityMessages),
                Spec(3, MessageInterest.SpecificEventsOnly(new[] { new URN("od:match:9") })),
            },
            Producers,
            null);
        var eventId = new URN("od:match:1");

        Assert.Equal(TrueTrueFalse, plan.Sessions.Select(session => session.Info.Receives(eventId)));
        Assert.Equal(TrueTrueTrue, plan.Sessions.Select(session => session.TakesSnapshotComplete));
    }
}
