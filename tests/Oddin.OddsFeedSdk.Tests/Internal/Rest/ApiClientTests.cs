using System.Reflection;
using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.Internal;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

/// <summary>The REST transport against the fake API: the rules one attempt can show.</summary>
public class ApiClientTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);

    private const string Summary = "/sports/en/sport_events/od:match:1/summary";
    private const string Whoami = "/users/whoami";
    private const string Producers = "/descriptions/producers";
    private const string EventRecovery = "/pre/odds/events/od:match:1/initiate_request";
    private const string StatefulRecovery = "/live/stateful_messages/events/od:match:1/initiate_request";
    private const string ProducerRecovery = "/pre/recovery/initiate_request";
    private const string LiveRecovery = "/live/recovery/initiate_request";
    private const string MarketDescriptions = "/descriptions/en/markets";
    private const string ReplayStop = "/replay/stop";
    private const string ReplayClear = "/replay/clear";

    [Fact]
    public async Task EveryCallSaysWhoIsAskingAndWhichSdk()
    {
        await using var api = await FakeRestServer.StartAsync();
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost));

        var result = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, Whoami, true, CancellationToken.None);
        var request = await api.AwaitRequestAsync("GET", RestTestSupport.Route(Whoami));

        Assert.True(result.Succeeded);
        Assert.Equal(["token"], request.Headers["x-access-token"]);
        Assert.Equal(["application/xml"], request.Headers["accept"]);
        var userAgent = Assert.Single(request.Headers["user-agent"]);
        Assert.Equal(SdkVersion.UserAgent, userAgent);
        Assert.StartsWith("oddin-netcoresdk/", userAgent, StringComparison.Ordinal);
        var sdkVersion = Assert.Single(request.Headers["x-oddin-sdk-version"]);
        Assert.Equal(SdkVersion.Version, sdkVersion);
        Assert.False(string.IsNullOrWhiteSpace(sdkVersion));
        Assert.Equal($"oddin-netcoresdk/{SdkVersion.Version} (.NET {Environment.Version})", SdkVersion.UserAgent);
        var informational = typeof(SdkVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Assert.Equal(SdkVersion.WithoutBuild(informational), SdkVersion.Version);
        Assert.Equal("2.0.0-dev", SdkVersion.WithoutBuild("2.0.0-dev+abc"));
        Assert.Equal("0.0.0-dev", SdkVersion.WithoutBuild(null));
    }

    [Fact]
    public async Task ARecoveryRequestGoesThroughWhileTheDataPoolIsExhausted()
    {
        await using var api = await FakeRestServer.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Respond(
            RestTestSupport.Route(Summary),
            new Reply(200, Fixtures.Read("rest/match_summary/match_summary.xml")).After(release.Task));
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10), restConcurrencyLimit: 2));
        try
        {
            var summaries = Enumerable.Range(0, 5)
                .Select(_ => transport.CallAsync(HttpMethod.Get, Pool.Data, Summary, true, CancellationToken.None))
                .ToArray();
            await api.AwaitRequestsAsync("GET", RestTestSupport.Route(Summary), 2);

            var recovery = await transport
                .CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, false, CancellationToken.None)
                .OrHang("the recovery request");
            var catalog = await transport
                .CallAsync(HttpMethod.Get, Pool.Catalog, MarketDescriptions, true, CancellationToken.None)
                .OrHang("the catalog request");

            Assert.True(recovery.Succeeded);
            Assert.True(catalog.Succeeded);
            Assert.Equal(2, api.Requests().Count(r => r.Method == "GET" && r.Path == RestTestSupport.Route(Summary)));

            release.TrySetResult();
            foreach (var summary in summaries)
                Assert.True((await summary.OrHang("a summary")).Succeeded);
            Assert.Equal(5, api.Requests().Count(r => r.Method == "GET" && r.Path == RestTestSupport.Route(Summary)));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task TheDeadlineCoversTheWaitForAPermit()
    {
        await using var api = await FakeRestServer.StartAsync();
        var clock = new FakeTimeProvider(Start);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Respond(
            RestTestSupport.Route(Whoami),
            new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")).After(release.Task));
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10)),
            clock);
        try
        {
            var first = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, CancellationToken.None);
            var second = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, CancellationToken.None);
            await api.AwaitRequestsAsync("GET", RestTestSupport.Route(Whoami), 2);

            var third = transport.CallAsync(HttpMethod.Get, Pool.Producer, Producers, true, CancellationToken.None);
            clock.Advance(TimeSpan.FromSeconds(10));

            var result = await third.OrHang("the third call");
            Assert.Equal(RestEnd.TimedOut, result.End);
            Assert.Equal(0, result.Status);
            Assert.Null(result.Headers);
            Assert.False(result.Succeeded);
            Assert.Equal(RestEnd.TimedOut, (await first.OrHang("the first holder")).End);
            Assert.Equal(RestEnd.TimedOut, (await second.OrHang("the second holder")).End);
            Assert.DoesNotContain(api.Requests(), r => r.Path == RestTestSupport.Route(Producers));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task TheDeadlineCoversTheQueueAndTheStalledBodyTogether()
    {
        await using var api = await FakeRestServer.StartAsync();
        var clock = new FakeTimeProvider(Start);
        var handler = new SignalingHandler(RestTestSupport.FakeHandler());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var budget = TimeSpan.FromSeconds(10);
        api.Respond(
            RestTestSupport.Route(Whoami),
            new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")).After(release.Task));
        api.Respond(
            RestTestSupport.Route(Summary),
            new Reply(200, Fixtures.Read("rest/match_summary/match_summary.xml")).StallingMidBody());
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings(api.ApiHost, budget, restConcurrencyLimit: 1),
            handler,
            clock);
        try
        {
            var first = transport.CallAsync(HttpMethod.Get, Pool.Data, Whoami, true, CancellationToken.None);
            await api.AwaitRequestAsync("GET", RestTestSupport.Route(Whoami));

            var second = transport.CallAsync(HttpMethod.Get, Pool.Data, Summary, true, CancellationToken.None);
            Assert.Equal(0, transport.FreePermits(Pool.Data));
            clock.Advance(TimeSpan.FromSeconds(4));
            Assert.False(second.IsCompleted);

            release.TrySetResult();
            Assert.True((await first.OrHang("the first call")).Succeeded);
            await api.AwaitRequestAsync("GET", RestTestSupport.Route(Summary));
            await handler.WaitForBodyReadsAsync(2).OrHang("the second body read");

            clock.Advance(budget - TimeSpan.FromSeconds(4) - TimeSpan.FromTicks(1));
            Assert.False(second.IsCompleted);

            clock.Advance(TimeSpan.FromTicks(1));
            var result = await second.OrHang("the second call", TimeSpan.FromSeconds(5));
            Assert.Equal(RestEnd.TimedOut, result.End);
            Assert.Equal(200, result.Status);
            Assert.False(result.Succeeded);
            Assert.NotNull(result.Failure);
            Assert.Equal(1, transport.FreePermits(Pool.Data));
        }
        finally
        {
            release.TrySetResult();
            api.ReleaseStalls();
        }
    }

    [Fact]
    public async Task AProducerRecoveryAndItsCallsWaitForNoEventRecovery()
    {
        await using var api = await FakeRestServer.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
            request.Path.Contains("/events/", StringComparison.Ordinal)
            && request.Path.EndsWith("/initiate_request", StringComparison.Ordinal)
                ? new Reply(202, string.Empty).After(release.Task)
                : null);
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(20)));
        try
        {
            var events = Enumerable.Range(0, 6)
                .Select(_ => transport.CallAsync(HttpMethod.Post, Pool.Recovery, EventRecovery, false, CancellationToken.None))
                .ToArray();
            await api.AwaitRequestsAsync("POST", RestTestSupport.Route(EventRecovery), 2);

            var producerCalls = new[]
            {
                transport.CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, false, CancellationToken.None),
                transport.CallAsync(HttpMethod.Post, Pool.Producer, LiveRecovery, false, CancellationToken.None),
                transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, CancellationToken.None),
                transport.CallAsync(HttpMethod.Get, Pool.Producer, Producers, true, CancellationToken.None),
            };
            foreach (var call in producerCalls)
                Assert.True((await call.OrHang("a producer call")).Succeeded);
            Assert.Equal(2, api.Requests().Count(r => r.Method == "POST" && r.Path == RestTestSupport.Route(EventRecovery)));

            release.TrySetResult();
            foreach (var call in events)
                Assert.True((await call.OrHang("an event recovery")).Succeeded);
            Assert.Equal(6, api.Requests().Count(r => r.Method == "POST" && r.Path == RestTestSupport.Route(EventRecovery)));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task TheProducersRecoveriesHoldTheProducerPermitsAndNoEventRecoveryWaitsForThem()
    {
        await using var api = await FakeRestServer.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
            request.Path.EndsWith("/recovery/initiate_request", StringComparison.Ordinal)
                ? new Reply(202, string.Empty).After(release.Task)
                : null);
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(20)));
        try
        {
            var pre = transport.CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, false, CancellationToken.None);
            var live = transport.CallAsync(HttpMethod.Post, Pool.Producer, LiveRecovery, false, CancellationToken.None);
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(ProducerRecovery));
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(LiveRecovery));

            var whoami = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, CancellationToken.None);
            var producers = transport.CallAsync(HttpMethod.Get, Pool.Producer, Producers, true, CancellationToken.None);

            var eventOdds = await transport
                .CallAsync(HttpMethod.Post, Pool.Recovery, EventRecovery, false, CancellationToken.None)
                .OrHang("the event odds recovery");
            var eventStateful = await transport
                .CallAsync(HttpMethod.Post, Pool.Recovery, StatefulRecovery, false, CancellationToken.None)
                .OrHang("the event stateful recovery");
            Assert.True(eventOdds.Succeeded);
            Assert.True(eventStateful.Succeeded);
            Assert.Equal(1, api.Requests().Count(r => r.Method == "POST" && r.Path == RestTestSupport.Route(EventRecovery)));
            Assert.DoesNotContain(api.Requests(), r => r.Path == RestTestSupport.Route(Whoami));
            Assert.DoesNotContain(api.Requests(), r => r.Path == RestTestSupport.Route(Producers));

            release.TrySetResult();
            Assert.True((await pre.OrHang("the pre recovery")).Succeeded);
            Assert.True((await live.OrHang("the live recovery")).Succeeded);
            Assert.True((await whoami.OrHang("whoami")).Succeeded);
            Assert.True((await producers.OrHang("the producer list")).Succeeded);

            Assert.True((await transport
                .CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, CancellationToken.None)
                .OrHang("whoami again")).Succeeded);
            Assert.True((await transport
                .CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, false, CancellationToken.None)
                .OrHang("a recovery again")).Succeeded);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task TwoProducersRecoveriesAreInFlightAtOnceWhileEventRecoveriesHoldTheirPermits()
    {
        await using var api = await FakeRestServer.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
            request.Path.EndsWith("/initiate_request", StringComparison.Ordinal)
                ? new Reply(202, string.Empty).After(release.Task)
                : null);
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(20)));
        try
        {
            var events = Enumerable.Range(0, 4)
                .Select(_ => transport.CallAsync(HttpMethod.Post, Pool.Recovery, EventRecovery, false, CancellationToken.None))
                .ToArray();
            await api.AwaitRequestsAsync("POST", RestTestSupport.Route(EventRecovery), 2);

            var pre = transport.CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, false, CancellationToken.None);
            var live = transport.CallAsync(HttpMethod.Post, Pool.Producer, LiveRecovery, false, CancellationToken.None);
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(ProducerRecovery));
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(LiveRecovery));
            Assert.Equal(2, api.Requests().Count(r => r.Method == "POST" && r.Path == RestTestSupport.Route(EventRecovery)));

            release.TrySetResult();
            Assert.True((await pre.OrHang("the pre recovery")).Succeeded);
            Assert.True((await live.OrHang("the live recovery")).Succeeded);
            foreach (var call in events)
                Assert.True((await call.OrHang("an event recovery")).Succeeded);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ABodyThatStallsMidwayIsCutOffAtTheDeadline()
    {
        await using var api = await FakeRestServer.StartAsync();
        var clock = new FakeTimeProvider(Start);
        var handler = new SignalingHandler(RestTestSupport.FakeHandler());
        api.Respond(
            RestTestSupport.Route(Summary),
            new Reply(200, Fixtures.Read("rest/match_summary/match_summary.xml")).StallingMidBody());
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10)),
            handler,
            clock);
        try
        {
            var call = transport.CallAsync(HttpMethod.Get, Pool.Data, Summary, true, CancellationToken.None);
            await api.AwaitRequestAsync("GET", RestTestSupport.Route(Summary));
            await handler.WaitForBodyReadsAsync(1).OrHang("the body read");

            clock.Advance(TimeSpan.FromSeconds(10));

            var result = await call.OrHang("the stalled call");
            Assert.Equal(RestEnd.TimedOut, result.End);
            Assert.Equal(200, result.Status);
            Assert.NotNull(result.Headers);
            Assert.False(result.Succeeded);
            Assert.NotNull(result.Failure);
        }
        finally
        {
            api.ReleaseStalls();
        }
    }

    [Fact]
    public async Task ARedirectIsNotFollowed()
    {
        await using var api = await FakeRestServer.StartAsync();
        await using var elsewhere = await FakeRestServer.StartAsync();
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost));
        api.Respond(
            RestTestSupport.Route(Whoami),
            new Reply(302, string.Empty).WithHeader("Location", $"https://{elsewhere.ApiHost}{RestTestSupport.Route(Whoami)}"));

        var result = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, Whoami, true, CancellationToken.None);

        Assert.Equal(302, result.Status);
        Assert.Equal(RestEnd.Answered, result.End);
        Assert.False(result.Succeeded);
        Assert.NotNull(result.Headers);
        Assert.Empty(elsewhere.Requests());
    }

    [Fact]
    public async Task ARecoveryRequestTheApiAcceptedIsDoneWhateverItsBodyDoes()
    {
        await using var api = await FakeRestServer.StartAsync();
        var clock = new FakeTimeProvider(Start);
        var handler = new SignalingHandler(RestTestSupport.FakeHandler());
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10)),
            handler,
            clock);
        try
        {
            api.Respond(RestTestSupport.Route(ProducerRecovery), new Reply(202, "<accepted/>").CutOffMidBody());
            var cut = await transport
                .CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, false, CancellationToken.None)
                .OrHang("the cut-off answer");
            Assert.Equal(RestEnd.Answered, cut.End);
            Assert.Equal(202, cut.Status);
            Assert.True(cut.Succeeded);
            Assert.Null(cut.Failure);
            Assert.NotEmpty(cut.Body);

            api.Respond(RestTestSupport.Route(ProducerRecovery), new Reply(202, "<accepted/>").StallingMidBody());
            var stalled = transport.CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, false, CancellationToken.None);
            await api.AwaitRequestsAsync("POST", RestTestSupport.Route(ProducerRecovery), 2);
            await handler.WaitForBodyReadsAsync(2).OrHang("the second body read");
            clock.Advance(TimeSpan.FromSeconds(10));

            var result = await stalled.OrHang("the stalled answer");
            Assert.Equal(RestEnd.TimedOut, result.End);
            Assert.Equal(202, result.Status);
            Assert.True(result.Succeeded);
            Assert.Null(result.Failure);
            Assert.Equal(2, api.Requests().Count(r => r.Method == "POST" && r.Path == RestTestSupport.Route(ProducerRecovery)));
        }
        finally
        {
            api.ReleaseStalls();
        }
    }

    [Fact]
    public async Task ACallThatNeedsNoBodyIsDoneWhenTheApiAcceptedItWhateverTheSizeOfItsBody()
    {
        await using var api = await FakeRestServer.StartAsync();
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost),
            maxBytes: 50,
            maxErrorBytes: 50);
        var big = "<accepted>" + new string(' ', 5000) + "</accepted>";

        api.Respond(RestTestSupport.Route(ReplayStop), new Reply(202, big));
        var stop = await transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, CancellationToken.None);
        Assert.True(stop.Succeeded);
        Assert.Equal(202, stop.Status);
        Assert.Equal(1, api.Requests().Count(r => r.Method == "POST" && r.Path == RestTestSupport.Route(ReplayStop)));

        api.Respond(RestTestSupport.Route("/replay/events/od:match:1"), new Reply(200, big));
        var put = await transport.CallAsync(
            HttpMethod.Put,
            Pool.Data,
            "/replay/events/od:match:1",
            false,
            CancellationToken.None);
        Assert.True(put.Succeeded);
        Assert.Equal(200, put.Status);
        Assert.Equal(1, api.Requests().Count(r => r.Method == "PUT" && r.Path == RestTestSupport.Route("/replay/events/od:match:1")));

        api.Respond(RestTestSupport.Route(ProducerRecovery), new Reply(202, big));
        var recovery = await transport.CallAsync(
            HttpMethod.Post,
            Pool.Producer,
            ProducerRecovery,
            false,
            CancellationToken.None);
        Assert.True(recovery.Succeeded);
        Assert.Equal(202, recovery.Status);
        Assert.Equal(1, api.Requests().Count(r => r.Method == "POST" && r.Path == RestTestSupport.Route(ProducerRecovery)));

        api.Respond(RestTestSupport.Route(Whoami), new Reply(200, big));
        var whoami = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, Whoami, true, CancellationToken.None);
        Assert.False(whoami.Succeeded);
        Assert.Equal(200, whoami.Status);
        Assert.Equal(RestEnd.Answered, whoami.End);
        var tooLarge = Assert.IsType<IOException>(whoami.Failure);
        Assert.Contains("the answer is over 50 bytes", tooLarge.Message, StringComparison.Ordinal);
        Assert.Equal(1, api.Requests().Count(r => r.Method == "GET" && r.Path == RestTestSupport.Route(Whoami)));

        api.Respond(RestTestSupport.Route(ReplayClear), new Reply(500, big));
        var clear = await transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayClear, false, CancellationToken.None);
        Assert.Equal(500, clear.Status);
        Assert.Equal(RestEnd.Answered, clear.End);
        Assert.False(clear.Succeeded);
        Assert.Null(clear.Failure);
        Assert.Equal(50, clear.Body.Length);
        Assert.Equal(1, api.Requests().Count(r => r.Method == "POST" && r.Path == RestTestSupport.Route(ReplayClear)));
    }

    [Fact]
    public async Task NothingIsSentOnceTheDeadlineHasPassed()
    {
        await using var api = await FakeRestServer.StartAsync();
        var clock = new SilentTimeProvider(Start);
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.Zero),
            clock);

        var result = await transport.CallAsync(HttpMethod.Get, Pool.Producer, Producers, true, CancellationToken.None);

        Assert.Equal(RestEnd.TimedOut, result.End);
        Assert.Equal(0, result.Status);
        Assert.Null(result.Headers);
        Assert.False(result.Succeeded);
        Assert.Null(clock.DueTime);
        Assert.Empty(api.Requests());
    }

    [Fact]
    public async Task ASuccessWhoseBodyStallsHoldsItsPermitUntilTheDeadlineAndTheReadFails()
    {
        await using var api = await FakeRestServer.StartAsync();
        var clock = new FakeTimeProvider(Start);
        var handler = new SignalingHandler(RestTestSupport.FakeHandler());
        var budget = TimeSpan.FromSeconds(2);
        var other = "/sports/en/sport_events/od:match:2/summary";
        api.Respond(
            RestTestSupport.Route(Summary),
            new Reply(200, Fixtures.Read("rest/match_summary/match_summary.xml")).StallingMidBody());
        api.Respond(RestTestSupport.Route(other), 200, Fixtures.Read("rest/match_summary/match_summary.xml"));
        var arrived = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
        {
            if (request.Path == RestTestSupport.Route(other))
                arrived.TrySetResult(clock.GetUtcNow());
            return null;
        });
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings(api.ApiHost, budget, restConcurrencyLimit: 1),
            handler,
            clock);
        try
        {
            var started = clock.GetUtcNow();
            var first = transport.CallAsync(HttpMethod.Get, Pool.Data, Summary, true, CancellationToken.None);
            await api.AwaitRequestAsync("GET", RestTestSupport.Route(Summary));
            await handler.WaitForBodyReadsAsync(1).OrHang("the body read");
            Assert.Equal(0, transport.FreePermits(Pool.Data));

            clock.Advance(TimeSpan.FromSeconds(1));
            var second = transport.CallAsync(HttpMethod.Get, Pool.Data, other, true, CancellationToken.None);
            clock.Advance(TimeSpan.FromSeconds(1));

            var firstResult = await first.OrHang("the stalled call");
            var secondResult = await second.OrHang("the second call");
            var arrivedAt = await arrived.Task.OrHang("the second request");

            Assert.Equal(RestEnd.TimedOut, firstResult.End);
            Assert.Equal(200, firstResult.Status);
            Assert.False(firstResult.Succeeded);
            Assert.NotNull(firstResult.Failure);
            Assert.True(secondResult.Succeeded);
            Assert.Equal(200, secondResult.Status);
            Assert.Equal(RestEnd.Answered, secondResult.End);
            Assert.True(arrivedAt >= started + budget, $"arrived at {arrivedAt}, started at {started}");
            Assert.True(arrivedAt < started + budget + TimeSpan.FromSeconds(5));
            Assert.Equal(1, api.Requests().Count(r => r.Method == "GET" && r.Path == RestTestSupport.Route(Summary)));
        }
        finally
        {
            api.ReleaseStalls();
        }
    }

    [Fact]
    public async Task ASuccessWhoseBodyStallsHoldsItsPermitUntilTheDeadlineAndControlIsDone()
    {
        await using var api = await FakeRestServer.StartAsync();
        var clock = new FakeTimeProvider(Start);
        var handler = new SignalingHandler(RestTestSupport.FakeHandler());
        var budget = TimeSpan.FromSeconds(2);
        var other = "/sports/en/sport_events/od:match:2/summary";
        api.Respond(RestTestSupport.Route(ReplayStop), new Reply(202, "<accepted/>").StallingMidBody());
        api.Respond(RestTestSupport.Route(other), 200, Fixtures.Read("rest/match_summary/match_summary.xml"));
        var arrived = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
        {
            if (request.Path == RestTestSupport.Route(other))
                arrived.TrySetResult(clock.GetUtcNow());
            return null;
        });
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings(api.ApiHost, budget, restConcurrencyLimit: 1),
            handler,
            clock);
        try
        {
            var started = clock.GetUtcNow();
            var first = transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, CancellationToken.None);
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(ReplayStop));
            await handler.WaitForBodyReadsAsync(1).OrHang("the body read");
            Assert.Equal(0, transport.FreePermits(Pool.Data));

            clock.Advance(TimeSpan.FromSeconds(1));
            var second = transport.CallAsync(HttpMethod.Get, Pool.Data, other, true, CancellationToken.None);
            clock.Advance(TimeSpan.FromSeconds(1));

            var firstResult = await first.OrHang("the stalled control");
            var secondResult = await second.OrHang("the second call");
            var arrivedAt = await arrived.Task.OrHang("the second request");

            Assert.Equal(RestEnd.TimedOut, firstResult.End);
            Assert.Equal(202, firstResult.Status);
            Assert.True(firstResult.Succeeded);
            Assert.Null(firstResult.Failure);
            Assert.True(secondResult.Succeeded);
            Assert.True(arrivedAt >= started + budget, $"arrived at {arrivedAt}, started at {started}");
            Assert.True(arrivedAt < started + budget + TimeSpan.FromSeconds(5));
            Assert.Equal(1, api.Requests().Count(r => r.Method == "POST" && r.Path == RestTestSupport.Route(ReplayStop)));
        }
        finally
        {
            api.ReleaseStalls();
        }
    }

    [Fact]
    public async Task AClosedClientCallsNothing()
    {
        await using var api = await FakeRestServer.StartAsync();
        var clock = new SilentTimeProvider(Start);
        var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost), clock);
        transport.Dispose();

        var result = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, Whoami, true, CancellationToken.None);

        Assert.Equal(RestEnd.Closed, result.End);
        Assert.Equal(0, result.Status);
        Assert.Null(result.Headers);
        Assert.False(result.Succeeded);
        Assert.Null(clock.DueTime);
        Assert.Empty(api.Requests());
    }

    [Fact]
    public async Task ClosingEndsAReplayRequestOnTheWireAndFreesItsPermit()
    {
        await using var api = await FakeRestServer.StartAsync();
        await CloseWithRequestsOnTheWire(
            api,
            [RestTestSupport.Route(ReplayStop)],
            [transport => transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, CancellationToken.None)],
            transport => transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayClear, false, CancellationToken.None));
    }

    [Fact]
    public async Task ClosingEndsTheProducerRecoveriesOnTheWireAndFreesTheirPermits()
    {
        await using var api = await FakeRestServer.StartAsync();
        await CloseWithRequestsOnTheWire(
            api,
            [RestTestSupport.Route(ProducerRecovery), RestTestSupport.Route(LiveRecovery)],
            [
                transport => transport.CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, false, CancellationToken.None),
                transport => transport.CallAsync(HttpMethod.Post, Pool.Producer, LiveRecovery, false, CancellationToken.None),
            ],
            transport => transport.CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, false, CancellationToken.None));
    }

    private static async Task CloseWithRequestsOnTheWire(
        FakeRestServer api,
        string[] paths,
        Func<RestTransport, Task<RestResult>>[] onTheWire,
        Func<RestTransport, Task<RestResult>> queued)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
            request.Method == "POST" && paths.Contains(request.Path, StringComparer.Ordinal)
                ? new Reply(202, string.Empty).After(release.Task)
                : null);
        var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(20), restConcurrencyLimit: 1));
        try
        {
            var held = new List<Task<RestResult>>();
            foreach (var call in onTheWire)
                held.Add(call(transport));
            foreach (var path in paths)
                await api.AwaitRequestAsync("POST", path);

            var waiting = queued(transport);
            transport.Dispose();

            foreach (var call in held)
            {
                var result = await call.OrHang("a call on the wire");
                Assert.Equal(RestEnd.Closed, result.End);
                Assert.False(result.Succeeded);
            }

            var queuedResult = await waiting.OrHang("the queued call");
            Assert.Equal(RestEnd.Closed, queuedResult.End);
            Assert.False(queuedResult.Succeeded);
            Assert.Equal(paths.Length, api.Requests().Count);
        }
        finally
        {
            release.TrySetResult();
            transport.Dispose();
        }
    }
}
