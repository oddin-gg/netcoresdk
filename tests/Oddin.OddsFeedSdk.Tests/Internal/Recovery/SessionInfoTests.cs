using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class SessionInfoTests
{
    [Fact]
    public void EqualityIsByContent()
    {
        var events = new[] { new URN("od:match:1"), new URN("od:match:2") };
        var one = new SessionInfo(1, MessageInterest.AllMessages, true, events);
        var same = new SessionInfo(1, MessageInterest.AllMessages, true, new[] { new URN("od:match:2"), new URN("od:match:1") });

        Assert.True(one.Equals(same));
        Assert.Equal(one.GetHashCode(), same.GetHashCode());
        Assert.False(one.Equals(new SessionInfo(2, MessageInterest.AllMessages, true, events)));
        Assert.False(one.Equals(new SessionInfo(1, MessageInterest.LiveMessagesOnly, true, events)));
        Assert.False(one.Equals(new SessionInfo(1, MessageInterest.AllMessages, false, events)));
        Assert.False(one.Equals(new SessionInfo(1, MessageInterest.AllMessages, true, new[] { new URN("od:match:1") })));
        Assert.False(one.Equals(null));
        Assert.False(one.Equals("session"));
    }

    [Fact]
    public void EventsAreCopied()
    {
        var source = new List<URN> { new("od:match:1") };
        var info = new SessionInfo(1, MessageInterest.SpecificEventsOnly(source), true, source);
        source.Add(new URN("od:match:2"));

        Assert.Equal(new URN("od:match:1"), Assert.Single(info.Events()));
    }

    [Fact]
    public void OverloadWithoutEventsHasNone()
    {
        var info = new SessionInfo(3, MessageInterest.LiveMessagesOnly, false);
        Assert.Equal(3, info.Id());
        Assert.Equal(MessageInterest.LiveMessagesOnly, info.Interest());
        Assert.False(info.TakesSnapshotComplete());
        Assert.Empty(info.Events());
    }

    [Fact]
    public void OtherInterestsReceiveEveryEvent()
    {
        var info = new SessionInfo(1, MessageInterest.AllMessages, true);
        Assert.True(info.Receives(new URN("od:match:1")));
        Assert.True(info.Receives(new URN("x:competitor:9")));
    }

    [Fact]
    public void SpecificEventsReceiveOnlyTheirCanonicalKeys()
    {
        var match = new SessionInfo(
            1, MessageInterest.SpecificEventsOnly(new[] { new URN("od:match:1") }), true,
            new[] { new URN("od:match:1") });
        Assert.True(match.Receives(new URN("od:match:1")));
        Assert.True(match.Receives(new URN("od:match:01")));
        Assert.False(match.Receives(new URN("od:match:2")));
        Assert.True(match.Receives(new URN("x:match:1")));
        Assert.False(match.Receives(new URN("od:competitor:1")));

        var otherPrefix = new SessionInfo(
            4, MessageInterest.SpecificEventsOnly(new[] { new URN("x:match:1") }), true,
            new[] { new URN("x:match:1") });
        Assert.False(otherPrefix.Receives(new URN("x:match:1")));
        Assert.False(otherPrefix.Receives(new URN("od:match:1")));

        var tournament = new SessionInfo(
            2, MessageInterest.SpecificEventsOnly(new[] { new URN("od:tournament:1") }), true,
            new[] { new URN("od:tournament:1") });
        Assert.True(tournament.Receives(new URN("od:competitor:1")));
        Assert.True(tournament.Receives(new URN("od:tournament:1")));

        var competitor = new SessionInfo(
            3, MessageInterest.SpecificEventsOnly(new[] { new URN("od:competitor:1") }), true,
            new[] { new URN("od:competitor:1") });
        Assert.False(competitor.Receives(new URN("od:competitor:1")));
    }

    [Fact]
    public void EventKeyCanonicalAndLiteral()
    {
        Assert.Equal(new SessionInfo.EventKey("od", "match", 1), SessionInfo.EventKey.Canonical(new URN("x:match:01")));
        Assert.Equal(
            new SessionInfo.EventKey("od", "tournament", 1),
            SessionInfo.EventKey.Canonical(new URN("od:competitor:1")));
        Assert.Equal(
            new SessionInfo.EventKey("x", "competitor", 1),
            SessionInfo.EventKey.Literal(new URN("x:competitor:1")));
    }
}
