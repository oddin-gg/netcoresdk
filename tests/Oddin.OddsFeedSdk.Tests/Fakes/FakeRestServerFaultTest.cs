using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Fakes;

public class FakeRestServerFaultTest
{
    private const string Whoami = "/v1/users/whoami";

    [Fact]
    public async Task AFailingStatusIsReturned()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.Respond(Whoami, 503, "<response>down</response>");

        using var response = await client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation);

        Assert.Equal(503, (int)response.StatusCode);
        Assert.Equal("<response>down</response>", await response.Content.ReadAsStringAsync(cancellation));
    }

    [Fact]
    public async Task ADelayedAnswerWaitsForTheTask()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Respond(Whoami, new Reply(200, "<ok/>").After(release.Task));

        var pending = client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation);
        await api.AwaitRequestAsync("GET", Whoami);
        // Another request goes there and back meanwhile: an answer that did not wait would be here by now.
        using var other = await client.GetAsync($"https://{api.ApiHost}/other", cancellation);
        Assert.False(pending.IsCompleted);

        release.SetResult();
        using var response = await pending.OrHang("the delayed answer");
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal("<ok/>", await response.Content.ReadAsStringAsync(cancellation));
    }

    [Fact]
    public async Task A429WithRetryAfterIsFollowedByANormalAnswer()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.Respond(
            Whoami,
            new Reply(429, "<busy/>").WithHeader("Retry-After", "1"),
            new Reply(200, "<ok/>"));

        using var first = await client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation);
        Assert.Equal(429, (int)first.StatusCode);
        Assert.Equal("1", first.Headers.GetValues("Retry-After").Single());

        using var second = await client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation);
        Assert.Equal(200, (int)second.StatusCode);
        Assert.Equal("<ok/>", await second.Content.ReadAsStringAsync(cancellation));

        // The last reply repeats.
        using var third = await client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation);
        Assert.Equal(200, (int)third.StatusCode);
    }

    [Fact]
    public async Task ACutBodyFailsWhileReading()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.Respond(
            Whoami,
            new Reply(200, "<response>" + new string('x', 64) + "</response>").CutOffMidBody());

        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{api.ApiHost}{Whoami}");
        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellation);
        Assert.Equal(200, (int)response.StatusCode);

        HttpIOException? error = null;
        try
        {
            await response.Content.ReadAsStringAsync(cancellation).OrHang("the cut body");
        }
        catch (HttpIOException e)
        {
            error = e;
        }
        catch (HttpRequestException e) when (e.InnerException is HttpIOException inner)
        {
            error = inner;
        }
        Assert.NotNull(error);
        Assert.Equal(HttpRequestError.ResponseEnded, error.HttpRequestError);
    }

    [Fact]
    public async Task AReplyThatNeverComesKeepsTheRequestOpenUntilCancelled()
    {
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.Respond(Whoami, new Reply(200, "<ok/>").NeverComes());
        using var cancel = new CancellationTokenSource();

        var pending = client.GetAsync($"https://{api.ApiHost}{Whoami}", cancel.Token);
        await api.AwaitRequestAsync("GET", Whoami);
        Assert.False(pending.IsCompleted);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.OrHang("the cancelled request"));
    }

    [Fact]
    public async Task AConnectionClosedBeforeTheStatusLineFailsTheRequest()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var api = await FakeRestServer.StartAsync();
        using var client = TestCertificates.CreateClient();
        api.Respond(Whoami, new Reply(200, "<ok/>").ClosesBeforeStatus());

        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync($"https://{api.ApiHost}{Whoami}", cancellation).OrHang("the closed connection"));
        Assert.Single(api.Requests());
    }
}
