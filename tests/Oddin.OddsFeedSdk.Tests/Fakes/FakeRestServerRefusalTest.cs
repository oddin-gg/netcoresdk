using System.Xml.Linq;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Fakes;

public class FakeRestServerRefusalTest
{
    private const string Pre = "/v1/pre/recovery/initiate_request";
    private const string Live = "/v1/live/recovery/initiate_request";
    private const string Odds = "/v1/live/odds/events/od:match:1/initiate_request";
    private const string Stateful = "/v1/live/stateful_messages/events/od:match:1/initiate_request";

    [Fact]
    public async Task AProducersRecoveryIsRefusedForTheChosenNumberOfRequestsAndThenAccepted()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.RefuseRecovery("pre", 409, 2);

        Assert.Equal(409, await SendAsync(client, api, Pre, HttpMethod.Post, cancellation));
        Assert.Equal(409, await SendAsync(client, api, Pre, HttpMethod.Post, cancellation));
        Assert.Equal(202, await SendAsync(client, api, Pre, HttpMethod.Post, cancellation));
        Assert.Equal(202, await SendAsync(client, api, Pre, HttpMethod.Post, cancellation));
        Assert.Equal(2, api.RecoveriesRefused);
    }

    [Fact]
    public async Task ARefusalTouchesNeitherTheOtherProducerNorARequestThatIsNotAPost()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.RefuseRecovery("pre", 404, 1);

        Assert.Equal(202, await SendAsync(client, api, Live, HttpMethod.Post, cancellation));
        Assert.Equal(404, await SendAsync(client, api, Pre, HttpMethod.Get, cancellation));
        Assert.Equal(200, await SendAsync(client, api, "/v1/users/whoami", HttpMethod.Get, cancellation));
        Assert.Equal(0, api.RecoveriesRefused);
        Assert.Equal(404, await SendAsync(client, api, Pre, HttpMethod.Post, cancellation));
        Assert.Equal(1, api.RecoveriesRefused);
    }

    [Fact]
    public async Task ARefusalWithoutACountHoldsUntilTheRecoveriesAreAcceptedAgain()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.RefuseRecovery("pre", 500);

        for (var i = 0; i < 5; i++)
            Assert.Equal(500, await SendAsync(client, api, Pre, HttpMethod.Post, cancellation));
        api.AcceptRecoveries();
        Assert.Equal(202, await SendAsync(client, api, Pre, HttpMethod.Post, cancellation));
    }

    [Fact]
    public async Task AnEventsRecoveryIsRefusedWithoutTouchingTheOtherKindOfRecoveryOfItOrOtherEvents()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.RefuseEventOddsRecovery("live", "od:match:1", 403, 1);
        api.RefuseEventStatefulRecovery("live", "od:match:1", 404, 1);

        Assert.Equal(
            202,
            await SendAsync(
                client,
                api,
                "/v1/live/odds/events/od:match:2/initiate_request",
                HttpMethod.Post,
                cancellation));
        Assert.Equal(
            202,
            await SendAsync(
                client,
                api,
                "/v1/pre/odds/events/od:match:1/initiate_request",
                HttpMethod.Post,
                cancellation));
        Assert.Equal(403, await SendAsync(client, api, Odds, HttpMethod.Post, cancellation));
        Assert.Equal(202, await SendAsync(client, api, Odds, HttpMethod.Post, cancellation));
        Assert.Equal(404, await SendAsync(client, api, Stateful, HttpMethod.Post, cancellation));
        Assert.Equal(202, await SendAsync(client, api, Stateful, HttpMethod.Post, cancellation));
        Assert.Equal(2, api.RecoveriesRefused);
    }

    [Fact]
    public async Task AnOutageBeatsARefusalWhichKeepsItsCountAndARefusalBeatsAHookAndAnOverride()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.Respond(Pre, 418, "teapot");
        api.RespondWith(_ => new Reply(503, "hook"));
        api.RefuseRecovery("pre", 409, 1);

        api.StartOutage(500);
        Assert.Equal(500, await SendAsync(client, api, Pre, HttpMethod.Post, cancellation));
        api.EndOutage();
        Assert.Equal(409, await SendAsync(client, api, Pre, HttpMethod.Post, cancellation));
        Assert.Equal(503, await SendAsync(client, api, Pre, HttpMethod.Post, cancellation));
        api.RespondWith(null);
        Assert.Equal(418, await SendAsync(client, api, Pre, HttpMethod.Post, cancellation));
    }

    [Fact]
    public async Task RefusingNoRequestAtAllIsAMistake()
    {
        await using var api = await FakeRestServer.StartAsync();
        Assert.Throws<ArgumentException>(() => api.RefuseRecovery("pre", 409, 0));
        Assert.Throws<ArgumentException>(() => api.RefuseEventOddsRecovery("pre", "od:match:1", 409, -2));
    }

    [Theory]
    [InlineData(403, "FORBIDDEN")]
    [InlineData(404, "NOT_FOUND")]
    [InlineData(409, "CONFLICT")]
    [InlineData(500, "INTERNAL_SERVER_ERROR")]
    [InlineData(503, "SERVICE_UNAVAILABLE")]
    public async Task AnOutageAndARefusalCarryTheStatusTextAsTheResponseCode(int status, string code)
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();

        api.StartOutage(status);
        using (var response = await client.GetAsync($"https://{api.ApiHost}/v1/users/whoami", cancellation))
        {
            Assert.Equal(status, (int)response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(cancellation);
            Assert.Equal(code, XDocument.Parse(body).Root!.Attribute("response_code")!.Value);
        }
        api.EndOutage();

        api.RefuseRecovery("pre", status, 1);
        using (var request = new HttpRequestMessage(HttpMethod.Post, $"https://{api.ApiHost}{Pre}"))
        using (var response = await client.SendAsync(request, cancellation))
        {
            Assert.Equal(status, (int)response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(cancellation);
            Assert.Equal(code, XDocument.Parse(body).Root!.Attribute("response_code")!.Value);
        }
    }

    [Fact]
    public async Task AStatusWithoutATextIsRefusedByAnOutageAndARefusal()
    {
        await using var api = await FakeRestServer.StartAsync();

        var outage = Assert.Throws<ArgumentException>(() => api.StartOutage(599));
        Assert.Contains("599", outage.Message, StringComparison.Ordinal);
        var refusal = Assert.Throws<ArgumentException>(() => api.RefuseRecovery("pre", 599, 1));
        Assert.Contains("599", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOutageRecordsTheRequestAndCompletesAWaiter()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.StartOutage(503);
        var seen = api.AwaitRequestAsync("GET", "/v1/users/whoami");

        using var response = await client.GetAsync($"https://{api.ApiHost}/v1/users/whoami", cancellation);

        Assert.Equal(503, (int)response.StatusCode);
        var recorded = await seen.OrHang("the recorded request");
        Assert.Same(recorded, Assert.Single(api.Requests()));
    }

    [Fact]
    public async Task ARefusalRecordsTheRequestAndCompletesAWaiter()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.RefuseRecovery("pre", 409, 1);
        var seen = api.AwaitRequestAsync("POST", Pre);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{api.ApiHost}{Pre}");
        using var response = await client.SendAsync(request, cancellation);

        Assert.Equal(409, (int)response.StatusCode);
        var recorded = await seen.OrHang("the recorded request");
        Assert.Same(recorded, Assert.Single(api.Requests()));
    }

    private static async Task<int> SendAsync(
        HttpClient client,
        FakeRestServer api,
        string path,
        HttpMethod method,
        CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(method, $"https://{api.ApiHost}{path}");
        using var response = await client.SendAsync(request, cancellation);
        return (int)response.StatusCode;
    }
}
