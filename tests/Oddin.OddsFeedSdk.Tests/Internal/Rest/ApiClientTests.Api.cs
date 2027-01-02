using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

/// <summary>The API client: the paths, parameters, pools and answers of every endpoint.</summary>
public partial class ApiClientTests
{
    private static readonly URN Match = new("od:match:1");
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");

    private static ApiClient Client(RestTransport transport, FeedSettings settings) =>
        Client(transport, settings, new ApiResults(NullLoggerFactory.Instance));

    private static ApiClient Client(RestTransport transport, FeedSettings settings, ApiResults results) =>
        new(new ApiReader(transport, settings, new LastSuccess()), settings, results);

    /// <summary>
    /// For the tests that say nothing about time: with the real clock an unexpected retry ends the call,
    /// with a clock that stands still it would wait for ever.
    /// </summary>
    private static RestTransport Transport(FeedSettings settings)
    {
#pragma warning disable RS0030 // The clock only ends a call that would hang; no assertion depends on it.
        return RestTestSupport.Transport(settings, TimeProvider.System);
#pragma warning restore RS0030
    }

    private static string Wire(RecordedRequest request) =>
        request.Method + " " + request.Path + (request.Query is null ? string.Empty : "?" + request.Query);

    [Fact]
    public async Task EveryReadCallsThePathZeroZeroXCalled()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);

        await client.GetWhoAmIAsync(CancellationToken.None);
        await client.GetProducersAsync(CancellationToken.None);
        await client.GetSports(En);
        client.GetMatchStatusDescriptions(En);
        await client.GetMarketDescriptionsAsync(En);
        await client.GetMarketDescriptionsWithDynamicOutcomesAsync(534, "od:dynamic_outcomes:27|v1", En);
        await client.GetMarketVoidReasonsAsync();
        client.GetFixtureChanges(En);
        client.GetFixture(Match, En);
        client.GetSchedule(0, 100, En);
        client.GetLiveMatches(En);
        client.GetMatches(new DateTime(2026, 9, 30), En);
        client.GetTournaments(new URN("od:sport:1"), En);
        client.GetTournament(new URN("od:tournament:2"), En);
        client.GetCompetitorProfile(new URN("od:competitor:3"), En);
        client.GetPlayerProfile(new URN("od:player:4"), En);
#pragma warning disable VSTHRD103 // The synchronous member is under test.
        client.GetMatchSummary(Match, En);
#pragma warning restore VSTHRD103
        await client.GetReplaySetContent(7);

        Assert.Equal(
            [
                "GET /v1/users/whoami",
                "GET /v1/descriptions/producers",
                "GET /v1/sports/en/sports",
                "GET /v1/descriptions/en/match_status",
                "GET /v1/descriptions/en/markets",
                "GET /v1/descriptions/en/markets/534/variants/od:dynamic_outcomes:27|v1",
                "GET /v1/descriptions/void_reasons",
                "GET /v1/sports/en/fixtures/changes",
                "GET /v1/sports/en/sport_events/od:match:1/fixture",
                "GET /v1/sports/en/schedules/pre/schedule?start=0&limit=100",
                "GET /v1/sports/en/schedules/live/schedule",
                "GET /v1/sports/en/schedules/2026-09-30/schedule",
                "GET /v1/sports/en/sports/od:sport:1/tournaments",
                "GET /v1/sports/en/tournaments/od:tournament:2/info",
                "GET /v1/sports/en/competitors/od:competitor:3/profile",
                "GET /v1/sports/en/players/od:player:4/profile",
                "GET /v1/sports/en/sport_events/od:match:1/summary",
                "GET /v1/replay?node_id=7",
            ],
            api.Requests().Select(Wire));
    }

    [Fact]
    public async Task TheHeroesAreReadFromTheOneListInNoLocale()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);

        var heroes = await client.GetHeroesAsync(CancellationToken.None);

        Assert.Equal(["GET /v1/descriptions/heroes"], api.Requests().Select(Wire));
        Assert.Equal(
            [
                (1u, "npc_dota_hero_antimage", "https://cdn.example.com/heroes/antimage.png"),
                (2u, "npc_dota_hero_axe", "https://cdn.example.com/heroes/axe.png"),
                (3u, "npc_dota_hero_unknown", (string?)null),
            ],
            heroes.hero.Select(hero => (hero.id, hero.key, hero.icon_path)));
    }

    [Fact]
    public async Task EveryControlCallSendsWhatZeroZeroXSent()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);

        await client.PostEventRecoveryRequest("pre", Match, 11, 7);
        await client.PostEventStatefulRecoveryRequest("live", Match, 12, 7);
        await client.PostRecoveryRequest("pre", 13, 7, 1_777_000_000_000L);
        await client.PostRecoveryRequest("live", 14, 7);
        await client.PutReplayEvent(Match, 7);
        await client.DeleteReplayEvent(Match, 7);
        await client.PostReplayStart(7, 10, 500, true, "1", false);
        await client.PostReplayStart(7);
        await client.PostReplayStart(null, null, 500, false, null, true);
        await client.PostReplayStop(7);
        await client.PostReplayClear(7);

        Assert.Equal(
            [
                "POST /v1/pre/odds/events/od:match:1/initiate_request?request_id=11&node_id=7",
                "POST /v1/live/stateful_messages/events/od:match:1/initiate_request?request_id=12&node_id=7",
                "POST /v1/pre/recovery/initiate_request?request_id=13&node_id=7&after=1777000000000",
                "POST /v1/live/recovery/initiate_request?request_id=14&node_id=7",
                "PUT /v1/replay/events/od:match:1?node_id=7",
                "DELETE /v1/replay/events/od:match:1?node_id=7",
                "POST /v1/replay/play?node_id=7&speed=10&max_delay=500&use_replay_timestamp=true"
                + "&run_parallel=false&product=1",
                "POST /v1/replay/play?node_id=7",
                "POST /v1/replay/play?max_delay=500&use_replay_timestamp=false&run_parallel=true",
                "POST /v1/replay/stop?node_id=7",
                "POST /v1/replay/clear?node_id=7",
            ],
            api.Requests().Select(Wire));
    }

    [Fact]
    public void AnIdIsOnePathSegmentWhateverItHolds()
    {
        Assert.Equal("od:match:1", ApiPath.Segment("od:match:1"));
        Assert.Equal("od:dynamic_outcomes:27%7Cv1", ApiPath.Segment("od:dynamic_outcomes:27|v1"));
        Assert.Equal("a%2Fb%20c", ApiPath.Segment("a/b c"));
        Assert.Equal("a%26b%3Dc", ApiPath.QueryValue("a&b=c"));
    }

    [Fact]
    public async Task AnIdStaysOnePathSegmentInEveryCallThatTakesOne()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);
        var id = new URN("od", "a/b?node_id=9#%2F", 1);

        await client.PutReplayEvent(id, 7);
        await client.DeleteReplayEvent(id, 7);
        await client.PostEventRecoveryRequest("pre", id, 11, 7);
        await client.PostEventStatefulRecoveryRequest("live", id, 12, 7);
        client.GetFixture(id, En);
