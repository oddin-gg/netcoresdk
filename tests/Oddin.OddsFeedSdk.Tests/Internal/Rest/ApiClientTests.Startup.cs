using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Composition;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Composition;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

/// <summary>The start of the feed: whoami and the producer list, in rounds until the startup timeout.</summary>
public partial class ApiClientTests
{
    private sealed record StartupData(Bookmaker Bookmaker, producers Producers);

    private static (FeedStart<StartupData> Start, StartupClock Time) Startup(
        ApiClient client,
        FeedClock clock,
        StartupClock time,
        TimeSpan timeout)
    {
        var start = new FeedStart<StartupData>(
            client,
            timeout,
            clock,
            NullLoggerFactory.Instance,
            (bookmaker, producers) => new StartupData(bookmaker, producers));
        return (start, time);
    }

    [Fact]
    public async Task StartupTriesAgainUntilTheApiAnswers()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(Whoami),
            new Reply(503, string.Empty),
            new Reply(503, string.Empty),
            new Reply(503, string.Empty),
            new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")));
        var time = new StartupClock(Start);
        var clock = FeedClock.Following(time);
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings, clock);
        var client = Client(transport, settings);
        var (start, _) = Startup(client, clock, time, TimeSpan.FromSeconds(20));

        var getting = start.GetAsync(CancellationToken.None);
        await api.AwaitRequestsAsync("GET", RestTestSupport.Route(Whoami), 1);
        time.AdvanceTo(await time.WaitForTimerAsync(2).OrHang("the first backoff"));
        await api.AwaitRequestsAsync("GET", RestTestSupport.Route(Whoami), 2);
        time.AdvanceTo(await time.WaitForTimerAsync(3).OrHang("the second backoff"));
        await api.AwaitRequestsAsync("GET", RestTestSupport.Route(Whoami), 3);
        var pauseAt = await time.WaitForTimerAsync(4).OrHang("the pause");
        Assert.Equal(TimeSpan.FromSeconds(1), pauseAt - TimeSpan.FromTicks(time.GetTimestamp()));
        time.AdvanceTo(pauseAt);
        await api.AwaitRequestsAsync("GET", RestTestSupport.Route(Whoami), 4);
        await api.AwaitRequestAsync("GET", RestTestSupport.Route(Producers));

        var started = await getting.OrHang("the start");

        Assert.NotNull(started.Bookmaker);
        Assert.NotEmpty(started.Producers.producer);
        Assert.Equal(4, api.Requests().Count(r => r.Method == "GET" && r.Path == RestTestSupport.Route(Whoami)));
        await time.WhenNoTimersAsync().OrHang("the timers to end");
        Assert.Equal(0, time.PendingTimers);
    }

    [Fact]
    public async Task StartupFailsClearlyAtItsDeadline()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.StartOutage(503);
        var time = new StartupClock(Start);
        var clock = FeedClock.Following(time);
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(1));
        using var transport = RestTestSupport.Transport(settings, clock);
        var client = Client(transport, settings);
        var (start, _) = Startup(client, clock, time, TimeSpan.FromMilliseconds(2500));
        try
        {
            var getting = start.GetAsync(CancellationToken.None);
            await api.AwaitRequestsAsync("GET", RestTestSupport.Route(Whoami), 1);
            time.AdvanceTo(await time.WaitForTimerAsync(2).OrHang("the first backoff"));
            await api.AwaitRequestsAsync("GET", RestTestSupport.Route(Whoami), 2);
            time.AdvanceTo(await time.WaitForTimerAsync(3).OrHang("the pause"));
            await api.AwaitRequestsAsync("GET", RestTestSupport.Route(Whoami), 3);
            time.AdvanceTo(await time.WaitForTimerAsync(5).OrHang("the second round's backoff"));
            await api.AwaitRequestsAsync("GET", RestTestSupport.Route(Whoami), 4);

            var thrown = await Assert.ThrowsAsync<CommunicationException>(() => getting.OrHang("the start"));

            Assert.StartsWith(
                "Failed to init odds feed: whoami and the producer list did not succeed within 2500 ms",
                thrown.Message,
                StringComparison.Ordinal);
            Assert.IsType<CommunicationException>(thrown.InnerException);
            Assert.True(time.GetUtcNow() - Start < TimeSpan.FromSeconds(4));
        }
        finally
        {
            api.EndOutage();
        }
    }

    [Fact]
    public async Task StartupFailsAtOnceWhenTheTokenIsRefused()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(401, Refused));
        var time = new StartupClock(Start);
        var clock = FeedClock.Following(time);
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings, clock);
        var client = Client(transport, settings);
        var (start, _) = Startup(client, clock, time, TimeSpan.FromSeconds(30));

        var thrown = await Assert.ThrowsAsync<CommunicationException>(
            () => start.GetAsync(CancellationToken.None).OrHang("the start"));

        Assert.Equal("Failed to init odds feed: the API refused the access token (401)", thrown.Message);
        Assert.Equal(HttpStatusCode.Unauthorized, thrown.ResponseCode);
        Assert.Equal("https://" + api.ApiHost + RestTestSupport.Route(Whoami), thrown.Url);
        Assert.Contains("<access token> refused", thrown.Response, StringComparison.Ordinal);
        Assert.IsType<CommunicationException>(thrown.InnerException);
        Assert.Equal(1, api.Requests().Count(r => r.Method == "GET" && r.Path == RestTestSupport.Route(Whoami)));
        await time.WhenNoTimersAsync().OrHang("the timers to end");
    }

    [Fact]
    public async Task StartupFailsAtOnceWhenTheProducerListIsRefused()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Producers), new Reply(403, Refused));
        var time = new StartupClock(Start);
        var clock = FeedClock.Following(time);
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings, clock);
        var client = Client(transport, settings);
        var (start, _) = Startup(client, clock, time, TimeSpan.FromSeconds(30));

        var thrown = await Assert.ThrowsAsync<CommunicationException>(
            () => start.GetAsync(CancellationToken.None).OrHang("the start"));

        Assert.Equal("Failed to init odds feed: the API refused the access token (403)", thrown.Message);
        Assert.Equal(HttpStatusCode.Forbidden, thrown.ResponseCode);
        Assert.Equal(1, api.Requests().Count(r => r.Method == "GET" && r.Path == RestTestSupport.Route(Producers)));
        await time.WhenNoTimersAsync().OrHang("the timers to end");
    }

    [Fact]
    public async Task StartupEndsAtItsTimeoutEvenWhenACallCouldTakeLonger()
    {
        await using var api = await FakeRestServer.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Respond(
            RestTestSupport.Route(Whoami),
            new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")).After(release.Task));
        var time = new StartupClock(Start);
        var clock = FeedClock.Following(time);
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(10));
        using var transport = RestTestSupport.Transport(settings, clock);
        var client = Client(transport, settings);
        var (start, _) = Startup(client, clock, time, TimeSpan.FromMilliseconds(800));
        try
        {
            var getting = start.GetAsync(CancellationToken.None);
            await api.AwaitRequestAsync("GET", RestTestSupport.Route(Whoami));
            time.AdvanceTo(await time.WaitForTimerAsync(0).OrHang("the startup deadline"));

            var thrown = await Assert.ThrowsAsync<CommunicationException>(() => getting.OrHang("the start"));

            Assert.Contains("within 800 ms", thrown.Message, StringComparison.Ordinal);
            Assert.Null(thrown.InnerException);
            Assert.True(time.GetUtcNow() - Start < TimeSpan.FromSeconds(2));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ClosingEndsAStartupThatIsTryingAgain()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.StartOutage(503);
        var time = new StartupClock(Start);
        var clock = FeedClock.Following(time);
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings, clock);
        var client = Client(transport, settings);
        var (start, _) = Startup(client, clock, time, TimeSpan.FromSeconds(30));
        try
        {
            var getting = start.GetAsync(CancellationToken.None);
            await api.AwaitRequestAsync("GET", RestTestSupport.Route(Whoami));
            var started = time.GetUtcNow();

            start.Stop();

            var thrown = await Assert.ThrowsAsync<ObjectDisposedException>(() => getting.OrHang("the start"));
            Assert.Equal("Feed", thrown.ObjectName);
            Assert.StartsWith("Failed to init odds feed: the feed was closed", thrown.Message, StringComparison.Ordinal);
            Assert.True(time.GetUtcNow() - started < TimeSpan.FromSeconds(1));
            await start.Ended.OrHang("the end");
            await time.WhenNoTimersAsync().OrHang("the timers to end");
        }
        finally
        {
            api.EndOutage();
        }
    }
}
