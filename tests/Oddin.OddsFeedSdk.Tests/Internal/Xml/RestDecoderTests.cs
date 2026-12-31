using System.Text;
using System.Xml.Schema;
using System.Xml.Serialization;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Internal.Xml;
using Oddin.OddsFeedSdk.Tests.Xml;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Xml;

/// <summary>What the REST decoder does with what it is given.</summary>
public class RestDecoderTests
{
    private const string Producers = "<producers response_code=\"OK\"/>";

    private static readonly Lazy<XmlSchemaSet> Schema = new(() =>
        XmlFixtures.Schema(Path.Combine(XmlFixtures.Vendored(), "schema", "rest")));

    private static string Fixtures => Path.Combine(XmlFixtures.Vendored(), "test", "fixtures", "rest");

    [Theory]
    [InlineData("<!DOCTYPE producers>")]
    [InlineData("<!DOCTYPE producers [<!ENTITY unused \"x\">]>")]
    [InlineData("<!DOCTYPE producers SYSTEM \"https://api.invalid/producers.dtd\">")]
    public void ADocumentTypeIsRefusedEvenWhenNothingUsesIt(string doctype)
    {
        var failure = Assert.Throws<DecodeException>(
            () => RestDecoder.Decode<producers>(Encoding.UTF8.GetBytes(doctype + Producers)));

        Assert.Contains("DTD", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnInternalEntityIsNotExpanded()
    {
        // the REST path reads through the feed's hardened parser: harmless if expanded - "OK" - so a
        // parser that expands it decodes the response and this fails
        var xml = """
            <?xml version="1.0"?>
            <!DOCTYPE producers [<!ENTITY ok "OK">]>
            <producers response_code="&ok;"/>
            """;
        var failure = Assert.Throws<DecodeException>(() => RestDecoder.Decode<producers>(Bytes(xml)));
        Assert.Contains("not a well-formed", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MalformedTextInsideAnElementIsRefusedAsWellFormednessNotThrownPast()
    {
        // a character reference XML forbids, in text the serializer reads only once it reaches the element:
        // a parser that reads text lazily finds it then, inside the serializer, and throws unchecked
        var xml = "<response response_code=\"NOT_FOUND\"><message>a&#0;b</message></response>";
        var failure = Assert.Throws<DecodeException>(() => RestDecoder.Decode<errorResponse>(Bytes(xml)));
        Assert.Contains("not a well-formed", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AResponseOfAnotherTypeIsRefused()
    {
        var failure = Assert.Throws<DecodeException>(
            () => RestDecoder.Decode<match_status_descriptions>(Bytes(Producers)));
        Assert.Contains("match_status_descriptions", failure.Message, StringComparison.Ordinal);
        Assert.Contains("producers", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARootOfANamedTypeDecodesToTheTypeNotToAJaxbElement()
    {
        var decoded = RestDecoder.Decode<matchSummaryEndpoint>(Fixture("match_summary/match_summary.xml"));
        Assert.IsType<matchSummaryEndpoint>(decoded);
    }

    [Fact]
    public void AnAttributeTheClassesDoNotKnowIsSkippedAndOnlyStrictDecodingFailsOnIt()
    {
        var xml = "<producers response_code=\"OK\" brand_new=\"x\"/>";
        Assert.Equal("OK", RestDecoder.Decode<producers>(Bytes(xml)).response_code);
        var problems = StrictProblems<producers>(xml);
        Assert.Contains(problems, problem => problem.Contains("brand_new", StringComparison.Ordinal));
    }

    [Fact]
    public void AnElementTheClassesDoNotKnowIsSkippedAndOnlyStrictDecodingFailsOnIt()
    {
        var xml = "<producers response_code=\"OK\"><brand_new_element/></producers>";
        Assert.Empty(RestDecoder.Decode<producers>(Bytes(xml)).producer);
        var problems = StrictProblems<producers>(xml);
        Assert.Contains(problems, problem => problem.Contains("brand_new_element", StringComparison.Ordinal));
    }

    [Fact]
    public void AnErrorKeepsItsTextsAndReadsItsCode()
    {
        var xml = File.ReadAllText(Path.Combine(Fixtures, "error/not_found.xml"));
        Assert.Empty(StrictProblems<errorResponse>(xml));
        var error = RestDecoder.Decode<errorResponse>(Bytes(xml));
        Assert.Equal("NOT_FOUND", error.response_code);
        Assert.Equal("Invalid market ID.. Not Found", error.action);
        Assert.Equal("ERROR. Invalid market ID.. Not Found", error.message);
        Assert.IsAssignableFrom<IResponseWithCode>(error);
    }

    [Fact]
    public void ANilRootIsRefusedAsAMalformedResponseIs()
    {
        var xml = """
            <match_summary xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:nil="true"/>
            """;
        var failure = Assert.Throws<DecodeException>(
            () => RestDecoder.Decode<matchSummaryEndpoint>(Bytes(xml)));
        Assert.Contains("nil root element match_summary", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnErrorCodeThisSdkDoesNotKnowKeepsItsText()
    {
        // the schema leaves the error's code open: the API can send any status text
        var error = RestDecoder.Decode<errorResponse>(Bytes("<response response_code=\"TOO_MANY_REQUESTS\"/>"));
        Assert.Equal("TOO_MANY_REQUESTS", error.response_code);
    }

    [Fact]
    public void ACompetitorProfileListsItsPlayers()
    {
        var profile = RestDecoder.Decode<competitorProfileEndpoint>(Fixture("competitor/competitor_profile.xml"));
        Assert.NotNull(profile.players);
        var player = Assert.Single(profile.players.player);
        Assert.Equal("Player One", player.name);
        Assert.NotNull(profile.competitor);
        Assert.False(profile.competitor._virtual);
        Assert.True(profile.competitor._virtualSpecified);

        var empty = RestDecoder.Decode<competitorProfileEndpoint>(Fixture("competitor/competitor_profile_no_players.xml"));
        Assert.NotNull(empty.players);
        Assert.Empty(empty.players.player);
    }

    [Fact]
    public void APlayerProfileDecodesItsGenerationTimeAndUnderage()
    {
        var profile = RestDecoder.Decode<playerProfileEndpoint>(Fixture("player/player_profile.xml"));
        Assert.Equal(new DateTime(2026, 8, 26, 12, 0, 0), profile.generated_at);
        Assert.True(profile.generated_atSpecified);
        Assert.NotNull(profile.player);
        Assert.Equal("1", profile.player.underage);
    }

    [Fact]
    public void AMissingScoreboardFlagIsNotSpecifiedAndFalse()
    {
        var status = RestDecoder.Decode<matchSummaryEndpoint>(Fixture("match_summary/match_summary.xml")).sport_event_status;
        Assert.NotNull(status);
        Assert.True(status.scoreboard_available);
        Assert.True(status.scoreboard_availableSpecified);

        var missing = RestDecoder.Decode<matchSummaryEndpoint>(
                Bytes("<match_summary><sport_event_status status=\"closed\"/></match_summary>"))
            .sport_event_status;
        Assert.NotNull(missing);
        Assert.False(missing.scoreboard_available);
        Assert.False(missing.scoreboard_availableSpecified);
    }

    [Fact]
    public void TheStartTimeFlagIsReadWhenPresentAndNotSpecifiedWhenMissing()
    {
        var summary = RestDecoder.Decode<matchSummaryEndpoint>(Fixture("match_summary/match_summary.xml"));
        Assert.NotNull(summary.sport_event);
        Assert.False(summary.sport_event.start_time_tbd);
        Assert.False(summary.sport_event.start_time_tbdSpecified);

        var present = RestDecoder.Decode<matchSummaryEndpoint>(
            Bytes("<match_summary><sport_event start_time_tbd=\"true\"/></match_summary>"));
        Assert.NotNull(present.sport_event);
        Assert.True(present.sport_event.start_time_tbd);
        Assert.True(present.sport_event.start_time_tbdSpecified);
    }

    [Fact]
    public void MatchStatusDescriptionsAreDecoded()
    {
        var descriptions = RestDecoder.Decode<match_status_descriptions>(
            Fixture("match_status/match_status_descriptions.xml"));
        Assert.Equal("OK", descriptions.response_code);
        Assert.NotEmpty(descriptions.match_status);
        Assert.Equal(0, descriptions.match_status[0].id);
        Assert.Equal("Not started", descriptions.match_status[0].description);
    }

    [Fact]
    public void AnUnknownElementNestedOneHundredThousandDeepDecodes()
    {
        var xml = new StringBuilder("<producers response_code=\"OK\">");
        for (var i = 0; i < 100_000; i++)
            xml.Append("<x>");
        for (var i = 0; i < 100_000; i++)
            xml.Append("</x>");
        xml.Append("</producers>");

        var decoded = RestDecoder.Decode<producers>(Bytes(xml.ToString()));

        Assert.Equal("OK", decoded.response_code);
        Assert.Empty(decoded.producer);
    }

    [Fact]
    public void RubbishAfterTheRootIsRefused()
    {
        var element = Assert.Throws<DecodeException>(() => RestDecoder.Decode<producers>(Bytes(Producers + "<junk/>")));
        Assert.Contains("not a well-formed", element.Message, StringComparison.Ordinal);
        var text = Assert.Throws<DecodeException>(() => RestDecoder.Decode<producers>(Bytes(Producers + "rubbish")));
        Assert.Contains("not a well-formed", text.Message, StringComparison.Ordinal);
        var later = Assert.Throws<DecodeException>(
            () => RestDecoder.Decode<producers>(Bytes(Producers + " <!-- c --> rubbish")));
        Assert.Contains("not a well-formed", later.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACutAnswerIsRefused()
    {
        var failure = Assert.Throws<DecodeException>(
            () => RestDecoder.Decode<producers>(Bytes("<producers response_code=\"OK\">")));
        Assert.Contains("not a well-formed", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEmptyBodyIsRefused()
    {
        var failure = Assert.Throws<DecodeException>(() => RestDecoder.Decode<producers>(Array.Empty<byte>()));
        Assert.Contains("not a well-formed", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AValueTheClassCannotHoldIsRefusedWithTheCause()
    {
        var failure = Assert.Throws<DecodeException>(
            () => RestDecoder.Decode<producers>(
                Bytes("<producers response_code=\"OK\"><producer id=\"not-a-number\"/></producers>")));
        Assert.Contains("not a well-formed", failure.Message, StringComparison.Ordinal);
        Assert.Contains("not-a-number", failure.Message, StringComparison.Ordinal);
        Assert.NotNull(failure.InnerException);
    }

    [Fact]
    public void EveryGeneratedTypeWithAResponseCodeImplementsTheInterface()
    {
        var generated = typeof(producers).Assembly.GetTypes()
            .Where(type => type.Namespace == "Oddin.OddsFeedSdk.API.Models")
            .Where(type => type.GetProperty("response_code") is not null)
            .ToList();

        Assert.NotEmpty(generated);
        Assert.All(
            generated,
            type => Assert.True(
                typeof(IResponseWithCode).IsAssignableFrom(type),
                type.Name + " has response_code but does not implement IResponseWithCode"));
    }

    private static byte[] Bytes(string xml) => Encoding.UTF8.GetBytes(xml);

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(Fixtures, name));

    private static List<string> StrictProblems<T>(string xml)
    {
        var unknown = new List<string>();
        var invalid = new List<string>();
        using var stream = new MemoryStream(Bytes(xml));
        XmlFixtures.Deserialize(stream, new XmlSerializer(typeof(T)), Schema.Value, unknown, invalid);
        return unknown.Concat(invalid).ToList();
    }
}
