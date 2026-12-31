using System.Globalization;
using Oddin.OddsFeedSdk.AMQP;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.AMQP;

public class TopicParsingHelperTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("hi.pre.-.bet_stop.42.-.123.-", "od:sport:42")]
    [InlineData("hi.pre.-.bet_stop.-.-.123.-", null)]
    public void GetSportUrnParsesSportSection(string? routingKey, string? expected)
    {
        Assert.Equal(expected, TopicParsingHelper.GetSportURN(routingKey)?.ToString());
    }

    [Fact]
    public void GetSportUrnRejectsWrongSectionCount()
    {
        Assert.Throws<ArgumentException>(() => TopicParsingHelper.GetSportURN("hi.pre.-.bet_stop.42"));
    }

    [Fact]
    public void GetSportUrnRejectsNonNumericSportSection()
    {
        Assert.Throws<ArgumentException>(() => TopicParsingHelper.GetSportURN("hi.pre.-.bet_stop.abc.-.123.-"));
    }

    [Fact]
    public void GetSportUrnIsNullForNullAndEmptyTopic()
    {
        Assert.Null(TopicParsingHelper.GetSportURN(null));
        Assert.Null(TopicParsingHelper.GetSportURN(""));
    }

    [Theory]
    [InlineData("hi.pre.-.bet_stop.42.-.123")]
    [InlineData("hi.pre.-.bet_stop.42.-.123.-.7.8")]
    public void EveryMethodRejectsAWrongSectionCount(string topic)
    {
        Assert.Throws<ArgumentException>(() => TopicParsingHelper.GetMessageType(topic));
        Assert.Throws<ArgumentException>(() => TopicParsingHelper.GetProducer(topic));
        Assert.Throws<ArgumentException>(() => TopicParsingHelper.GetEventId(topic));
        Assert.Throws<ArgumentException>(() => TopicParsingHelper.GetSportURN(topic));
    }

    [Theory]
    [InlineData("hi.pre.-.bet_stop.42.-.123.-", MessageType.BET_STOP)]
    [InlineData("hi.pre.-.odds_change.42.-.123.-", MessageType.ODDS_CHANGE)]
    [InlineData("hi.pre.-.alive.42.-.123.-", MessageType.ALIVE)]
    [InlineData("hi.pre.-.not_a_type.42.-.123.-", MessageType.UNKNOWN)]
    [InlineData("hi.pre.-..42.-.123.-", MessageType.UNKNOWN)]
    [InlineData("hi.pre.-.99.42.-.123.-", (MessageType)99)]
    [InlineData("hi.pre.-.99999999999.42.-.123.-", MessageType.UNKNOWN)]
    public void GetMessageTypeReadsTheTypeSection(string topic, MessageType expected)
    {
        Assert.Equal(expected, TopicParsingHelper.GetMessageType(topic));
    }

    [Fact]
    public void GetMessageTypeUsesInvariantUpperCase()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");

            Assert.Equal(MessageType.FIXTURE_CHANGE, TopicParsingHelper.GetMessageType("hi.pre.-.fixture_change.42.-.123.-"));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("hi.pre.-.bet_stop.42.-.123.-", "pre")]
    [InlineData("hi.-.live.bet_stop.42.-.123.-", "live")]
    [InlineData("hi.pre.live.bet_stop.42.-.123.-", "")]
    [InlineData("hi.-.-.bet_stop.42.-.123.-", "")]
    public void GetProducerReadsTheProducerSections(string topic, string expected)
    {
        Assert.Equal(expected, TopicParsingHelper.GetProducer(topic));
    }

    [Theory]
    [InlineData("hi.pre.-.bet_stop.42.-.od:match:123.-", "od:match:123")]
    [InlineData("hi.pre.-.bet_stop.42.-.-.-", "")]
    public void GetEventIdReadsTheEventSection(string topic, string expected)
    {
        Assert.Equal(expected, TopicParsingHelper.GetEventId(topic));
    }
}
