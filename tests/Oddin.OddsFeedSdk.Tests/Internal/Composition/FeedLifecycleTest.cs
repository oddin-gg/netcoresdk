using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Composition;
using Oddin.OddsFeedSdk.Internal.Messages;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Configuration;
using Oddin.OddsFeedSdk.Tests.Internal.Entity;
using Oddin.OddsFeedSdk.Tests.Internal.Loader;
using Oddin.OddsFeedSdk.Tests.Internal.Logging;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Oddin.OddsFeedSdk.Tests.Internal.Session;
using Xunit;

#pragma warning disable VSTHRD002 // The tests block on the fake server's request threads and on the feed's synchronous members, as the hooks require.
#pragma warning disable VSTHRD103 // The synchronous getters are what some tests call, as the client does.

namespace Oddin.OddsFeedSdk.Tests.Internal.Composition;

/// <summary>
/// The feed's parts and its close: what is built before any API call, what works before any open, and
/// how the close stops everything under one deadline, from any thread, and leaves nothing behind.
/// </summary>
public class FeedLifecycleTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly DateTimeOffset Start = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);
    private const string WhoamiRoute = "/v1/users/whoami";

    [Fact]
    public async Task BuildingThePartsSendsNoRequestAndStartsNothing()
    {
        await using var api = await FakeRestServer.StartAsync();
        var time = new StartupClock(Start);
        var recorder = new ClientRecorder();
        using var client = new TestClientFactory(recorder);
        var owner = new FakeFeed();
        var parts = new FeedParts(Configuration(api), client, owner, time, RestTestSupport.FakeHandler());
        var lifecycle = new FeedLifecycle(parts);
        try
        {
            Assert.Empty(api.Requests());
            Assert.False(parts.Results.HasThread);
            Assert.False(parts.Results.HasSubscribers);
            Assert.False(parts.SideLoads.Ended.IsCompleted);
            Assert.False(parts.Sessions.IsOpen);
            Assert.Same(owner, parts.GlobalEvents.Sender);
            OddsFeedSession session = parts.Sessions.Register(MessageInterest.AllMessages);
            Assert.Same(owner, session.Feed);
            Assert.NotNull(parts.LogFactory);
            Assert.False(parts.LogFactory!.Drained.IsCompleted);
            Assert.Equal(0, recorder.LogCalls);
            Assert.Equal(0, time.PendingTimers);
        }
        finally
        {
            await lifecycle.CloseAsync().OrHang("the close");
        }
    }

    [Fact]
    public async Task ABadConfigurationThrowsBeforeAnythingExistsThatNeedsDisposing()
    {
        await using var api = await FakeRestServer.StartAsync();
        var recorder = new ClientRecorder();
        using var client = new TestClientFactory(recorder);
        var handler = RestTestSupport.FakeHandler();
        var configuration = new TestFeedOptionsConfiguration
        {
            AccessToken = "token",
            ApiHost = api.ApiHost,
            HttpClientTimeout = 0,
        };

        Assert.Throws<ArgumentOutOfRangeException>(
            () => new FeedParts(configuration, client, new FakeFeed(), new StartupClock(Start), handler));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new FeedParts(configuration, client, null!, new StartupClock(Start), handler));

        Assert.Equal(0, recorder.CreateCalls);
        Assert.Empty(api.Requests());
        handler.Dispose();
    }

    [Fact]
    public async Task TheSideLoadsHoldAThousandLoadsInEachQueueAndRunHalfTheLimitOfWorkers()
    {
        await using var api = await FakeRestServer.StartAsync();
        var lifecycle = NewLifecycle(api, new StartupClock(Start));
        FeedParts parts = lifecycle.Parts;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new Counter();
        try
        {
            for (int i = 0; i < 8; i++)
            {
                Assert.True(parts.SideLoads.Offer(async (_, _) =>
                {
                    started.Increment();
                    await gate.Task;
                }));
            }

            await started.WaitAsync(8).OrHang("the eight workers");
            for (int i = 0; i < 1_000; i++)
                Assert.True(parts.SideLoads.Offer((_, _) => Task.CompletedTask));
            Assert.Equal(0, parts.SideLoads.Dropped);
            Assert.False(parts.SideLoads.Offer((_, _) => Task.CompletedTask));
            Assert.Equal(1, parts.SideLoads.Dropped);

            for (int i = 0; i < 1_000; i++)
                Assert.True(parts.SideLoads.OfferWhenIdle((_, _) => Task.CompletedTask));
            Assert.Equal(1, parts.SideLoads.Dropped);
            Assert.False(parts.SideLoads.OfferWhenIdle((_, _) => Task.CompletedTask));
            Assert.Equal(2, parts.SideLoads.Dropped);
        }
        finally
        {
            gate.TrySetResult();
            await lifecycle.CloseAsync().OrHang("the close");
        }
    }

    [Fact]
    public async Task TheCoreMapsAMessageWithItsProducerEventAndMarketNames()
    {
        await using var api = await FakeRestServer.StartAsync();
        var lifecycle = NewLifecycle(api, new StartupClock(Start));
        try
        {
            FeedCoreParts core = await lifecycle.CoreAsync(TestContext.Current.CancellationToken).OrHang("the core");
            Assert.Equal(53, core.Bookmaker.BookmakerId);
            Assert.NotNull(core.Core.FixtureChanges);
            var message = new odds_change
            {
                product = 2,
                event_id = "od:match:198314",
                timestamp = 1,
                odds = new odds_changeodds
                {
                    market =
                    [
                        new oddsChangeMarket { id = 1, statusSpecified = true, status = 1 },
                    ],
                },
            };
            IOddsChange<ISportEvent> change = core.Core.MessageMapper.MapOddsChange<ISportEvent>(
                message,
                Routes.Parse("hi.-.live.odds_change.5.od:match.198314.-"),
                [],
                new MessageTimes(1, 1, 1),
                []);
            Assert.Equal(2, change.Producer.Id);
            Assert.Equal("live", change.Producer.Name);
            Assert.Equal(new URN("od:match:198314"), change.Event.Id);
            IMarketWithOdds market = Assert.Single(change.Markets!);
            Assert.Equal("Winner", market.GetName(En));
        }
        finally
        {
            await lifecycle.CloseAsync().OrHang("the close");
        }
    }

    [Fact]
    public async Task EveryManagerWorksBeforeAnyOpen()
    {
        await using var api = await FakeRestServer.StartAsync();
        var lifecycle = NewLifecycle(api, new StartupClock(Start));
        try
        {
            FeedParts parts = lifecycle.Parts;
            Assert.NotEmpty(parts.DescriptionManager.GetMarketDescriptions());
            Assert.NotEmpty(parts.HeroManager.GetHeroes());
            IMatch match = parts.SportDataProvider.GetMatch(new URN("od:match:198314"));
            Assert.Equal("Team Alpha vs Team Beta", await match.GetNameAsync(En).OrHang("the match name"));
            ISportDataProvider provider = parts.SportDataProvider;
            Assert.NotEmpty(await provider.GetSportsAsync(En).OrHang("the sports"));
            FeedCoreParts core = await lifecycle.CoreAsync(TestContext.Current.CancellationToken).OrHang("the core");
            Assert.NotEmpty(core.ProducerManager.Producers);
            IBookmakerDetails details = parts.Client.GetBookmakerDetails();
            Assert.Equal(53, details.BookmakerId);
        }
        finally
        {
            await lifecycle.CloseAsync().OrHang("the close");
        }
    }

    [Fact]
    public async Task AfterACloseAGetterThatMustLoadThrowsAndOneThatHasItsValueStillServesIt()
    {
        await using var api = await FakeRestServer.StartAsync();
        var lifecycle = NewLifecycle(api, new StartupClock(Start));
        FeedParts parts = lifecycle.Parts;
        Assert.NotEmpty(parts.DescriptionManager.GetMarketDescriptions(En));
        int requests = api.Requests().Count;

        await lifecycle.CloseAsync().OrHang("the close");

        Assert.NotEmpty(parts.DescriptionManager.GetMarketDescriptions(En));
        Assert.Equal(requests, api.Requests().Count);
        Assert.Throws<ObjectDisposedException>(() => parts.DescriptionManager.GetMarketDescriptions(De));
    }

    [Fact]
    public async Task TwoClosesAtOnceShareOneTask()
    {
        await using var api = await FakeRestServer.StartAsync();
        var lifecycle = NewLifecycle(api, new StartupClock(Start));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new DelegateObserver<IRequestResult<string>>(onNext: _ =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        });
        using var subscription = lifecycle.Parts.Results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        lifecycle.Parts.Results.Publish(Result("one"));
        await entered.Task.OrHang("the blocked subscriber");

        Task first = lifecycle.CloseAsync();
        Task second = lifecycle.CloseAsync();

        Assert.Same(first, second);
        Assert.False(first.IsCompleted);
        release.TrySetResult();
        await first.OrHang("the close");
        await second.OrHang("the close");
        await lifecycle.Parts.Results.Ended.OrHang("the results end");
    }

    [Fact]
    public async Task ASecondCloseFromTheResultsThreadReturnsAtOnce()
    {
        await using var api = await FakeRestServer.StartAsync();
        var lifecycle = NewLifecycle(api, new StartupClock(Start));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new DelegateObserver<IRequestResult<string>>(onNext: _ =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            Task again = lifecycle.CloseAsync();
            secondCompleted.TrySetResult(again.IsCompleted && again.IsCompletedSuccessfully);
        });
        using var subscription = lifecycle.Parts.Results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        lifecycle.Parts.Results.Publish(Result("one"));
        await entered.Task.OrHang("the blocked subscriber");

        Task first = lifecycle.CloseAsync();
        Assert.False(first.IsCompleted);
        release.TrySetResult();

        Assert.True(await secondCompleted.Task.OrHang("the second close at once"));
        await first.OrHang("the close");
        await lifecycle.Parts.Results.Ended.OrHang("the results end");
    }

    [Fact]
    public async Task ASecondCloseFromTheLogThreadReturnsAtOnce()
    {
        await using var api = await FakeRestServer.StartAsync();
        var recorder = new ClientRecorder();
        using var client = new TestClientFactory(recorder);
        var lifecycle = NewLifecycle(api, new StartupClock(Start), client);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new DelegateObserver<IRequestResult<string>>(onNext: _ =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        });
        using var subscription = lifecycle.Parts.Results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        lifecycle.Parts.Results.Publish(Result("one"));
        await entered.Task.OrHang("the blocked subscriber");

        Task first = lifecycle.CloseAsync();
        Assert.False(first.IsCompleted);
        var secondCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.OnLog = (call, _, _) =>
        {
            if (call == 1)
            {
                Task again = lifecycle.CloseAsync();
                secondCompleted.TrySetResult(again.IsCompleted && again.IsCompletedSuccessfully);
            }
        };
        TestLog.Information(lifecycle.Parts.LoggerFactory.CreateLogger("test"), "hello");

        Assert.True(await secondCompleted.Task.OrHang("the second close at once"));
        release.TrySetResult();
        await first.OrHang("the close");
        await lifecycle.Parts.Results.Ended.OrHang("the results end");
        await lifecycle.Parts.LogFactory!.Drained.OrHang("the log thread's end");
    }

    [Fact]
    public async Task ACloseFromOnNextCompletesTheCloseAndTheStream()
    {
        await using var api = await FakeRestServer.StartAsync();
        var lifecycle = NewLifecycle(api, new StartupClock(Start));
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new DelegateObserver<IRequestResult<string>>(
            onNext: _ =>
            {
                lifecycle.Close();
                closed.TrySetResult();
            },
            onCompleted: () => completed.TrySetResult());
        using var subscription = lifecycle.Parts.Results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        lifecycle.Parts.Results.Publish(Result("one"));

        await closed.Task.OrHang("the close from OnNext");
        await completed.Task.OrHang("the completion");
        await lifecycle.Parts.Results.Ended.OrHang("the results end");
        Assert.True(lifecycle.CloseAsync().IsCompleted);
    }

    [Fact]
    public async Task ACloseFromTheClientLoggerCompletesWithoutWaitingForTheLogThread()
    {
        await using var api = await FakeRestServer.StartAsync();
        var recorder = new ClientRecorder();
        using var client = new TestClientFactory(recorder);
        var lifecycle = NewLifecycle(api, new StartupClock(Start), client);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.OnLog = (call, _, _) =>
        {
            if (call == 1)
            {
                lifecycle.Close();
                closed.TrySetResult();
            }
        };
        TestLog.Information(lifecycle.Parts.LoggerFactory.CreateLogger("test"), "hello");

        await closed.Task.OrHang("the close from the logger");
        Assert.True(lifecycle.CloseAsync().IsCompleted);
        await lifecycle.Parts.LogFactory!.Drained.OrHang("the log thread's end");
        Assert.Contains(recorder.History, line => line.Text == "hello");
    }

    [Fact]
    public async Task ACloseWhileTheStartIsInACallEndsTheStartAndTheClose()
    {
        await using var api = await FakeRestServer.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Respond(WhoamiRoute, new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")).After(release.Task));
        var recorder = new ClientRecorder();
        using var client = new TestClientFactory(recorder);
        var time = new StartupClock(Start);
        var lifecycle = NewLifecycle(api, time, client);
        try
        {
            Task<FeedCoreParts> core = lifecycle.CoreAsync(TestContext.Current.CancellationToken);
            await api.AwaitRequestAsync("GET", WhoamiRoute).OrHang("the whoami request");

            Task close = lifecycle.CloseAsync();
            await close.OrHang("the close");

            await Assert.ThrowsAsync<ObjectDisposedException>(() => core.OrHang("the core"));
            Assert.False(lifecycle.Parts.Results.HasThread);
            Assert.DoesNotContain(recorder.History, line => line.Level == LogLevel.Warning);
            await time.WhenNoTimersAsync().OrHang("the timers to end");
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ACloseWhileTheStartIsInItsPauseEndsItAtOnce()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(WhoamiRoute, 404, string.Empty);
        var time = new FakeTime();
        var lifecycle = NewLifecycle(api, time);
        Task<FeedCoreParts> core = lifecycle.CoreAsync(TestContext.Current.CancellationToken);
        await api.AwaitRequestAsync("GET", WhoamiRoute).OrHang("the whoami request");
        await time.WaitForShortTimersAsync(1, TimeSpan.FromSeconds(2), "the pause").OrHang("the pause");

        Task close = lifecycle.CloseAsync();

        await close.OrHang("the close");
        await Assert.ThrowsAsync<ObjectDisposedException>(() => core.OrHang("the core"));
        Assert.Equal(1, api.Requests().Count(request => request.Path == WhoamiRoute));
    }

    [Fact]
    public async Task ASubscriberThatNeverReturnsHoldsTheCloseToTheDeadlineWithAWarning()
    {
        await using var api = await FakeRestServer.StartAsync();
        var recorder = new ClientRecorder();
        using var client = new TestClientFactory(recorder);
        var time = new FakeTime();
        TimeSpan shutdown = TimeSpan.FromSeconds(5);
        var lifecycle = NewLifecycle(
            api,
            time,
            client,
            configuration: Configuration(api, shutdownTimeout: shutdown));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new DelegateObserver<IRequestResult<string>>(onNext: _ =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        });
        using var subscription = lifecycle.Parts.Results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        lifecycle.Parts.Results.Publish(Result("one"));
        await entered.Task.OrHang("the blocked subscriber");

        Task close = lifecycle.CloseAsync();
        Assert.False(close.IsCompleted);
        time.Advance(shutdown);
        await close.OrHang("the close at the deadline");

        ClientLine warning = Assert.Single(recorder.History, line => line.Level == LogLevel.Warning);
        Assert.Equal("The API results did not end within the shutdown timeout of the feed's close", warning.Text);
        release.TrySetResult();
        await lifecycle.Parts.Results.Ended.OrHang("the results end");
    }

    [Fact]
    public async Task ASideLoadAndAnEventsHandlerThatIgnoreTheStopAreEachNamedAtTheDeadline()
    {
        await using var api = await FakeRestServer.StartAsync();
        var recorder = new ClientRecorder();
        using var client = new TestClientFactory(recorder);
        var time = new FakeTime();
        TimeSpan shutdown = TimeSpan.FromSeconds(5);
        var lifecycle = NewLifecycle(
            api,
            time,
            client,
            configuration: Configuration(api, shutdownTimeout: shutdown));
        FeedCoreParts core = await lifecycle.CoreAsync(TestContext.Current.CancellationToken).OrHang("the core");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(lifecycle.Parts.SideLoads.Offer(async (_, _) =>
        {
            loading.TrySetResult();
            await release.Task;
        }));
        lifecycle.Parts.GlobalEvents.Closed += (_, _) =>
        {
            handling.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        };
        core.Core.EventsDispatcher.Start();
        core.Core.EventsDispatcher.Down("lost");
        await loading.Task.OrHang("the side load");
        await handling.Task.OrHang("the event handler");

        Task close = lifecycle.CloseAsync();
        time.Advance(shutdown - TimeSpan.FromMilliseconds(1));
        Assert.False(close.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(1));
        await close.OrHang("the close at the deadline");

        string[] warnings = recorder.History
            .Where(line => line.Level == LogLevel.Warning)
            .Select(line => line.Text)
            .ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.Contains(warnings, text => text.Contains("the side loads", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            warnings,
            text => text.Contains(core.Core.EventsDispatcher.Thread.Name!, StringComparison.Ordinal));
        release.TrySetResult();
        await lifecycle.Parts.SideLoads.Ended.OrHang("the side loads' end");
    }

    [Fact]
    public async Task ACallTheCloseCutsOffIsNotTold()
    {
        await using var api = await FakeRestServer.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Respond(WhoamiRoute, new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")).After(release.Task));
        var lifecycle = NewLifecycle(api, new StartupClock(Start));
        int told = 0;
        var observer = new DelegateObserver<object>(onNext: _ => Interlocked.Increment(ref told));
        using var subscription = lifecycle.Parts.Results.SubscribeForClass<object>().Subscribe(observer);
        try
        {
            Task<FeedCoreParts> core = lifecycle.CoreAsync(TestContext.Current.CancellationToken);
            await api.AwaitRequestAsync("GET", WhoamiRoute).OrHang("the whoami request");

            await lifecycle.CloseAsync().OrHang("the close");

            await Assert.ThrowsAsync<ObjectDisposedException>(() => core.OrHang("the core"));
            Assert.Equal(0, Volatile.Read(ref told));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task NoOnNextAfterTheCloseBegan()
    {
        await using var api = await FakeRestServer.StartAsync();
        var lifecycle = NewLifecycle(api, new StartupClock(Start));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<string>();
        var observer = new DelegateObserver<IRequestResult<string>>(
            onNext: result =>
            {
                seen.Add(result.RawData);
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            },
            onCompleted: () => completed.TrySetResult());
        using var subscription = lifecycle.Parts.Results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        lifecycle.Parts.Results.Publish(Result("one"));
        await entered.Task.OrHang("the first result");
        lifecycle.Parts.Results.Publish(Result("two"));

        Task close = lifecycle.CloseAsync();
        Assert.Equal(0, lifecycle.Parts.Results.Publish(Result("three")));
        release.TrySetResult();
        await close.OrHang("the close");
        await completed.Task.OrHang("the completion");

        Assert.Equal(["one"], seen);
    }

    [Fact]
    public async Task ACloseStopsTheEventsDispatcherOfTheCore()
    {
        await using var api = await FakeRestServer.StartAsync();
        var lifecycle = NewLifecycle(api, new StartupClock(Start));
        FeedCoreParts core = await lifecycle.CoreAsync(TestContext.Current.CancellationToken).OrHang("the core");
        bool raised = false;
        lifecycle.Parts.GlobalEvents.Closed += (_, _) => raised = true;

        await lifecycle.CloseAsync().OrHang("the close");
        core.Core.EventsDispatcher.Down("lost");

        Assert.Equal(0, core.Core.EventsDispatcher.Queued);
        Assert.False(raised);
        Assert.False(core.Core.EventsDispatcher.Thread.IsAlive);
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => lifecycle.CoreAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => lifecycle.CoreAsync(new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task ASecondCloseFromTheEventsThreadReturnsAtOnce()
    {
        await using var api = await FakeRestServer.StartAsync();
        var lifecycle = NewLifecycle(api, new StartupClock(Start));
        FeedCoreParts core = await lifecycle.CoreAsync(TestContext.Current.CancellationToken).OrHang("the core");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lifecycle.Parts.GlobalEvents.Closed += (_, _) =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            Task again = lifecycle.CloseAsync();
            secondCompleted.TrySetResult(again.IsCompleted && again.IsCompletedSuccessfully);
        };
        core.Core.EventsDispatcher.Start();
        core.Core.EventsDispatcher.Down("lost");
        await entered.Task.OrHang("the event handler");

        Task first = lifecycle.CloseAsync();
        Assert.False(first.IsCompleted);
        release.TrySetResult();

        Assert.True(await secondCompleted.Task.OrHang("the second close at once"));
        await first.OrHang("the close");
        Assert.False(core.Core.EventsDispatcher.Thread.IsAlive);
    }

    [Fact]
    public async Task ACloseFromAnEventsHandlerDoesNotWaitForItsOwnThread()
    {
        await using var api = await FakeRestServer.StartAsync();
        var lifecycle = NewLifecycle(api, new StartupClock(Start));
        FeedCoreParts core = await lifecycle.CoreAsync(TestContext.Current.CancellationToken).OrHang("the core");
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lifecycle.Parts.GlobalEvents.Closed += (_, _) =>
        {
            lifecycle.Close();
            closed.TrySetResult();
        };
        core.Core.EventsDispatcher.Start();

        core.Core.EventsDispatcher.Down("lost");

        await closed.Task.OrHang("the close from the event handler");
        await core.Core.EventsDispatcher.AwaitStop(lifecycle.Parts.Clock.MonoMillis() + 5_000, Thread.CurrentThread)
            .OrHang("the events thread's end");
    }

    [Fact]
    public async Task ABlockingClientLoggerGetsTwoHundredMillisecondsAfterTheDeadline()
    {
        await using var api = await FakeRestServer.StartAsync();
        var recorder = new ClientRecorder();
        using var client = new TestClientFactory(recorder);
        var time = new FakeTime();
        TimeSpan shutdown = TimeSpan.FromSeconds(5);
        var lifecycle = NewLifecycle(
            api,
            time,
            client,
            configuration: Configuration(api, shutdownTimeout: shutdown));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseObserver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLog = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.OnLog = (_, _, _) =>
        {
            logEntered.TrySetResult();
            releaseLog.Task.GetAwaiter().GetResult();
        };
        var observer = new DelegateObserver<IRequestResult<string>>(onNext: _ =>
        {
            entered.TrySetResult();
            releaseObserver.Task.GetAwaiter().GetResult();
        });
        using var subscription = lifecycle.Parts.Results.SubscribeForClass<IRequestResult<string>>().Subscribe(observer);
        lifecycle.Parts.Results.Publish(Result("one"));
        await entered.Task.OrHang("the blocked subscriber");

        Task close = lifecycle.CloseAsync();
        time.Advance(shutdown);
        await logEntered.Task.OrHang("the blocked client logger");
        await time.WaitForShortTimersAsync(1, TimeSpan.FromMilliseconds(201), "the wait for the logger");
        Assert.False(close.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(199));
        Assert.False(close.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(1));
        await close.OrHang("the close after the logger's floor");

        releaseLog.TrySetResult();
        releaseObserver.TrySetResult();
        await lifecycle.Parts.Results.Ended.OrHang("the results end");
        await lifecycle.Parts.LogFactory!.Drained.OrHang("the log thread's end");
    }

    [Fact]
    public async Task AClosedFeedIsCollectedAfterRestCallsAStartAndSideLoads()
    {
        await using var api = await FakeRestServer.StartAsync();
        var time = new StartupClock(Start);
        (string Name, WeakReference Reference)[] weak = UseAndClose(api, time);

        await api.WaitForNoConnectionsAsync().OrHang("the connections to end");
        await time.WhenNoTimersAsync().OrHang("the timers to end");
        for (var attempt = 0; attempt < 50 && weak.Any(part => part.Reference.IsAlive); attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.Empty(weak.Where(part => part.Reference.IsAlive).Select(part => part.Name));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (string Name, WeakReference Reference)[] UseAndClose(FakeRestServer api, StartupClock time)
    {
        using var client = new TestClientFactory(new ClientRecorder());
        var owner = new FakeFeed();
        var parts = new FeedParts(Configuration(api), client, owner, time, RestTestSupport.FakeHandler());
        var lifecycle = new FeedLifecycle(parts);
        parts.Results.SubscribeForClass<object>().Subscribe(new DelegateObserver<object>(_ => { }));
        TestLog.Information(parts.LoggerFactory.CreateLogger("test"), "hello");
        parts.DescriptionManager.GetMarketDescriptions(En);
        parts.HeroManager.GetHeroes();
        IMatch match = parts.SportDataProvider.GetMatch(new URN("od:match:198314"));
#pragma warning disable VSTHRD002 // The helper runs the feed synchronously, as the client's synchronous members do.
        match.GetNameAsync(En).GetAwaiter().GetResult();
        lifecycle.CoreAsync(CancellationToken.None).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(parts.SideLoads.Offer((_, _) =>
        {
            done.TrySetResult();
            return Task.CompletedTask;
        }));
#pragma warning disable VSTHRD002 // The helper waits for a load it offered before closing the feed.
        done.Task.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        lifecycle.Close();
        Assert.True(parts.SideLoads.Ended.IsCompleted);
        Assert.True(parts.Results.Ended.IsCompleted);
        Assert.True(parts.LogFactory!.Drained.IsCompleted);
        return
        [
            ("the owner", new WeakReference(owner)),
            ("the parts", new WeakReference(parts)),
            ("the lifecycle", new WeakReference(lifecycle)),
        ];
    }

    private static FeedLifecycle NewLifecycle(
        FakeRestServer api,
        TimeProvider time,
        ILoggerFactory? loggerFactory = null,
        HttpMessageHandler? handler = null,
        TestFeedOptionsConfiguration? configuration = null) =>
        new(new FeedParts(
            configuration ?? Configuration(api),
            loggerFactory,
            new FakeFeed(),
            time,
            handler ?? RestTestSupport.FakeHandler()));

    private static TestFeedOptionsConfiguration Configuration(
        FakeRestServer api,
        TimeSpan? shutdownTimeout = null)
    {
        FeedOptions options = new();
        if (shutdownTimeout is { } shutdown)
            options = options with { ShutdownTimeout = shutdown };
        return new TestFeedOptionsConfiguration
        {
            AccessToken = "token",
            ApiHost = api.ApiHost,
            Options = options,
        };
    }

    private static RequestResult<string> Result(string raw) =>
        RequestResult<string>.Success(raw, HttpStatusCode.OK, raw, null, raw.Length);

    private sealed class DelegateObserver<T> : IObserver<T>
    {
        private readonly Action<T> _onNext;
        private readonly Action? _onCompleted;
        private readonly Action<Exception>? _onError;

        internal DelegateObserver(Action<T> onNext, Action? onCompleted = null, Action<Exception>? onError = null)
        {
            _onNext = onNext;
            _onCompleted = onCompleted;
            _onError = onError;
        }

        public void OnCompleted() => _onCompleted?.Invoke();

        public void OnError(Exception error) => _onError?.Invoke(error);

        public void OnNext(T value) => _onNext(value);
    }
}
