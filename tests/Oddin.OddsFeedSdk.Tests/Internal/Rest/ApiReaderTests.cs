using System.Net;
using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Internal.Xml;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

/// <summary>The reader above the transport: what it decodes, records and throws.</summary>
public class ApiReaderTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);

    private const string Summary = "/sports/en/sport_events/od:match:1/summary";
    private const string Whoami = "/users/whoami";
    private const string Producers = "/descriptions/producers";
    private const string Heroes = "/descriptions/heroes";
    private const string VoidReasons = "/descriptions/void_reasons";
    private const string ReplayStop = "/replay/stop";
    private const string ReplayClear = "/replay/clear";
    private const string Secret = "s3cr3t+tok=en";
    private const string Token = "test-token";

    private static readonly string EncodedSecret = Uri.EscapeDataString(Secret);

    [Fact]
    public async Task AnApiErrorGivesTheExceptionItsMessageAsInZeroZeroX()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Summary), new Reply(404, Fixtures.Read("rest/error/not_found.xml")));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var last = new LastSuccess();
        var reader = new ApiReader(transport, settings, last);

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<matchSummaryEndpoint>(Pool.Data, Summary, CancellationToken.None).OrHang("the call"));

        Assert.Equal("ERROR. Invalid market ID.. Not Found - Invalid market ID.. Not Found", failure.Message);
        Assert.Equal(HttpStatusCode.NotFound, failure.ResponseCode);
        Assert.Equal("https://" + api.ApiHost + RestTestSupport.Route(Summary), failure.Url);
        Assert.Contains("ERROR. Invalid market ID.. Not Found", failure.Response, StringComparison.Ordinal);
        Assert.Null(failure.InnerException);
        Assert.Equal(0, last.AtMono);
        Assert.Single(api.Requests());
    }

    [Fact]
    public async Task TheHeroesAndTheVoidReasonsAnsweredWithACodeThatIsNotOkFailAsTheOtherListsDo()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(Heroes),
            new Reply(200, "<heroes response_code=\"SERVICE_UNAVAILABLE\"><hero id=\"1\" name=\"Axe\" key=\"axe\"/></heroes>"));
        api.Respond(
            RestTestSupport.Route(VoidReasons),
            new Reply(200, "<void_reasons response_code=\"SERVICE_UNAVAILABLE\"><void_reason id=\"1\" name=\"NOT_PLAYED\"/></void_reasons>"));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var last = new LastSuccess();
        var reader = new ApiReader(transport, settings, last);

        var heroes = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<heroes>(Pool.Catalog, Heroes, CancellationToken.None).OrHang("the call"));
        Assert.Equal("Not acceptable response code from API: SERVICE_UNAVAILABLE", heroes.Message);

        var voidReasons = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<void_reasons>(Pool.Catalog, VoidReasons, CancellationToken.None).OrHang("the call"));
        Assert.Equal("Not acceptable response code from API: SERVICE_UNAVAILABLE", voidReasons.Message);
        Assert.Equal(0, last.AtMono);
    }

    [Fact]
    public async Task AnAnswerThatIsNotOkOrNotReadableFails()
    {
        await using var api = await FakeRestServer.StartAsync();
        var producers = Fixtures.Read("rest/producers/producers.xml")
            .Replace("response_code=\"OK\"", "response_code=\"FORBIDDEN\"", StringComparison.Ordinal);
        api.Respond(RestTestSupport.Route(Producers), new Reply(200, producers));
        api.Respond(RestTestSupport.Route(Summary), new Reply(200, "<match_summary"));
        var settings = RestTestSupport.Settings(api.ApiHost, accessToken: Token);
        using var transport = RestTestSupport.Transport(settings);
        var last = new LastSuccess();
        var reader = new ApiReader(transport, settings, last);

        var forbidden = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<producers>(Pool.Catalog, Producers, CancellationToken.None).OrHang("the call"));
        Assert.Equal("Not acceptable response code from API: FORBIDDEN", forbidden.Message);

        var unreadable = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<matchSummaryEndpoint>(Pool.Data, Summary, CancellationToken.None).OrHang("the call"));
        Assert.Contains("could not be read", unreadable.Message, StringComparison.Ordinal);
        Assert.IsType<DecodeException>(unreadable.InnerException);
        Assert.Equal(0, last.AtMono);
    }

    [Fact]
    public async Task TheLastSuccessIsRecordedOnEveryKindOfSuccessAtTheEndOfTheAttempt()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(Whoami),
            new Reply(503, string.Empty),
            new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")));
        api.Respond(RestTestSupport.Route(ReplayStop), new Reply(503, string.Empty), new Reply(202, string.Empty));
        api.Respond(RestTestSupport.Route(ReplayClear), new Reply(503, string.Empty), new Reply(200, string.Empty));
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings, clock);
        var last = new LastSuccess();
        var reader = new ApiReader(transport, settings, last);

        var read = reader.GetAsync<bookmakerDetail>(Pool.Producer, Whoami, CancellationToken.None);
        clock.Advance(await clock.WaitForTimerAsync(1).OrHang("the read pause"));
        await read.OrHang("the read");
        Assert.Equal(clock.GetUtcNow().ToUnixTimeMilliseconds(), last.AtMono);

        var send = reader.SendAsync(HttpMethod.Post, Pool.Data, ReplayStop, true, CancellationToken.None);
        clock.Advance(await clock.WaitForTimerAsync(3).OrHang("the send pause"));
        await send.OrHang("the send");
        Assert.Equal(clock.GetUtcNow().ToUnixTimeMilliseconds(), last.AtMono);

        var status = reader.SendForStatusAsync(HttpMethod.Post, Pool.Data, ReplayClear, true, CancellationToken.None);
        clock.Advance(await clock.WaitForTimerAsync(5).OrHang("the status pause"));
        Assert.Equal(200, (await status.OrHang("the status")).Status);
        Assert.Equal(clock.GetUtcNow().ToUnixTimeMilliseconds(), last.AtMono);
    }

    [Fact]
    public async Task TheLastSuccessIsNotRecordedForABadCodeAnUnreadableBodyOrAFailure()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Producers), new Reply(200, "<producers response_code=\"FORBIDDEN\"/>"));
        api.Respond(RestTestSupport.Route(Summary), new Reply(200, "<match_summary"));
        api.Respond(RestTestSupport.Route(Whoami), new Reply(404, "<response response_code=\"NOT_FOUND\"/>"));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var last = new LastSuccess();
        var reader = new ApiReader(transport, settings, last);

        await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<producers>(Pool.Catalog, Producers, CancellationToken.None).OrHang("the call"));
        Assert.Equal(0, last.AtMono);

        await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<matchSummaryEndpoint>(Pool.Data, Summary, CancellationToken.None).OrHang("the call"));
        Assert.Equal(0, last.AtMono);

        await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<bookmakerDetail>(Pool.Catalog, Whoami, CancellationToken.None).OrHang("the call"));
        Assert.Equal(0, last.AtMono);
    }

    [Fact]
    public async Task ACallCancelledBeforeItIsSentThrowsWithTheCallersToken()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(
            () => reader.GetAsync<producers>(Pool.Catalog, Producers, cancellation.Token).OrHang("the call"));

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Empty(api.Requests());
    }

    [Fact]
    public async Task ACallCancelledInTheBodyThrowsWithTheCallersToken()
    {
        await using var api = await FakeRestServer.StartAsync();
        var handler = new SignalingHandler(RestTestSupport.FakeHandler());
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10));
        using var transport = RestTestSupport.TransportWith(settings, handler, new FakeTimeProvider(Start));
        var reader = new ApiReader(transport, settings, new LastSuccess());
        api.Respond(
            RestTestSupport.Route(Summary),
            new Reply(200, Fixtures.Read("rest/match_summary/match_summary.xml")).StallingMidBody());
        using var cancellation = new CancellationTokenSource();
        try
        {
            var call = reader.GetAsync<matchSummaryEndpoint>(Pool.Data, Summary, cancellation.Token);
            await api.AwaitRequestAsync("GET", RestTestSupport.Route(Summary));
            await handler.WaitForBodyReadsAsync(1).OrHang("the body read");
            await cancellation.CancelAsync();

            var failure = await Assert.ThrowsAsync<OperationCanceledException>(
                () => call.OrHang("the cancelled call"));
            Assert.Equal(cancellation.Token, failure.CancellationToken);
        }
        finally
        {
            api.ReleaseStalls();
        }
    }

    [Fact]
    public async Task ACallCancelledInThePauseAfterARateLimitThrowsWithTheCallersToken()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(429, string.Empty).WithHeader("Retry-After", "5"));
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10));
        using var transport = RestTestSupport.Transport(settings, clock);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        using var cancellation = new CancellationTokenSource();

        var call = reader.SendAsync(HttpMethod.Get, Pool.Producer, Whoami, true, cancellation.Token);
        await api.AwaitRequestAsync("GET", RestTestSupport.Route(Whoami));
        await clock.WaitForTimerAsync(1).OrHang("the pause");
        await cancellation.CancelAsync();

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(
            () => call.OrHang("the cancelled call"));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Single(api.Requests());
    }

    [Fact]
    public async Task ATransportDisposedWhileCallsWaitThrowsObjectDisposed()
    {
        await using var api = await FakeRestServer.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
            request.Path == RestTestSupport.Route(Whoami)
                ? new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")).After(release.Task)
                : null);
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(20));
        var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        try
        {
            var first = reader.GetAsync<bookmakerDetail>(Pool.Producer, Whoami, CancellationToken.None);
            var second = reader.GetAsync<bookmakerDetail>(Pool.Producer, Whoami, CancellationToken.None);
            await api.AwaitRequestsAsync("GET", RestTestSupport.Route(Whoami), 2);
            var waiting = reader.GetAsync<bookmakerDetail>(Pool.Producer, Whoami, CancellationToken.None);
            transport.Dispose();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting.OrHang("the waiting call"));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => first.OrHang("the first call"));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => second.OrHang("the second call"));
        }
        finally
        {
            release.TrySetResult();
            transport.Dispose();
        }
    }

    [Fact]
    public async Task TheDeadlineThrowsCommunicationException()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Summary), new Reply(200, string.Empty).NeverComes());
        var clock = new FakeTimeProvider(Start);
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromMilliseconds(800));
        using var transport = RestTestSupport.Transport(settings, clock);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var call = reader.GetAsync<matchSummaryEndpoint>(Pool.Data, Summary, CancellationToken.None);
        await api.AwaitRequestAsync("GET", RestTestSupport.Route(Summary));
        clock.Advance(TimeSpan.FromMilliseconds(800));

        var failure = await Assert.ThrowsAsync<CommunicationException>(() => call.OrHang("the timed out call"));
        Assert.Contains("Failed to get data: GET ", failure.Message, StringComparison.Ordinal);
        Assert.Contains("not done within 800 ms, waiting for the answer", failure.Message, StringComparison.Ordinal);
        Assert.Equal((HttpStatusCode)0, failure.ResponseCode);
        Assert.Equal("https://" + api.ApiHost + RestTestSupport.Route(Summary), failure.Url);
        Assert.Equal(string.Empty, failure.Response);
        Assert.NotNull(failure.InnerException);
    }

    [Fact]
    public async Task NoAnswerAtAllThrowsCommunicationException()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ReplayStop), new Reply(200, string.Empty).ClosesBeforeStatus());
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.SendAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, CancellationToken.None).OrHang("the call"));

        Assert.StartsWith(
            "Failed to post data: POST https://" + api.ApiHost + RestTestSupport.Route(ReplayStop) + ": ",
            failure.Message,
            StringComparison.Ordinal);
        Assert.Equal((HttpStatusCode)0, failure.ResponseCode);
        Assert.Equal("https://" + api.ApiHost + RestTestSupport.Route(ReplayStop), failure.Url);
        Assert.Equal(string.Empty, failure.Response);
        Assert.NotNull(failure.InnerException);
    }

    [Theory]
    [InlineData("<response response_code=\"NOT_FOUND\"><message>only message</message></response>", "only message")]
    [InlineData("<response response_code=\"NOT_FOUND\"><action>only action</action></response>", "only action")]
    [InlineData("<response response_code=\"NOT_FOUND\"><message>m</message><action>a</action></response>", "m - a")]
    [InlineData("<response response_code=\"NOT_FOUND\"><message>   </message><action>only action</action></response>", "only action")]
    [InlineData("<response response_code=\"NOT_FOUND\"><message>only message</message><action>  </action></response>", "only message")]
    public async Task AnErrorResponseGivesTheExceptionItsMessage(string body, string expected)
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(404, body));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<bookmakerDetail>(Pool.Catalog, Whoami, CancellationToken.None).OrHang("the call"));

        Assert.Equal(expected, failure.Message);
        Assert.Equal(HttpStatusCode.NotFound, failure.ResponseCode);
        Assert.Equal(body, failure.Response);
    }

    [Theory]
    [InlineData("<response response_code=\"NOT_FOUND\"/>")]
    [InlineData("<response response_code=\"NOT_FOUND\"><message>  </message><action> </action></response>")]
    [InlineData("Not Found")]
    [InlineData("")]
    public async Task AnErrorWithoutMessageOrActionFallsBackToTheFailureText(string body)
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(404, body));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<bookmakerDetail>(Pool.Catalog, Whoami, CancellationToken.None).OrHang("the call"));

        Assert.StartsWith(
            "Failed to get data: GET https://" + api.ApiHost + RestTestSupport.Route(Whoami) + ": answered 404",
            failure.Message,
            StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, failure.ResponseCode);
        Assert.Equal(body, failure.Response);
    }

    [Fact]
    public async Task AnErrorBodyOfASuccessThatBrokeOffIsNotItsMessage()
    {
        await using var api = await FakeRestServer.StartAsync();
        var body = "<response response_code=\"NOT_FOUND\"><message>m</message><action>a</action></response>"
            + new string(' ', 200);
        api.Respond(RestTestSupport.Route(Whoami), new Reply(200, body).CutOffMidBody());
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings(api.ApiHost, accessToken: Token);
        using var transport = RestTestSupport.Transport(settings, clock);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var call = reader.GetAsync<bookmakerDetail>(Pool.Catalog, Whoami, CancellationToken.None);
        clock.Advance(await clock.WaitForTimerAsync(1).OrHang("the first pause"));
        clock.Advance(await clock.WaitForTimerAsync(2).OrHang("the second pause"));
        var failure = await Assert.ThrowsAsync<CommunicationException>(() => call.OrHang("the call"));

        Assert.StartsWith("Failed to get data: GET ", failure.Message, StringComparison.Ordinal);
        Assert.Contains("gave up after 3 attempts", failure.Message, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, failure.ResponseCode);
        Assert.IsAssignableFrom<IOException>(failure.InnerException);
        Assert.Equal(3, api.Requests().Count);
    }

    [Fact]
    public async Task ARefusalWithAnErrorResponseCutInTheMiddleFallsBackToTheFailureText()
    {
        await using var api = await FakeRestServer.StartAsync();
        var body = "<response response_code=\"FORBIDDEN\"><action>whoami</action><message>token refused</message></response>";
        api.Respond(RestTestSupport.Route(Whoami), new Reply(403, body).CutOffMidBody());
        var settings = RestTestSupport.Settings(api.ApiHost, accessToken: Token);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<bookmakerDetail>(Pool.Catalog, Whoami, CancellationToken.None).OrHang("the call"));

        Assert.StartsWith("Failed to get data: GET ", failure.Message, StringComparison.Ordinal);
        Assert.Contains("answered 403", failure.Message, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, failure.ResponseCode);
        Assert.NotEmpty(failure.Response!);
        Assert.StartsWith(failure.Response!, body, StringComparison.Ordinal);
        Assert.IsAssignableFrom<IOException>(failure.InnerException);
    }

    [Theory]
    [InlineData("GET", "Failed to get data")]
    [InlineData("PUT", "Failed to put data")]
    [InlineData("DELETE", "Failed to delete data")]
    [InlineData("POST", "Failed to post data")]
    public async Task TheFailureTextNamesEachMethod(string methodName, string expected)
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ReplayStop), new Reply(500, "down"));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.SendAsync(new HttpMethod(methodName), Pool.Data, ReplayStop, false, CancellationToken.None).OrHang("the call"));

        Assert.StartsWith(
            expected + ": " + methodName + " https://" + api.ApiHost + RestTestSupport.Route(ReplayStop) + ": ",
            failure.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnreadableAnswerNamesTheUriAndKeepsTheDecodeException()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Summary), new Reply(200, "<match_summary"));
        var settings = RestTestSupport.Settings(api.ApiHost, accessToken: Token);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        var uri = "https://" + api.ApiHost + RestTestSupport.Route(Summary);

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<matchSummaryEndpoint>(Pool.Data, Summary, CancellationToken.None).OrHang("the call"));

        Assert.Equal("Failed to get data: the answer to " + uri + " could not be read", failure.Message);
        Assert.IsType<DecodeException>(failure.InnerException);
        Assert.NotNull(failure.InnerException!.InnerException);
        Assert.Equal((HttpStatusCode)200, failure.ResponseCode);
        Assert.Equal("<match_summary", failure.Response);
        Assert.Equal(uri, failure.Url);
    }

    [Theory]
    [InlineData("<producers response_code=\"FORBIDDEN\"/>", "FORBIDDEN")]
    [InlineData("<producers/>", "null")]
    [InlineData("<producers response_code=\"ok\"/>", "ok")]
    public async Task ACodeThatIsNotOkNamesTheCodeAndNullWhenItIsMissing(string body, string code)
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Producers), new Reply(200, body));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<producers>(Pool.Catalog, Producers, CancellationToken.None).OrHang("the call"));

        Assert.Equal("Not acceptable response code from API: " + code, failure.Message);
        Assert.Equal((HttpStatusCode)200, failure.ResponseCode);
        Assert.Null(failure.InnerException);
    }

    [Fact]
    public async Task TheUrlHasNoQueryAndTheResponseIsTheBodyAsUtf8()
    {
        await using var api = await FakeRestServer.StartAsync();
        var body = "<response response_code=\"NOT_FOUND\"><message>Ünïcødé</message><action>a</action></response>";
        api.Respond(RestTestSupport.Route(Whoami), new Reply(404, body));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<bookmakerDetail>(Pool.Catalog, Whoami + "?start=0&limit=100", CancellationToken.None).OrHang("the call"));

        Assert.Equal("https://" + api.ApiHost + RestTestSupport.Route(Whoami), failure.Url);
        Assert.DoesNotContain("?", failure.Url, StringComparison.Ordinal);
        Assert.Equal(body, failure.Response);
        Assert.Equal(HttpStatusCode.NotFound, failure.ResponseCode);
        Assert.Equal("Ünïcødé - a", failure.Message);
    }

    [Fact]
    public async Task TheResponseTextIsAtMostOneMebibyte()
    {
        await using var api = await FakeRestServer.StartAsync();
        var body = "<match_summary" + new string(' ', 1_500_000);
        api.Respond(RestTestSupport.Route(Summary), new Reply(200, body));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<matchSummaryEndpoint>(Pool.Data, Summary, CancellationToken.None).OrHang("the call"));

        Assert.Equal(1_048_576, ApiReader.MaxResponseText);
        Assert.NotNull(failure.Response);
        Assert.Equal(ApiReader.MaxResponseText, failure.Response.Length);
        Assert.Equal(body[..ApiReader.MaxResponseText], failure.Response);
    }

    [Fact]
    public async Task SendForStatusGivesTheStatusOfAnyAnswer()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(ReplayStop),
            new Reply(200, "ok"),
            new Reply(404, "missing"),
            new Reply(500, "down"));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var last = new LastSuccess();
        var reader = new ApiReader(transport, settings, last);

        Assert.Equal(
            200,
            (await reader.SendForStatusAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, CancellationToken.None).OrHang("the call")).Status);
        Assert.True(last.AtMono > 0);
        var afterSuccess = last.AtMono;

        Assert.Equal(
            404,
            (await reader.SendForStatusAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, CancellationToken.None).OrHang("the call")).Status);
        Assert.Equal(afterSuccess, last.AtMono);

        Assert.Equal(
            500,
            (await reader.SendForStatusAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, CancellationToken.None).OrHang("the call")).Status);
        Assert.Equal(afterSuccess, last.AtMono);
        Assert.Equal(3, api.Requests().Count);
    }

    [Fact]
    public async Task SendForStatusWithoutAnAnswerThrows()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ReplayStop), new Reply(200, string.Empty).ClosesBeforeStatus());
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.SendForStatusAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, CancellationToken.None).OrHang("the call"));

        Assert.Equal((HttpStatusCode)0, failure.ResponseCode);
        Assert.StartsWith("Failed to post data: POST ", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendForStatusCancelledThrowsWithTheCallersToken()
    {
        var settings = RestTestSupport.Settings("api.invalid");
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(
            () => reader.SendForStatusAsync(
                HttpMethod.Post,
                Pool.Data,
                ReplayStop,
                false,
                cancellation.Token).OrHang("the call"));

        Assert.Equal(cancellation.Token, failure.CancellationToken);
    }

    [Fact]
    public async Task SendForStatusClosedThrowsObjectDisposed()
    {
        var settings = RestTestSupport.Settings("api.invalid");
        var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        transport.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => reader.SendForStatusAsync(
                HttpMethod.Post,
                Pool.Data,
                ReplayStop,
                false,
                CancellationToken.None).OrHang("the call"));
    }

    [Fact]
    public async Task SendForStatusCancelledInTheBodyGivesTheStatus()
    {
        await using var api = await FakeRestServer.StartAsync();
        var handler = new SignalingHandler(RestTestSupport.FakeHandler());
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10));
        using var transport = RestTestSupport.TransportWith(settings, handler, new FakeTimeProvider(Start));
        var reader = new ApiReader(transport, settings, new LastSuccess());
        api.Respond(RestTestSupport.Route(ReplayStop), new Reply(403, "refused").StallingMidBody());
        using var cancellation = new CancellationTokenSource();
        try
        {
            var call = reader.SendForStatusAsync(
                HttpMethod.Post,
                Pool.Data,
                ReplayStop,
                false,
                cancellation.Token);
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(ReplayStop));
            await handler.WaitForBodyReadsAsync(1).OrHang("the body read");
            await cancellation.CancelAsync();

            Assert.Equal(403, (await call.OrHang("the cancelled call")).Status);
        }
        finally
        {
            api.ReleaseStalls();
        }
    }

    [Fact]
    public async Task SendForStatusClosedWhileTheBodyStallsGivesTheStatus()
    {
        await using var api = await FakeRestServer.StartAsync();
        var handler = new SignalingHandler(RestTestSupport.FakeHandler());
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10));
        var transport = RestTestSupport.TransportWith(settings, handler, new FakeTimeProvider(Start));
        var reader = new ApiReader(transport, settings, new LastSuccess());
        api.Respond(RestTestSupport.Route(ReplayStop), new Reply(403, "refused").StallingMidBody());
        try
        {
            var call = reader.SendForStatusAsync(
                HttpMethod.Post,
                Pool.Data,
                ReplayStop,
                false,
                CancellationToken.None);
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(ReplayStop));
            await handler.WaitForBodyReadsAsync(1).OrHang("the body read");
            transport.Dispose();

            Assert.Equal(403, (await call.OrHang("the closed call")).Status);
        }
        finally
        {
            api.ReleaseStalls();
            transport.Dispose();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendForStatusEndedInThePauseGivesTheStatus(bool cancels)
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ReplayStop), new Reply(429, "slow down"));
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings, clock);
        var last = new LastSuccess();
        var reader = new ApiReader(transport, settings, last);
        using var cancellation = new CancellationTokenSource();

        var call = reader.SendForStatusAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, cancellation.Token);
        await clock.WaitForTimerAsync(1).OrHang("the pause");
        if (cancels)
            await cancellation.CancelAsync();
        else
            transport.Dispose();

        Assert.Equal(429, (await call.OrHang("the ended call")).Status);
        Assert.Single(api.Requests());
        Assert.Equal(0, last.AtMono);
    }

    [Fact]
    public async Task SendForStatusWhoseRepeatGotNoAnswerThrows()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(ReplayStop),
            new Reply(429, "slow down"),
            new Reply(200, string.Empty).ClosesBeforeStatus());
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings, clock);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var call = reader.SendForStatusAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, CancellationToken.None);
        clock.Advance(await clock.WaitForTimerAsync(1).OrHang("the pause"));

        var failure = await Assert.ThrowsAsync<CommunicationException>(() => call.OrHang("the repeated call"));
        Assert.Equal((HttpStatusCode)0, failure.ResponseCode);
        Assert.Equal(2, api.Requests().Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWriteWhoseSuccessBrokeOffIsDoneAndNotRepeated(bool givesStatus)
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ReplayStop), new Reply(200, "<response response_code=\"OK\"/>").CutOffMidBody());
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var last = new LastSuccess();
        var reader = new ApiReader(transport, settings, last);

        if (givesStatus)
        {
            Assert.Equal(
                200,
                (await reader.SendForStatusAsync(HttpMethod.Post, Pool.Data, ReplayStop, true, CancellationToken.None)
                    .OrHang("the call")).Status);
        }
        else
        {
            await reader.SendAsync(HttpMethod.Post, Pool.Data, ReplayStop, true, CancellationToken.None)
                .OrHang("the call");
        }

        Assert.Single(api.Requests());
        Assert.True(last.AtMono > 0);
    }

    [Fact]
    public async Task AWriteCancelledInTheBodyOfItsSuccessIsDone()
    {
        await using var api = await FakeRestServer.StartAsync();
        var handler = new SignalingHandler(RestTestSupport.FakeHandler());
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10));
        using var transport = RestTestSupport.TransportWith(settings, handler, new FakeTimeProvider(Start));
        var last = new LastSuccess();
        var reader = new ApiReader(transport, settings, last);
        api.Respond(RestTestSupport.Route(ReplayStop), new Reply(200, "done").StallingMidBody());
        using var cancellation = new CancellationTokenSource();
        try
        {
            var call = reader.SendAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, cancellation.Token);
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(ReplayStop));
            await handler.WaitForBodyReadsAsync(1).OrHang("the body read");
            await cancellation.CancelAsync();

            await call.OrHang("the cancelled call");
            Assert.True(last.AtMono > 0);
        }
        finally
        {
            api.ReleaseStalls();
        }
    }

    [Fact]
    public async Task AReadGivesTheWholeAnswerWithAndWithoutACodeOfItsOwn()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")));
        api.Respond(RestTestSupport.Route(Summary), new Reply(200, Fixtures.Read("rest/match_summary/match_summary.xml")));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);

        var bookmaker = await new ApiReader(transport, settings, new LastSuccess())
            .GetAsync<bookmakerDetail>(Pool.Catalog, Whoami, CancellationToken.None).OrHang("the bookmaker");
        Assert.Equal("53", bookmaker.bookmaker_id);
        Assert.Equal("/oddinfeed/53", bookmaker.virtual_host);

        var last = new LastSuccess();
        var summary = await new ApiReader(transport, settings, last)
            .GetAsync<matchSummaryEndpoint>(Pool.Data, Summary, CancellationToken.None).OrHang("the summary");
        Assert.Equal("od:match:198314", summary.sport_event?.id);
        Assert.Equal("od:competitor:47214", summary.sport_event_status?.winner_id);
        Assert.True(last.AtMono > 0);
    }

    [Fact]
    public async Task AnErrorResponseGivesAPostFailureItsMessage()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(ReplayStop),
            new Reply(403, "<response response_code=\"FORBIDDEN\"><action>stop</action><message>not allowed</message></response>"));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.SendAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, CancellationToken.None).OrHang("the call"));

        Assert.Equal("not allowed - stop", failure.Message);
        Assert.Equal(HttpStatusCode.Forbidden, failure.ResponseCode);
    }

    [Fact]
    public async Task TheTokenIsMaskedInAnErrorResponseInTheUriAndInTheResponse()
    {
        await using var api = await FakeRestServer.StartAsync();
        var body = "<response response_code=\"NOT_FOUND\"><message>bad " + Secret + " and " + EncodedSecret
            + "</message><action>act " + Secret + "</action></response>";
        api.RespondWith(_ => new Reply(404, body));
        var settings = RestTestSupport.Settings(api.ApiHost, accessToken: Secret);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        var path = "/users/" + EncodedSecret + "/whoami?token=" + Secret;

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<bookmakerDetail>(Pool.Catalog, path, CancellationToken.None).OrHang("the call"));

        Assert.Equal(
            "bad <access token> and <access token> - act <access token>",
            failure.Message);
        Assert.DoesNotContain("?", failure.Url, StringComparison.Ordinal);
        AssertNoToken(failure, Secret);
    }

    [Fact]
    public async Task TheTokenIsMaskedInTheCode()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(Producers),
            new Reply(200, "<producers response_code=\"" + Secret + " " + EncodedSecret + "\"/>"));
        var settings = RestTestSupport.Settings(api.ApiHost, accessToken: Secret);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<producers>(Pool.Catalog, Producers, CancellationToken.None).OrHang("the call"));

        Assert.Equal(
            "Not acceptable response code from API: <access token> <access token>",
            failure.Message);
        AssertNoToken(failure, Secret);
    }

    [Fact]
    public async Task TheTokenIsMaskedInTheCauseOfAnUnreadableAnswer()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(Producers),
            new Reply(200, "<producers response_code=\"OK\"><producer id=\"" + Secret + "\"/></producers>"));
        var settings = RestTestSupport.Settings(api.ApiHost, accessToken: Secret);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<producers>(Pool.Catalog, Producers, CancellationToken.None).OrHang("the call"));

        Assert.IsType<MaskedException>(failure.InnerException);
        Assert.Contains("<access token>", failure.InnerException.Message, StringComparison.Ordinal);
        AssertNoToken(failure, Secret);
    }

    [Fact]
    public async Task TheTokenIsMaskedInALongReasonWhereverItStands()
    {
        // the mask knows only a whole token, so nothing may cut the reason before it
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost, accessToken: Token);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        var id = string.Concat(Enumerable.Repeat(Token + "-", 100));
        api.Respond(
            RestTestSupport.Route(Producers),
            new Reply(200, "<producers response_code=\"OK\"><producer id=\"" + id + "\"/></producers>"));

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<producers>(Pool.Catalog, Producers, CancellationToken.None).OrHang("the call"));

        Assert.DoesNotContain(Token[..^1], failure.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Token[..(Token.Length / 2)], failure.InnerException!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATokenThatXmlEscapesIsMaskedInTheResponse()
    {
        const string token = "s3cr3t&tok<en";
        await using var api = await FakeRestServer.StartAsync();
        api.RespondWith(_ => new Reply(
            403,
            "<response response_code=\"FORBIDDEN\"><message>s3cr3t&amp;tok&lt;en</message></response>"));
        var settings = RestTestSupport.Settings(api.ApiHost, accessToken: token);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<bookmakerDetail>(Pool.Catalog, Whoami, CancellationToken.None).OrHang("the call"));

        Assert.Equal("<access token>", failure.Message);
        Assert.Equal(
            "<response response_code=\"FORBIDDEN\"><message><access token></message></response>",
            failure.Response);
    }

    [Fact]
    public async Task TheTokenIsMaskedInTheInnerException()
    {
        var handler = new StubHandler((_, _) => Task.FromException<HttpResponseMessage>(
            new HttpRequestException("boom " + Secret + " " + EncodedSecret)));
        var settings = RestTestSupport.Settings("api.invalid", accessToken: Secret);
        using var transport = RestTestSupport.TransportWith(settings, handler);
        var reader = new ApiReader(transport, settings, new LastSuccess());

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.SendAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, CancellationToken.None).OrHang("the call"));

        Assert.NotNull(failure.InnerException);
        Assert.IsType<MaskedException>(failure.InnerException);
        AssertNoToken(failure, Secret);
    }

    [Fact]
    public async Task TheTokenIsMaskedInTheGenericFailureText()
    {
        await using var api = await FakeRestServer.StartAsync();
        var body = "down " + Secret + " " + EncodedSecret;
        api.Respond(RestTestSupport.Route(ReplayStop), new Reply(500, body));
        var settings = RestTestSupport.Settings(api.ApiHost, accessToken: Secret);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        var path = ReplayStop + "?token=" + Secret;

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.SendAsync(HttpMethod.Post, Pool.Data, path, false, CancellationToken.None).OrHang("the call"));

        Assert.StartsWith("Failed to post data: POST ", failure.Message, StringComparison.Ordinal);
        Assert.Contains("<access token>", failure.Message, StringComparison.Ordinal);
        AssertNoToken(failure, Secret);
    }

    [Fact]
    public async Task TheTokenIsMaskedInACancelledCall()
    {
        var settings = RestTestSupport.Settings("api.invalid", accessToken: Secret);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var path = ReplayStop + "?token=" + EncodedSecret;

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(
            () => reader.SendAsync(HttpMethod.Post, Pool.Data, path, false, cancellation.Token).OrHang("the call"));

        Assert.Contains("<access token>", failure.Message, StringComparison.Ordinal);
        AssertNoToken(failure, Secret);
    }

    [Fact]
    public async Task TheTokenIsMaskedInAClosedCall()
    {
        var settings = RestTestSupport.Settings("api.invalid", accessToken: Secret);
        var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        transport.Dispose();
        var path = ReplayStop + "?token=" + EncodedSecret;

        var failure = await Assert.ThrowsAsync<ObjectDisposedException>(
            () => reader.SendAsync(HttpMethod.Post, Pool.Data, path, false, CancellationToken.None).OrHang("the call"));

        Assert.Equal(nameof(Feed), failure.ObjectName);
        Assert.Contains("<access token>", failure.Message, StringComparison.Ordinal);
        AssertNoToken(failure, Secret);
    }

    [Fact]
    public async Task AnAddressOverTheLongestTextIsCutAndTheReasonAfterItStaysWhole()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        api.RespondWith(_ => new Reply(404, ""));
        Assert.Equal(512, Quoted.MaxTextLength);
        const string pathPrefix = "/users/";
        string prefix = "https://" + api.ApiHost + "/v1" + pathPrefix;
        string exact = prefix + new string('a', Quoted.MaxTextLength - prefix.Length);
        string longer = prefix + new string('a', Quoted.MaxTextLength - prefix.Length + 1);
        Assert.Equal(Quoted.MaxTextLength, exact.Length);
        Assert.Equal(Quoted.MaxTextLength + 1, longer.Length);

        var unchanged = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<bookmakerDetail>(
                Pool.Catalog, pathPrefix + exact[prefix.Length..], CancellationToken.None).OrHang("the exact call"));
        Assert.Equal("Failed to get data: GET " + exact + ": answered 404", unchanged.Message);

        var cut = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<bookmakerDetail>(
                Pool.Catalog, pathPrefix + longer[prefix.Length..], CancellationToken.None).OrHang("the longer call"));
        Assert.Equal(
            "Failed to get data: GET " + Quoted.Short(longer, Quoted.MaxTextLength) + ": answered 404",
            cut.Message);
        Assert.EndsWith(": answered 404", cut.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATokenAcrossTheCutOfAnAddressLeavesNoPartOfItself()
    {
        await using var api = await FakeRestServer.StartAsync();
        const string token = "QzXwVuTrSqPoNmLkJiHg";
        var settings = RestTestSupport.Settings(api.ApiHost, accessToken: token);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        api.RespondWith(_ => new Reply(404, ""));
        string path = PathWithTokenAcrossTheCut(api.ApiHost, "/users/", "", token);

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<bookmakerDetail>(Pool.Catalog, path, CancellationToken.None).OrHang("the call"));

        Assert.Contains(TokenMask.Token, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(token[..4], failure.Message, StringComparison.Ordinal);
        Assert.EndsWith(": answered 404", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATokenAcrossTheCutOfTheAddressOfAnUnreadableAnswerLeavesNoPartOfItself()
    {
        await using var api = await FakeRestServer.StartAsync();
        const string token = "QzXwVuTrSqPoNmLkJiHg";
        var settings = RestTestSupport.Settings(api.ApiHost, accessToken: token);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        api.RespondWith(_ => new Reply(200, "<match_summary"));
        string path = PathWithTokenAcrossTheCut(api.ApiHost, "/sports/en/sport_events/", "/summary", token);

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<matchSummaryEndpoint>(Pool.Data, path, CancellationToken.None).OrHang("the call"));

        Assert.Contains(TokenMask.Token, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(token[..4], failure.Message, StringComparison.Ordinal);
        Assert.EndsWith(" could not be read", failure.Message, StringComparison.Ordinal);
        Assert.IsType<DecodeException>(failure.InnerException);
    }

    [Fact]
    public async Task ATokenAcrossTheCutOfTheAddressOfAnAnswerWithoutThePartLeavesNoPartOfItself()
    {
        await using var api = await FakeRestServer.StartAsync();
        const string token = "QzXwVuTrSqPoNmLkJiHg";
        var settings = RestTestSupport.Settings(api.ApiHost, accessToken: token);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        api.RespondWith(_ => new Reply(200, "<competitor_profile><players/></competitor_profile>"));
        string path = PathWithTokenAcrossTheCut(api.ApiHost, "/sports/en/competitors/", "/profile", token);

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.ReadPartWithResultAsync<competitorProfileEndpoint, teamExtended>(
                Pool.Data, path, profile => profile.competitor, "competitor", CancellationToken.None).OrHang("the call"));

        Assert.Contains(TokenMask.Token, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(token[..4], failure.Message, StringComparison.Ordinal);
        Assert.EndsWith(" has no competitor", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A path whose address holds <paramref name="token"/> across position <see cref="Quoted.MaxTextLength"/>.
    /// </summary>
    private static string PathWithTokenAcrossTheCut(string apiHost, string pathPrefix, string suffix, string token)
    {
        string prefix = "https://" + apiHost + "/v1" + pathPrefix;
        string padding = new string('a', 497 - prefix.Length);
        string path = pathPrefix + padding + token + "tail" + suffix;
        string address = prefix + padding + token + "tail" + suffix;
        Assert.Equal(497, address.IndexOf(token, StringComparison.Ordinal));
        Assert.True(address.Length > Quoted.MaxTextLength);
        return path;
    }

    [Fact]
    public async Task TheAddressOfAnUnreadableAnswerIsCutAndTheReasonAfterItStaysWhole()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost, accessToken: Token);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        const string pathPrefix = "/sports/en/sport_events/";
        string prefix = "https://" + api.ApiHost + "/v1" + pathPrefix;
        string path = pathPrefix + new string('e', Quoted.MaxTextLength - prefix.Length + 10) + "/summary";
        string address = "https://" + api.ApiHost + "/v1" + path;
        Assert.True(address.Length > Quoted.MaxTextLength);
        api.RespondWith(_ => new Reply(200, "<match_summary"));

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.GetAsync<matchSummaryEndpoint>(Pool.Data, path, CancellationToken.None).OrHang("the call"));

        Assert.Equal(
            "Failed to get data: the answer to " + Quoted.Short(address, Quoted.MaxTextLength) + " could not be read",
            failure.Message);
        Assert.EndsWith(" could not be read", failure.Message, StringComparison.Ordinal);
        Assert.IsType<DecodeException>(failure.InnerException);
    }

    [Fact]
    public async Task TheAddressOfAnAnswerWithoutThePartIsCutAndTheReasonAfterItStaysWhole()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var reader = new ApiReader(transport, settings, new LastSuccess());
        const string pathPrefix = "/sports/en/competitors/";
        string prefix = "https://" + api.ApiHost + "/v1" + pathPrefix;
        string path = pathPrefix + new string('c', Quoted.MaxTextLength - prefix.Length + 10) + "/profile";
        string address = "https://" + api.ApiHost + "/v1" + path;
        Assert.True(address.Length > Quoted.MaxTextLength);
        api.RespondWith(_ => new Reply(200, "<competitor_profile><players/></competitor_profile>"));

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => reader.ReadPartWithResultAsync<competitorProfileEndpoint, teamExtended>(
                Pool.Data, path, profile => profile.competitor, "competitor", CancellationToken.None).OrHang("the call"));

        Assert.Equal(
            "Failed to get data: the answer to " + Quoted.Short(address, Quoted.MaxTextLength) + " has no competitor",
            failure.Message);
        Assert.EndsWith(" has no competitor", failure.Message, StringComparison.Ordinal);
    }

    private static void AssertNoToken(Exception exception, string token)
    {
        var encoded = Uri.EscapeDataString(token);
        var texts = new List<string> { exception.Message, exception.ToString() };
        if (exception is CommunicationException communication)
        {
            texts.Add(communication.Url ?? string.Empty);
            texts.Add(communication.Response ?? string.Empty);
            texts.Add(communication.ResponseCode.ToString());
            texts.Add(communication.ToString());
        }

        for (var inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            texts.Add(inner.Message);
            texts.Add(inner.ToString());
            texts.Add(inner.StackTrace ?? string.Empty);
        }

        foreach (var text in texts)
        {
            Assert.DoesNotContain(token, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(encoded, text, StringComparison.OrdinalIgnoreCase);
        }
    }
}
