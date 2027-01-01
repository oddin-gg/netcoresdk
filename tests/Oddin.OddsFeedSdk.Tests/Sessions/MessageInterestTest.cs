using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Sessions;

public class MessageInterestTest
{
    private static readonly ProducerScope[] Prematch = { ProducerScope.Prematch };
    private static readonly ProducerScope[] Live = { ProducerScope.Live };

    [Fact]
    public void TheScopedInterestsTakeOnlyTheirProducersAndTheRestTakeAll()
    {
        Assert.True(MessageInterest.PrematchMessagesOnly.IsProducerInScope(Prematch));
        Assert.False(MessageInterest.PrematchMessagesOnly.IsProducerInScope(Live));
        Assert.True(MessageInterest.LiveMessagesOnly.IsProducerInScope(Live));
        Assert.False(MessageInterest.LiveMessagesOnly.IsProducerInScope(Prematch));

        var all = new[]
        {
            MessageInterest.AllMessages,
            MessageInterest.HighPriorityMessages,
            MessageInterest.LowPriorityMessages,
            MessageInterest.SpecificEventsOnly(new[] { new URN("od:match:1") }),
            MessageInterest.SystemAliveOnlyMessages
        };
        foreach (var interest in all)
        {
            Assert.True(interest.IsProducerInScope(Prematch));
            Assert.True(interest.IsProducerInScope(Live));
            Assert.True(interest.IsProducerInScope(Array.Empty<ProducerScope>()));
        }

        Assert.False(MessageInterest.LiveMessagesOnly.IsProducerInScope(Prematch));
        Assert.False(MessageInterest.PrematchMessagesOnly.IsProducerInScope(Array.Empty<ProducerScope>()));
        Assert.False(MessageInterest.LiveMessagesOnly.IsProducerInScope(Array.Empty<ProducerScope>()));
    }

    [Fact]
    public void EachInterestKeepsItsRoutingKeys()
    {
        Assert.Equal("*.*.*.*.*.*.*", Assert.Single(MessageInterest.AllMessages.RoutingKeys));
        Assert.Equal("*.*.live.*.*.*.*", Assert.Single(MessageInterest.LiveMessagesOnly.RoutingKeys));
        Assert.Equal("*.pre.*.*.*.*.*", Assert.Single(MessageInterest.PrematchMessagesOnly.RoutingKeys));
        Assert.Equal("hi.*.*.*.*.*.*", Assert.Single(MessageInterest.HighPriorityMessages.RoutingKeys));
        Assert.Equal("lo.*.*.*.*.*.*", Assert.Single(MessageInterest.LowPriorityMessages.RoutingKeys));
        Assert.Equal("-.-.-.alive.#", Assert.Single(MessageInterest.SystemAliveOnlyMessages.RoutingKeys));
    }

    [Fact]
    public void SpecificEventsOnlyReadsItsArgumentOnce()
    {
        var events = new Queue<URN>(new[] { new URN("od:match:1"), new URN("od:match:2") });

        var interest = MessageInterest.SpecificEventsOnly(Drain(events));

        Assert.Collection(
            interest.RoutingKeys,
            key => Assert.Equal("#.od:match.1", key),
            key => Assert.Equal("#.od:match.2", key));
    }

    private static IEnumerable<URN> Drain(Queue<URN> events)
    {
        while (events.TryDequeue(out var next))
        {
            yield return next;
        }
    }

    [Fact]
    public void SpecificEventsOnlyBuildsItsRoutingKeys()
    {
        var interest = MessageInterest.SpecificEventsOnly(new[]
        {
            new URN("od:match:1"),
            new URN("od:match:1"),
            new URN("od:tournament:2"),
            new URN("x:match:1"),
            new URN("od:competitor:1")
        });

        Assert.Equal("specific_events", interest.Name);
        Assert.Equal(MessageInterestType.SpecificEvents, interest.MessageInterestType);
        Assert.Collection(
            interest.RoutingKeys,
            key => Assert.Equal("#.od:match.1", key),
            key => Assert.Equal("#.od:tournament.2", key),
            key => Assert.Equal("#.x:match.1", key),
            key => Assert.Equal("#.od:competitor.1", key));
    }

    [Fact]
    public void SpecificEventsOnlyRejectsNullAndEmpty()
    {
        Assert.Throws<ArgumentNullException>(() => MessageInterest.SpecificEventsOnly(null!));
        Assert.Throws<ArgumentException>(() => MessageInterest.SpecificEventsOnly(Array.Empty<URN>()));
    }

    [Fact]
    public void SpecificEventsOnlyKeepsItsDistinctEventsInOrderAndOtherInterestsHaveNone()
    {
        var second = new URN("od:match:2");
        var first = new URN("od:match:1");
        var tournament = new URN("od:tournament:3");

        var interest = MessageInterest.SpecificEventsOnly(new[] { second, first, second, tournament });

        Assert.Equal(new[] { second, first, tournament }, interest.Events);
        foreach (var other in new[]
                 {
                     MessageInterest.AllMessages,
                     MessageInterest.LiveMessagesOnly,
                     MessageInterest.PrematchMessagesOnly,
                     MessageInterest.HighPriorityMessages,
                     MessageInterest.LowPriorityMessages,
                     MessageInterest.SystemAliveOnlyMessages,
                 })
        {
            Assert.Empty(other.Events);
        }
    }

    [Fact]
    public void TheEventsOfAnInterestAreItsOwn()
    {
        var given = new List<URN> { new("od:match:1") };
        var interest = MessageInterest.SpecificEventsOnly(given);

        given.Add(new URN("od:match:2"));

        Assert.Equal(new URN("od:match:1"), Assert.Single(interest.Events));
        Assert.Single(interest.RoutingKeys);
        Assert.Throws<NotSupportedException>(() => ((IList<URN>)interest.Events).Add(new URN("od:match:3")));
    }

    [Fact]
    public void EqualityIsByType()
    {
        var one = MessageInterest.SpecificEventsOnly(new[] { new URN("od:match:1") });
        var two = MessageInterest.SpecificEventsOnly(new[] { new URN("od:match:2") });

        Assert.True(one.Equals(two));
        Assert.Equal(one.GetHashCode(), two.GetHashCode());
        Assert.True(MessageInterest.AllMessages.Equals(MessageInterest.AllMessages));
        Assert.False(MessageInterest.AllMessages.Equals(MessageInterest.LiveMessagesOnly));
        Assert.False(MessageInterest.AllMessages.Equals(null));
        Assert.False(MessageInterest.AllMessages.Equals("all"));
    }

    [Fact]
    public void StaticInterestsHaveTheirNames()
    {
        Assert.Equal("all", MessageInterest.AllMessages.Name);
        Assert.Equal("live", MessageInterest.LiveMessagesOnly.Name);
        Assert.Equal("prematch", MessageInterest.PrematchMessagesOnly.Name);
        Assert.Equal("high_priority", MessageInterest.HighPriorityMessages.Name);
        Assert.Equal("low_priority", MessageInterest.LowPriorityMessages.Name);
        Assert.Equal("system_alive", MessageInterest.SystemAliveOnlyMessages.Name);
    }
}
