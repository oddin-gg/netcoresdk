using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

/// <summary>A call its maker cancels sends nothing more and ends; a call nobody cancels is not touched by it.</summary>
public class RestTransportCancellationTests
{
    private const string ProducerRecovery = "/pre/recovery/initiate_request";
    private const string LiveRecovery = "/live/recovery/initiate_request";

    [Fact]
    public async Task ACallCancelledBeforeItStartsSendsNothing()
    {
        await using var api = await FakeRestServer.StartAsync();
        var clock = new SilentTimeProvider(new DateTimeOffset(2026, 10, 14, 12, 0, 0, TimeSpan.Zero));
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost), clock);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var result = await transport.CallAsync(
            HttpMethod.Post,
            Pool.Producer,
            ProducerRecovery,
            false,
            cancellation.Token);

        Assert.Equal(RestEnd.Cancelled, result.End);
        Assert.Equal(0, result.Status);
        Assert.Null(result.Headers);
        Assert.False(result.Succeeded);
        Assert.Null(clock.DueTime);
        Assert.Empty(api.Requests());
    }

    [Fact]
    public async Task CallsCancelledWhileTheyWaitForTheirTurnSendNothingAndKeepNoPermit()
    {
        await using var api = await FakeRestServer.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
            request.Path.EndsWith("/recovery/initiate_request", StringComparison.Ordinal)
                ? new Reply(202, string.Empty).After(release.Task)
                : null);
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost));
        using var cancellation1 = new CancellationTokenSource();
        using var cancellation2 = new CancellationTokenSource();
        try
        {
            var pre = transport.CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, false, CancellationToken.None);
            var live = transport.CallAsync(HttpMethod.Post, Pool.Producer, LiveRecovery, false, CancellationToken.None);
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(ProducerRecovery));
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(LiveRecovery));

            var waiting1 = transport.CallAsync(
                HttpMethod.Post,
                Pool.Producer,
                ProducerRecovery,
                false,
                cancellation1.Token);
            var waiting2 = transport.CallAsync(
                HttpMethod.Post,
                Pool.Producer,
                ProducerRecovery,
                false,
                cancellation2.Token);
            Assert.Equal(2, api.Requests().Count);

            await cancellation1.CancelAsync();
            await cancellation2.CancelAsync();

            Assert.Equal(RestEnd.Cancelled, (await waiting1.OrHang("the first waiting call")).End);
            Assert.Equal(RestEnd.Cancelled, (await waiting2.OrHang("the second waiting call")).End);
            Assert.Equal(2, api.Requests().Count);
            Assert.Equal(0, transport.FreePermits(Pool.Producer));

            release.TrySetResult();
            Assert.True((await pre.OrHang("the pre recovery")).Succeeded);
            Assert.True((await live.OrHang("the live recovery")).Succeeded);
            Assert.Equal(2, transport.FreePermits(Pool.Producer));
            Assert.Equal(2, api.Requests().Count);

            var next = await transport
                .CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, false, CancellationToken.None)
                .OrHang("the next call");
            Assert.True(next.Succeeded);
            Assert.Equal(3, api.Requests().Count);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ACallCancelledBeforeItStartsDoesNotWaitForItsTurn()
    {
        await using var api = await FakeRestServer.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
            request.Path.EndsWith("/recovery/initiate_request", StringComparison.Ordinal)
                ? new Reply(202, string.Empty).After(release.Task)
                : null);
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost));
        using var cancellation = new CancellationTokenSource();
        var pre = transport.CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, false, CancellationToken.None);
        var live = transport.CallAsync(HttpMethod.Post, Pool.Producer, LiveRecovery, false, CancellationToken.None);
        try
        {
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(ProducerRecovery));
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(LiveRecovery));
            await cancellation.CancelAsync();

            var result = await transport
                .CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, false, cancellation.Token)
                .OrHang("the cancelled call");

            Assert.Equal(RestEnd.Cancelled, result.End);
            Assert.Equal(2, api.Requests().Count);
        }
        finally
        {
            release.TrySetResult();
            await pre.OrHang("the pre recovery");
            await live.OrHang("the live recovery");
        }
    }

    [Fact]
    public async Task CancellingACallThatEndedChangesNothing()
    {
        await using var api = await FakeRestServer.StartAsync();
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost));
        using var cancellation = new CancellationTokenSource();

        var first = await transport
            .CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, false, cancellation.Token)
            .OrHang("the first call");
        Assert.True(first.Succeeded);

        await cancellation.CancelAsync();
        await cancellation.CancelAsync();
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Single(api.Requests());

        var next = await transport
            .CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, false, CancellationToken.None)
            .OrHang("the next call");
        Assert.True(next.Succeeded);
        Assert.Equal(2, api.Requests().Count);
    }
}
