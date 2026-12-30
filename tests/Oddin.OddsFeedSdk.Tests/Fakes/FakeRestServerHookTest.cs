using System.Xml.Linq;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Fakes;

public class FakeRestServerHookTest
{
    private const string Whoami = "/v1/users/whoami";
    private const string Pre = "/v1/pre/recovery/initiate_request";

    [Fact]
    public async Task AHookReplyAnswersAndNullLeavesTheRequestToTheRoutes()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.RespondWith(request => request.Path == Whoami ? new Reply(503, "down") : null);

        Assert.Equal(503, await GetAsync(client, api, Whoami, cancellation));
        Assert.Equal(200, await GetAsync(client, api, "/v1/descriptions/producers", cancellation));
        Assert.Equal(404, await GetAsync(client, api, "/v1/nowhere", cancellation));
    }

    [Fact]
    public async Task AHookBeatsAnOverrideOfTheSamePathButAnOutageBeatsTheHook()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.Respond(Whoami, 418, "teapot");
        api.RespondWith(_ => new Reply(503, "hook"));
        Assert.Equal(503, await GetAsync(client, api, Whoami, cancellation));

        api.StartOutage(500);
        Assert.Equal(500, await GetAsync(client, api, Whoami, cancellation));

        api.EndOutage();
        api.RespondWith(null);
        Assert.Equal(418, await GetAsync(client, api, Whoami, cancellation));
    }

    [Fact]
    public async Task AFunctionThatThrowsIsAnsweredWith500AndTheTextOfTheException()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.RespondWith(_ => throw new InvalidOperationException("bad <value> & more"));
        var seen = api.AwaitRequestAsync("GET", Whoami);

        using var response = await client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation);
        var recorded = await seen.OrHang("the recorded request");

        Assert.Equal(500, (int)response.StatusCode);
        var root = XDocument.Parse(await response.Content.ReadAsStringAsync(cancellation)).Root!;
        Assert.Equal("INTERNAL_SERVER_ERROR", root.Attribute("response_code")!.Value);
        Assert.Equal("respond_with", root.Element("action")!.Value);
        Assert.Equal("bad <value> & more", root.Element("message")!.Value);
        Assert.Same(recorded, Assert.Single(api.Requests()));
    }

    [Fact]
    public async Task AnOutageStartedWhileTheFunctionRunsAnswersThatRequest()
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
            return new Reply(200, "hook");
        });
        var pending = client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation);
        try
        {
            await asked.Task.OrHang("the question for the reply");
            api.StartOutage(503);
            Assert.Empty(api.Requests());
        }
        finally
        {
            decide.Set();
        }

        using var response = await pending.OrHang("the answer");
        Assert.Equal(503, (int)response.StatusCode);
        var root = XDocument.Parse(await response.Content.ReadAsStringAsync(cancellation)).Root!;
        Assert.Equal("outage", root.Element("action")!.Value);
        Assert.Single(api.Requests());
    }

    [Fact]
    public async Task ARefusalStartedWhileTheFunctionRunsAnswersThatRequestAndIsUsedUp()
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
            return new Reply(200, "hook");
        });
        var pending = client.PostAsync($"https://{api.ApiHost}{Pre}", content: null, cancellation);
        try
        {
            await asked.Task.OrHang("the question for the reply");
            api.RefuseRecovery("pre", 409, 1);
        }
        finally
        {
            decide.Set();
        }

        using var response = await pending.OrHang("the refused answer");
        Assert.Equal(409, (int)response.StatusCode);
        Assert.Equal(1, api.RecoveriesRefused);
        Assert.Single(api.Requests());
        api.RespondWith(null);
        using var next = await client.PostAsync($"https://{api.ApiHost}{Pre}", content: null, cancellation);
        Assert.Equal(202, (int)next.StatusCode);
    }

    [Fact]
    public async Task ReleasingTheStallsEndsAStalledReplyAtOnce()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        var whole = "<response>" + new string('x', 64) + "</response>";
        api.Respond(Whoami, new Reply(200, whole).StallingMidBody());
        using var response = await client.GetAsync(
            $"https://{api.ApiHost}{Whoami}",
            HttpCompletionOption.ResponseHeadersRead,
            cancellation).OrHang("the headers");
        Assert.Equal(200, (int)response.StatusCode);
        var body = response.Content.ReadAsStringAsync(cancellation);
        // Another request goes there and back meanwhile: a body that did not stall would be here by now.
        using var other = await client.GetAsync($"https://{api.ApiHost}/other", cancellation);
        Assert.False(body.IsCompleted);

        api.ReleaseStalls();

        Assert.Equal(whole, await body.OrHang("the rest of the body"));

        // A later request stalls anew.
        using var again = await client.GetAsync(
            $"https://{api.ApiHost}{Whoami}",
            HttpCompletionOption.ResponseHeadersRead,
            cancellation).OrHang("the headers of the second answer");
        var secondBody = again.Content.ReadAsStringAsync(cancellation);
        using var another = await client.GetAsync($"https://{api.ApiHost}/other", cancellation);
        Assert.False(secondBody.IsCompleted);
        api.ReleaseStalls();
        Assert.Equal(whole, await secondBody.OrHang("the rest of the second body"));
    }

    [Fact]
    public async Task ClosingStopsTheServerEvenWhenARequestNeverEnds()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var api = await FakeRestServer.StartAsync(TimeSpan.FromMilliseconds(200));
        using var stuck = new ManualResetEventSlim(false);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = TestCertificates.CreateClient();
        Task<HttpResponseMessage>? pending = null;
        try
        {
            api.RespondWith(_ =>
            {
                asked.TrySetResult();
                stuck.Wait(cancellation);
                return new Reply(200, "late");
            });
            pending = client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation);
            await asked.Task.OrHang("the request");

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => api.DisposeAsync().AsTask().OrHang("the dispose"));
            Assert.Contains("still calling the fake", error.Message);

            await Assert.ThrowsAnyAsync<HttpRequestException>(
                () => client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation)
                    .OrHang("the request to the stopped server"));
        }
        finally
        {
            stuck.Set();
            if (pending is not null)
            {
                try
                {
                    using var response = await pending;
                }
                catch (HttpRequestException)
                {
                }
                catch (OperationCanceledException)
                {
                }
            }
            try
            {
                await api.DisposeAsync();
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private static async Task<int> GetAsync(
        HttpClient client,
        FakeRestServer api,
        string path,
        CancellationToken cancellation)
    {
        using var response = await client.GetAsync($"https://{api.ApiHost}{path}", cancellation);
        return (int)response.StatusCode;
    }
}
