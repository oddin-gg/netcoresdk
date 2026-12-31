using System.Globalization;
using System.Net;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.Internal;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

/// <summary>The REST transport against the fake API: what a call sends, repeats and answers.</summary>
public partial class ApiClientTests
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
    private const string ReplayPlay = "/replay/play";
    private const string VoidReasons = "/descriptions/void_reasons";
    private const string NoVoidReasons = "<void_reasons response_code=\"OK\"/>";
    private const string Refused = "<response response_code=\"FORBIDDEN\"><action>whoami</action><message>token refused</message></response>";

    [Fact]
    public async Task EveryCallSaysWhoIsAskingAndWhichSdk()
    {
        await using var api = await FakeRestServer.StartAsync();
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost));

        var result = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, Whoami, true, true, CancellationToken.None);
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
                .Select(_ => transport.CallAsync(HttpMethod.Get, Pool.Data, Summary, true, true, CancellationToken.None))
                .ToArray();
            await api.AwaitRequestsAsync("GET", RestTestSupport.Route(Summary), 2);

            var recovery = await transport
                .CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, true, false, CancellationToken.None)
                .OrHang("the recovery request");
            var catalog = await transport
                .CallAsync(HttpMethod.Get, Pool.Catalog, MarketDescriptions, true, true, CancellationToken.None)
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
            var first = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None);
            var second = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None);
            await api.AwaitRequestsAsync("GET", RestTestSupport.Route(Whoami), 2);

            var third = transport.CallAsync(HttpMethod.Get, Pool.Producer, Producers, true, true, CancellationToken.None);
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
            var first = transport.CallAsync(HttpMethod.Get, Pool.Data, Whoami, true, true, CancellationToken.None);
            await api.AwaitRequestAsync("GET", RestTestSupport.Route(Whoami));

            var second = transport.CallAsync(HttpMethod.Get, Pool.Data, Summary, true, true, CancellationToken.None);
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
                .Select(_ => transport.CallAsync(HttpMethod.Post, Pool.Recovery, EventRecovery, true, false, CancellationToken.None))
                .ToArray();
            await api.AwaitRequestsAsync("POST", RestTestSupport.Route(EventRecovery), 2);

            var producerCalls = new[]
            {
                transport.CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, true, false, CancellationToken.None),
                transport.CallAsync(HttpMethod.Post, Pool.Producer, LiveRecovery, true, false, CancellationToken.None),
                transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None),
                transport.CallAsync(HttpMethod.Get, Pool.Producer, Producers, true, true, CancellationToken.None),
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
            var pre = transport.CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, true, false, CancellationToken.None);
            var live = transport.CallAsync(HttpMethod.Post, Pool.Producer, LiveRecovery, true, false, CancellationToken.None);
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(ProducerRecovery));
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(LiveRecovery));

            var whoami = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None);
            var producers = transport.CallAsync(HttpMethod.Get, Pool.Producer, Producers, true, true, CancellationToken.None);

            var eventOdds = await transport
                .CallAsync(HttpMethod.Post, Pool.Recovery, EventRecovery, true, false, CancellationToken.None)
                .OrHang("the event odds recovery");
            var eventStateful = await transport
                .CallAsync(HttpMethod.Post, Pool.Recovery, StatefulRecovery, true, false, CancellationToken.None)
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
                .CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None)
                .OrHang("whoami again")).Succeeded);
            Assert.True((await transport
                .CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, true, false, CancellationToken.None)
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
                .Select(_ => transport.CallAsync(HttpMethod.Post, Pool.Recovery, EventRecovery, true, false, CancellationToken.None))
                .ToArray();
            await api.AwaitRequestsAsync("POST", RestTestSupport.Route(EventRecovery), 2);

            var pre = transport.CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, true, false, CancellationToken.None);
            var live = transport.CallAsync(HttpMethod.Post, Pool.Producer, LiveRecovery, true, false, CancellationToken.None);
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
            var call = transport.CallAsync(HttpMethod.Get, Pool.Data, Summary, true, true, CancellationToken.None);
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

        var result = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, Whoami, true, true, CancellationToken.None);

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
                .CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, true, false, CancellationToken.None)
                .OrHang("the cut-off answer");
            Assert.Equal(RestEnd.Answered, cut.End);
            Assert.Equal(202, cut.Status);
            Assert.True(cut.Succeeded);
            Assert.Null(cut.Failure);
            Assert.NotEmpty(cut.Body);

            api.Respond(RestTestSupport.Route(ProducerRecovery), new Reply(202, "<accepted/>").StallingMidBody());
            var stalled = transport.CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, true, false, CancellationToken.None);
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
        var stop = await transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, false, CancellationToken.None);
        Assert.True(stop.Succeeded);
        Assert.Equal(202, stop.Status);
        Assert.Equal(1, api.Requests().Count(r => r.Method == "POST" && r.Path == RestTestSupport.Route(ReplayStop)));

        api.Respond(RestTestSupport.Route("/replay/events/od:match:1"), new Reply(200, big));
        var put = await transport.CallAsync(
            HttpMethod.Put,
            Pool.Data,
            "/replay/events/od:match:1",
            false,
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
            true,
            false,
            CancellationToken.None);
        Assert.True(recovery.Succeeded);
        Assert.Equal(202, recovery.Status);
        Assert.Equal(1, api.Requests().Count(r => r.Method == "POST" && r.Path == RestTestSupport.Route(ProducerRecovery)));

        api.Respond(RestTestSupport.Route(Whoami), new Reply(200, big));
        var whoami = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, Whoami, true, true, CancellationToken.None);
        Assert.False(whoami.Succeeded);
        Assert.Equal(200, whoami.Status);
        Assert.Equal(RestEnd.Answered, whoami.End);
        var tooLarge = Assert.IsAssignableFrom<IOException>(whoami.Failure);
        Assert.Contains("the answer is over 50 bytes", tooLarge.Message, StringComparison.Ordinal);
        Assert.Equal(1, api.Requests().Count(r => r.Method == "GET" && r.Path == RestTestSupport.Route(Whoami)));

        api.Respond(RestTestSupport.Route(ReplayClear), new Reply(500, big));
        var clear = await transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayClear, false, false, CancellationToken.None);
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

        var result = await transport.CallAsync(HttpMethod.Get, Pool.Producer, Producers, true, true, CancellationToken.None);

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
            var first = transport.CallAsync(HttpMethod.Get, Pool.Data, Summary, true, true, CancellationToken.None);
            await api.AwaitRequestAsync("GET", RestTestSupport.Route(Summary));
            await handler.WaitForBodyReadsAsync(1).OrHang("the body read");
            Assert.Equal(0, transport.FreePermits(Pool.Data));

            clock.Advance(TimeSpan.FromSeconds(1));
            var second = transport.CallAsync(HttpMethod.Get, Pool.Data, other, true, true, CancellationToken.None);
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
            var first = transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, false, CancellationToken.None);
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(ReplayStop));
            await handler.WaitForBodyReadsAsync(1).OrHang("the body read");
            Assert.Equal(0, transport.FreePermits(Pool.Data));

            clock.Advance(TimeSpan.FromSeconds(1));
            var second = transport.CallAsync(HttpMethod.Get, Pool.Data, other, true, true, CancellationToken.None);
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

        var result = await transport.CallAsync(HttpMethod.Get, Pool.Catalog, Whoami, true, true, CancellationToken.None);

        Assert.Equal(RestEnd.Closed, result.End);
        Assert.Equal(0, result.Status);
        Assert.Null(result.Headers);
        Assert.False(result.Succeeded);
        Assert.Equal(0, result.AtMono);
        Assert.Equal(0, result.Attempts);
        Assert.Null(result.RetryAfter);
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
            [transport => transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, false, CancellationToken.None)],
            transport => transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayClear, false, false, CancellationToken.None));
    }

    [Fact]
    public async Task ClosingEndsTheProducerRecoveriesOnTheWireAndFreesTheirPermits()
    {
        await using var api = await FakeRestServer.StartAsync();
        await CloseWithRequestsOnTheWire(
            api,
            [RestTestSupport.Route(ProducerRecovery), RestTestSupport.Route(LiveRecovery)],
            [
                transport => transport.CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, true, false, CancellationToken.None),
                transport => transport.CallAsync(HttpMethod.Post, Pool.Producer, LiveRecovery, true, false, CancellationToken.None),
            ],
            transport => transport.CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, true, false, CancellationToken.None));
    }

    [Fact]
    public async Task ADateInThePastLeavesTheBackoffAlone()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(Whoami),
            new Reply(429, string.Empty).WithHeader("Retry-After", "Sun, 06 Nov 1994 08:49:37 GMT"),
            new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")));
        var clock = new TimerCountingClock(Start);
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(5)),
            clock);

        var call = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None);
        await api.AwaitRequestAsync("GET", RestTestSupport.Route(Whoami));
        var pause = await clock.WaitForTimerAsync(1).OrHang("the pause");
        Assert.InRange(pause.TotalMilliseconds, 350, 650);
        clock.Advance(pause);
        var result = await call.OrHang("the call");

        Assert.True(result.Succeeded);
        Assert.Equal(2, api.Requests().Count);
    }

    [Fact]
    public async Task AFailedConnectionIsRetriedForReadsAndRecoveryButNotForReplayControl()
    {
        var handler = new StubHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused")));
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings("api.invalid", TimeSpan.FromSeconds(5));
        using var transport = RestTestSupport.TransportWith(settings, handler, clock);

        var read = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None);
        await AdvancePauseAsync(clock, 1);
        await AdvancePauseAsync(clock, 2);
        var readResult = await read.OrHang("the read");
        Assert.Equal(RestEnd.NoAnswer, readResult.End);
        Assert.Equal(3, readResult.Attempts);
        Assert.Equal(3, handler.Calls);

        var recovery = transport
            .CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, true, false, CancellationToken.None);
        await AdvancePauseAsync(clock, 4);
        await AdvancePauseAsync(clock, 5);
        Assert.Equal(RestEnd.NoAnswer, (await recovery.OrHang("the recovery")).End);
        Assert.Equal(6, handler.Calls);

        var replay = await transport
            .CallAsync(HttpMethod.Post, Pool.Data, ReplayPlay, false, false, CancellationToken.None)
            .OrHang("the replay control");
        Assert.Equal(RestEnd.NoAnswer, replay.End);
        Assert.NotNull(replay.Failure);
        Assert.Equal(1, replay.Attempts);
        Assert.Equal(7, handler.Calls);
    }

    [Fact]
    public async Task APermitIsFreeWhileAFailedCallWaitsToTryAgain()
    {
        var handler = new StubHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused")));
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings("api.invalid", TimeSpan.FromSeconds(5), restConcurrencyLimit: 1);
        using var transport = RestTestSupport.TransportWith(settings, handler, clock);

        var retrying = transport.CallAsync(HttpMethod.Get, Pool.Data, Summary, true, true, CancellationToken.None);
        var firstPause = await clock.WaitForTimerAsync(1).OrHang("the pause");
        Assert.Equal(1, transport.FreePermits(Pool.Data));

        var replay = await transport
            .CallAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, false, CancellationToken.None)
            .OrHang("the replay control");
        Assert.Equal(RestEnd.NoAnswer, replay.End);
        Assert.Equal(1, replay.Attempts);

        clock.Advance(firstPause);
        await AdvancePauseAsync(clock, 3);
        var result = await retrying.OrHang("the retrying call");
        Assert.Equal(3, result.Attempts);
        Assert.False(result.Succeeded);
        Assert.Equal(4, handler.Calls);
    }

    [Fact]
    public async Task AReadGivesUpAfterThreeAttempts()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(500, string.Empty));
        var clock = new TimerCountingClock(Start);
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(5)),
            clock);

        var call = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None);
        var first = await clock.WaitForTimerAsync(1).OrHang("the first pause");
        Assert.InRange(first.TotalMilliseconds, 350, 650);
        clock.Advance(first);
        var second = await clock.WaitForTimerAsync(2).OrHang("the second pause");
        Assert.InRange(second.TotalMilliseconds, 700, 1300);
        clock.Advance(second);
        var result = await call.OrHang("the call");

        Assert.Equal(RestEnd.Answered, result.End);
        Assert.Equal(500, result.Status);
        Assert.Null(result.Failure);
        Assert.Equal(3, result.Attempts);
        Assert.Contains("gave up after 3 attempts", result.Why, StringComparison.Ordinal);
        Assert.Equal(3, api.Requests().Count);
    }

    [Fact]
    public async Task AReadIsRetriedAfterAServerErrorAndControlIsNot()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(Whoami),
            new Reply(503, string.Empty),
            new Reply(502, string.Empty),
            new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")));
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(5));
        using var transport = RestTestSupport.Transport(settings, clock);

        var read = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None);
        await AdvancePauseAsync(clock, 1);
        await AdvancePauseAsync(clock, 2);
        Assert.True((await read.OrHang("the read")).Succeeded);
        Assert.Equal(3, api.Requests().Count(r => r.Path == RestTestSupport.Route(Whoami)));

        api.Respond(RestTestSupport.Route(ReplayPlay), new Reply(503, string.Empty), new Reply(202, string.Empty));
        var replay = await transport
            .CallAsync(HttpMethod.Post, Pool.Data, ReplayPlay, false, false, CancellationToken.None)
            .OrHang("the replay control");
        Assert.Equal(RestEnd.Answered, replay.End);
        Assert.Equal(503, replay.Status);
        Assert.Equal(1, replay.Attempts);
        Assert.Single(api.Requests(), r => r.Path == RestTestSupport.Route(ReplayPlay));

        api.Respond(RestTestSupport.Route(ProducerRecovery), new Reply(500, string.Empty), new Reply(202, string.Empty));
        var recovery = transport
            .CallAsync(HttpMethod.Post, Pool.Producer, ProducerRecovery, true, false, CancellationToken.None);
        await AdvancePauseAsync(clock, 5);
        Assert.True((await recovery.OrHang("the recovery")).Succeeded);
        Assert.Equal(2, api.Requests().Count(r => r.Path == RestTestSupport.Route(ProducerRecovery)));
    }

    [Fact]
    public async Task ASuccessOverTheSizeLimitFailsAtOnceAndAnErrorIsCutShort()
    {
        await using var api = await FakeRestServer.StartAsync();
        var padded = Fixtures.Read("rest/whoami/bookmaker_details.xml") + new string(' ', 100_000);
        var size = System.Text.Encoding.UTF8.GetByteCount(padded);
        api.Respond(RestTestSupport.Route(Whoami), new Reply(200, padded));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using (var exact = RestTestSupport.Transport(settings, maxBytes: size, maxErrorBytes: 50))
        {
            var ok = await exact.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None);
            Assert.True(ok.Succeeded);
        }

        using (var tight = RestTestSupport.Transport(settings, maxBytes: size - 1, maxErrorBytes: 50))
        {
            var over = await tight.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None);
            Assert.False(over.Succeeded);
            Assert.Equal(200, over.Status);
            Assert.Equal(1, over.Attempts);
            var tooLarge = Assert.IsAssignableFrom<IOException>(over.Failure);
            Assert.Equal($"the answer is over {size - 1} bytes", tooLarge.Message);
            Assert.Equal(tooLarge.Message, over.Why);
            Assert.Equal(2, api.Requests().Count(r => r.Path == RestTestSupport.Route(Whoami)));

            api.Respond(RestTestSupport.Route(Producers), new Reply(200, Fixtures.Read("rest/producers/producers.xml")));
            var producers = await tight
                .CallAsync(HttpMethod.Get, Pool.Producer, Producers, true, true, CancellationToken.None)
                .OrHang("the producer list");
            Assert.True(producers.Succeeded);

            api.Respond(
                RestTestSupport.Route(Whoami),
                new Reply(403, Refused + new string(' ', 1_000)).StallingMidBody());
            try
            {
                var refused = await tight
                    .CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None)
                    .OrHang("the refused call");
                Assert.Equal(403, refused.Status);
                Assert.Equal(RestEnd.Answered, refused.End);
                Assert.False(refused.Succeeded);
                Assert.Null(refused.Failure);
                Assert.Equal(50, refused.Body.Length);
                Assert.Equal(1, refused.Attempts);
                Assert.Contains("answered 403", refused.Why, StringComparison.Ordinal);
            }
            finally
            {
                api.ReleaseStalls();
            }
        }
    }

    [Fact]
    public async Task ASuccessWhoseBodyBreaksOffIsReadAgainUnlessItWasControl()
    {
        await using var api = await FakeRestServer.StartAsync();
        var summary = Fixtures.Read("rest/match_summary/match_summary.xml");
        api.Respond(
            RestTestSupport.Route(Summary),
            new Reply(200, summary).CutOffMidBody(),
            new Reply(200, summary));
        var clock = new TimerCountingClock(Start);
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(5)),
            clock);

        var read = transport.CallAsync(HttpMethod.Get, Pool.Data, Summary, true, true, CancellationToken.None);
        await AdvancePauseAsync(clock, 1);
        Assert.True((await read.OrHang("the summary")).Succeeded);
        Assert.Equal(2, api.Requests().Count(r => r.Path == RestTestSupport.Route(Summary)));

        api.Respond(RestTestSupport.Route(ReplayClear), new Reply(202, "<accepted/>").CutOffMidBody());
        var clear = await transport
            .CallAsync(HttpMethod.Post, Pool.Data, ReplayClear, false, false, CancellationToken.None)
            .OrHang("the replay clear");
        Assert.True(clear.Succeeded);
        Assert.Equal(202, clear.Status);
        Assert.Null(clear.Failure);
        Assert.Single(api.Requests(), r => r.Path == RestTestSupport.Route(ReplayClear));

        var always = "/sports/en/sport_events/od:match:2/summary";
        api.Respond(RestTestSupport.Route(always), new Reply(200, summary).CutOffMidBody());
        var broken = transport.CallAsync(HttpMethod.Get, Pool.Data, always, true, true, CancellationToken.None);
        await AdvancePauseAsync(clock, 4);
        await AdvancePauseAsync(clock, 5);
        var result = await broken.OrHang("the broken summary");
        Assert.False(result.Succeeded);
        Assert.Equal(200, result.Status);
        Assert.Equal(RestEnd.Answered, result.End);
        Assert.IsAssignableFrom<IOException>(result.Failure);
        Assert.Equal(3, result.Attempts);
        Assert.Equal(3, api.Requests().Count(r => r.Path == RestTestSupport.Route(always)));
    }

    [Fact]
    public async Task ARequestThatMayNotBeRepeatedIsNotSentAgainWhenItsSuccessBreaksOff()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ReplayClear), new Reply(200, "<accepted/>").CutOffMidBody());
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(5)),
            new FakeTimeProvider(Start));

        var clear = await transport
            .CallAsync(HttpMethod.Post, Pool.Data, ReplayClear, false, needsBody: true, CancellationToken.None)
            .OrHang("the replay clear");

        Assert.False(clear.Succeeded);
        Assert.Equal(200, clear.Status);
        Assert.Equal(1, clear.Attempts);
        Assert.Single(api.Requests(), r => r.Path == RestTestSupport.Route(ReplayClear));
    }

    [Fact]
    public async Task ABodyThatStallsIsStillJudgedByItsStatus()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(403, Refused).StallingMidBody());
        api.Respond(RestTestSupport.Route(ReplayStop), new Reply(202, "<accepted/>").StallingMidBody());
        var clock = new FakeTimeProvider(Start);
        var handler = new SignalingHandler(RestTestSupport.FakeHandler());
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromMilliseconds(800)),
            handler,
            clock);
        try
        {
            var call = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None);
            await api.AwaitRequestAsync("GET", RestTestSupport.Route(Whoami));
            await handler.WaitForBodyReadsAsync(1).OrHang("the body read");
            clock.Advance(TimeSpan.FromMilliseconds(800));
            var refused = await call.OrHang("the refused call");
            Assert.Equal(403, refused.Status);
            Assert.Equal(RestEnd.TimedOut, refused.End);
            Assert.False(refused.Succeeded);
            Assert.Equal(1, refused.Attempts);
            Assert.Single(api.Requests(), r => r.Path == RestTestSupport.Route(Whoami));

            var stop = transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, false, CancellationToken.None);
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(ReplayStop));
            await handler.WaitForBodyReadsAsync(2).OrHang("the second body read");
            clock.Advance(TimeSpan.FromMilliseconds(800));
            var stopped = await stop.OrHang("the replay stop");
            Assert.Equal(202, stopped.Status);
            Assert.True(stopped.Succeeded);
            Assert.Null(stopped.Failure);
            Assert.Equal(RestEnd.TimedOut, stopped.End);
            Assert.Equal(1, stopped.Attempts);
            Assert.Single(api.Requests(), r => r.Path == RestTestSupport.Route(ReplayStop));
        }
        finally
        {
            api.ReleaseStalls();
        }
    }

    [Fact]
    public async Task AnAnswerThatBreaksOffIsJudgedByItsStatus()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(403, Refused).CutOffMidBody());
        var clock = new TimerCountingClock(Start);
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(5)),
            clock);

        var refused = await transport
            .CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None)
            .OrHang("the refused call");
        Assert.Equal(403, refused.Status);
        Assert.Equal(RestEnd.Answered, refused.End);
        Assert.False(refused.Succeeded);
        Assert.IsAssignableFrom<IOException>(refused.Failure);
        Assert.Equal(1, refused.Attempts);
        Assert.Equal("answered 403", refused.Why);
        Assert.Single(api.Requests(), r => r.Path == RestTestSupport.Route(Whoami));

        api.Respond(
            RestTestSupport.Route(ReplayPlay),
            new Reply(429, Refused).CutOffMidBody(),
            new Reply(202, string.Empty));
        var play = transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayPlay, false, false, CancellationToken.None);
        await AdvancePauseAsync(clock, 2);
        var result = await play.OrHang("the replay play");
        Assert.True(result.Succeeded);
        Assert.Equal(202, result.Status);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(2, api.Requests().Count(r => r.Path == RestTestSupport.Route(ReplayPlay)));
    }

    [Fact]
    public async Task AUnixTimeInThePastOrZeroLeavesTheBackoffAlone()
    {
        await using var api = await FakeRestServer.StartAsync();
        var allowed = new[] { "0", UnixTime(-60) };
        for (var i = 0; i < allowed.Length; i++)
        {
            api.Respond(
                RestTestSupport.Route(Whoami),
                new Reply(429, string.Empty).WithHeader("Retry-After", allowed[i]),
                new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")));
            var clock = new TimerCountingClock(Start);
            using var transport = RestTestSupport.Transport(
                RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(5)),
                clock);
            var call = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None);
            await api.AwaitRequestsAsync("GET", RestTestSupport.Route(Whoami), (2 * i) + 1);
            var pause = await clock.WaitForTimerAsync(1).OrHang("the pause");
            Assert.InRange(pause.TotalMilliseconds, 350, 650);
            clock.Advance(pause);
            Assert.True((await call.OrHang("the call")).Succeeded);
            Assert.Equal(2 * (i + 1), api.Requests().Count(r => r.Path == RestTestSupport.Route(Whoami)));
        }
    }

    [Fact]
    public async Task ClosingWakesACallWaitingToTryAgain()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(429, string.Empty).WithHeader("Retry-After", "5"));
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10));
        var transport = RestTestSupport.Transport(settings, clock);
        try
        {
            var call = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None);
            await api.AwaitRequestAsync("GET", RestTestSupport.Route(Whoami));
            await clock.WaitForTimerAsync(1).OrHang("the pause");

            transport.Dispose();
            var result = await call.OrHang("the closed call");

            Assert.Equal("the feed is closed", result.Why);
            Assert.Equal(RestEnd.Closed, result.End);
            Assert.Equal(429, result.Status);
            Assert.Equal(1, result.Attempts);
            Assert.Single(api.Requests());
        }
        finally
        {
            transport.Dispose();
        }
    }

    [Fact]
    public async Task EveryAttemptIsLoggedWhenTheConfigurationAsksAndNoneOtherwise()
    {
        Assert.Equal("Oddin.OddsFeedSdk.ApiCalls", ApiCallLog.Category);
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(VoidReasons),
            new Reply(503, string.Empty),
            new Reply(200, NoVoidReasons));
        var clock = new TimerCountingClock(Start);
        var logs = new RecordingLoggerFactory();
        using (var transport = RestTestSupport.Transport(
                   RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(5)),
                   clock,
                   loggerFactory: logs))
        {
            var call = transport.CallAsync(HttpMethod.Get, Pool.Catalog, VoidReasons, true, true, CancellationToken.None);
            await AdvancePauseAsync(clock, 1);
            Assert.True((await call.OrHang("the call")).Succeeded);
        }

        Assert.Empty(logs.Lines);

        api.Respond(
            RestTestSupport.Route(VoidReasons),
            new Reply(503, string.Empty),
            new Reply(200, NoVoidReasons));
        var loggedClock = new TimerCountingClock(Start);
        var logged = new RecordingLoggerFactory();
        using (var transport = RestTestSupport.Transport(
                   RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(5), apiCallLogging: true),
                   loggedClock,
                   loggerFactory: logged))
        {
            var call = transport.CallAsync(HttpMethod.Get, Pool.Catalog, VoidReasons, true, true, CancellationToken.None);
            await AdvancePauseAsync(loggedClock, 1);
            Assert.True((await call.OrHang("the logged call")).Succeeded);
        }

        var uri = "https://" + api.ApiHost + RestTestSupport.Route(VoidReasons);
        Assert.Equal(2, logged.Lines.Count);
        Assert.All(logged.Lines, line =>
        {
            Assert.Equal("Oddin.OddsFeedSdk.ApiCalls", line.Category);
            Assert.Equal(LogLevel.Information, line.Level);
        });
        Assert.StartsWith("API call GET " + uri + ": 503 in ", logged.Lines[0].Text, StringComparison.Ordinal);
        Assert.Contains(" ms, attempt 1, failed: answered 503", logged.Lines[0].Text, StringComparison.Ordinal);
        Assert.StartsWith("API call GET " + uri + ": 200 in ", logged.Lines[1].Text, StringComparison.Ordinal);
        Assert.EndsWith(" ms, attempt 2", logged.Lines[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACallThatNeedsNoBodyLogsNoFailure()
    {
        await using var api = await FakeRestServer.StartAsync();
        var big = "<accepted>" + new string(' ', 5000) + "</accepted>";
        api.Respond(RestTestSupport.Route(ReplayStop), new Reply(202, big));
        var logs = new RecordingLoggerFactory();
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, apiCallLogging: true),
            maxBytes: 50,
            loggerFactory: logs);

        var result = await transport
            .CallAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, false, CancellationToken.None)
            .OrHang("the call");

        Assert.True(result.Succeeded);
        var line = Assert.Single(logs.Lines);
        Assert.StartsWith("API call POST ", line.Text, StringComparison.Ordinal);
        Assert.Contains(": 202 in ", line.Text, StringComparison.Ordinal);
        Assert.EndsWith(" ms, attempt 1", line.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("failed", line.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAttemptCutOffByACancellationIsLoggedAndToldToo()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Summary), new Reply(200, string.Empty).NeverComes());
        var logs = new RecordingLoggerFactory();
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, apiCallLogging: true),
            loggerFactory: logs);
        using var cancellation = new CancellationTokenSource();
        var call = transport.CallAsync(HttpMethod.Get, Pool.Data, Summary, true, true, cancellation.Token);
        await api.AwaitRequestAsync("GET", RestTestSupport.Route(Summary));

        // A thread that is alive until the call has ended, so that no other thread can have its number.
        using var ended = new ManualResetEventSlim(false);
        var canceller = new Thread(() =>
        {
            cancellation.Cancel();
            ended.Wait();
        })
        {
            IsBackground = true,
        };
        try
        {
            canceller.Start();
            var result = await call.OrHang("the cancelled call");

            Assert.Equal(RestEnd.Cancelled, result.End);
            Assert.Equal("the request was given up", result.Why);
            Assert.Equal(0, result.Status);
            Assert.Equal(1, result.Attempts);
            Assert.IsAssignableFrom<OperationCanceledException>(result.Failure);
            var line = Assert.Single(logs.Lines);
            Assert.Equal(LogLevel.Information, line.Level);
            Assert.StartsWith(
                "API call GET https://" + api.ApiHost + RestTestSupport.Route(Summary) + ": 0 in ",
                line.Text,
                StringComparison.Ordinal);
            Assert.Contains(", attempt 1, failed: System.", line.Text, StringComparison.Ordinal);
            Assert.NotEqual(canceller.ManagedThreadId, line.ThreadId);
        }
        finally
        {
            ended.Set();
            canceller.Join();
        }
    }

    [Fact]
    public async Task ACancelledCallSaysSo()
    {
        await using var api = await FakeRestServer.StartAsync();
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost));

        var result = await transport
            .CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, new CancellationToken(canceled: true))
            .OrHang("the cancelled call");

        Assert.Equal(RestEnd.Cancelled, result.End);
        Assert.Equal("the request was given up", result.Why);
        Assert.Empty(api.Requests());
    }

    [Fact]
    public async Task ACallCancelledOnTheWireThatMayNotBeRepeatedSaysSo()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ReplayClear), new Reply(200, string.Empty).NeverComes());
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost));
        using var cancellation = new CancellationTokenSource();
        try
        {
            var clear = transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayClear, false, false, cancellation.Token);
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(ReplayClear));
            await cancellation.CancelAsync();

            var result = await clear.OrHang("the replay clear");
            Assert.Equal(0, result.Status);
            Assert.Equal(RestEnd.Cancelled, result.End);
            Assert.Equal("the request was given up", result.Why);
        }
        finally
        {
            api.ReleaseStalls();
        }
    }

    [Fact]
    public async Task ACallCancelledInTheBodyOfItsLastErrorSaysSo()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(Summary),
            new Reply(503, "<down/>"),
            new Reply(503, "<down/>"),
            new Reply(503, "<down/>").StallingMidBody());
        var clock = new TimerCountingClock(Start);
        var handler = new SignalingHandler(RestTestSupport.FakeHandler());
        using var transport = RestTestSupport.TransportWith(RestTestSupport.Settings(api.ApiHost), handler, clock);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var read = transport.CallAsync(HttpMethod.Get, Pool.Data, Summary, true, true, cancellation.Token);
            await AdvancePauseAsync(clock, 1);
            await AdvancePauseAsync(clock, 2);
            await handler.WaitForBodyReadsAsync(3).OrHang("the third body read");
            await cancellation.CancelAsync();

            var result = await read.OrHang("the summary");
            Assert.Equal(503, result.Status);
            Assert.Equal(3, result.Attempts);
            Assert.Equal(RestEnd.Cancelled, result.End);
            Assert.Equal("the request was given up", result.Why);
        }
        finally
        {
            api.ReleaseStalls();
        }
    }

    [Theory]
    [InlineData(200)]
    [InlineData(401)]
    [InlineData(0)]
    public async Task TheTimeOfAnAnswerIsTheFeedsMonotonicClockAtTheEndOfTheLastAttempt(int status)
    {
        await using var api = await FakeRestServer.StartAsync();
        var last = new Reply(status == 0 ? 200 : status, string.Empty);
        api.Respond(
            RestTestSupport.Route(Whoami),
            new Reply(503, string.Empty),
            status == 0 ? last.ClosesBeforeStatus() : last);
        var time = new TimerCountingClock(Start);
        var clock = FeedClock.Of(time);
        time.Advance(TimeSpan.FromSeconds(5));
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost), clock);

        var call = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None);
        time.Advance(await time.WaitForTimerAsync(1).OrHang("the first pause"));
        if (status == 0)
        {
            // The third attempt fails like the second.
            time.Advance(await time.WaitForTimerAsync(2).OrHang("the second pause"));
        }

        var result = await call.OrHang("the call");

        Assert.Equal(status, result.Status);
        Assert.Equal(status == 0 ? 3 : 2, result.Attempts);
        Assert.Equal(clock.MonoMillis(), result.AtMono);
    }

    [Fact]
    public async Task AnAttemptCutOffByACancellationAfterTheHeadersIsLoggedWithTheirStatus()
    {
        await using var api = await FakeRestServer.StartAsync();
        var summary = Fixtures.Read("rest/match_summary/match_summary.xml");
        api.Respond(RestTestSupport.Route(Summary), new Reply(200, summary).StallingMidBody());
        var clock = new FakeTimeProvider(Start);
        var handler = new SignalingHandler(RestTestSupport.FakeHandler());
        var logs = new RecordingLoggerFactory();
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10), restConcurrencyLimit: 1, apiCallLogging: true),
            handler,
            clock,
            loggerFactory: logs);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var call = transport.CallAsync(
                HttpMethod.Get, Pool.Data, Summary, true, true, cancellation.Token);
            await api.AwaitRequestAsync("GET", RestTestSupport.Route(Summary));
            await handler.WaitForBodyReadsAsync(1).OrHang("the body read");

            await cancellation.CancelAsync();
            api.ReleaseStalls();
            var result = await call.OrHang("the cancelled call");

            Assert.Equal(RestEnd.Cancelled, result.End);
            Assert.Equal(200, result.Status);
            Assert.False(result.Succeeded);
            Assert.IsAssignableFrom<OperationCanceledException>(result.Failure);
            Assert.Equal(1, result.Attempts);
            var line = Assert.Single(logs.Lines);
            Assert.Equal("Oddin.OddsFeedSdk.ApiCalls", line.Category);
            Assert.Equal(LogLevel.Information, line.Level);
            Assert.StartsWith(
                "API call GET https://" + api.ApiHost + RestTestSupport.Route(Summary) + ": 200 in ",
                line.Text,
                StringComparison.Ordinal);
            Assert.Contains(", attempt 1, failed: ", line.Text, StringComparison.Ordinal);

            api.Respond(RestTestSupport.Route(Summary), new Reply(200, summary));
            var next = await transport
                .CallAsync(HttpMethod.Get, Pool.Data, Summary, true, true, CancellationToken.None)
                .OrHang("the next call");
            Assert.True(next.Succeeded);
        }
        finally
        {
            api.ReleaseStalls();
        }
    }

    [Fact]
    public void TheBackoffDoublesUpToFiveSecondsWithJitter()
    {
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            var expected = Math.Min(500 * Math.Pow(2, attempt - 1), 5000);
            var backoff = RestTransport.Backoff(attempt);
            Assert.InRange(backoff.TotalMilliseconds, expected * 0.7, expected * 1.3);
        }

        // Without jitter, or with less of it, one of the two bounds is never crossed.
        var first = Enumerable.Range(0, 500).Select(_ => RestTransport.Backoff(1).TotalMilliseconds).ToArray();
        Assert.Contains(first, pause => pause < 400);
        Assert.Contains(first, pause => pause > 600);
    }

    [Theory]
    [InlineData(nameof(RestEnd.Cancelled), "the request was given up")]
    [InlineData(nameof(RestEnd.TimedOut), "not done within 5000 ms, waiting for its turn")]
    [InlineData(nameof(RestEnd.Closed), "the feed is closed")]
    public async Task ACallThatEndsWhileItWaitsForItsNextTurnKeepsItsLastAnswer(string ending, string why)
    {
        var end = Enum.Parse<RestEnd>(ending);
        var holds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(Whoami, StringComparison.Ordinal))
                return Task.FromResult(AskedToWait(1));
            holds.TrySetResult();
            return release.Task;
        });
        var clock = new TimerCountingClock(Start);
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings("api.invalid", TimeSpan.FromSeconds(5), restConcurrencyLimit: 1),
            handler,
            clock);
        using var cancellation = new CancellationTokenSource();

        var call = transport.CallAsync(HttpMethod.Get, Pool.Data, Whoami, true, true, cancellation.Token);
        var pause = await clock.WaitForTimerAsync(1).OrHang("the pause");
        // The other call starts later, so its own deadline is still ahead when this one's passes.
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var holder = transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, false, CancellationToken.None);
        await holds.Task.OrHang("the call that holds the permit");
        clock.Advance(pause - TimeSpan.FromMilliseconds(100));
        switch (end)
        {
            case RestEnd.Cancelled:
                await cancellation.CancelAsync();
                break;
            case RestEnd.TimedOut:
                clock.Advance(TimeSpan.FromSeconds(5) - pause);
                break;
            default:
                transport.Dispose();
                break;
        }

        var result = await call.OrHang("the call that waits for its turn");
        Assert.Equal(end, result.End);
        Assert.Equal(why, result.Why);
        Assert.Equal(429, result.Status);
        Assert.NotNull(result.Headers);
        Assert.Equal(TimeSpan.FromSeconds(1), result.RetryAfter);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(2, handler.Calls);

        using var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
        release.TrySetResult(accepted);
        await holder.OrHang("the call that held the permit");
        if (end != RestEnd.Closed)
        {
            var next = await transport
                .CallAsync(HttpMethod.Post, Pool.Data, ReplayStop, false, false, CancellationToken.None)
                .OrHang("the next call");
            Assert.Equal(1, next.Attempts);
        }
    }

    [Theory]
    [InlineData(nameof(RestEnd.Cancelled), "the request was given up")]
    [InlineData(nameof(RestEnd.TimedOut), "not done within 5000 ms, waiting for the answer")]
    [InlineData(nameof(RestEnd.Closed), "the feed is closed")]
    public async Task ARetryThatEndsOnTheWireTellsNothingOfTheAnswerBeforeIt(string ending, string why)
    {
        var end = Enum.Parse<RestEnd>(ending);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var handler = new StubHandler(async (_, token) =>
        {
            switch (Interlocked.Increment(ref calls))
            {
                case 1:
                    return AskedToWait(1);
                case 2:
                    second.TrySetResult();
                    await new TaskCompletionSource().Task.WaitAsync(token);
                    break;
            }

            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        var clock = new TimerCountingClock(Start);
        using var transport = RestTestSupport.TransportWith(
            RestTestSupport.Settings("api.invalid", TimeSpan.FromSeconds(5), restConcurrencyLimit: 1),
            handler,
            clock);
        using var cancellation = new CancellationTokenSource();

        var call = transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayPlay, false, false, cancellation.Token);
        await AdvancePauseAsync(clock, 1);
        await second.Task.OrHang("the second attempt");
        switch (end)
        {
            case RestEnd.Cancelled:
                await cancellation.CancelAsync();
                break;
            case RestEnd.TimedOut:
                // What the first attempt and the pause left of the one deadline.
                clock.Advance(TimeSpan.FromSeconds(4));
                break;
            default:
                transport.Dispose();
                break;
        }

        var result = await call.OrHang("the call");
        Assert.Equal(end, result.End);
        Assert.Equal(why, result.Why);
        Assert.Equal(0, result.Status);
        Assert.Null(result.Headers);
        Assert.Null(result.RetryAfter);
        Assert.Equal(2, result.Attempts);
        if (end != RestEnd.Closed)
        {
            var next = await transport
                .CallAsync(HttpMethod.Post, Pool.Data, ReplayPlay, false, false, CancellationToken.None)
                .OrHang("the next call");
            Assert.True(next.Succeeded);
        }
    }

    [Fact]
    public async Task TheTimeOfAnAnswerIsWhenItCameNotWhenItWasAskedForOrTheCallEnded()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler((_, _) =>
        {
            asked.TrySetResult();
            return answer.Task;
        });
        var time = new TimerCountingClock(Start);
        var clock = FeedClock.Of(time);
        using var transport = RestTestSupport.TransportWith(RestTestSupport.Settings("api.invalid"), handler, clock);
        using var cancellation = new CancellationTokenSource();

        var call = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, cancellation.Token);
        await asked.Task.OrHang("the request");
        time.Advance(TimeSpan.FromMilliseconds(300));
        var came = clock.MonoMillis();
        answer.SetResult(AskedToWait(5));
        await time.WaitForTimerAsync(1).OrHang("the pause");
        time.Advance(TimeSpan.FromMilliseconds(700));
        await cancellation.CancelAsync();

        var result = await call.OrHang("the call");
        Assert.Equal(RestEnd.Cancelled, result.End);
        Assert.Equal(429, result.Status);
        Assert.Equal(came, result.AtMono);
    }

    [Fact]
    public async Task AnErrorWhoseBodyBreaksOffTellsTheStatusAndWhatBrokeIt()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ReplayPlay), new Reply(404, Refused).CutOffMidBody());
        using var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost));

        var result = await transport
            .CallAsync(HttpMethod.Post, Pool.Data, ReplayPlay, false, false, CancellationToken.None)
            .OrHang("the call");

        Assert.Equal(404, result.Status);
        Assert.StartsWith("answered 404, then System.", result.Why, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDeadlineCoversTheCallAndEveryRetry()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Summary), new Reply(200, string.Empty).NeverComes());
        var clock = new FakeTimeProvider(Start);
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromMilliseconds(800)),
            clock);

        var call = transport.CallAsync(HttpMethod.Get, Pool.Data, Summary, true, true, CancellationToken.None);
        await api.AwaitRequestAsync("GET", RestTestSupport.Route(Summary));
        clock.Advance(TimeSpan.FromMilliseconds(800));
        var timedOut = await call.OrHang("the timed out call");
        Assert.Equal(RestEnd.TimedOut, timedOut.End);
        Assert.Equal(0, timedOut.Status);
        Assert.Equal(1, timedOut.Attempts);
        Assert.Contains("not done within 800 ms, waiting for the answer", timedOut.Why, StringComparison.Ordinal);
        Assert.Single(api.Requests(), r => r.Path == RestTestSupport.Route(Summary));

        api.Respond(RestTestSupport.Route(Whoami), new Reply(503, string.Empty));
        var retryClock = new TimerCountingClock(Start);
        using var retryTransport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromMilliseconds(800)),
            retryClock);
        var retried = retryTransport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None);
        await api.AwaitRequestAsync("GET", RestTestSupport.Route(Whoami));
        var pause = await retryClock.WaitForTimerAsync(1).OrHang("the pause");
        retryClock.Advance(pause);
        var result = await retried.OrHang("the retried call");
        Assert.Equal(RestEnd.Answered, result.End);
        Assert.Equal(503, result.Status);
        Assert.Equal(2, result.Attempts);
        Assert.Contains("not done within 800 ms", result.Why, StringComparison.Ordinal);
        Assert.Equal(2, api.Requests().Count(r => r.Path == RestTestSupport.Route(Whoami)));
    }

    [Fact]
    public async Task TooManyRequestsIsRetriedAfterTheTimeTheApiAsksFor()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(ReplayPlay),
            new Reply(429, string.Empty).WithHeader("Retry-After", "1"),
            new Reply(202, string.Empty));
        var clock = new TimerCountingClock(Start);
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(5)),
            clock);

        var call = transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayPlay, false, false, CancellationToken.None);
        await api.AwaitRequestAsync("POST", RestTestSupport.Route(ReplayPlay));
        var pause = await clock.WaitForTimerAsync(1).OrHang("the pause");
        Assert.Equal(TimeSpan.FromSeconds(1), pause);
        clock.Advance(pause);
        var result = await call.OrHang("the call");

        Assert.True(result.Succeeded);
        Assert.Equal(202, result.Status);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(2, api.Requests().Count(r => r.Path == RestTestSupport.Route(ReplayPlay)));
    }

    [Fact]
    public async Task TooManyRequestsFailsAtOnceWhenTheApiAsksForLongerThanTheDeadline()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(429, string.Empty).WithHeader("Retry-After", "30"));
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(2)));

        var result = await transport
            .CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None)
            .OrHang("the call");

        Assert.Equal(RestEnd.Answered, result.End);
        Assert.Equal(429, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Contains("not done within 2000 ms, before it could try again", result.Why, StringComparison.Ordinal);
        Assert.Single(api.Requests());
    }

    [Fact]
    public async Task APauseThatEndsExactlyAtTheDeadlineIsNotBegun()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(429, string.Empty).WithHeader("Retry-After", "10"));
        // The clock stands still, so the time left after the first attempt is the whole timeout.
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10)),
            new FakeTimeProvider(Start));

        var result = await transport
            .CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None)
            .OrHang("the call");

        Assert.Equal(429, result.Status);
        Assert.Equal(RestEnd.Answered, result.End);
        Assert.Equal(1, result.Attempts);
        Assert.Single(api.Requests());
    }

    [Fact]
    public async Task TooManyRequestsIsRetriedAfterTheDateTheApiAsksFor()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(ReplayPlay),
            new Reply(429, string.Empty).WithHeader("Retry-After", HttpDate(3)),
            new Reply(202, string.Empty));
        var clock = new TimerCountingClock(Start);
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(5)),
            clock);

        var call = transport.CallAsync(HttpMethod.Post, Pool.Data, ReplayPlay, false, false, CancellationToken.None);
        await api.AwaitRequestAsync("POST", RestTestSupport.Route(ReplayPlay));
        var pause = await clock.WaitForTimerAsync(1).OrHang("the pause");
        Assert.Equal(TimeSpan.FromSeconds(3), pause);
        clock.Advance(pause);
        var result = await call.OrHang("the call");

        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(2, api.Requests().Count(r => r.Path == RestTestSupport.Route(ReplayPlay)));
    }

    [Fact]
    public async Task TooManyRequestsFailsAtOnceWhenTheDateTheApiAsksForIsAfterTheDeadline()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(429, string.Empty).WithHeader("Retry-After", HttpDate(30)));
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(2)),
            new FakeTimeProvider(Start));

        var result = await transport
            .CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None)
            .OrHang("the call");

        Assert.Equal(RestEnd.Answered, result.End);
        Assert.Equal(TimeSpan.FromSeconds(30), result.RetryAfter);
        Assert.Equal(429, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Contains("not done within 2000 ms, before it could try again", result.Why, StringComparison.Ordinal);
        Assert.Single(api.Requests());
    }

    [Fact]
    public async Task TooManyRequestsIsRetriedAfterTheUnixTimeTheApiAsksFor()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(Whoami),
            new Reply(429, string.Empty).WithHeader("Retry-After", UnixTime(3)),
            new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")));
        var clock = new TimerCountingClock(Start);
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(5)),
            clock);

        var call = transport.CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None);
        await api.AwaitRequestAsync("GET", RestTestSupport.Route(Whoami));
        var pause = await clock.WaitForTimerAsync(1).OrHang("the pause");
        Assert.Equal(TimeSpan.FromSeconds(3), pause);
        clock.Advance(pause);
        var result = await call.OrHang("the call");

        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(2, api.Requests().Count(r => r.Path == RestTestSupport.Route(Whoami)));
    }

    [Fact]
    public async Task TooManyRequestsFailsAtOnceWhenTheUnixTimeTheApiAsksForIsAfterTheDeadline()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(429, string.Empty).WithHeader("Retry-After", UnixTime(30)));
        using var transport = RestTestSupport.Transport(
            RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(2)),
            new FakeTimeProvider(Start));

        var result = await transport
            .CallAsync(HttpMethod.Get, Pool.Producer, Whoami, true, true, CancellationToken.None)
            .OrHang("the call");

        Assert.Equal(RestEnd.Answered, result.End);
        Assert.Equal(TimeSpan.FromSeconds(30), result.RetryAfter);
        Assert.Equal(429, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Contains("not done within 2000 ms, before it could try again", result.Why, StringComparison.Ordinal);
        Assert.Single(api.Requests());
    }

    [Theory]
    [InlineData("")]
    [InlineData("Bad Request")]
    [InlineData("Supported is only 3 day range")]
    public async Task AFourHundredOfARecoveryIsNotRejected(string body)
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ProducerRecovery), new Reply(400, body));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var requests = Requests(transport, settings);

        var outcome = await requests.SendAsync(
            Snapshot(1, DateTimeOffset.FromUnixTimeMilliseconds(1000)),
            CancellationToken.None).OrHang("the request");

        var failed = Assert.IsType<RequestOutcome.Failed>(outcome);
        Assert.Equal(400, failed.HttpStatus);
        Assert.Contains("answered 400", failed.Message, StringComparison.Ordinal);
        Assert.Single(api.Requests());
    }

    [Theory]
    [InlineData("")]
    [InlineData("Not Found")]
    [InlineData("<error><message>The match was not found</message></error>")]
    public async Task AFourOhFourThatIsNotTheRangeAnswerIsNotRejected(string body)
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ProducerRecovery), new Reply(404, body));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var requests = Requests(transport, settings);

        var outcome = await requests.SendAsync(
            Snapshot(1, DateTimeOffset.FromUnixTimeMilliseconds(1000)),
            CancellationToken.None).OrHang("the request");

        var failed = Assert.IsType<RequestOutcome.Failed>(outcome);
        Assert.Equal(404, failed.HttpStatus);
        Assert.Contains("answered 404", failed.Message, StringComparison.Ordinal);
        Assert.Single(api.Requests());
    }

    [Fact]
    public async Task ARecoveryFromAStartTheApiRejectsFailsAsRejected()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ProducerRecovery), new Reply(404, "Supported is only 3 day range"));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var requests = Requests(transport, settings);

        var outcome = await requests.SendAsync(
            Snapshot(1, DateTimeOffset.FromUnixTimeMilliseconds(1000)),
            CancellationToken.None).OrHang("the request");

        var rejected = Assert.IsType<RequestOutcome.StartRejected>(outcome);
        Assert.Equal(404, rejected.HttpStatus);
        Assert.Single(api.Requests());
    }

    private static RecoveryRequests Requests(
        RestTransport transport,
        FeedSettings settings,
        LastSuccess? last = null,
        ILoggerFactory? logs = null) =>
        new(transport, settings, last ?? new LastSuccess(), logs ?? NullLoggerFactory.Instance);

    private static IOutbox.Call.Snapshot Snapshot(long requestId, DateTimeOffset? after = null) =>
        new(1, "pre", requestId, after);

    private static string HttpDate(long seconds) =>
        (Start + TimeSpan.FromSeconds(seconds)).ToUniversalTime().ToString("r", CultureInfo.InvariantCulture);

    private static string UnixTime(long seconds) =>
        (Start.ToUnixTimeSeconds() + seconds).ToString(CultureInfo.InvariantCulture);

    private static async Task AdvancePauseAsync(TimerCountingClock clock, int index)
    {
        var pause = await clock.WaitForTimerAsync(index).OrHang("the pause");
        clock.Advance(pause);
    }

    private static HttpResponseMessage AskedToWait(int seconds)
    {
        var answer = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        answer.Headers.Add("Retry-After", seconds.ToString(CultureInfo.InvariantCulture));
        return answer;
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
