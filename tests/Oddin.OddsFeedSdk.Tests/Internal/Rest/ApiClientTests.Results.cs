using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Abstractions;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

/// <summary>The API client publishes one result for every successful call, with the type it read.</summary>
public partial class ApiClientTests
{
    [Fact]
    public async Task EveryMemberPublishesItsResultWithItsOwnType()
    {
        await using var api = await FakeRestServer.StartAsync().OrHang("the fake server");
        var german = CultureInfo.GetCultureInfo("de");
        var settings = RestTestSupport.Settings(api.ApiHost) with { DefaultLocale = german };
        using var transport = Transport(settings);
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var client = Client(transport, settings, results);
        var observer = new ResultObserver();
        var subscription = client.SubscribeForClass<IRequestResult<object>>().Subscribe(observer);
        var rows = ResultRows();
        var expected = 0;

        foreach (var row in rows)
        {
            await row.Call(client).OrHang(row.Name);
            expected++;
            await observer.WaitForCountAsync(expected).OrHang(row.Name + " result");
            var result = observer.Items[^1];

            Assert.True(result.Successful, row.Name);
            Assert.Equal(string.Empty, result.Message);
            Assert.Equal(row.ResponseCode, result.ResponseCode);
            Assert.Equal(row.RawData, result.RawData);
            Assert.Equal(row.Culture, result.Culture);
            var resultType = result.GetType();
            Assert.True(
                resultType.IsGenericType && resultType.GetGenericTypeDefinition() == typeof(RequestResult<>),
                row.Name);
            Assert.Equal(row.DataType, resultType.GetGenericArguments()[0]);
            if (row.DataType == typeof(object))
            {
                Assert.Null(result.Data);
            }
            else
            {
                Assert.NotNull(result.Data);
                Assert.IsType(row.DataType, result.Data);
            }
        }

        Assert.Equal(rows.Length, observer.Items.Length);
        Assert.Equal(0, observer.Errors);
        Assert.Equal(0, observer.Completed);
        subscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public async Task TheResolvedCultureIsPublishedAndNoneForTheMarketDescriptions()
    {
        await using var api = await FakeRestServer.StartAsync().OrHang("the fake server");
        var german = CultureInfo.GetCultureInfo("de");
        var settings = RestTestSupport.Settings(api.ApiHost) with { DefaultLocale = german };
        using var transport = Transport(settings);
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var client = Client(transport, settings, results);
        var observer = new ResultObserver();
        var subscription = client.SubscribeForClass<IRequestResult<object>>().Subscribe(observer);

        await client.GetSports(null).OrHang("GetSports");
        client.GetFixture(Match, null);
        await client.GetSports(En).OrHang("GetSports");
        await client.GetMarketDescriptionsAsync(null).OrHang("GetMarketDescriptionsAsync");
        await client.GetMarketDescriptionsAsync(En).OrHang("GetMarketDescriptionsAsync");
        await client.GetWhoAmIAsync(CancellationToken.None).OrHang("GetWhoAmIAsync");
        await observer.WaitForCountAsync(6).OrHang("the results");

        var cultures = observer.Items.Select(result => result.Culture).ToArray();
        Assert.Equal([german, german, En, null, null, null], cultures);
        subscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public async Task TheEventRecoveryMembersPublishEveryStatus()
    {
        await using var api = await FakeRestServer.StartAsync().OrHang("the fake server");
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var client = Client(transport, settings, results);
        var observer = new ResultObserver();
        var subscription = client.SubscribeForClass<IRequestResult<object>>().Subscribe(observer);
        (string Path, Func<ApiClient, Task<HttpStatusCode>> Call)[] members =
        [
            ("/v1/pre/odds/events/od:match:1/initiate_request",
                c => c.PostEventRecoveryRequest("pre", Match, 1, 7)),
            ("/v1/live/stateful_messages/events/od:match:1/initiate_request",
                c => c.PostEventStatefulRecoveryRequest("live", Match, 2, 7)),
        ];
        var expected = 0;

        foreach (var (path, call) in members)
        {
            foreach (var status in new[] { 202, 400, 401, 403, 404 })
            {
                var body = status == 202 ? string.Empty : Refused;
                api.Respond(path, new Reply(status, body));
                Assert.Equal((HttpStatusCode)status, await call(client).OrHang("the recovery call"));
                expected++;
                await observer.WaitForCountAsync(expected).OrHang("the result of " + status);
                var result = observer.Items[^1];

                Assert.True(result.Successful);
                Assert.Equal(string.Empty, result.Message);
                Assert.Equal((HttpStatusCode)status, result.ResponseCode);
                Assert.Equal(
                    status == 202
                        ? string.Empty
                        : Refused.Replace(RestTestSupport.Token, TokenMask.Token, StringComparison.Ordinal),
                    result.RawData);
                Assert.Null(result.Data);
                Assert.Null(result.Culture);
                Assert.Equal(typeof(object), result.GetType().GetGenericArguments()[0]);
            }
        }

        Assert.Equal(expected, observer.Items.Length);
        subscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public async Task ARefusedEventRecoveryPublishesItsBodyWithTheTokenMasked()
    {
        await using var api = await FakeRestServer.StartAsync().OrHang("the fake server");
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var client = Client(transport, settings, results);
        var observer = new ResultObserver();
        var subscription = client.SubscribeForClass<IRequestResult<object>>().Subscribe(observer);
        (string Path, Func<ApiClient, Task<HttpStatusCode>> Call)[] members =
        [
            ("/v1/pre/odds/events/od:match:1/initiate_request",
                c => c.PostEventRecoveryRequest("pre", Match, 1, 7)),
            ("/v1/live/stateful_messages/events/od:match:1/initiate_request",
                c => c.PostEventStatefulRecoveryRequest("live", Match, 2, 7)),
        ];
        var forms = new[]
        {
            RestTestSupport.Token,
            string.Concat(RestTestSupport.Token.Select(c => $"%{(int)c:X2}")),
            string.Concat(RestTestSupport.Token.Select(c => $"&#{(int)c};")),
        };
        var expected = 0;

        foreach (var (path, call) in members)
        {
            foreach (var form in forms)
            {
                var body = "<response response_code=\"FORBIDDEN\"><message>refused " + form + "</message></response>";
                api.Respond(path, new Reply(403, body));
                Assert.Equal(HttpStatusCode.Forbidden, await call(client).OrHang("the recovery call"));
                expected++;
                await observer.WaitForCountAsync(expected).OrHang("the result of the refused recovery");
                var result = Assert.IsType<RequestResult<object>>(observer.Items[^1]);

                Assert.Equal(HttpStatusCode.Forbidden, result.ResponseCode);
                Assert.Equal(
                    "<response response_code=\"FORBIDDEN\"><message>refused " + TokenMask.Token + "</message></response>",
                    result.RawData);
                Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(body), result.BodyBytes);
                Assert.Null(result.Data);
                Assert.Null(result.Culture);
            }
        }

        Assert.Equal(expected, observer.Items.Length);
        subscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public async Task AnAcceptedEventRecoveryPublishesTheTokenAsItCame()
    {
        await using var api = await FakeRestServer.StartAsync().OrHang("the fake server");
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var client = Client(transport, settings, results);
        var observer = new ResultObserver();
        var subscription = client.SubscribeForClass<IRequestResult<object>>().Subscribe(observer);
        (string Path, Func<ApiClient, Task<HttpStatusCode>> Call)[] members =
        [
            ("/v1/pre/odds/events/od:match:1/initiate_request",
                c => c.PostEventRecoveryRequest("pre", Match, 1, 7)),
            ("/v1/live/stateful_messages/events/od:match:1/initiate_request",
                c => c.PostEventStatefulRecoveryRequest("live", Match, 2, 7)),
        ];
        var expected = 0;

        foreach (var (path, call) in members)
        {
            foreach (var status in new[] { 200, 202, 299 })
            {
                var body = "<accepted>" + RestTestSupport.Token + "</accepted>";
                api.Respond(path, new Reply(status, body));
                Assert.Equal((HttpStatusCode)status, await call(client).OrHang("the recovery call"));
                expected++;
                await observer.WaitForCountAsync(expected).OrHang("the result of " + status);
                var result = Assert.IsType<RequestResult<object>>(observer.Items[^1]);

                Assert.Equal((HttpStatusCode)status, result.ResponseCode);
                Assert.Equal(body, result.RawData);
                Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(body), result.BodyBytes);
                Assert.Null(result.Data);
                Assert.Null(result.Culture);
            }
        }

        Assert.Equal(expected, observer.Items.Length);
        subscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Theory]
    [InlineData(199)]
    [InlineData(200)]
    [InlineData(299)]
    [InlineData(300)]
    public async Task TheTokenIsMaskedOnlyOutsideTheSuccessStatuses(int status)
    {
        var body = "<response>" + RestTestSupport.Token + "</response>";
        var handler = new StubHandler((_, _) => Task.FromResult(
            new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/xml"),
            }));
        var settings = RestTestSupport.Settings("api.invalid");
        using var transport = RestTestSupport.TransportWith(settings, handler);
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var client = Client(transport, settings, results);
        var observer = new ResultObserver();
        var subscription = client.SubscribeForClass<IRequestResult<object>>().Subscribe(observer);

        Assert.Equal(
            (HttpStatusCode)status,
            await client.PostEventRecoveryRequest("pre", Match, 1, 7).OrHang("the recovery call"));
        await observer.WaitForCountAsync(1).OrHang("the result");
        var result = Assert.IsType<RequestResult<object>>(observer.Items[^1]);

        var expected = status is >= 200 and <= 299
            ? body
            : "<response>" + TokenMask.Token + "</response>";
        Assert.Equal((HttpStatusCode)status, result.ResponseCode);
        Assert.Equal(expected, result.RawData);
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(body), result.BodyBytes);
        subscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public async Task AnEventRecoveryWithoutAStatusPublishesNothing()
    {
        var calls = 0;
        var handler = new StubHandler((_, _) =>
        {
            if (Interlocked.Increment(ref calls) <= 3)
                return Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
        });
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings("api.invalid", TimeSpan.FromSeconds(5));
        using var transport = RestTestSupport.TransportWith(settings, handler, clock);
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var client = Client(transport, settings, results);
        var observer = new ResultObserver();
        var subscription = client.SubscribeForClass<IRequestResult<object>>().Subscribe(observer);

        var failed = client.PostEventRecoveryRequest("pre", Match, 1, 7);
        await AdvancePauseAsync(clock, 1);
        await AdvancePauseAsync(clock, 2);
        var failure = await Assert.ThrowsAsync<CommunicationException>(() => failed.OrHang("the failed recovery"));
        Assert.Equal((HttpStatusCode)0, failure.ResponseCode);

        await client.PostEventRecoveryRequest("pre", Match, 2, 7).OrHang("the recovery call");
        await observer.WaitForCountAsync(1).OrHang("the successful result");
        Assert.Equal(1, observer.Count);
        Assert.Equal(HttpStatusCode.Accepted, observer.Items[0].ResponseCode);
        subscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public async Task ACallThatThrowsPublishesNothing()
    {
        await using var api = await FakeRestServer.StartAsync().OrHang("the fake server");
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var client = Client(transport, settings, results);
        var observer = new ResultObserver();
        var subscription = client.SubscribeForClass<IRequestResult<object>>().Subscribe(observer);

        api.Respond("/v1/descriptions/void_reasons", new Reply(404, Refused));
        await Assert.ThrowsAsync<CommunicationException>(
            () => client.GetMarketVoidReasonsAsync().OrHang("the refused call"));
        api.Respond("/v1/descriptions/void_reasons", new Reply(200, NoVoidReasons));
        await client.GetMarketVoidReasonsAsync().OrHang("the successful call");
        await observer.WaitForCountAsync(1).OrHang("the successful result");
        Assert.Equal(1, observer.Count);
        Assert.Equal(NoVoidReasons, observer.Items[0].RawData);
        Assert.Equal(typeof(void_reasons), observer.Items[0].GetType().GetGenericArguments()[0]);

        const string missingPart = "<competitor_profile><players/></competitor_profile>";
        api.Respond("/v1/sports/en/competitors/od:competitor:3/profile", new Reply(200, missingPart));
        Assert.Throws<CommunicationException>(
            () => client.GetCompetitorProfile(new URN("od:competitor:3"), En));
        var competitor = Fixtures.Read("rest/competitor/competitor_profile.xml");
        api.Respond("/v1/sports/en/competitors/od:competitor:3/profile", new Reply(200, competitor));
        client.GetCompetitorProfile(new URN("od:competitor:3"), En);
        await observer.WaitForCountAsync(2).OrHang("the second successful result");
        Assert.Equal(2, observer.Count);
        Assert.Equal(competitor, observer.Items[1].RawData);
        Assert.Equal(typeof(competitorProfileEndpoint), observer.Items[1].GetType().GetGenericArguments()[0]);
        subscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public async Task WithNoSubscriberNothingIsKeptAndNoThreadStarts()
    {
        await using var api = await FakeRestServer.StartAsync().OrHang("the fake server");
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var client = Client(transport, settings, results);

        await client.GetWhoAmIAsync(CancellationToken.None).OrHang("GetWhoAmIAsync");
        await client.PostReplayClear(7).OrHang("PostReplayClear");
        Assert.False(results.HasThread);
        Assert.Equal(0, results.Dropped);

        var observer = new ResultObserver();
        var subscription = client.SubscribeForClass<IRequestResult<object>>().Subscribe(observer);
        await client.GetWhoAmIAsync(CancellationToken.None).OrHang("GetWhoAmIAsync");
        await observer.WaitForCountAsync(1).OrHang("the result after subscribing");
        Assert.True(results.HasThread);
        Assert.Equal(1, observer.Count);
        Assert.Equal(typeof(bookmakerDetail), observer.Items[0].GetType().GetGenericArguments()[0]);
        subscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    [Fact]
    public async Task TheBodyBytesAreCountedAsTheyWereReadAndTheTextHasNoByteOrderMark()
    {
        await using var api = await FakeRestServer.StartAsync().OrHang("the fake server");
        const string body = "<void_reasons response_code=\"OK\">"
            + "<void_reason id=\"1\" name=\"NOT_PLAYED\" description=\"Mätch\"/></void_reasons>";
        api.Respond("/v1/descriptions/void_reasons", new Reply(200, "\uFEFF" + body));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var client = Client(transport, settings, results);
        var observer = new ResultObserver();
        var subscription = client.SubscribeForClass<IRequestResult<object>>().Subscribe(observer);

        await client.GetMarketVoidReasonsAsync().OrHang("GetMarketVoidReasonsAsync");
        await observer.WaitForCountAsync(1).OrHang("the result");

        var result = Assert.IsType<RequestResult<void_reasons>>(observer.Items[0]);
        Assert.Equal(body, result.RawData);
        Assert.NotEqual(result.RawData.Length, result.BodyBytes);
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount("\uFEFF" + body), result.BodyBytes);
        subscription.Dispose();
        results.Dispose();
        await results.Ended.OrHang("the stream end");
    }

    private static ResultRow[] ResultRows() =>
    [
        new("GetSports", c => c.GetSports(En), typeof(sportsEndpoint), En,
            Fixtures.Read("rest/sports/sports.xml"), HttpStatusCode.OK),
        new("GetTournaments",
            c =>
            {
                c.GetTournaments(new URN("od:sport:1"), En);
                return Task.CompletedTask;
            },
            typeof(sportTournaments), En, Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml"),
            HttpStatusCode.OK),
        new("GetMarketDescriptionsAsync", c => c.GetMarketDescriptionsAsync(En), typeof(market_descriptions), null,
            Fixtures.Read("rest/markets/market_descriptions.xml"), HttpStatusCode.OK),
        new("GetMarketDescriptionsWithDynamicOutcomesAsync",
            c => c.GetMarketDescriptionsWithDynamicOutcomesAsync(534, "v1", En), typeof(market_descriptions), null,
            Fixtures.Read("rest/markets/market_descriptions.xml"), HttpStatusCode.OK),
        new("PostEventRecoveryRequest", c => c.PostEventRecoveryRequest("pre", Match, 1, 7), typeof(object), null,
            string.Empty, HttpStatusCode.Accepted),
        new("GetMarketVoidReasonsAsync", c => c.GetMarketVoidReasonsAsync(), typeof(void_reasons), null,
            Fixtures.Read("rest/void_reasons/void_reasons.xml"), HttpStatusCode.OK),
        new("PostEventStatefulRecoveryRequest",
            c => c.PostEventStatefulRecoveryRequest("live", Match, 2, 7), typeof(object), null, string.Empty,
            HttpStatusCode.Accepted),
        new("PostRecoveryRequest", c => c.PostRecoveryRequest("pre", 3, 7), typeof(object), null, string.Empty,
            HttpStatusCode.Accepted),
        new("GetTournament",
            c =>
            {
                c.GetTournament(new URN("od:tournament:2"), En);
                return Task.CompletedTask;
            },
            typeof(tournamentInfo), En, Fixtures.Read("rest/tournament_info/tournament_info.xml"),
            HttpStatusCode.OK),
        new("GetCompetitorProfile",
            c =>
            {
                c.GetCompetitorProfile(new URN("od:competitor:3"), En);
                return Task.CompletedTask;
            },
            typeof(competitorProfileEndpoint), En, Fixtures.Read("rest/competitor/competitor_profile.xml"),
            HttpStatusCode.OK),
        new("GetCompetitorProfileWithPlayers",
            c =>
            {
                c.GetCompetitorProfileWithPlayers(new URN("od:competitor:3"), En);
                return Task.CompletedTask;
            },
            typeof(competitorProfileEndpoint), En, Fixtures.Read("rest/competitor/competitor_profile.xml"),
            HttpStatusCode.OK),
        new("GetPlayerProfile",
            c =>
            {
                c.GetPlayerProfile(new URN("od:player:4"), En);
                return Task.CompletedTask;
            },
            typeof(playerProfileEndpoint), En, Fixtures.Read("rest/player/player_profile.xml"),
            HttpStatusCode.OK),
        new("GetMatchSummary",
            c =>
            {
#pragma warning disable VSTHRD103 // The synchronous member is under test.
                c.GetMatchSummary(Match, En);
#pragma warning restore VSTHRD103
                return Task.CompletedTask;
            },
            typeof(matchSummaryEndpoint), En, Fixtures.Read("rest/match_summary/match_summary.xml"),
            HttpStatusCode.OK),
        new("GetFixture",
            c =>
            {
                c.GetFixture(Match, En);
                return Task.CompletedTask;
            },
            typeof(fixturesEndpoint), En, Fixtures.Read("rest/fixtures_fixture/fixtures_fixture.xml"),
            HttpStatusCode.OK),
        new("GetMatchStatusDescriptions",
            c =>
            {
                c.GetMatchStatusDescriptions(En);
                return Task.CompletedTask;
            },
            typeof(match_status_descriptions), En, Fixtures.Read("rest/match_status/match_status_descriptions.xml"),
            HttpStatusCode.OK),
        new("GetLiveMatches",
            c =>
            {
                c.GetLiveMatches(En);
                return Task.CompletedTask;
            },
            typeof(scheduleEndpoint), En, Fixtures.Read("rest/schedule/schedule.xml"), HttpStatusCode.OK),
        new("GetMatches",
            c =>
            {
                c.GetMatches(new DateTime(2026, 9, 30), En);
                return Task.CompletedTask;
            },
            typeof(scheduleEndpoint), En, Fixtures.Read("rest/schedule/schedule.xml"), HttpStatusCode.OK),
        new("GetSchedule",
            c =>
            {
                c.GetSchedule(0, 10, En);
                return Task.CompletedTask;
            },
            typeof(scheduleEndpoint), En, Fixtures.Read("rest/schedule/schedule.xml"), HttpStatusCode.OK),
        new("GetFixtureChanges",
            c =>
            {
                c.GetFixtureChanges(En);
                return Task.CompletedTask;
            },
            typeof(fixtureChangesEndpoint), En, Fixtures.Read("rest/fixture_changes/fixture_changes.xml"),
            HttpStatusCode.OK),
        new("PostReplayClear", c => c.PostReplayClear(7), typeof(object), null, string.Empty,
            HttpStatusCode.Accepted),
        new("PostReplayStop", c => c.PostReplayStop(7), typeof(object), null, string.Empty,
            HttpStatusCode.Accepted),
        new("GetReplaySetContent", c => c.GetReplaySetContent(7), typeof(replayEndpoint), null,
            Fixtures.Read("rest/replay_content/replay_set_content.xml"), HttpStatusCode.OK),
        new("PutReplayEvent", c => c.PutReplayEvent(Match, 7), typeof(object), null, string.Empty,
            HttpStatusCode.Accepted),
        new("DeleteReplayEvent", c => c.DeleteReplayEvent(Match, 7), typeof(object), null, string.Empty,
            HttpStatusCode.Accepted),
        new("GetStatusOfReplay", c => c.GetStatusOfReplay(), typeof(replayStatusEndpoint), null,
            Fixtures.Read("rest/replay_status/player_status.xml"), HttpStatusCode.OK),
        new("PostReplayStart", c => c.PostReplayStart(7), typeof(object), null, string.Empty,
            HttpStatusCode.Accepted),
        new("GetProducersAsync", c => c.GetProducersAsync(CancellationToken.None), typeof(producers), null,
            Fixtures.Read("rest/producers/producers.xml"), HttpStatusCode.OK),
        new("GetWhoAmIAsync", c => c.GetWhoAmIAsync(CancellationToken.None), typeof(bookmakerDetail), null,
            Fixtures.Read("rest/whoami/bookmaker_details.xml"), HttpStatusCode.OK),
        new("GetHeroesAsync", c => c.GetHeroesAsync(CancellationToken.None), typeof(heroes), null,
            Fixtures.Read("rest/heroes/heroes.xml"), HttpStatusCode.OK),
        new("GetMatchSummaryAsync",
            c => c.GetMatchSummaryAsync(Match, En, CancellationToken.None), typeof(matchSummaryEndpoint), En,
            Fixtures.Read("rest/match_summary/match_summary.xml"), HttpStatusCode.OK),
    ];

    private sealed record ResultRow(
        string Name,
        Func<ApiClient, Task> Call,
        Type DataType,
        CultureInfo? Culture,
        string RawData,
        HttpStatusCode ResponseCode);

    private sealed class ResultObserver : IObserver<IRequestResult<object>>
    {
        private readonly object _lock = new();
        private readonly List<IRequestResult<object>> _items = new();
        private readonly List<(int Count, TaskCompletionSource Signal)> _waiters = new();
        private int _completed;
        private int _errors;

        internal IRequestResult<object>[] Items
        {
            get
            {
                lock (_lock)
                    return _items.ToArray();
            }
        }

        internal int Count
        {
            get
            {
                lock (_lock)
                    return _items.Count;
            }
        }

        internal int Completed => Volatile.Read(ref _completed);

        internal int Errors => Volatile.Read(ref _errors);

        internal Task WaitForCountAsync(int count)
        {
            lock (_lock)
            {
                if (_items.Count >= count)
                    return Task.CompletedTask;
                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, signal));
                return signal.Task;
            }
        }

        public void OnNext(IRequestResult<object> value)
        {
            lock (_lock)
            {
                _items.Add(value);
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Count <= _items.Count)
                    {
                        _waiters[i].Signal.TrySetResult();
                        _waiters.RemoveAt(i);
                    }
                }
            }
        }

        public void OnError(Exception error) => Interlocked.Increment(ref _errors);

        public void OnCompleted() => Interlocked.Increment(ref _completed);
    }
}
