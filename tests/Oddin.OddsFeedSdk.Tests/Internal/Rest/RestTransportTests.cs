using System.Net;
using System.Security.Authentication;
using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

/// <summary>The rules of one attempt that the fake API cannot show on its own.</summary>
public class RestTransportTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TwoCallsWhoseHandlerNeverEndsAreCancelledAndAThirdGoesOut()
    {
        var never = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var handler = new StubHandler((_, _) =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n <= 2)
            {
                if (n == 2)
                    entered.TrySetResult();
                return never.Task;
            }

            return Task.FromResult(EmptyResponse(200));
        });
        using var transport = RestTestSupport.TransportWith(RestTestSupport.Settings("api.invalid"), handler);
        using var firstCancel = new CancellationTokenSource();
        using var secondCancel = new CancellationTokenSource();
        var first = transport.CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", true, true, firstCancel.Token);
        var second = transport.CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", true, true, secondCancel.Token);
        await entered.Task.OrHang("both calls in the handler");

        await firstCancel.CancelAsync();
        await secondCancel.CancelAsync();
        var firstResult = await first.OrHang("the first call");
        var secondResult = await second.OrHang("the second call");
        Assert.Equal(RestEnd.Cancelled, firstResult.End);
        Assert.Equal(RestEnd.Cancelled, secondResult.End);
        Assert.Equal(0, firstResult.Status);
        Assert.Equal(0, secondResult.Status);

        var third = await transport
            .CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", true, true, CancellationToken.None)
            .OrHang("the third call");
        Assert.True(third.Succeeded);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task TwoCallsWhoseHandlerNeverEndsAreTimedOutAndAThirdGoesOut()
    {
        var never = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var handler = new StubHandler((_, _) =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n <= 2)
            {
                if (n == 2)
                    entered.TrySetResult();
                return never.Task;
            }

            return Task.FromResult(EmptyResponse(200));
        });
        var clock = new FakeTimeProvider(Start);
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings("api.invalid", TimeSpan.FromSeconds(10)),
            handler,
            clock);
        var first = transport.CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", true, true, CancellationToken.None);
        var second = transport.CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", true, true, CancellationToken.None);
        await entered.Task.OrHang("both calls in the handler");

        clock.Advance(TimeSpan.FromSeconds(10));
        var firstResult = await first.OrHang("the first call");
        var secondResult = await second.OrHang("the second call");
        Assert.Equal(RestEnd.TimedOut, firstResult.End);
        Assert.Equal(RestEnd.TimedOut, secondResult.End);
        Assert.Equal(0, firstResult.Status);
        Assert.Equal(0, secondResult.Status);

        var third = await transport
            .CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", true, true, CancellationToken.None)
            .OrHang("the third call");
        Assert.True(third.Succeeded);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task TwoCallsWhoseHandlerNeverEndsAreClosedOnDisposeAndNoThirdGoesOut()
    {
        var never = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var handler = new StubHandler((_, _) =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n <= 2)
            {
                if (n == 2)
                    entered.TrySetResult();
                return never.Task;
            }

            return Task.FromResult(EmptyResponse(200));
        });
        var transport = RestTestSupport.TransportWith(RestTestSupport.Settings("api.invalid"), handler);
        try
        {
            var first = transport.CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", true, true, CancellationToken.None);
            var second = transport.CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", true, true, CancellationToken.None);
            await entered.Task.OrHang("both calls in the handler");

            transport.Dispose();
            var firstResult = await first.OrHang("the first call");
            var secondResult = await second.OrHang("the second call");
            Assert.Equal(RestEnd.Closed, firstResult.End);
            Assert.Equal(RestEnd.Closed, secondResult.End);
            Assert.Equal(0, firstResult.Status);
            Assert.Equal(0, secondResult.Status);

            var third = await transport
                .CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", true, true, CancellationToken.None)
                .OrHang("the third call");
            Assert.Equal(RestEnd.Closed, third.End);
            Assert.Equal(2, handler.Calls);
        }
        finally
        {
            transport.Dispose();
        }
    }

    [Theory]
    [InlineData(401)]
    [InlineData(429)]
    [InlineData(202)]
    public async Task TheStatusSurvivesWhenTheCancellationFallsAfterTheHeaders(int status)
    {
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new BlockingStream(readStarted, release, ignoreCancellation: true);
        var handler = new StubHandler((_, _) =>
            Task.FromResult(Response(status, new StreamContent(stream), "X-Test", "yes")));
        using var transport = RestTestSupport.TransportWith(RestTestSupport.Settings("api.invalid"), handler);
        using var cancellation = new CancellationTokenSource();
        var needsBody = status != 202;
        var call = transport.CallAsync(HttpMethod.Get, Pool.Catalog, "/users/whoami", true, needsBody, cancellation.Token);
        await readStarted.Task.OrHang("the body read");

        try
        {
            await cancellation.CancelAsync();
            var result = await call.OrHang("the cancelled call");

            Assert.Equal(status, result.Status);
            Assert.NotNull(result.Headers);
            Assert.Equal("yes", Assert.Single(result.Headers!.GetValues("X-Test")));
            Assert.Equal(RestEnd.Cancelled, result.End);
            if (status == 202)
                Assert.True(result.Succeeded);
            else
                Assert.False(result.Succeeded);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(401)]
    [InlineData(429)]
    [InlineData(202)]
    public async Task TheStatusSurvivesWhenTheCancellationComesFirstAndTheStreamEndsAfter(int status)
    {
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new BlockingStream(readStarted, release, ignoreCancellation: true);
        var handler = new StubHandler((_, _) =>
            Task.FromResult(Response(status, new StreamContent(stream), "X-Test", "yes")));
        using var transport = RestTestSupport.TransportWith(RestTestSupport.Settings("api.invalid"), handler);
        using var cancellation = new CancellationTokenSource();
        var call = transport.CallAsync(HttpMethod.Get, Pool.Catalog, "/users/whoami", true, true, cancellation.Token);
        await readStarted.Task.OrHang("the body read");

        await cancellation.CancelAsync();
        release.TrySetResult();
        var result = await call.OrHang("the call");

        Assert.Equal(status, result.Status);
        Assert.NotNull(result.Headers);
        Assert.Equal("yes", Assert.Single(result.Headers!.GetValues("X-Test")));
        Assert.Equal(RestEnd.Cancelled, result.End);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task ACancelledAttemptThatFinishedBeforeTheWaitIsReportedAsCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new StubHandler((_, _) =>
        {
#pragma warning disable VSTHRD103 // The handler cancels synchronously to race the wait.
            cancellation.Cancel();
#pragma warning restore VSTHRD103
            return Task.FromException<HttpResponseMessage>(new OperationCanceledException());
        });
        using var transport = RestTestSupport.TransportWith(RestTestSupport.Settings("api.invalid"), handler);

        var result = await transport.CallAsync(
            HttpMethod.Get,
            Pool.Catalog,
            "/users/whoami",
            true,
            true,
            cancellation.Token);

        Assert.Equal(RestEnd.Cancelled, result.End);
        Assert.Equal(0, result.Status);
    }

    [Fact]
    public async Task AnAwaiterThatBlocksAfterItsCancelledCallDoesNotStopDisposeOrTheEndingOfTheOtherCalls()
    {
        var never = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var handler = new StubHandler((_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 2)
                entered.TrySetResult();
            return never.Task;
        });
        var transport = RestTestSupport.TransportWith(RestTestSupport.Settings("api.invalid"), handler);
        using var blocked = new ManualResetEventSlim(false);
        try
        {
            var first = transport.CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", true, true, CancellationToken.None);
            var second = transport.CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", true, true, CancellationToken.None);
            await entered.Task.OrHang("both calls in the handler");

            var awaiter = first.ContinueWith(
                _ => blocked.Wait(),
                TestContext.Current.CancellationToken,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            var dispose = Task.Run(() => transport.Dispose(), TestContext.Current.CancellationToken);
            await dispose.OrHang("the dispose");

            var secondResult = await second.OrHang("the other call");
            Assert.Equal(RestEnd.Closed, secondResult.End);

            // The awaiter blocks the thread that completes the first call, and with it whoever began to
            // wait for that call later.
            blocked.Set();
            await awaiter.OrHang("the awaiter");
            Assert.Equal(RestEnd.Closed, (await first.OrHang("the first call")).End);
        }
        finally
        {
            blocked.Set();
            transport.Dispose();
        }
    }

    [Fact]
    public Task AnAwaiterThatBlocksOnAQueuedCallDoesNotStopDispose() =>
        AQueuedCallsBlockingAwaiterDoesNotStop(QueuedTrigger.Dispose);

    [Fact]
    public Task AnAwaiterThatBlocksOnAQueuedCallDoesNotStopItsCancellation() =>
        AQueuedCallsBlockingAwaiterDoesNotStop(QueuedTrigger.Cancel);

    [Fact]
    public Task AnAwaiterThatBlocksOnAQueuedCallDoesNotStopTheDeadline() =>
        AQueuedCallsBlockingAwaiterDoesNotStop(QueuedTrigger.Deadline);

    [Fact]
    public Task ACancelledCallEndsWhileItsHandlerBlocksSynchronously() =>
        ACallEndsWhileItsHandlerBlocksSynchronously(deadline: false);

    [Fact]
    public Task ATimedOutCallEndsWhileItsHandlerBlocksSynchronously() =>
        ACallEndsWhileItsHandlerBlocksSynchronously(deadline: true);

    private enum QueuedTrigger
    {
        Dispose,
        Cancel,
        Deadline,
    }

    private static async Task AQueuedCallsBlockingAwaiterDoesNotStop(QueuedTrigger trigger)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var handler = new StubHandler(async (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 2)
                entered.TrySetResult();
            await release.Task;
            return EmptyResponse(200);
        });
        var clock = new FakeTimeProvider(Start);
        var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings("api.invalid", TimeSpan.FromSeconds(10)),
            handler,
            clock);
        using var cancellation = new CancellationTokenSource();
        using var blocked = new ManualResetEventSlim(false);
        try
        {
            var first = transport.CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", true, true, CancellationToken.None);
            var second = transport.CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", true, true, CancellationToken.None);
            await entered.Task.OrHang("both calls in the handler");

            var queued = transport.CallAsync(
                HttpMethod.Get,
                Pool.Producer,
                "/users/whoami",
                true,
                true,
                trigger == QueuedTrigger.Cancel ? cancellation.Token : CancellationToken.None);
            Assert.False(queued.IsCompleted);
            Assert.Equal(0, transport.FreePermits(Pool.Producer));
            var awaiter = queued.ContinueWith(
                _ => blocked.Wait(),
                TestContext.Current.CancellationToken,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            switch (trigger)
            {
                case QueuedTrigger.Dispose:
                    await Task.Run(() => transport.Dispose(), TestContext.Current.CancellationToken)
                        .OrHang("the dispose");
                    break;
                case QueuedTrigger.Cancel:
                    await Task.Run(() => cancellation.Cancel(), TestContext.Current.CancellationToken)
                        .OrHang("the cancel");
                    break;
                default:
                    await Task.Run(
                            () => clock.Advance(TimeSpan.FromSeconds(10)),
                            TestContext.Current.CancellationToken)
                        .OrHang("the deadline");
                    break;
            }

            var end = trigger switch
            {
                QueuedTrigger.Dispose => RestEnd.Closed,
                QueuedTrigger.Cancel => RestEnd.Cancelled,
                _ => RestEnd.TimedOut,
            };
            if (trigger == QueuedTrigger.Cancel)
            {
                // The holders are not cancelled by the queued call's token; let them end while the awaiter blocks.
                release.TrySetResult();
                Assert.True((await first.OrHang("the first holder")).Succeeded);
                Assert.True((await second.OrHang("the second holder")).Succeeded);
            }
            else
            {
                Assert.Equal(end, (await first.OrHang("the first holder")).End);
                Assert.Equal(end, (await second.OrHang("the second holder")).End);
            }

            Assert.False(awaiter.IsCompleted, "the awaiter is still blocked");
            blocked.Set();
            await awaiter.OrHang("the awaiter");
            Assert.Equal(end, (await queued.OrHang("the queued call")).End);
            Assert.Equal(2, transport.FreePermits(Pool.Producer));
        }
        finally
        {
            blocked.Set();
            release.TrySetResult();
            transport.Dispose();
        }
    }

    private static async Task ACallEndsWhileItsHandlerBlocksSynchronously(bool deadline)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var blocked = new ManualResetEventSlim(false);
        var handler = new StubHandler((_, _) =>
        {
            entered.TrySetResult();
            blocked.Wait(CancellationToken.None);
            return Task.FromResult(EmptyResponse(200));
        });
        var clock = new FakeTimeProvider(Start);
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings("api.invalid", TimeSpan.FromSeconds(10), restConcurrencyLimit: 1),
            handler,
            clock);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var call = Task.Run(
                () => transport.CallAsync(
                    HttpMethod.Get,
                    Pool.Data,
                    "/users/whoami",
                    true,
                    true,
                    deadline ? CancellationToken.None : cancellation.Token),
                TestContext.Current.CancellationToken);
            await entered.Task.OrHang("the handler to be entered");
            Assert.Equal(0, transport.FreePermits(Pool.Data));

            if (deadline)
                clock.Advance(TimeSpan.FromSeconds(10));
            else
                await cancellation.CancelAsync();

            var result = await call.OrHang("the call", TimeSpan.FromSeconds(5));
            Assert.Equal(deadline ? RestEnd.TimedOut : RestEnd.Cancelled, result.End);
            Assert.Equal(0, result.Status);
            Assert.Null(result.Headers);
            Assert.False(result.Succeeded);
            Assert.Equal(1, transport.FreePermits(Pool.Data));
        }
        finally
        {
            blocked.Set();
        }
    }

    [Fact]
    public async Task TheDeadlineReadFromTheClockAfterThePermitStopsTheCall()
    {
        await using var api = await FakeRestServer.StartAsync();
        var clock = new SilentTimeProvider(Start);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
            request.Path.EndsWith("/recovery/initiate_request", StringComparison.Ordinal)
                ? new Reply(202, string.Empty).After(release.Task)
                : null);
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10)),
            clock);
        try
        {
            var pre = transport.CallAsync(
                HttpMethod.Post,
                Pool.Producer,
                "/pre/recovery/initiate_request",
                true,
                false,
                CancellationToken.None);
            var live = transport.CallAsync(
                HttpMethod.Post,
                Pool.Producer,
                "/live/recovery/initiate_request",
                true,
                false,
                CancellationToken.None);
            await api.AwaitRequestAsync("POST", RestTestSupport.Route("/pre/recovery/initiate_request"));
            await api.AwaitRequestAsync("POST", RestTestSupport.Route("/live/recovery/initiate_request"));

            var third = transport.CallAsync(
                HttpMethod.Get,
                Pool.Producer,
                "/descriptions/producers",
                true,
                true,
                CancellationToken.None);
            clock.Advance(TimeSpan.FromSeconds(10));
            release.TrySetResult();

            Assert.True((await pre.OrHang("the pre recovery")).Succeeded);
            Assert.True((await live.OrHang("the live recovery")).Succeeded);
            var result = await third.OrHang("the third call");
            Assert.Equal(RestEnd.TimedOut, result.End);
            Assert.Equal(0, result.Status);
            Assert.Null(result.Headers);
            Assert.False(result.Succeeded);
            Assert.DoesNotContain(
                api.Requests(),
                r => r.Path == RestTestSupport.Route("/descriptions/producers"));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData((int)RestEnd.TimedOut)]
    [InlineData((int)RestEnd.Cancelled)]
    [InlineData((int)RestEnd.Closed)]
    public async Task NothingIsSentWhenTheCallHasToEndBetweenThePermitAndTheSend(int end)
    {
        var expected = (RestEnd)end;
        var clock = new SilentTimeProvider(Start);
        using var cancellation = new CancellationTokenSource();
        var handler = new StubHandler((_, _) => Task.FromResult(EmptyResponse(200)));
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings("api.invalid", TimeSpan.FromSeconds(10), restConcurrencyLimit: 1),
            handler,
            clock);
        int? afterThePermit = null;
        int? lastLook = null;
        clock.OnTimestamp = read =>
        {
            if (read == 4)
                lastLook = Task.CurrentId;
            if (read != 3)
                return;
            afterThePermit = Task.CurrentId;
            if (expected == RestEnd.TimedOut)
                clock.Advance(TimeSpan.FromSeconds(10));
            else if (expected == RestEnd.Cancelled)
                cancellation.Cancel();
            else
                transport.Dispose();
        };

        var result = await transport
            .CallAsync(HttpMethod.Get, Pool.Data, "/users/whoami", true, true, cancellation.Token)
            .OrHang("the call");

        Assert.Equal(expected, result.End);
        Assert.Equal(0, result.Status);
        Assert.Null(result.Headers);
        Assert.False(result.Succeeded);
        Assert.Equal(0, handler.Calls);
        Assert.Equal(1, transport.FreePermits(Pool.Data));
        if (expected != RestEnd.TimedOut)
            return;
        // The last look is part of the attempt's own task: a look before that task has a thread would
        // not see what happens while it waits for one.
        Assert.NotNull(lastLook);
        Assert.NotEqual(afterThePermit, lastLook);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACallThatIsCancelledOrTimedOutLeavesNoConnectionBehind(bool cancel)
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route("/users/whoami"), new Reply(200, string.Empty).NeverComes());
        api.Respond(RestTestSupport.Route("/descriptions/producers"), new Reply(200, "<producers/>"));
        var clock = new FakeTimeProvider(Start);
        using var cancellation = new CancellationTokenSource();
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10)), clock);
        try
        {
            var silent = transport.CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", true, true, cancellation.Token);
            await api.AwaitRequestAsync("GET", RestTestSupport.Route("/users/whoami"));
            Assert.Equal(1, api.OpenConnections);

            if (cancel)
                await cancellation.CancelAsync();
            else
                clock.Advance(TimeSpan.FromSeconds(10));

            var result = await silent.OrHang("the silent call");
            Assert.Equal(cancel ? RestEnd.Cancelled : RestEnd.TimedOut, result.End);
            // The transport is still open, so only the cancelled request can have closed it.
            await api.WaitForNoConnectionsAsync().OrHang("the connection to close");
            var next = await transport
                .CallAsync(HttpMethod.Get, Pool.Producer, "/descriptions/producers", true, true, CancellationToken.None)
                .OrHang("the next call");
            Assert.True(next.Succeeded);
        }
        finally
        {
            api.ReleaseStalls();
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task AStepOfTheWallClockNeitherEndsNorStretchesACall(int days)
    {
        await using var api = await FakeRestServer.StartAsync();
        var clock = new SilentTimeProvider(Start);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Respond(
            RestTestSupport.Route("/descriptions/en/markets"),
            new Reply(200, "<ok/>").After(release.Task));
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10)),
            clock);
        Task<RestResult> Call() =>
            transport.CallAsync(HttpMethod.Get, Pool.Catalog, "/descriptions/en/markets", true, true, CancellationToken.None);
        try
        {
            var first = Call();
            var second = Call();
            await api.AwaitRequestsAsync("GET", RestTestSupport.Route("/descriptions/en/markets"), 2)
                .OrHang("two calls on the wire");
            var third = Call();
            clock.StepWallClock(TimeSpan.FromDays(days));
            if (days < 0)
                clock.Advance(TimeSpan.FromSeconds(10));
            release.TrySetResult();

            await first.OrHang("the first call");
            await second.OrHang("the second call");
            Assert.Equal(days < 0 ? RestEnd.TimedOut : RestEnd.Answered, (await third.OrHang("the third call")).End);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task ARefusalOfTheApiIsAPlainResultOfOneRequest(int status)
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route("/users/whoami"),
            new Reply(status, "<error/>").WithHeader("Retry-After", "60"));
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost));

        var result = await transport
            .CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", false, true, CancellationToken.None)
            .OrHang("the call");

        Assert.Equal(RestEnd.Answered, result.End);
        Assert.Equal(status, result.Status);
        Assert.False(result.Succeeded);
        Assert.Null(result.Failure);
        Assert.Equal("<error/>", System.Text.Encoding.UTF8.GetString(result.Body));
        Assert.Equal("60", Assert.Single(result.Headers!.GetValues("Retry-After")));
        Assert.Equal(status == 429 ? TimeSpan.FromSeconds(60) : null, result.RetryAfter);
        Assert.Equal(1, result.Attempts);
        Assert.NotEqual(0, result.AtMono);
        Assert.Single(api.Requests());
    }

    [Fact]
    public async Task APostOnAReusedConnectionTheServerClosesWithoutAnAnswerArrivesOnce()
    {
        await using var api = new RawRestServer();
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost));
        var first = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, "/users/whoami", true, true, CancellationToken.None);
        Assert.True(first.Succeeded);

        var result = await transport.CallAsync(
            HttpMethod.Post,
            Pool.Producer,
            "/pre/recovery/initiate_request",
            false,
            false,
            CancellationToken.None);

        Assert.Equal(RestEnd.NoAnswer, result.End);
        Assert.Equal(0, result.Status);
        Assert.Null(result.Headers);
        Assert.False(result.Succeeded);
        Assert.Equal(1, api.Posts);
        Assert.Equal(1, api.PostsOnAReusedConnection);
    }

    [Fact]
    public async Task ABodyOfExactlyTheLimitAndOneByteMoreWithAndWithoutContentLength()
    {
        const int limit = 100;
        var cases = new[]
        {
            (ContentLength: true, Over: false),
            (ContentLength: true, Over: true),
            (ContentLength: false, Over: false),
            (ContentLength: false, Over: true),
        };
        foreach (var (contentLength, over) in cases)
        {
            var size = over ? limit + 1 : limit;
            var bytes = Enumerable.Repeat((byte)'x', size).ToArray();
            var stream = new CountingStream(bytes);
            var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new BytesContent(bytes, contentLength, stream),
            }));
            using var transport = RestTestSupport.TransportWith(
                RestTestSupport.Settings("api.invalid"),
                handler,
                maxBytes: limit,
                maxErrorBytes: 1000);
            var result = await transport
                .CallAsync(HttpMethod.Get, Pool.Data, "/users/whoami", true, true, CancellationToken.None)
                .OrHang("the call");

            Assert.Equal(200, result.Status);
            Assert.Equal(RestEnd.Answered, result.End);
            Assert.Equal(limit, result.Body.Length);
            Assert.Equal(over ? limit + 1 : limit, stream.BytesRead);
            if (over)
            {
                Assert.False(result.Succeeded);
                var error = Assert.IsAssignableFrom<IOException>(result.Failure);
                Assert.Equal($"the answer is over {limit} bytes", error.Message);
            }
            else
            {
                Assert.True(result.Succeeded);
                Assert.Null(result.Failure);
            }
        }
    }

    [Theory]
    [InlineData(200, 3 * 16384, 3 * 16384)]
    [InlineData(200, (3 * 16384) + 1, 3 * 16384)]
    [InlineData(200, 50000, 1000000)]
    [InlineData(500, 50000, 3 * 16384)]
    [InlineData(500, 50000, 40000)]
    public async Task ABodyOfManyReadsComesInOrder(int status, int size, int limit)
    {
        // 251 is prime, so no read of a round size begins at the same place of the pattern twice.
        var bytes = Enumerable.Range(0, size).Select(i => (byte)(i % 251)).ToArray();
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new BytesContent(bytes, contentLength: false),
        }));
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings("api.invalid"),
            handler,
            maxBytes: limit,
            maxErrorBytes: limit);

        var result = await transport
            .CallAsync(HttpMethod.Get, Pool.Data, "/users/whoami", false, true, CancellationToken.None)
            .OrHang("the call");

        Assert.Equal(status, result.Status);
        Assert.Equal(status == 200 && size <= limit, result.Succeeded);
        Assert.Equal(bytes.Take(limit), result.Body);
    }

    [Fact]
    public async Task AnErrorBodyOverItsLimitIsCutShort()
    {
        const int limit = 50;
        var bytes = Enumerable.Repeat((byte)'x', 5000).ToArray();
        var stream = new CountingStream(bytes);
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new BytesContent(bytes, true, stream),
        }));
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings("api.invalid"),
            handler,
            maxBytes: 1000,
            maxErrorBytes: limit);
        var result = await transport
            .CallAsync(HttpMethod.Get, Pool.Catalog, "/users/whoami", false, true, CancellationToken.None)
            .OrHang("the call");

        Assert.Equal(500, result.Status);
        Assert.Equal(RestEnd.Answered, result.End);
        Assert.False(result.Succeeded);
        Assert.Null(result.Failure);
        Assert.Equal(limit, result.Body.Length);
        Assert.Equal(limit + 1, stream.BytesRead);
    }

    [Fact]
    public async Task ANeededSuccessBodyCutOffByTheServerIsNoSuccess()
    {
        await using var api = await FakeRestServer.StartAsync();
        var clock = new FakeTimeProvider(Start);
        api.RespondWith(_ =>
        {
            // Leaves less time than any pause takes, so the call ends with this answer.
            clock.Advance(TimeSpan.FromSeconds(9.9));
            return new Reply(200, "<ok>...</ok>").CutOffMidBody();
        });
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10), restConcurrencyLimit: 1),
            clock);

        var result = await transport
            .CallAsync(HttpMethod.Get, Pool.Data, "/descriptions/producers", true, true, CancellationToken.None)
            .OrHang("the call");

        Assert.Equal(200, result.Status);
        Assert.Equal(RestEnd.Answered, result.End);
        Assert.False(result.Succeeded);
        Assert.NotNull(result.Failure);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(1, transport.FreePermits(Pool.Data));
    }

    [Fact]
    public async Task PathEncodingArrivesOnTheWireExactlyAsGiven()
    {
        await using var api = await FakeRestServer.StartAsync();
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost));
        var seen = new TaskCompletionSource<RecordedRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
        {
            seen.TrySetResult(request);
            return new Reply(200, "<ok/>");
        });

        var firstPath = "/descriptions/en/markets/534/variants/od:dynamic_outcomes:27%7Cv1";
        var first = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, firstPath, true, true, CancellationToken.None);
        Assert.True(first.Succeeded);
        var firstRequest = await seen.Task.OrHang("the first request");
        Assert.Equal("/v1" + firstPath, firstRequest.RawTarget);

        var secondSeen = new TaskCompletionSource<RecordedRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
        {
            secondSeen.TrySetResult(request);
            return new Reply(200, "<ok/>");
        });
        var secondPath = "/sports/en/sport_events/a%2Fb/summary";
        var second = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, secondPath, true, true, CancellationToken.None);
        Assert.True(second.Succeeded);
        var secondRequest = await secondSeen.Task.OrHang("the second request");
        Assert.Equal("/v1" + secondPath, secondRequest.RawTarget);
        Assert.DoesNotContain("%25", secondRequest.RawTarget, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpIsUsedWhenUseApiSslIsOff()
    {
        Uri? seen = null;
        var handler = new StubHandler((request, _) =>
        {
            seen = request.RequestUri;
            return Task.FromResult(EmptyResponse(200));
        });
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings("api.invalid:8080", useApiSsl: false),
            handler);

        var result = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, "/users/whoami", true, true, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.NotNull(seen);
        Assert.Equal("http", seen!.Scheme);
        Assert.Equal("api.invalid", seen.Host);
        Assert.Equal(8080, seen.Port);
        Assert.Equal("/v1/users/whoami", seen.AbsolutePath);
        Assert.Equal("http", result.Uri.Scheme);
    }

    [Fact]
    public async Task AnUntrustedServerCertificateEndsTheCallWithoutARequest()
    {
        await using var api = await FakeRestServer.StartAsync();
        using var transport = RestTestSupport.TransportWithProductionTls(
            RestTestSupport.Settings(api.ApiHost));

        var result = await transport
            .CallAsync(HttpMethod.Get, Pool.Catalog, "/users/whoami", false, true, CancellationToken.None)
            .OrHang("the call");

        Assert.Equal(0, result.Status);
        Assert.Equal(RestEnd.NoAnswer, result.End);
        Assert.False(result.Succeeded);
        Assert.NotNull(result.Failure);
        Assert.True(HasInChain<AuthenticationException>(result.Failure), "the failure holds an AuthenticationException");
        Assert.Empty(api.Requests());
    }

    [Fact]
    public async Task TheConnectionsOfADisposedTransportCloseAtTheServer()
    {
        await using var api = await FakeRestServer.StartAsync();
        var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost));
        var result = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, "/users/whoami", true, true, CancellationToken.None);
        Assert.True(result.Succeeded);
        Assert.Equal(1, api.OpenConnections);

        transport.Dispose();
        await api.WaitForNoConnectionsAsync().OrHang("the connections to close");
        Assert.Equal(0, api.OpenConnections);
    }

    [Fact]
    public async Task DisposeClosesTheConnectionsAndTimersOfTheCallsOnTheWire()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route("/users/whoami"), new Reply(200, string.Empty).NeverComes());
        api.Respond(RestTestSupport.Route("/descriptions/producers"), new Reply(200, "<producers/>").StallingMidBody());
        var clock = new TimerCountingClock(Start);
        var handler = new SignalingHandler(RestTestSupport.FakeHandler());
        var transport = RestTestSupport.TransportWith(RestTestSupport.Settings(api.ApiHost), handler, clock);
        try
        {
            var silent = transport.CallAsync(HttpMethod.Get, Pool.Producer, "/users/whoami", true, true, CancellationToken.None);
            var stalled = transport.CallAsync(
                HttpMethod.Get,
                Pool.Producer,
                "/descriptions/producers",
                true,
                true,
                CancellationToken.None);
            await api.AwaitRequestAsync("GET", RestTestSupport.Route("/users/whoami"));
            await handler.WaitForBodyReadsAsync(1).OrHang("the body read");
            Assert.Equal(2, api.OpenConnections);
            Assert.Equal(2, clock.LiveTimers);

            transport.Dispose();

            Assert.Equal(RestEnd.Closed, (await silent.OrHang("the silent call")).End);
            Assert.Equal(RestEnd.Closed, (await stalled.OrHang("the stalled call")).End);
            Assert.Equal(0, clock.LiveTimers);
            await api.WaitForNoConnectionsAsync().OrHang("the connections to close");
        }
        finally
        {
            transport.Dispose();
            api.ReleaseStalls();
        }
    }

    [Fact]
    public async Task NoResultTextOrExceptionHoldsTheToken()
    {
        const string token = "s3cr3t-token-value";
        var failing = new StubHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("the network failed")));
        using (var transport = RestTestSupport.TransportWith(
                   RestTestSupport.Settings("api.invalid", accessToken: token),
                   failing))
        {
            var result = await transport.CallAsync(
                HttpMethod.Get,
                Pool.Catalog,
                "/users/whoami",
                false,
                true,
                CancellationToken.None);
            Assert.Equal(RestEnd.NoAnswer, result.End);
            Assert.NotNull(result.Failure);
            Assert.DoesNotContain(token, result.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(token, result.Failure!.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(token, result.Failure.Message, StringComparison.Ordinal);
        }

        var ok = new StubHandler((_, _) => Task.FromResult(EmptyResponse(200)));
        using (var transport = RestTestSupport.TransportWith(
                   RestTestSupport.Settings("api.invalid", accessToken: token),
                   ok))
        {
            var result = await transport.CallAsync(
                HttpMethod.Get,
                Pool.Catalog,
                "/users/whoami",
                false,
                true,
                CancellationToken.None);
            Assert.True(result.Succeeded);
            Assert.DoesNotContain(token, result.ToString(), StringComparison.Ordinal);
        }

        const string invalid = "s3cr3t token";
        var untouched = new StubHandler((_, _) => Task.FromResult(EmptyResponse(200)));
        using (var transport = RestTestSupport.TransportWith(
                   RestTestSupport.Settings("api.invalid", accessToken: invalid),
                   untouched))
        {
            var result = await transport.CallAsync(
                HttpMethod.Get,
                Pool.Catalog,
                "/users/whoami",
                false,
                true,
                CancellationToken.None);
            Assert.Equal(RestEnd.NoAnswer, result.End);
            Assert.NotNull(result.Failure);
            Assert.Equal(0, untouched.Calls);
            Assert.DoesNotContain("s3cr3t", result.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("s3cr3t", result.Failure!.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AFailureThatQuotesTheTokenIsToldAndLoggedWithoutIt(bool afterTheStatus, bool encoded)
    {
        const string token = "s3cr3t/token+value";
        var quoted = encoded ? Uri.EscapeDataString(token) : token;
        var handler = new StubHandler((_, _) => afterTheStatus
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StreamContent(new BrokenStream("the proxy refused " + quoted)),
            })
            : Task.FromException<HttpResponseMessage>(new HttpRequestException("the proxy refused " + quoted)));
        var logs = new RecordingLoggerFactory();
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings("api.invalid", accessToken: token, apiCallLogging: true),
            handler,
            loggerFactory: logs);

        var result = await transport
            .CallAsync(HttpMethod.Post, Pool.Data, "/replay/play", false, false, CancellationToken.None)
            .OrHang("the failed call");

        var line = Assert.Single(logs.Lines);
        Assert.Equal(
            afterTheStatus
                ? "answered 404, then System.IO.IOException: the proxy refused " + TokenMask.Token
                : "System.Net.Http.HttpRequestException: the proxy refused " + TokenMask.Token,
            result.Why);
        Assert.EndsWith("failed: " + result.Why, line.Text, StringComparison.Ordinal);
        foreach (var text in new[] { result.Why, result.ToString(), line.Text })
        {
            Assert.DoesNotContain("s3cr3t", text, StringComparison.Ordinal);
            Assert.DoesNotContain("value", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TwoCatalogCallsAreInFlightAtOnceAndAThirdWaits()
    {
        await using var api = await FakeRestServer.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
            request.Path == RestTestSupport.Route("/descriptions/en/markets")
                ? new Reply(200, Fixtures.Read("rest/markets/market_descriptions.xml")).After(release.Task)
                : null);
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost));
        try
        {
            var calls = Enumerable.Range(0, 3)
                .Select(_ => transport.CallAsync(
                    HttpMethod.Get,
                    Pool.Catalog,
                    "/descriptions/en/markets",
                    true,
                    true,
                    CancellationToken.None))
                .ToArray();
            await api.AwaitRequestsAsync("GET", RestTestSupport.Route("/descriptions/en/markets"), 2)
                .OrHang("two catalog calls", TimeSpan.FromSeconds(5));
            Assert.Equal(
                2,
                api.Requests().Count(r =>
                    r.Method == "GET" && r.Path == RestTestSupport.Route("/descriptions/en/markets")));

            release.TrySetResult();
            foreach (var call in calls)
                Assert.True((await call.OrHang("a catalog call")).Succeeded);
            Assert.Equal(
                3,
                api.Requests().Count(r =>
                    r.Method == "GET" && r.Path == RestTestSupport.Route("/descriptions/en/markets")));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task TheHandlerIsBuiltAsTheApiNeeds()
    {
        SocketsHttpHandler? built = null;
        using (new RestTransport(
                   RestTestSupport.Settings("api.invalid"),
                   Oddin.OddsFeedSdk.Internal.Clock.FeedClock.Following(new FakeTimeProvider(Start)),
                   Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
                   handler => built = handler))
        {
            Assert.NotNull(built);
            Assert.False(built!.AllowAutoRedirect);
            Assert.False(built.UseCookies);
            Assert.Equal(DecompressionMethods.None, built.AutomaticDecompression);
            Assert.Equal(TimeSpan.FromMinutes(5), built.PooledConnectionLifetime);
            Assert.Null(built.ActivityHeadersPropagator);
            Assert.True(built.UseProxy);
            Assert.Equal(TimeSpan.FromSeconds(30), built.ConnectTimeout);
        }

        var handler = new StubHandler((request, _) =>
        {
            Assert.Equal(HttpVersion.Version11, request.Version);
            Assert.Equal(HttpVersionPolicy.RequestVersionExact, request.VersionPolicy);
            return Task.FromResult(EmptyResponse(200));
        });
        using var transport = RestTestSupport.TransportWith(RestTestSupport.Settings("api.invalid"), handler);
        var result = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, "/users/whoami", true, true, CancellationToken.None);
        Assert.True(result.Succeeded);
    }

    [Fact]
    public async Task ALongTimeoutIsCutToTheLargestTimer()
    {
        var clock = new SilentTimeProvider(Start);
        var settings = RestTestSupport.Settings("api.invalid", TimeSpan.FromDays(30));
        TimeSpan? connect = null;
        using (new RestTransport(
                   settings,
                   Oddin.OddsFeedSdk.Internal.Clock.FeedClock.Following(clock),
                   Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
                   handler => connect = handler.ConnectTimeout))
        {
            Assert.Equal(TimeSpan.FromMilliseconds(int.MaxValue), connect);
        }

        var handler = new StubHandler((_, _) => Task.FromResult(EmptyResponse(200)));
        using var transport = RestTestSupport.TransportWith(settings, handler, clock);
        var result = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, "/users/whoami", true, true, CancellationToken.None);
        Assert.True(result.Succeeded);
        Assert.Equal(TimeSpan.FromMilliseconds(int.MaxValue), clock.DueTime);
    }

    [Fact]
    public async Task TheLateResponseOfAnAbandonedAttemptIsDisposed()
    {
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler((_, _) =>
        {
            sent.TrySetResult();
            return answer.Task;
        });
        using var transport = RestTestSupport.TransportWith(RestTestSupport.Settings("api.invalid"), handler);
        using var cancellation = new CancellationTokenSource();

        var call = transport.CallAsync(HttpMethod.Get, Pool.Catalog, "/users/whoami", true, true, cancellation.Token);
        await sent.Task.OrHang("the request");
        await cancellation.CancelAsync();
        Assert.Equal(RestEnd.Cancelled, (await call.OrHang("the call")).End);
        Assert.Equal(RestTransport.CatalogPermits, transport.FreePermits(Pool.Catalog));

        answer.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new DisposingContent(disposed) });

        await disposed.Task.OrHang("the late response to be disposed");
    }

    [Fact]
    public async Task TheResponseIsDisposedWhenTheAttemptEnds()
    {
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new DisposingContent(disposed),
        }));
        using var transport = RestTestSupport.TransportWith(RestTestSupport.Settings("api.invalid"), handler);

        var result = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, "/users/whoami", true, true, CancellationToken.None);

        Assert.True(result.Succeeded);
        await disposed.Task.OrHang("the response to be disposed");
    }

    private static bool HasInChain<T>(Exception? error)
        where T : Exception
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is T)
                return true;
        }

        return false;
    }

    private static HttpResponseMessage EmptyResponse(int status) =>
        new((HttpStatusCode)status) { Content = new ByteArrayContent(Array.Empty<byte>()) };

    private static HttpResponseMessage Response(
        int status,
        HttpContent content,
        string? headerName = null,
        string? headerValue = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = content };
        if (headerName is not null)
            response.Headers.TryAddWithoutValidation(headerName, headerValue);
        return response;
    }
}
