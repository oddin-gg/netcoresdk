using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Fakes;

public class FakeRestServerTest
{
    private const string Whoami = "/v1/users/whoami";

    [Theory]
    [InlineData("/v1/users/whoami", "rest/whoami/bookmaker_details.xml")]
    [InlineData("/v1/descriptions/producers", "rest/producers/producers.xml")]
    [InlineData("/v1/descriptions/void_reasons", "rest/void_reasons/void_reasons.xml")]
    [InlineData("/v1/descriptions/heroes", "rest/heroes/heroes.xml")]
    [InlineData("/v1/descriptions/en/markets", "rest/markets/market_descriptions.xml")]
    [InlineData("/v1/descriptions/en/markets/1/variants/2", "rest/markets/market_descriptions.xml")]
    [InlineData("/v1/descriptions/en/match_status", "rest/match_status/match_status_descriptions.xml")]
    [InlineData("/v1/sports/en/sports", "rest/sports/sports.xml")]
    [InlineData("/v1/sports/en/sports/1/tournaments", "rest/sport_tournaments/sport_tournaments.xml")]
    [InlineData("/v1/sports/en/tournaments/1/info", "rest/tournament_info/tournament_info.xml")]
    [InlineData("/v1/sports/en/sport_events/1/summary", "rest/match_summary/match_summary.xml")]
    [InlineData("/v1/sports/en/sport_events/1/fixture", "rest/fixtures_fixture/fixtures_fixture.xml")]
    [InlineData("/v1/sports/en/fixtures/changes", "rest/fixture_changes/fixture_changes.xml")]
    [InlineData("/v1/sports/en/schedules/1/schedule", "rest/schedule/schedule.xml")]
    [InlineData("/v1/sports/en/competitors/1/profile", "rest/competitor/competitor_profile.xml")]
    [InlineData("/v1/sports/en/players/1/profile", "rest/player/player_profile.xml")]
    [InlineData("/v1/replay", "rest/replay_content/replay_set_content.xml")]
    [InlineData("/v1/replay/status", "rest/replay_status/player_status.xml")]
    public async Task EveryRouteAnswersWithItsFixture(string path, string fixture)
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();