#pragma warning disable VSTHRD103 // The synchronous member is under test.
        client.GetMatchSummary(id, En);
#pragma warning restore VSTHRD103
        await client.GetMatchSummaryAsync(id, En, CancellationToken.None);
        client.GetTournaments(id, En);
        client.GetTournament(id, En);
        client.GetCompetitorProfile(id, En);
        client.GetCompetitorProfileWithPlayers(id, En);
        client.GetPlayerProfile(id, En);

        const string segment = "od:a%2Fb%3Fnode_id=9%23%252F:1";
        Assert.Equal(
            [
                "PUT /v1/replay/events/" + segment + "?node_id=7",
                "DELETE /v1/replay/events/" + segment + "?node_id=7",
                "POST /v1/pre/odds/events/" + segment + "/initiate_request?request_id=11&node_id=7",
                "POST /v1/live/stateful_messages/events/" + segment + "/initiate_request?request_id=12&node_id=7",
                "GET /v1/sports/en/sport_events/" + segment + "/fixture",
                "GET /v1/sports/en/sport_events/" + segment + "/summary",
                "GET /v1/sports/en/sport_events/" + segment + "/summary",
                "GET /v1/sports/en/sports/" + segment + "/tournaments",
                "GET /v1/sports/en/tournaments/" + segment + "/info",
                "GET /v1/sports/en/competitors/" + segment + "/profile",
                "GET /v1/sports/en/competitors/" + segment + "/profile",
                "GET /v1/sports/en/players/" + segment + "/profile",
            ],
            api.Requests().Select(request => request.Method + " " + request.RawTarget));
    }

    [Fact]
    public async Task ACancelledInternalReadSendsNothing()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        Func<Task>[] calls =
        [
            () => client.GetWhoAmIAsync(cancellation.Token),
            () => client.GetProducersAsync(cancellation.Token),
            () => client.GetHeroesAsync(cancellation.Token),
            () => client.GetMatchSummaryAsync(Match, En, cancellation.Token),
            () => client.GetCompetitorProfileAsync(new URN("od:competitor:1"), En, cancellation.Token),
        ];
        foreach (var call in calls)
        {
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(call);
            Assert.Equal(cancellation.Token, failure.CancellationToken);
        }

        Assert.Empty(api.Requests());
    }

    [Theory]
    [InlineData("GetSports")]
    [InlineData("GetTournaments")]
    [InlineData("GetTournament")]
    [InlineData("GetCompetitorProfileWithPlayers")]
    [InlineData("GetPlayerProfile")]
    [InlineData("GetFixture")]
    [InlineData("GetLiveMatches")]
    [InlineData("GetMatches")]
    [InlineData("GetSchedule")]
    [InlineData("GetFixtureChanges")]
    public async Task ACancelledInternalReadEndsAsCancelledWhileTheServerHoldsTheAnswer(string method)
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);
        var (path, call) = InternalRead(method, client);
        api.Respond(path, new Reply(200, string.Empty).NeverComes());
        using var cancellation = new CancellationTokenSource();

        var read = call(cancellation.Token);
        await api.AwaitRequestAsync("GET", path);
        await cancellation.CancelAsync();

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.OrHang(method));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
    }

    private static (string Path, Func<CancellationToken, Task> Call) InternalRead(string method, ApiClient client) =>
        method switch
        {
            "GetSports" => ("/v1/sports/en/sports", token => client.GetSportsAsync(En, token)),
            "GetTournaments" => ("/v1/sports/en/sports/od:sport:1/tournaments",
                token => client.GetTournamentsAsync(new URN("od:sport:1"), En, token)),
            "GetTournament" => ("/v1/sports/en/tournaments/od:tournament:2/info",
                token => client.GetTournamentAsync(new URN("od:tournament:2"), En, token)),
            "GetCompetitorProfileWithPlayers" => ("/v1/sports/en/competitors/od:competitor:3/profile",
                token => client.GetCompetitorProfileWithPlayersAsync(new URN("od:competitor:3"), En, token)),
            "GetPlayerProfile" => ("/v1/sports/en/players/od:player:4/profile",
                token => client.GetPlayerProfileAsync(new URN("od:player:4"), En, token)),
            "GetFixture" => ("/v1/sports/en/sport_events/od:match:1/fixture",
                token => client.GetFixtureAsync(Match, En, token)),
            "GetLiveMatches" => ("/v1/sports/en/schedules/live/schedule",
                token => client.GetLiveMatchesAsync(En, token)),
            "GetMatches" => ("/v1/sports/en/schedules/2026-09-30/schedule",
                token => client.GetMatchesAsync(new DateTime(2026, 9, 30), En, token)),
            "GetSchedule" => ("/v1/sports/en/schedules/pre/schedule",
                token => client.GetScheduleAsync(0, 10, En, token)),
            "GetFixtureChanges" => ("/v1/sports/en/fixtures/changes",
                token => client.GetFixtureChangesAsync(En, token)),
            _ => throw new ArgumentOutOfRangeException(nameof(method), method, "not an internal read"),
        };

    [Fact]
    public async Task TheInternalMembersReadTheirPaths()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);

        await client.GetWhoAmIAsync(CancellationToken.None);
        await client.GetProducersAsync(CancellationToken.None);
        await client.GetHeroesAsync(CancellationToken.None);
        await client.GetMatchSummaryAsync(Match, En, CancellationToken.None);

        Assert.Equal(
            [
                "GET /v1/users/whoami",
                "GET /v1/descriptions/producers",
                "GET /v1/descriptions/heroes",
                "GET /v1/sports/en/sport_events/od:match:1/summary",
            ],
            api.Requests().Select(request => request.Method + " " + request.Path));
    }

    [Fact]
    public async Task ACultureThatIsNotAvailableThrowsBeforeAnythingIsSent()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);
        var unsupported = CultureInfo.GetCultureInfo("en-US");
        var expected = $"Provided culture: {unsupported.DisplayName} is not supported! Supported cultures are: "
            + string.Join(", ", Feed.AvailableLanguages().Select(culture => culture.DisplayName));

        Action<ApiClient>[] sync =
        [
            c => c.GetTournaments(new URN("od:sport:1"), unsupported),
            c => c.GetTournament(new URN("od:tournament:2"), unsupported),
            c => c.GetCompetitorProfile(new URN("od:competitor:3"), unsupported),
            c => c.GetCompetitorProfileWithPlayers(new URN("od:competitor:3"), unsupported),
            c => c.GetPlayerProfile(new URN("od:player:4"), unsupported),
            c => c.GetMatchSummary(Match, unsupported),
            c => c.GetFixture(Match, unsupported),
            c => c.GetMatchStatusDescriptions(unsupported),
            c => c.GetLiveMatches(unsupported),
            c => c.GetMatches(new DateTime(2026, 9, 30), unsupported),
            c => c.GetSchedule(0, 10, unsupported),
            c => c.GetFixtureChanges(unsupported),
        ];
        foreach (var call in sync)
        {
            var failure = Assert.Throws<InvalidOperationException>(() => call(client));
            Assert.Equal(expected, failure.Message);
        }

        Func<ApiClient, Task>[] async =
        [
            c => c.GetSports(unsupported),
            c => c.GetMarketDescriptionsAsync(unsupported),
            c => c.GetMarketDescriptionsWithDynamicOutcomesAsync(534, "v1", unsupported),
            c => c.GetMatchSummaryAsync(Match, unsupported, CancellationToken.None),
        ];
        foreach (var call in async)
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => call(client));
            Assert.Equal(expected, failure.Message);
        }

        Assert.Empty(api.Requests());
    }

    [Fact]
    public async Task ACultureThatIsNullUsesTheDefaultLocale()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost) with { DefaultLocale = CultureInfo.GetCultureInfo("de") };
        using var transport = Transport(settings);
        var client = Client(transport, settings);

        await client.GetSports(null);
        client.GetMatchStatusDescriptions(null);
        await client.GetMarketDescriptionsAsync(null);
        await client.GetMarketDescriptionsWithDynamicOutcomesAsync(534, "v1", null);
        client.GetFixtureChanges(null);
        client.GetFixture(Match, null);
        client.GetSchedule(0, 10, null);
        client.GetLiveMatches(null);
        client.GetMatches(new DateTime(2026, 9, 30), null);
        client.GetTournaments(new URN("od:sport:1"), null);
        client.GetTournament(new URN("od:tournament:2"), null);
        client.GetCompetitorProfile(new URN("od:competitor:3"), null);
        client.GetCompetitorProfileWithPlayers(new URN("od:competitor:3"), null);
        client.GetPlayerProfile(new URN("od:player:4"), null);
