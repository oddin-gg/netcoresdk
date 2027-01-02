using System.Globalization;
using System.Net;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

#pragma warning disable xUnit1051 // The public method takes no token; the internal overload that takes one is not this call.

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

/// <summary>The match summary the API client gives over its public method.</summary>
public partial class ApiClientTests
{
    [Fact]
    public async Task TheMatchSummaryIsReadFromItsPathInTheDefaultCulture()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost) with { DefaultLocale = CultureInfo.GetCultureInfo("de") };
        using var transport = Transport(settings);
        var client = Client(transport, settings);

        await client.GetMatchSummaryAsync(Match);
        await client.GetMatchSummaryAsync(Match, En);

        Assert.Equal(
            [
                "GET /v1/sports/de/sport_events/od:match:1/summary",
                "GET /v1/sports/en/sport_events/od:match:1/summary",
            ],
            api.Requests().Select(Wire));
    }

    [Fact]
    public async Task TheMatchSummaryGivesTheValuesOfItsSportEvent()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);
        api.Respond(
            RestTestSupport.Route(Summary),
            new Reply(
                200,
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <match_summary generated_at="2026-08-26T12:00:00">
                    <sport_event id="od:match:1" name="Team Alpha vs Team Beta" scheduled="2026-08-26T18:00:00" scheduled_end="2026-08-26T20:00:00">
                        <tournament id="od:tournament:1042">
                            <sport id="od:sport:23" name="PenaltyArena"/>
                        </tournament>
                    </sport_event>
                    <sport_event_status status="closed"/>
                </match_summary>
                """));

        var summary = await client.GetMatchSummaryAsync(Match, En);

        Assert.Equal("Team Alpha vs Team Beta", summary.Name);
        Assert.Equal(new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc), summary.ScheduledTime);
        Assert.Equal(new DateTime(2026, 8, 26, 20, 0, 0, DateTimeKind.Utc), summary.ScheduledEndTime);
        Assert.Equal(new URN("od:sport:23"), summary.SportId);
    }

    [Fact]
    public async Task AMatchSummaryWithoutValuesGivesNullForEach()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);
        api.Respond(
            RestTestSupport.Route(Summary),
            new Reply(200, "<match_summary><sport_event/><sport_event_status status=\"closed\"/></match_summary>"));

        var summary = await client.GetMatchSummaryAsync(Match, En);

        Assert.Null(summary.Name);
        Assert.Null(summary.ScheduledTime);
        Assert.Null(summary.ScheduledEndTime);
        Assert.Null(summary.SportId);
    }

    [Fact]
    public async Task AMatchSummaryWithoutAScheduledTimeGivesNullForIt()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);
        api.Respond(
            RestTestSupport.Route(Summary),
            new Reply(200, "<match_summary><sport_event scheduled_end=\"2026-08-26T20:00:00\"/></match_summary>"));

        var summary = await client.GetMatchSummaryAsync(Match, En);

        Assert.Null(summary.ScheduledTime);
        Assert.Equal(new DateTime(2026, 8, 26, 20, 0, 0, DateTimeKind.Utc), summary.ScheduledEndTime);
    }

    [Fact]
    public async Task AMatchSummaryWithoutAScheduledEndGivesNullForIt()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);
        api.Respond(
            RestTestSupport.Route(Summary),
            new Reply(200, "<match_summary><sport_event scheduled=\"2026-08-26T18:00:00\"/></match_summary>"));

        var summary = await client.GetMatchSummaryAsync(Match, En);

        Assert.Equal(new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc), summary.ScheduledTime);
        Assert.Null(summary.ScheduledEndTime);
    }

    [Theory]
    [InlineData("<sport_event name=\"Team Alpha vs Team Beta\"/>")]
    [InlineData("<sport_event name=\"Team Alpha vs Team Beta\"><tournament/></sport_event>")]
    [InlineData("<sport_event name=\"Team Alpha vs Team Beta\"><tournament><sport/></tournament></sport_event>")]
    [InlineData("<sport_event name=\"Team Alpha vs Team Beta\"><tournament><sport id=\"not a urn\"/></tournament></sport_event>")]
    public async Task AMatchSummaryWithoutASportUrnGivesNullForItsSportId(string sportEvent)
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);
        api.Respond(RestTestSupport.Route(Summary), new Reply(200, "<match_summary>" + sportEvent + "</match_summary>"));

        var summary = await client.GetMatchSummaryAsync(Match, En);

        Assert.Equal("Team Alpha vs Team Beta", summary.Name);
        Assert.Null(summary.SportId);
    }

    [Theory]
    [InlineData("2026-08-26T18:00:00")]
    [InlineData("2026-08-26T20:00:00+02:00")]
    [InlineData("2026-08-26T13:00:00-05:00")]
    public async Task TheMatchSummaryTimesAreUtcWhateverTheZoneOfTheAnswer(string time)
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);
        api.Respond(
            RestTestSupport.Route(Summary),
            new Reply(
                200,
                $"<match_summary><sport_event scheduled=\"{time}\" scheduled_end=\"{time}\"/></match_summary>"));

        var summary = await client.GetMatchSummaryAsync(Match, En);

        var expected = new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc);
        Assert.Equal(expected, summary.ScheduledTime);
        Assert.Equal(DateTimeKind.Utc, summary.ScheduledTime!.Value.Kind);
        Assert.Equal(expected, summary.ScheduledEndTime);
        Assert.Equal(DateTimeKind.Utc, summary.ScheduledEndTime!.Value.Kind);
    }

    [Fact]
    public async Task AMatchSummaryWithoutASportEventIsAMappingFailure()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);
        api.Respond(
            RestTestSupport.Route(Summary),
            new Reply(200, "<match_summary><sport_event_status status=\"closed\"/></match_summary>"));

        var failure = await Assert.ThrowsAsync<MappingException>(() => client.GetMatchSummaryAsync(Match, En));

        Assert.Equal("the match summary has no sport_event", failure.Message);
        var inner = Assert.IsType<ArgumentException>(failure.InnerException);
        Assert.Equal("sport_event is missing", inner.Message);
    }

    [Fact]
    public async Task AFailedMatchSummaryThrowsWhatTheInternalMethodThrows()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var apiClient = Client(transport, settings);
        var client = apiClient;
        api.Respond(RestTestSupport.Route(Summary), new Reply(404, Refused));

        var expected = await Assert.ThrowsAsync<CommunicationException>(
            () => apiClient.GetMatchSummaryAsync(Match, En, CancellationToken.None));
        var failure = await Assert.ThrowsAsync<CommunicationException>(() => client.GetMatchSummaryAsync(Match, En));

        Assert.Equal(HttpStatusCode.NotFound, failure.ResponseCode);
        Assert.Equal("<access token> refused - whoami", failure.Message);
        Assert.Equal($"https://{api.ApiHost}{RestTestSupport.Route(Summary)}", failure.Url);
        Assert.Equal(expected.Message, failure.Message);
        Assert.Equal(expected.ResponseCode, failure.ResponseCode);
        Assert.Equal(expected.Url, failure.Url);
        Assert.Equal(expected.Response, failure.Response);
    }
}