        using var response = await client.GetAsync($"https://{api.ApiHost}{path}", cancellation);

        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal(Fixtures.Read(fixture), await response.Content.ReadAsStringAsync(cancellation));
    }

    [Fact]
    public async Task AnUnknownPathIs404WithTheNotFoundFixture()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();

        using var response = await client.GetAsync($"https://{api.ApiHost}/v1/nowhere", cancellation);

        Assert.Equal(404, (int)response.StatusCode);
        Assert.Equal(
            Fixtures.Read("rest/error/not_found.xml"),
            await response.Content.ReadAsStringAsync(cancellation));
    }

    [Fact]
    public async Task APostWithoutARuleIs202WithAnEmptyBody()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();

        using var response = await client.PostAsync($"https://{api.ApiHost}{Whoami}", content: null, cancellation);

        Assert.Equal(202, (int)response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync(cancellation));
    }

    [Fact]
    public async Task TheQueryAndTheHeadersAreRecorded()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://{api.ApiHost}{Whoami}?lang=en&x=a%20b");
        request.Headers.TryAddWithoutValidation("X-Test", "hello");

        using var response = await client.SendAsync(request, cancellation);
        var recorded = await api.AwaitRequestAsync("GET", Whoami);

        Assert.Equal("GET", recorded.Method);
        Assert.Equal(Whoami, recorded.Path);
        Assert.Equal("lang=en&x=a%20b", recorded.Query);
        Assert.Equal(["hello"], recorded.Headers["x-test"]);
    }

    [Fact]
    public async Task AHeaderSentAsTwoLinesIsRecordedAsTwoValues()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        var uri = new Uri($"https://{api.ApiHost}");
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(uri.Host, uri.Port, cancellation);
        using var ssl = new SslStream(tcp.GetStream(), false);
        await ssl.AuthenticateAsClientAsync(
            new SslClientAuthenticationOptions
            {
                TargetHost = uri.Host,
                CertificateChainPolicy = TestCertificates.CreateChainPolicy(),
            },
            cancellation);
        var raw = $"GET {Whoami} HTTP/1.1\r\nHost: {api.ApiHost}\r\nX-Test: a\r\nX-Test: b\r\nConnection: close\r\n\r\n";
        await ssl.WriteAsync(Encoding.UTF8.GetBytes(raw), cancellation);
        using var reader = new StreamReader(ssl);
        var reply = await reader.ReadToEndAsync(cancellation).OrHang("the end of the reply");
        Assert.Contains("200 OK", reply, StringComparison.Ordinal);
        var recorded = await api.AwaitRequestAsync("GET", Whoami);

        Assert.Equal(["a", "b"], recorded.Headers["x-test"]);
    }

    [Fact]
    public async Task AHeaderSentOnceWithACommaIsOneValue()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{api.ApiHost}{Whoami}");
        request.Headers.TryAddWithoutValidation("X-List", "a, b");

        using var response = await client.SendAsync(request, cancellation);
        var recorded = await api.AwaitRequestAsync("GET", Whoami);

        Assert.Equal(["a, b"], recorded.Headers["x-list"]);
    }

    [Fact]
    public async Task AWaitForTwoRequestsDoesNotEndWithTheFirst()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        var one = api.AwaitRequestsAsync("GET", Whoami, 1);
        var two = api.AwaitRequestsAsync("GET", Whoami, 2);

        using var first = await client.GetAsync($"https://{api.ApiHost}{Whoami}?n=1", cancellation);
        Assert.Single(await one);
        Assert.False(two.IsCompleted);

        using var second = await client.GetAsync($"https://{api.ApiHost}{Whoami}?n=2", cancellation);
        Assert.Equal(["n=1", "n=2"], (await two).Select(r => r.Query));
        Assert.Equal(2, (await api.AwaitRequestsAsync("GET", Whoami, 2)).Count);
    }

    [Fact]
    public async Task ARequestIsRecordedOnceItsReplyIsCertain()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        using var decide = new ManualResetEventSlim(false);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(_ =>
        {
            asked.TrySetResult();
            decide.Wait(cancellation);
            return null;
        });
        api.Respond(Whoami, 503, "down");
        var seen = api.AwaitRequestAsync("GET", Whoami);
        var pending = client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation);
        try
        {
            await asked.Task.OrHang("the question for the reply");
            Assert.Empty(api.Requests());
        }
        finally
        {
            decide.Set();
        }

        await seen;
        api.Respond(Whoami, 200, "up");
        using var response = await pending.OrHang("the answer");
        Assert.Equal(503, (int)response.StatusCode);
    }

    [Fact]
    public async Task TwoServersDoNotSeeEachOthersRequests()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var first = await FakeRestServer.StartAsync();
        await using var second = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();

        using var response = await client.GetAsync($"https://{first.ApiHost}{Whoami}", cancellation);
        await first.AwaitRequestAsync("GET", Whoami);

        Assert.Single(first.Requests());
        Assert.Empty(second.Requests());
    }

    [Fact]
    public async Task AClientWithoutTheAuthorityIsRefusedByTls()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = new HttpClient();

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation));

        Assert.IsAssignableFrom<AuthenticationException>(error.InnerException);
        Assert.Empty(api.Requests());
    }

    [Fact]
    public async Task AClientRefusesAServerOfAnotherAuthority()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync(TestCertificates.ForeignServerCertificate);
        using var client = TestCertificates.CreateClient();

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation));

        Assert.IsAssignableFrom<AuthenticationException>(error.InnerException);
        Assert.Empty(api.Requests());
    }

    [Fact]
    public async Task DisposeEndsAnOpenDelayedAnswerWithoutAnError()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Respond(Whoami, new Reply(200, "<ok/>").After(release.Task));
        var pending = client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation);
        await api.AwaitRequestAsync("GET", Whoami);

        await api.DisposeAsync().AsTask().OrHang("dispose");

        await Assert.ThrowsAsync<HttpRequestException>(() => pending.OrHang("the abandoned answer"));
    }

    [Fact]
    public async Task DisposeEndsAnOpenStallWithoutAnError()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.Respond(
            Whoami,
            new Reply(200, "<response>" + new string('x', 64) + "</response>").StallingMidBody());
        var pending = client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation);
        await api.AwaitRequestAsync("GET", Whoami);

        await api.DisposeAsync().AsTask().OrHang("dispose");

        try
        {
            using var response = await pending.OrHang("the stalled answer");
        }
        catch (HttpRequestException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task DisposingTwiceDoesNothingTheSecondTime()
    {
        var api = await FakeRestServer.StartAsync();

        await api.DisposeAsync();
        await api.DisposeAsync();
    }

    [Fact]
    public async Task OpenConnectionsAreCountedAndTheEndOfTheLastIsSignalled()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        Assert.Equal(0, api.OpenConnections);
        await api.WaitForNoConnectionsAsync().OrHang("no connections at the start");
        var client = TestCertificates.CreateClient();

        using (var response = await client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation))
        {
            Assert.Equal(200, (int)response.StatusCode);
        }

        Assert.Equal(1, api.OpenConnections);
        client.Dispose();
        await api.WaitForNoConnectionsAsync().OrHang("the connection to close");
        Assert.Equal(0, api.OpenConnections);
    }

    [Fact]
    public async Task TheRawTargetIsRecordedAsItArrived()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        const string path = "/v1/sports/en/sport_events/a%2Fb/summary?x=a%7Cb";
        var seen = new TaskCompletionSource<RecordedRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
        {
            seen.TrySetResult(request);
            return new Reply(200, "<ok/>");
        });

        using var response = await client.GetAsync($"https://{api.ApiHost}{path}", cancellation);
        var recorded = await seen.Task.OrHang("the recorded request");

        Assert.Equal(path, recorded.RawTarget);
    }
}