#pragma warning disable VSTHRD103 // The synchronous member is under test.
        client.GetMatchSummary(Match, null);
#pragma warning restore VSTHRD103
        await client.GetMatchSummaryAsync(Match, null, CancellationToken.None);

        Assert.All(api.Requests(), request =>
            Assert.Contains("/de/", request.Path, StringComparison.Ordinal));

        await client.GetSports(CultureInfo.GetCultureInfo("fr"));
        Assert.Equal("/v1/sports/fr/sports", api.Requests()[^1].Path);
    }

    [Fact]
    public async Task ANullArgumentIsRefusedBeforeAnythingIsSent()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);

        (string ParamName, Action<ApiClient> Call)[] sync =
        [
            ("sportId", c => c.GetTournaments(null!, En)),
            ("id", c => c.GetTournament(null!, En)),
            ("id", c => c.GetCompetitorProfile(null!, En)),
            ("id", c => c.GetCompetitorProfileWithPlayers(null!, En)),
            ("id", c => c.GetPlayerProfile(null!, En)),
            ("sportEventId", c => c.GetMatchSummary(null!, En)),
            ("id", c => c.GetFixture(null!, En)),
        ];
        foreach (var (paramName, call) in sync)
        {
            var failure = Assert.Throws<ArgumentNullException>(() => call(client));
            Assert.Equal(paramName, failure.ParamName);
        }

        (string ParamName, Func<ApiClient, Task> Call)[] async =
        [
            ("producerName", c => c.PostEventRecoveryRequest(null!, Match, 1, null)),
            ("sportEventId", c => c.PostEventRecoveryRequest("pre", null!, 1, null)),
            ("producerName", c => c.PostEventStatefulRecoveryRequest(null!, Match, 1, null)),
            ("sportEventId", c => c.PostEventStatefulRecoveryRequest("pre", null!, 1, null)),
            ("producerName", c => c.PostRecoveryRequest(null!, 1, null)),
            ("marketVariant", c => c.GetMarketDescriptionsWithDynamicOutcomesAsync(1, null!)),
            ("eventId", c => c.PutReplayEvent(null!, null)),
            ("eventId", c => c.DeleteReplayEvent(null!, null)),
            ("sportEventId", c => c.GetMatchSummaryAsync(null!, En, CancellationToken.None)),
        ];
        foreach (var (paramName, call) in async)
        {
            var task = call(client);
            Assert.True(task.IsFaulted, $"{paramName}: the exception did not come from the returned task");
            var failure = await Assert.ThrowsAsync<ArgumentNullException>(() => task);
            Assert.Equal(paramName, failure.ParamName);
        }

        Assert.Empty(api.Requests());
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public async Task ANameThatWouldLeadToAnotherEndpointIsRefusedBeforeAnythingIsSent(string name)
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);

        (string ParamName, Func<Task> Call)[] calls =
        [
            ("producerName", () => client.PostRecoveryRequest(name, 1, null)),
            ("producerName", () => client.PostEventRecoveryRequest(name, Match, 1, null)),
            ("producerName", () => client.PostEventStatefulRecoveryRequest(name, Match, 1, null)),
            ("marketVariant", () => client.GetMarketDescriptionsWithDynamicOutcomesAsync(1, name, En)),
        ];
        foreach (var (paramName, call) in calls)
        {
            var failure = await Assert.ThrowsAsync<ArgumentException>(call);
            Assert.Equal(paramName, failure.ParamName);
            Assert.StartsWith("\"" + name + "\" cannot be a part of a path.", failure.Message, StringComparison.Ordinal);
        }

        Assert.Empty(api.Requests());
    }

    [Fact]
    public async Task QueryValuesAndSegmentsAreEncoded()
    {
        Assert.Equal("-._~!$'()*,;:@", ApiPath.QueryValue("-._~!$'()*,;:@"));
        Assert.Equal("a%2Bb%7Cc%20d", ApiPath.QueryValue("a+b|c d"));
        Assert.Equal("%C5%BE", ApiPath.QueryValue("\u017e"));

        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);

        await client.PostReplayStart(7, null, null, null, "a&b=c+d|e f", null);
        await client.PostRecoveryRequest("a b/c", 1, null);
        await client.PostEventRecoveryRequest("a b/c", Match, 2, null);
        await client.GetMarketDescriptionsWithDynamicOutcomesAsync(534, "a/b c", En);
        client.GetSchedule(-5, 0, En);

        Assert.Equal(
            [
                "/v1/replay/play?node_id=7&product=a%26b%3Dc%2Bd%7Ce%20f",
                "/v1/a%20b%2Fc/recovery/initiate_request?request_id=1",
                "/v1/a%20b%2Fc/odds/events/od:match:1/initiate_request?request_id=2",
                "/v1/descriptions/en/markets/534/variants/a%2Fb%20c",
                "/v1/sports/en/schedules/pre/schedule?start=-5&limit=0",
            ],
            api.Requests().Select(request => request.RawTarget));
    }

    [Fact]
    public async Task TheNodeIdIsSentOnlyWhenThereIsOne()
    {
        await using var api = await FakeRestServer.StartAsync();
        var withNode = RestTestSupport.Settings(api.ApiHost, nodeId: 7);
        using (var transport = Transport(withNode))
        {
            var client = Client(transport, withNode);
            await client.GetStatusOfReplay();
            await client.GetReplaySetContent(null);
            await client.GetReplaySetContent(9);
            await client.PostReplayClear(9);
            await client.PostReplayClear(null);
            await client.PostReplayStop(null);
            await client.PostReplayStart(9);
            await client.PutReplayEvent(Match, 9);
            await client.PutReplayEvent(Match, null);
            await client.DeleteReplayEvent(Match, null);
            await client.PostEventRecoveryRequest("pre", Match, 1, 9);
            await client.PostEventRecoveryRequest("pre", Match, 2, null);
            await client.PostEventStatefulRecoveryRequest("live", Match, 3, 9);
            await client.PostEventStatefulRecoveryRequest("live", Match, 7, null);
            await client.PostRecoveryRequest("pre", 4, 9, 0);
            await client.PostRecoveryRequest("pre", 5, 9, 1000);
            await client.PostRecoveryRequest("pre", 6, null, 0);
        }

        Assert.Equal(
            [
                "/v1/replay/status?node_id=7",
                "/v1/replay",
                "/v1/replay?node_id=9",
                "/v1/replay/clear?node_id=9",
                "/v1/replay/clear",
                "/v1/replay/stop",
                "/v1/replay/play?node_id=9",
                "/v1/replay/events/od:match:1?node_id=9",
                "/v1/replay/events/od:match:1",
                "/v1/replay/events/od:match:1",
                "/v1/pre/odds/events/od:match:1/initiate_request?request_id=1&node_id=9",
                "/v1/pre/odds/events/od:match:1/initiate_request?request_id=2",
                "/v1/live/stateful_messages/events/od:match:1/initiate_request?request_id=3&node_id=9",
                "/v1/live/stateful_messages/events/od:match:1/initiate_request?request_id=7",
                "/v1/pre/recovery/initiate_request?request_id=4&node_id=9",
                "/v1/pre/recovery/initiate_request?request_id=5&node_id=9&after=1000",
                "/v1/pre/recovery/initiate_request?request_id=6",
            ],
            api.Requests().Select(request => request.RawTarget));

        var withoutNode = RestTestSupport.Settings(api.ApiHost, nodeId: null);
        using (var transport = Transport(withoutNode))
        {
            var client = Client(transport, withoutNode);
            await client.GetStatusOfReplay();
            await client.GetReplaySetContent(null);
        }

        Assert.Equal(
            ["/v1/replay/status", "/v1/replay"],
            api.Requests().Skip(17).Select(request => request.RawTarget));
    }

    [Fact]
    public async Task TheCompetitorProfileGivesItsCompetitorAndThePlayerProfileItsPlayer()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);

        var competitor = client.GetCompetitorProfile(new URN("od:competitor:47214"), En);
        var withPlayers = client.GetCompetitorProfileWithPlayers(new URN("od:competitor:47214"), En);
        var player = client.GetPlayerProfile(new URN("od:player:9001"), En);

        Assert.Equal("od:competitor:47214", competitor.id);
        Assert.Equal("Team Alpha", competitor.name);
        Assert.Equal("/icons/alpha.svg", competitor.icon_path);
        Assert.Equal("od:competitor:47214", withPlayers.competitor?.id);
        Assert.Equal("od:player:9001", Assert.Single(withPlayers.players!.player).id);
        Assert.Equal("od:player:9001", player.id);
        Assert.Equal("Player One", player.name);
    }

    [Fact]
    public async Task AnAnswerWithoutTheWantedPartFailsWithItsName()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var last = new LastSuccess();
        var client = new ApiClient(
            new ApiReader(transport, settings, last),
            settings,
            new ApiResults(NullLoggerFactory.Instance));
        const string competitorBody = "<competitor_profile><players/></competitor_profile>";
        const string playerBody = "<player_profile generated_at=\"2026-08-26T12:00:00\"/>";
        api.Respond("/v1/sports/en/competitors/od:competitor:3/profile", new Reply(200, competitorBody));
        api.Respond("/v1/sports/en/players/od:player:4/profile", new Reply(200, playerBody));

        var competitor = Assert.Throws<CommunicationException>(
            () => client.GetCompetitorProfile(new URN("od:competitor:3"), En));
        Assert.Equal(
            $"Failed to get data: the answer to https://{api.ApiHost}/v1/sports/en/competitors/od:competitor:3/profile has no competitor",
            competitor.Message);
        Assert.Equal($"https://{api.ApiHost}/v1/sports/en/competitors/od:competitor:3/profile", competitor.Url);
        Assert.Equal(HttpStatusCode.OK, competitor.ResponseCode);
        Assert.Equal(competitorBody, competitor.Response);
        Assert.Null(competitor.InnerException);
        Assert.Equal(0, last.AtMono);

        var player = Assert.Throws<CommunicationException>(
            () => client.GetPlayerProfile(new URN("od:player:4"), En));
        Assert.Equal(
            $"Failed to get data: the answer to https://{api.ApiHost}/v1/sports/en/players/od:player:4/profile has no player",
            player.Message);
        Assert.Equal(playerBody, player.Response);
        Assert.Equal(0, last.AtMono);

        var whole = client.GetCompetitorProfileWithPlayers(new URN("od:competitor:3"), En);
        Assert.Null(whole.competitor);
        Assert.NotNull(whole.players);
        Assert.True(last.AtMono > 0);

        api.Respond(
            "/v1/sports/en/competitors/od:competitor:3/profile",
            new Reply(200, Fixtures.Read("rest/competitor/competitor_profile.xml")));
        var ofThePart = new LastSuccess();
        var fresh = new ApiClient(
            new ApiReader(transport, settings, ofThePart),
            settings,
            new ApiResults(NullLoggerFactory.Instance));
        Assert.NotNull(fresh.GetCompetitorProfile(new URN("od:competitor:3"), En));
        Assert.True(ofThePart.AtMono > 0);
    }

    [Fact]
    public async Task AnAnswerWithoutTheWantedPartMasksTheTokenAsItsOthersDo()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost, accessToken: "competitors");
        using var transport = Transport(settings);
        var client = Client(transport, settings);
        api.Respond(
            "/v1/sports/en/competitors/od:competitor:3/profile",
            new Reply(200, "<competitor_profile><players/></competitor_profile>"));

        var failure = Assert.Throws<CommunicationException>(
            () => client.GetCompetitorProfile(new URN("od:competitor:3"), En));

        var masked = $"https://{api.ApiHost}/v1/sports/en/{TokenMask.Token}/od:competitor:3/profile";
        Assert.Equal($"Failed to get data: the answer to {masked} has no competitor", failure.Message);
        Assert.Equal(masked, failure.Url);
        Assert.DoesNotContain("competitors", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheEventRecoveryMembersReturnEveryStatusAndThrowOnlyWithoutOne()
    {
        await using var api = await FakeRestServer.StartAsync();
        (string Path, Func<ApiClient, Task<HttpStatusCode>> Call)[] members =
        [
            ("/v1/pre/odds/events/od:match:1/initiate_request",
                c => c.PostEventRecoveryRequest("pre", Match, 1, 7)),
            ("/v1/live/stateful_messages/events/od:match:1/initiate_request",
                c => c.PostEventStatefulRecoveryRequest("live", Match, 2, 7)),
        ];
        foreach (var (path, call) in members)
        {
            foreach (var status in new[] { 202, 400, 401, 403, 404 })
            {
                api.Respond(path, new Reply(status, status == 202 ? string.Empty : Refused));
                var settings = RestTestSupport.Settings(api.ApiHost);
                using var transport = Transport(settings);
                Assert.Equal((HttpStatusCode)status, await call(Client(transport, settings)));
            }

            api.Respond(path, new Reply(403, Refused).CutOffMidBody());
            var cutSettings = RestTestSupport.Settings(api.ApiHost);
            using (var cutTransport = Transport(cutSettings))
                Assert.Equal(HttpStatusCode.Forbidden, await call(Client(cutTransport, cutSettings)));

            api.Respond(path, new Reply(500, string.Empty));
            var clock = new TimerCountingClock(Start);
            var retrySettings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(5));
            using (var retryTransport = RestTestSupport.Transport(retrySettings, clock))
            {
                var retried = call(Client(retryTransport, retrySettings));
                await AdvancePauseAsync(clock, 1);
                await AdvancePauseAsync(clock, 2);
                Assert.Equal(HttpStatusCode.InternalServerError, await retried.OrHang("the retried recovery"));
            }

            var handler = new StubHandler((_, _) =>
                Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused")));
            var failureClock = new TimerCountingClock(Start);
            var unreachable = RestTestSupport.Settings("api.invalid", TimeSpan.FromSeconds(5));
            using (var failureTransport = RestTestSupport.TransportWith(unreachable, handler, failureClock))
            {
                var failed = call(Client(failureTransport, unreachable));
                await AdvancePauseAsync(failureClock, 1);
                await AdvancePauseAsync(failureClock, 2);
                var failure = await Assert.ThrowsAsync<CommunicationException>(
                    () => failed.OrHang("the recovery without an answer"));
                Assert.Equal((HttpStatusCode)0, failure.ResponseCode);
                Assert.Contains("Failed to post data", failure.Message, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task TheBooleanMembersReturnTrueOrThrow()
    {
        await using var api = await FakeRestServer.StartAsync();
        (string Path, Func<ApiClient, Task<bool>> Call)[] members =
        [
            ("/v1/pre/recovery/initiate_request", c => c.PostRecoveryRequest("pre", 1, 7)),
            ("/v1/replay/clear", c => c.PostReplayClear(7)),
            ("/v1/replay/stop", c => c.PostReplayStop(7)),
            ("/v1/replay/events/od:match:1", c => c.PutReplayEvent(Match, 7)),
            ("/v1/replay/events/od:match:1", c => c.DeleteReplayEvent(Match, 7)),
            ("/v1/replay/play", c => c.PostReplayStart(7)),
        ];
        foreach (var (path, call) in members)
        {
            api.Respond(path, new Reply(202, string.Empty));
            var settings = RestTestSupport.Settings(api.ApiHost);
            using (var transport = Transport(settings))
                Assert.True(await call(Client(transport, settings)));

            api.Respond(path, new Reply(400, string.Empty));
            using (var transport = Transport(settings))
            {
                var failure = await Assert.ThrowsAsync<CommunicationException>(() => call(Client(transport, settings)));
                Assert.Equal(HttpStatusCode.BadRequest, failure.ResponseCode);
            }
        }
    }

    [Fact]
    public async Task EverySynchronousMemberReturnsOnABlockingSynchronizationContext()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new BlockingSynchronizationContext());
            try
            {
                Assert.NotNull(client.GetTournaments(new URN("od:sport:1"), En));
                Assert.NotNull(client.GetTournament(new URN("od:tournament:2"), En));
                Assert.NotNull(client.GetCompetitorProfile(new URN("od:competitor:3"), En));
                Assert.NotNull(client.GetCompetitorProfileWithPlayers(new URN("od:competitor:3"), En));
                Assert.NotNull(client.GetPlayerProfile(new URN("od:player:4"), En));
                Assert.NotNull(client.GetMatchSummary(Match, En));
                Assert.NotNull(client.GetFixture(Match, En));
                Assert.NotNull(client.GetMatchStatusDescriptions(En));
                Assert.NotNull(client.GetLiveMatches(En));
                Assert.NotNull(client.GetMatches(new DateTime(2026, 9, 30), En));
                Assert.NotNull(client.GetSchedule(0, 10, En));
                Assert.NotNull(client.GetFixtureChanges(En));
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                done.TrySetResult();
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();

        await done.Task.OrHang("the synchronous members on a blocking context");
        thread.Join();

        Assert.Null(failure);
        Assert.Equal(12, api.Requests().Count);
    }

    private static Task ProbeAsync(ApiClient client, Pool pool) =>
        pool == Pool.Catalog ? client.GetWhoAmIAsync(CancellationToken.None) : client.GetMarketVoidReasonsAsync();

    private static int PoolSize(Pool pool) => pool == Pool.Data ? 1 : 2;

    private static Member[] Members() =>
    [
        new("GetSports", Pool.Catalog, true, "GET", "/v1/sports/en/sports", c => c.GetSports(En)),
        new("GetTournaments", Pool.Data, true, "GET", "/v1/sports/en/sports/od:sport:1/tournaments",
            c => Task.Run(() => c.GetTournaments(new URN("od:sport:1"), En))),
        new("GetMarketDescriptionsAsync", Pool.Catalog, true, "GET", "/v1/descriptions/en/markets",
            c => c.GetMarketDescriptionsAsync(En)),
        new("GetMarketDescriptionsWithDynamicOutcomesAsync", Pool.Catalog, true, "GET",
            "/v1/descriptions/en/markets/534/variants/v1",
            c => c.GetMarketDescriptionsWithDynamicOutcomesAsync(534, "v1", En)),
        new("PostEventRecoveryRequest", Pool.Recovery, true, "POST",
            "/v1/pre/odds/events/od:match:1/initiate_request",
            c => c.PostEventRecoveryRequest("pre", Match, 1, 7), ReturnsStatus: true),
        new("GetMarketVoidReasonsAsync", Pool.Catalog, true, "GET", "/v1/descriptions/void_reasons",
            c => c.GetMarketVoidReasonsAsync()),
        new("PostEventStatefulRecoveryRequest", Pool.Recovery, true, "POST",
            "/v1/live/stateful_messages/events/od:match:1/initiate_request",
            c => c.PostEventStatefulRecoveryRequest("live", Match, 2, 7), ReturnsStatus: true),
        new("PostRecoveryRequest", Pool.Producer, true, "POST", "/v1/pre/recovery/initiate_request",
            c => c.PostRecoveryRequest("pre", 3, 7)),
        new("GetTournament", Pool.Data, true, "GET", "/v1/sports/en/tournaments/od:tournament:2/info",
            c => Task.Run(() => c.GetTournament(new URN("od:tournament:2"), En))),
        new("GetCompetitorProfile", Pool.Data, true, "GET", "/v1/sports/en/competitors/od:competitor:3/profile",
            c => Task.Run(() => c.GetCompetitorProfile(new URN("od:competitor:3"), En))),
        new("GetCompetitorProfileWithPlayers", Pool.Data, true, "GET",
            "/v1/sports/en/competitors/od:competitor:3/profile",
            c => Task.Run(() => c.GetCompetitorProfileWithPlayers(new URN("od:competitor:3"), En))),
        new("GetPlayerProfile", Pool.Data, true, "GET", "/v1/sports/en/players/od:player:4/profile",
            c => Task.Run(() => c.GetPlayerProfile(new URN("od:player:4"), En))),
        new("GetMatchSummary", Pool.Data, true, "GET", "/v1/sports/en/sport_events/od:match:1/summary",
            c => Task.Run(() => c.GetMatchSummary(Match, En))),
        new("GetFixture", Pool.Data, true, "GET", "/v1/sports/en/sport_events/od:match:1/fixture",
            c => Task.Run(() => c.GetFixture(Match, En))),
        new("GetMatchStatusDescriptions", Pool.Catalog, true, "GET", "/v1/descriptions/en/match_status",
            c => Task.Run(() => c.GetMatchStatusDescriptions(En))),
        new("GetLiveMatches", Pool.Data, true, "GET", "/v1/sports/en/schedules/live/schedule",
            c => Task.Run(() => c.GetLiveMatches(En))),
        new("GetMatches", Pool.Data, true, "GET", "/v1/sports/en/schedules/2026-09-30/schedule",
            c => Task.Run(() => c.GetMatches(new DateTime(2026, 9, 30), En))),
        new("GetSchedule", Pool.Data, true, "GET", "/v1/sports/en/schedules/pre/schedule",
            c => Task.Run(() => c.GetSchedule(0, 10, En))),
        new("GetFixtureChanges", Pool.Data, true, "GET", "/v1/sports/en/fixtures/changes",
            c => Task.Run(() => c.GetFixtureChanges(En))),
        new("PostReplayClear", Pool.Data, false, "POST", "/v1/replay/clear", c => c.PostReplayClear(7)),
        new("PostReplayStop", Pool.Data, false, "POST", "/v1/replay/stop", c => c.PostReplayStop(7)),
        new("GetReplaySetContent", Pool.Data, true, "GET", "/v1/replay", c => c.GetReplaySetContent(7)),
        new("PutReplayEvent", Pool.Data, false, "PUT", "/v1/replay/events/od:match:1",
            c => c.PutReplayEvent(Match, 7)),
        new("DeleteReplayEvent", Pool.Data, false, "DELETE", "/v1/replay/events/od:match:1",
            c => c.DeleteReplayEvent(Match, 7)),
        new("GetStatusOfReplay", Pool.Data, true, "GET", "/v1/replay/status", c => c.GetStatusOfReplay()),
        new("PostReplayStart", Pool.Data, false, "POST", "/v1/replay/play", c => c.PostReplayStart(7)),
        new("GetProducersAsync", Pool.Producer, true, "GET", "/v1/descriptions/producers",
            c => c.GetProducersAsync(CancellationToken.None)),
        new("GetWhoAmIAsync", Pool.Producer, true, "GET", "/v1/users/whoami",
            c => c.GetWhoAmIAsync(CancellationToken.None)),
        new("GetHeroesAsync", Pool.Catalog, true, "GET", "/v1/descriptions/heroes",
            c => c.GetHeroesAsync(CancellationToken.None)),
        new("GetMatchSummaryAsync", Pool.Data, true, "GET", "/v1/sports/en/sport_events/od:match:1/summary",
            c => c.GetMatchSummaryAsync(Match, En, CancellationToken.None)),
    ];

    [Fact]
    public async Task EveryMemberWaitsForItsPoolAndOnlyTheIdempotentOnesAreRepeated()
    {
        await using var api = await FakeRestServer.StartAsync();
        var table = Members();
        for (var row = 0; row < table.Length; row++)
        {
            var member = table[row];
            var clock = new TimerCountingClock(Start);
            var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10), restConcurrencyLimit: 1);
            using var transport = RestTestSupport.Transport(settings, clock);
            var client = Client(transport, settings);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            api.RespondWith(request => request.Path.StartsWith("/v1/hold/", StringComparison.Ordinal)
                ? new Reply(200, string.Empty).After(release.Task)
                : null);
            var holders = PoolSize(member.Pool);
            var held = new List<Task<RestResult>>();
            for (var i = 0; i < holders; i++)
            {
                var holderPath = "/hold/" + row + "/" + i;
                held.Add(transport.CallAsync(HttpMethod.Get, member.Pool, holderPath, true, false, CancellationToken.None));
                await api.AwaitRequestAsync("GET", "/v1" + holderPath);
            }

            var before = api.Requests().Count(request => request.Method == member.Method && request.Path == member.Path);
            var call = member.Call(client);
            await clock.WaitForTimerAsync(holders).OrHang(member.Name + " waiting for its pool");
            await ProbeAsync(client, member.Pool).OrHang(member.Name + ": a member of another pool");
            Assert.False(call.IsCompleted, member.Name + " did not wait for its pool");
            Assert.Equal(
                before,
                api.Requests().Count(request => request.Method == member.Method && request.Path == member.Path));

            clock.Advance(TimeSpan.FromSeconds(10));
            var failure = await Assert.ThrowsAsync<CommunicationException>(() => call.OrHang(member.Name));
            Assert.Contains("waiting for its turn", failure.Message, StringComparison.Ordinal);
            Assert.Equal(
                before,
                api.Requests().Count(request => request.Method == member.Method && request.Path == member.Path));

            release.TrySetResult();
            await Task.WhenAll(held).OrHang(member.Name + " holders");
            api.RespondWith(null);
        }

        foreach (var member in table)
        {
            api.Respond(member.Path, new Reply(503, string.Empty));
            var clock = new TimerCountingClock(Start);
            var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(5), restConcurrencyLimit: 1);
            using var transport = RestTestSupport.Transport(settings, clock);
            var client = Client(transport, settings);
            var before = api.Requests().Count(request => request.Method == member.Method && request.Path == member.Path);
            var call = member.Call(client);
            if (member.Idempotent)
            {
                await AdvancePauseAsync(clock, 1);
                await AdvancePauseAsync(clock, 2);
            }

            if (member.ReturnsStatus)
            {
                var status = Assert.IsAssignableFrom<Task<HttpStatusCode>>(call);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, await status.OrHang(member.Name));
            }
            else
            {
                await Assert.ThrowsAsync<CommunicationException>(() => call.OrHang(member.Name));
            }

            var attempts = api.Requests().Count(request => request.Method == member.Method && request.Path == member.Path)
                - before;
            Assert.Equal(member.Idempotent ? 3 : 1, attempts);
        }
    }

    [Theory]
    [InlineData("ar-SA")]
    [InlineData("fa-IR")]
    [InlineData("th-TH")]
    public async Task AMachineCultureWithAnotherCalendarAndDigitsChangesNothingOnTheWire(string name)
    {
        // Which calendar a culture starts with depends on the culture data of the machine.
        var culture = new CultureInfo(name);
        culture.DateTimeFormat.Calendar = culture.OptionalCalendars.First(calendar => calendar is not GregorianCalendar);
        var original = CultureInfo.CurrentCulture;
        var originalUi = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        try
        {
            await using var api = await FakeRestServer.StartAsync();
            var settings = RestTestSupport.Settings(api.ApiHost);
            using var transport = Transport(settings);
            var client = Client(transport, settings);

            client.GetSchedule(-1, 100, En);
            client.GetMatches(new DateTime(2026, 9, 30), En);
            await client.PostRecoveryRequest("pre", 13, 7, 1_777_000_000_000L);
            await client.PostReplayStart(7, 10, 500, true, "1", false);
            client.GetFixture(Match, En);
            await client.PostEventRecoveryRequest("pre", Match, 11, 7);
            await client.PostReplayClear(7);
            await client.GetMarketDescriptionsWithDynamicOutcomesAsync(534, "od:dynamic_outcomes:27|v1", En);

            Assert.Equal(
                [
                    "GET /v1/sports/en/schedules/pre/schedule?start=-1&limit=100",
                    "GET /v1/sports/en/schedules/2026-09-30/schedule",
                    "POST /v1/pre/recovery/initiate_request?request_id=13&node_id=7&after=1777000000000",
                    "POST /v1/replay/play?node_id=7&speed=10&max_delay=500&use_replay_timestamp=true"
                    + "&run_parallel=false&product=1",
                    "GET /v1/sports/en/sport_events/od:match:1/fixture",
                    "POST /v1/pre/odds/events/od:match:1/initiate_request?request_id=11&node_id=7",
                    "POST /v1/replay/clear?node_id=7",
                    "GET /v1/descriptions/en/markets/534/variants/od:dynamic_outcomes:27%7Cv1",
                ],
                api.Requests().Select(request => request.Method + " " + request.RawTarget));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
            CultureInfo.CurrentUICulture = originalUi;
        }
    }

    private sealed record Member(
        string Name,
        Pool Pool,
        bool Idempotent,
        string Method,
        string Path,
        Func<ApiClient, Task> Call,
        bool ReturnsStatus = false);

    private sealed class BlockingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
        }

        public override SynchronizationContext CreateCopy() => this;
    }
}
