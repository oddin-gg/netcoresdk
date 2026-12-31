using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Fakes;

public class FakeFeedRoutingKeyTest
{
    [Fact]
    public void ALiveEventMessageCarriesItsTypeAndEvent()
    {
        Assert.Equal(
            "hi.-.live.odds_change.-.od:match.198314.-",
            FeedMessages.RoutingKey(Fixtures.Read("feed/odds_change/odds_change_markets_only.xml")));
    }

    [Fact]
    public void ALowPriorityMessageCarriesLo()
    {
        Assert.Equal(
            "lo.pre.-.odds_change.-.od:match.7.-",
            FeedMessages.RoutingKey(
                "<odds_change product=\"1\" event_id=\"od:match:7\" timestamp=\"1\"/>",
                "-",
                lowPriority: true));
        Assert.Equal(
            "lo.-.live.odds_change.-.od:match.7.8",
            FeedMessages.RoutingKey(
                "<odds_change product=\"2\" event_id=\"od:match:7\" timestamp=\"1\"/>",
                "8",
                lowPriority: true));
    }

    [Fact]
    public void TheProducerDecidesPrematchOrLive()
    {
        Assert.Equal(
            "hi.pre.-.bet_stop.-.od:match.7.-",
            FeedMessages.RoutingKey("<bet_stop product=\"1\" event_id=\"od:match:7\" timestamp=\"1\"/>"));
        Assert.Equal(
            "hi.-.-.bet_stop.-.od:match.7.-",
            FeedMessages.RoutingKey("<bet_stop product=\"3\" event_id=\"od:match:7\" timestamp=\"1\"/>"));
    }

    [Fact]
    public void SystemMessagesCarryOnlyTheirType()
    {
        Assert.Equal("-.-.-.alive.-.-.-.-", FeedMessages.RoutingKey(Fixtures.Read("feed/alive/alive.xml")));
        Assert.Equal(
            "-.-.-.snapshot_complete.-.-.-.-",
            FeedMessages.RoutingKey(Fixtures.Read("feed/snapshot_complete/snapshot_complete.xml")));
    }

    [Fact]
    public void AnXmlDeclarationIsSkipped()
    {
        Assert.Equal(
            "hi.-.live.odds_change.-.od:match.1.-",
            FeedMessages.RoutingKey("<?xml version=\"1.0\"?>\n<odds_change product=\"2\" event_id=\"od:match:1\"/>"));
    }

    [Fact]
    public void SomethingElseIsRefused()
    {
        Assert.Throws<ArgumentException>(() => FeedMessages.RoutingKey("not xml"));
    }

    [Fact]
    public void ADoctypeIsRefused()
    {
        Assert.Throws<ArgumentException>(
            () => FeedMessages.RoutingKey("<!DOCTYPE alive><alive product=\"1\" timestamp=\"1\"/>"));
    }

    [Fact]
    public void ANodeReplacesTheAnyNodeOfTheKey()
    {
        Assert.Equal(
            "hi.-.live.odds_change.-.od:match.198314.7",
            FeedMessages.RoutingKey(Fixtures.Read("feed/odds_change/odds_change_markets_only.xml"), 7));
        Assert.Equal(
            "hi.pre.-.bet_stop.-.od:match.7.0",
            FeedMessages.RoutingKey("<bet_stop product=\"1\" event_id=\"od:match:7\" timestamp=\"1\"/>", 0));
    }

    [Fact]
    public void ASnapshotCompleteForANodeCarriesItAtTheEnd()
    {
        Assert.Equal(
            "-.-.-.snapshot_complete.-.-.-.8",
            FeedMessages.RoutingKey(Fixtures.Read("feed/snapshot_complete/snapshot_complete.xml"), 8));
    }

    [Fact]
    public void AnAliveForANodeKeepsTheShapeTheAliveBindingTakes()
    {
        Assert.Equal(
            "-.-.-.alive.-.-.-.8",
            FeedMessages.RoutingKey(Fixtures.Read("feed/alive/alive.xml"), 8));
    }

    [Fact]
    public void NoNodeIsTheKeyForAnyNode()
    {
        var message = Fixtures.Read("feed/odds_change/odds_change_markets_only.xml");
        var key = FeedMessages.RoutingKey(message);
        Assert.EndsWith(".-", key);
        Assert.Equal(key[..^1] + "3", FeedMessages.RoutingKey(message, 3));
    }
}
