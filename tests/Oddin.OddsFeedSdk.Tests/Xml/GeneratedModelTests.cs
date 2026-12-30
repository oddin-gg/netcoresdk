using System.Xml;
using System.Xml.Serialization;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Models;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Xml;

public class GeneratedModelTests
{
    private static T Deserialize<T>(string xml)
    {
        var serializer = new XmlSerializer(typeof(T));
        using var stringReader = new StringReader(xml);
        using var reader = XmlReader.Create(stringReader, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        });
        return (T)serializer.Deserialize(reader)!;
    }

    [Fact]
    public void AnUnknownEnumerationNumberIsReadAsItsNumber()
    {
        var message = Deserialize<odds_change>(
            "<odds_change product=\"1\" event_id=\"od:match:1\" timestamp=\"1\">" +
            "<sport_event_status status=\"99\" match_status=\"0\"/></odds_change>");

        Assert.NotNull(message.sport_event_status);
        Assert.Equal(99, message.sport_event_status.status);
        Assert.True(message.sport_event_status.statusSpecified);
    }

    [Fact]
    public void AnUnknownEnumerationTextIsReadAsItsText()
    {
        var message = Deserialize<errorResponse>("<response response_code=\"SOMETHING_NEW\"/>");

        Assert.Equal("SOMETHING_NEW", message.response_code);
    }

    [Fact]
    public void AMissingResultAndStatusAreNotSpecifiedAndAPresentZeroIs()
    {
        var settlement = Deserialize<bet_settlement>(
            "<bet_settlement product=\"1\" event_id=\"od:match:1\" timestamp=\"1\">" +
            "<outcomes><market id=\"1\"><outcome id=\"1\" result=\"0\"/><outcome id=\"2\"/></market></outcomes>" +
            "</bet_settlement>");
        var outcomes = settlement.outcomes!.market[0].outcome;
        Assert.True(outcomes[0].resultSpecified);
        Assert.Equal(0, outcomes[0].result);
        Assert.False(outcomes[1].resultSpecified);
        Assert.Equal(0, outcomes[1].result);

        var present = Deserialize<odds_change>(
            "<odds_change product=\"1\" event_id=\"od:match:1\" timestamp=\"1\">" +
            "<sport_event_status status=\"0\" match_status=\"0\"/></odds_change>");
        Assert.True(present.sport_event_status!.statusSpecified);
        Assert.Equal(0, present.sport_event_status.status);

        var missing = Deserialize<odds_change>(
            "<odds_change product=\"1\" event_id=\"od:match:1\" timestamp=\"1\">" +
            "<sport_event_status match_status=\"0\"/></odds_change>");
        Assert.False(missing.sport_event_status!.statusSpecified);
    }

    [Fact]
    public void AnAbsentOddsIsNullAndAnEmptyOddsIsNotNull()
    {
        var absent = Deserialize<odds_change>(
            "<odds_change product=\"1\" event_id=\"od:match:1\" timestamp=\"1\"/>");
        Assert.Null(absent.odds);

        var empty = Deserialize<odds_change>(
            "<odds_change product=\"1\" event_id=\"od:match:1\" timestamp=\"1\"><odds/></odds_change>");
        Assert.NotNull(empty.odds);
        Assert.NotNull(empty.odds.market);
        Assert.Empty(empty.odds.market);
    }

    [Fact]
    public void AMissingRequiredStringIsNull()
    {
        var message = Deserialize<odds_change>("<odds_change product=\"1\" timestamp=\"1\"/>");

        Assert.Null(message.event_id);
    }

    [Fact]
    public void AListIsNeverNull()
    {
        Assert.NotNull(new odds_changeodds().market);
        Assert.NotNull(new periodscoresType().period_score);
        Assert.NotNull(new bet_settlementoutcomes().market);
        Assert.NotNull(new competitorProfileEndpointplayers().player);
    }
}
