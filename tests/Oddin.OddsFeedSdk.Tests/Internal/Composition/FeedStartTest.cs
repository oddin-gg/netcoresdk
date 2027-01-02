using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Composition;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Composition;

/// <summary>The start of the feed: one shared start, the caller's token, the close and the deadline.</summary>
public class FeedStartTest
{
    private static readonly DateTimeOffset StartTime = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);
    private const string WhoamiRoute = "/v1/users/whoami";
    private const string ProducersRoute = "/v1/descriptions/producers";
    private const string Refused = "<response response_code=\"FORBIDDEN\"><action>whoami</action><message>token refused</message></response>";

    private sealed record TestCore(Bookmaker Bookmaker, producers Producers);

    private sealed class World : IAsyncDisposable
    {
        private World(
            FakeRestServer api,
            StartupClock time,
            FeedClock clock,
            FeedSettings settings,
            RestTransport transport,
            ApiClient client,
            ILoggerFactory loggerFactory,
            TimeSpan startupTimeout)
        {
            Api = api;
            Time = time;
            Clock = clock;
            Settings = settings;
            Transport = transport;
            Client = client;
            LoggerFactory = loggerFactory;
            Start = new FeedStart<TestCore>(
                client,
                startupTimeout,
                clock,
                loggerFactory,
                (bookmaker, producers) =>
                {
                    BuildCalls++;
                    return new TestCore(bookmaker, producers);
                });
        }

        internal FakeRestServer Api { get; }

        internal StartupClock Time { get; }

        internal FeedClock Clock { get; }

        internal FeedSettings Settings { get; }

        internal RestTransport Transport { get; }

        internal ApiClient Client { get; }

        internal ILoggerFactory LoggerFactory { get; }

        internal FeedStart<TestCore> Start { get; }

        internal int BuildCalls { get; set; }

        internal static async Task<World> CreateAsync(
            TimeSpan? startupTimeout = null,
            TimeSpan? httpTimeout = null,
            ILoggerFactory? logs = null)
        {
            var api = await FakeRestServer.StartAsync();
            var time = new StartupClock(StartTime);
            var clock = FeedClock.Following(time);
            var settings = RestTestSupport.Settings(api.ApiHost, httpTimeout ?? TimeSpan.FromSeconds(30));
            var transport = RestTestSupport.Transport(settings, clock);
            var client = new ApiClient(
                new ApiReader(transport, settings, new LastSuccess()),
                settings,
                new ApiResults(NullLoggerFactory.Instance));
            return new World(
                api,
                time,
                clock,
                settings,
                transport,
                client,
                logs ?? NullLoggerFactory.Instance,
                startupTimeout ?? TimeSpan.FromSeconds(30));
        }

        public ValueTask DisposeAsync()
        {
            Transport.Dispose();
            return Api.DisposeAsync();
        }
    }

    private static Task<World> NewWorldAsync(
        TimeSpan? startupTimeout = null,
        TimeSpan? httpTimeout = null,
        ILoggerFactory? logs = null) =>
        World.CreateAsync(startupTimeout, httpTimeout, logs);

    [Fact]
    public async Task TheConstructorStartsNothingAndCallsNothing()
    {
        await using var world = await NewWorldAsync();
        Assert.Equal(0, world.BuildCalls);
        Assert.Empty(world.Api.Requests());
        Assert.Equal(0, world.Time.PendingTimers);
        Assert.False(world.Start.Ended.IsCompleted);
    }

    [Fact]
    public async Task ConcurrentCallersShareOneStartAndGetTheSameCore()
    {
        await using var world = await NewWorldAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            WhoamiRoute,
            new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")).After(release.Task));

        var first = world.Start.GetAsync(CancellationToken.None);
        var second = world.Start.GetAsync(CancellationToken.None);
        var third = world.Start.GetAsync(CancellationToken.None);
        await world.Api.AwaitRequestAsync("GET", WhoamiRoute);
        Assert.Equal(1, world.Api.Requests().Count(r => r.Path == WhoamiRoute));
        Assert.Equal(0, world.BuildCalls);

        release.TrySetResult();
        var cores = await Task.WhenAll(first, second, third).OrHang("the three callers");

        Assert.Same(cores[0], cores[1]);
        Assert.Same(cores[1], cores[2]);
        Assert.Equal(1, world.BuildCalls);
        Assert.Equal(1, world.Api.Requests().Count(r => r.Path == WhoamiRoute));
        Assert.Equal(1, world.Api.Requests().Count(r => r.Path == ProducersRoute));
        await world.Time.WhenNoTimersAsync().OrHang("the timers to end");
    }

    [Fact]
    public async Task AFailedStartIsNotKeptAndTheNextStartsAgainWithANewDeadline()
    {
        await using var world = await NewWorldAsync();
        world.Api.Respond(
            WhoamiRoute,
            new Reply(401, Refused),
            new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")));

        var first = await Assert.ThrowsAsync<CommunicationException>(
            () => world.Start.GetAsync(CancellationToken.None).OrHang("the first start"));
        Assert.Equal("Failed to init odds feed: the API refused the access token (401)", first.Message);
        Assert.Equal(0, world.BuildCalls);
        await world.Time.WhenNoTimersAsync().OrHang("the timers of the first start to end");
        int timersOfTheFirst = world.Time.CreatedTimers;
        world.Time.Advance(TimeSpan.FromSeconds(10));

        var core = await world.Start.GetAsync(CancellationToken.None).OrHang("the second start");
        Assert.NotNull(core);
        Assert.Equal(1, world.BuildCalls);
        Assert.Equal(2, world.Api.Requests().Count(r => r.Path == WhoamiRoute));
        Assert.Equal(
            TimeSpan.FromSeconds(10 + 30),
            await world.Time.WaitForTimerAsync(timersOfTheFirst).OrHang("the second deadline"));
    }

    [Fact]
    public async Task ACallersTokenEndsOnlyItsWaiting()
    {
        await using var world = await NewWorldAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            WhoamiRoute,
            new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")).After(release.Task));
        using var cancellation = new CancellationTokenSource();

        var leaving = world.Start.GetAsync(cancellation.Token);
        var staying = world.Start.GetAsync(CancellationToken.None);
        await world.Api.AwaitRequestAsync("GET", WhoamiRoute);

        await cancellation.CancelAsync();
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving.OrHang("the leaving caller"));
        Assert.Equal(cancellation.Token, thrown.CancellationToken);
        Assert.False(staying.IsCompleted);

        release.TrySetResult();
        var core = await staying.OrHang("the staying caller");
        Assert.NotNull(core);
        Assert.Equal(1, world.BuildCalls);
        Assert.Equal(1, world.Api.Requests().Count(r => r.Path == WhoamiRoute));
    }

    [Fact]
    public async Task ACallerTokenCancelledBeforeTheCallStartsNothing()
    {
        await using var world = await NewWorldAsync();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => world.Start.GetAsync(cancellation.Token));

        Assert.Equal(cancellation.Token, thrown.CancellationToken);
        Assert.Empty(world.Api.Requests());
        Assert.Equal(0, world.BuildCalls);
        Assert.Equal(0, world.Time.PendingTimers);
        Assert.False(world.Start.Ended.IsCompleted);
    }

    [Fact]
    public async Task StopDuringACallEndsItAndItsCallersGetObjectDisposed()
    {
        await using var world = await NewWorldAsync();
        world.Api.Respond(WhoamiRoute, new Reply(200, string.Empty).NeverComes());
        var getting = world.Start.GetAsync(CancellationToken.None);
        await world.Api.AwaitRequestAsync("GET", WhoamiRoute);

        world.Start.Stop();

        var thrown = await Assert.ThrowsAsync<ObjectDisposedException>(() => getting.OrHang("the caller"));
        Assert.Equal("Feed", thrown.ObjectName);
        Assert.StartsWith("Failed to init odds feed: the feed was closed", thrown.Message, StringComparison.Ordinal);
        await world.Start.Ended.OrHang("the end");
        await world.Time.WhenNoTimersAsync().OrHang("the timers to end");
        Assert.Equal(0, world.BuildCalls);
    }

    [Fact]
    public async Task StopDuringThePauseEndsItAtOnce()
    {
        await using var world = await NewWorldAsync();
        world.Api.Respond(WhoamiRoute, new Reply(404, string.Empty));
        var getting = world.Start.GetAsync(CancellationToken.None);
        await world.Api.AwaitRequestAsync("GET", WhoamiRoute);
        await world.Time.WaitForTimerAsync(2).OrHang("the pause");

        world.Start.Stop();

        var thrown = await Assert.ThrowsAsync<ObjectDisposedException>(() => getting.OrHang("the caller"));
        Assert.Equal("Feed", thrown.ObjectName);
        await world.Start.Ended.OrHang("the end");
        await world.Time.WhenNoTimersAsync().OrHang("the timers to end");
        Assert.Equal(1, world.Api.Requests().Count(r => r.Path == WhoamiRoute));
    }

    [Fact]
    public async Task StopBeforeAnyStartCompletesEndedAtOnceAndEveryCallIsRefused()
    {
        await using var world = await NewWorldAsync();
        world.Start.Stop();
        world.Start.Stop();
        Assert.True(world.Start.Ended.IsCompleted);

        var thrown = await Assert.ThrowsAsync<ObjectDisposedException>(
            () => world.Start.GetAsync(CancellationToken.None));

        Assert.Equal("Feed", thrown.ObjectName);
        Assert.Empty(world.Api.Requests());
        Assert.Equal(0, world.BuildCalls);
        Assert.Equal(0, world.Time.PendingTimers);
        Assert.Equal(0, world.Time.CreatedTimers);
    }

    [Fact]
    public async Task StopAfterASuccessKeepsTheCoreForLaterCalls()
    {
        await using var world = await NewWorldAsync();
        var core = await world.Start.GetAsync(CancellationToken.None).OrHang("the start");

        world.Start.Stop();
        await world.Start.Ended.OrHang("the end");
        Assert.True(world.Start.Ended.IsCompleted);

        var later = await world.Start.GetAsync(CancellationToken.None).OrHang("the later call");
        Assert.Same(core, later);
        Assert.Equal(1, world.BuildCalls);
        Assert.Equal(1, world.Api.Requests().Count(r => r.Path == WhoamiRoute));
        await world.Time.WhenNoTimersAsync().OrHang("the timers to end");
    }

    [Fact]
    public async Task AStartupTimeoutLongerThanATimerCanBeIsTheLongestTimer()
    {
        await using var world = await NewWorldAsync(startupTimeout: TimeSpan.MaxValue);

        Assert.NotNull(await world.Start.GetAsync(CancellationToken.None).OrHang("the start"));

        Assert.Equal(
            TimeSpan.FromMilliseconds(int.MaxValue),
            await world.Time.WaitForTimerAsync(0).OrHang("the deadline"));
    }

    [Fact]
    public async Task AStopBeforeTheProducerListIsAnsweredNeverRunsTheBuild()
    {
        await using var world = await NewWorldAsync();
        world.Api.RespondWith(request =>
        {
            if (request.Path == ProducersRoute)
                world.Start.Stop();
            return null;
        });
        var getting = world.Start.GetAsync(CancellationToken.None);

        var thrown = await Assert.ThrowsAsync<ObjectDisposedException>(() => getting.OrHang("the caller"));

        Assert.Equal("Feed", thrown.ObjectName);
        Assert.Equal(0, world.BuildCalls);
        await world.Start.Ended.OrHang("the end");
        await world.Time.WhenNoTimersAsync().OrHang("the timers to end");
    }

    [Fact]
    public async Task AStopDuringTheBuildThrowsTheResultAwayAndEndedWaitsForTheBuild()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim(false);
        var api = await FakeRestServer.StartAsync();
        var time = new StartupClock(StartTime);
        var clock = FeedClock.Following(time);
        var settings = RestTestSupport.Settings(api.ApiHost);
        var transport = RestTestSupport.Transport(settings, clock);
        var client = new ApiClient(
            new ApiReader(transport, settings, new LastSuccess()),
            settings,
            new ApiResults(NullLoggerFactory.Instance));
        var builds = 0;
        var start = new FeedStart<TestCore>(
            client,
            TimeSpan.FromSeconds(30),
            clock,
            NullLoggerFactory.Instance,
            (bookmaker, producers) =>
            {
                Interlocked.Increment(ref builds);
                entered.TrySetResult();
                release.Wait();
                return new TestCore(bookmaker, producers);
            });
        try
        {
            var getting = start.GetAsync(CancellationToken.None);
            await entered.Task.OrHang("the build");
            var stopping = Task.Run(start.Stop, TestContext.Current.CancellationToken);
            await stopping.OrHang("the stop");
            Assert.False(start.Ended.IsCompleted);

            release.Set();
            var thrown = await Assert.ThrowsAsync<ObjectDisposedException>(() => getting.OrHang("the caller"));
            Assert.Equal("Feed", thrown.ObjectName);
            await start.Ended.OrHang("the end");
            Assert.Equal(1, Volatile.Read(ref builds));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => start.GetAsync(CancellationToken.None));
            await time.WhenNoTimersAsync().OrHang("the timers to end");
        }
        finally
        {
            release.Set();
            release.Dispose();
            transport.Dispose();
            await api.DisposeAsync();
        }
    }

    [Fact]
    public async Task StopDoesNotRunACallersContinuationInline()
    {
        await using var world = await NewWorldAsync();
        world.Api.Respond(WhoamiRoute, new Reply(200, string.Empty).NeverComes());
        var getting = world.Start.GetAsync(CancellationToken.None);
        var continued = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = getting.ContinueWith(
            task =>
            {
                _ = task.Exception;
                continued.TrySetResult(Environment.CurrentManagedThreadId);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        await world.Api.AwaitRequestAsync("GET", WhoamiRoute);
        var stopThread = 0;
        var stopper = new Thread(() =>
        {
            stopThread = Environment.CurrentManagedThreadId;
            world.Start.Stop();
        })
        {
            IsBackground = true,
        };
        stopper.Start();
        stopper.Join();

        var continuedOn = await continued.Task.OrHang("the caller's continuation");
        Assert.NotEqual(stopThread, continuedOn);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => getting);
        await world.Start.Ended.OrHang("the end");
    }

    [Fact]
    public async Task TheTokenExpiryWarningIsLoggedOnceAndNothingElseAtWarning()
    {
        var logs = new RecordingLoggerFactory();
        await using var world = await NewWorldAsync(logs: logs);
        var whoami = Fixtures.Read("rest/whoami/bookmaker_details.xml")
            .Replace("2099-12-31T23:59:59", "2026-10-20T12:00:00", StringComparison.Ordinal);
        world.Api.Respond(WhoamiRoute, new Reply(200, whoami));

        await world.Start.GetAsync(CancellationToken.None).OrHang("the start");

        var warning = Assert.Single(logs.Lines, line => line.Level == LogLevel.Warning);
        Assert.Equal("Oddin.OddsFeedSdk.Feed", warning.Category);
        var expiry = new DateTimeOffset(new DateTime(2026, 10, 20, 12, 0, 0))
            .ToUniversalTime()
            .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        Assert.Equal("Access token will expire soon (" + expiry + ")", warning.Text);
    }

    [Fact]
    public async Task ATokenThatExpiresLaterLogsNoWarning()
    {
        var logs = new RecordingLoggerFactory();
        await using var world = await NewWorldAsync(logs: logs);

        await world.Start.GetAsync(CancellationToken.None).OrHang("the start");

        Assert.DoesNotContain(logs.Lines, line => line.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task AFailedRoundIsOneDebugLineAndNoWarning()
    {
        var logs = new RecordingLoggerFactory();
        await using var world = await NewWorldAsync(logs: logs);
        world.Api.Respond(WhoamiRoute, new Reply(401, Refused));

        await Assert.ThrowsAsync<CommunicationException>(
            () => world.Start.GetAsync(CancellationToken.None).OrHang("the start"));

        Assert.DoesNotContain(logs.Lines, line => line.Level == LogLevel.Warning);
        var line = Assert.Single(logs.Lines, line => line.Level == LogLevel.Debug);
        Assert.Equal("Oddin.OddsFeedSdk.Feed", line.Category);
    }

    [Fact]
    public async Task TheTimeoutSaysHowManyRoundsRanAndKeepsTheLastFailure()
    {
        await using var world = await NewWorldAsync(startupTimeout: TimeSpan.FromMilliseconds(1500));
        world.Api.Respond(WhoamiRoute, new Reply(404, string.Empty));
        var getting = world.Start.GetAsync(CancellationToken.None);
        await world.Api.AwaitRequestsAsync("GET", WhoamiRoute, 1);
        await world.Time.WaitForTimerAsync(2).OrHang("the pause");
        world.Time.AdvanceTo(await world.Time.WaitForTimerAsync(2));
        await world.Api.AwaitRequestsAsync("GET", WhoamiRoute, 2);

        var thrown = await Assert.ThrowsAsync<CommunicationException>(() => getting.OrHang("the start"));

        Assert.EndsWith("within 1500 ms, 2 rounds", thrown.Message, StringComparison.Ordinal);
        var inner = Assert.IsType<CommunicationException>(thrown.InnerException);
        Assert.Equal(HttpStatusCode.NotFound, inner.ResponseCode);
        Assert.Equal(HttpStatusCode.NotFound, thrown.ResponseCode);
        Assert.Equal(inner.Url, thrown.Url);
        Assert.Equal(inner.Response, thrown.Response);
        await world.Time.WhenNoTimersAsync().OrHang("the timers to end");
    }

    [Fact]
    public async Task TheAnswerWithoutWhatTheFeedNeedsFailsAtOnce()
    {
        await using var world = await NewWorldAsync();
        var whoami = Fixtures.Read("rest/whoami/bookmaker_details.xml")
            .Replace(" expire_at=\"2099-12-31T23:59:59\"", string.Empty, StringComparison.Ordinal);
        world.Api.Respond(WhoamiRoute, new Reply(200, whoami));

        var thrown = await Assert.ThrowsAsync<CommunicationException>(
            () => world.Start.GetAsync(CancellationToken.None).OrHang("the start"));

        Assert.Equal("Failed to init odds feed: whoami answered without expire_at", thrown.Message);
        Assert.Equal(1, world.Api.Requests().Count(r => r.Path == WhoamiRoute));
        Assert.Equal(1, world.Api.Requests().Count(r => r.Path == ProducersRoute));
        Assert.Equal(0, world.BuildCalls);
        await world.Time.WhenNoTimersAsync().OrHang("the timers to end");
    }

    [Fact]
    public async Task AnIdThatIsNotANumberFailsAtOnceWithTheApiClientsMessage()
    {
        await using var world = await NewWorldAsync();
        world.Api.Respond(
            WhoamiRoute,
            new Reply(
                200,
                "<bookmaker_details response_code=\"OK\" expire_at=\"2099-12-31T23:59:59\" bookmaker_id=\"one\""
                + " virtual_host=\"/oddinfeed/53\"/>"));
        var getting = world.Start.GetAsync(CancellationToken.None);

        var thrown = await Assert.ThrowsAsync<CommunicationException>(() => getting.OrHang("the start"));

        Assert.Equal("Failed to init odds feed: bookmaker_id 'one' is not a number the SDK can read", thrown.Message);
        Assert.Equal(1, world.Api.Requests().Count(r => r.Path == WhoamiRoute));
        Assert.Equal(1, world.Api.Requests().Count(r => r.Path == ProducersRoute));
    }

    [Fact]
    public async Task TheBuildFailureIsNotKeptAndTheNextStartBuildsAgain()
    {
        var api = await FakeRestServer.StartAsync();
        var time = new StartupClock(StartTime);
        var clock = FeedClock.Following(time);
        var settings = RestTestSupport.Settings(api.ApiHost);
        var transport = RestTestSupport.Transport(settings, clock);
        var client = new ApiClient(
            new ApiReader(transport, settings, new LastSuccess()),
            settings,
            new ApiResults(NullLoggerFactory.Instance));
        var builds = 0;
        var start = new FeedStart<TestCore>(
            client,
            TimeSpan.FromSeconds(30),
            clock,
            NullLoggerFactory.Instance,
            (bookmaker, producers) =>
            {
                switch (Interlocked.Increment(ref builds))
                {
                    case 1:
                        throw new CommunicationException("boom");
                    case 2:
                        throw new InvalidOperationException("bang");
                }

                return new TestCore(bookmaker, producers);
            });
        try
        {
            var first = await Assert.ThrowsAsync<CommunicationException>(
                () => start.GetAsync(CancellationToken.None).OrHang("the first start"));
            Assert.Equal("Failed to init odds feed: boom", first.Message);
            Assert.IsType<CommunicationException>(first.InnerException);

            var second = await Assert.ThrowsAsync<CommunicationException>(
                () => start.GetAsync(CancellationToken.None).OrHang("the second start"));
            Assert.Equal("Failed to init odds feed: bang", second.Message);
            Assert.IsType<InvalidOperationException>(second.InnerException);

            var core = await start.GetAsync(CancellationToken.None).OrHang("the third start");
            Assert.NotNull(core);
            Assert.Equal(3, Volatile.Read(ref builds));
            Assert.Equal(3, api.Requests().Count(r => r.Path == WhoamiRoute));
        }
        finally
        {
            transport.Dispose();
            await api.DisposeAsync();
        }
    }

    [Fact]
    public async Task AStartWithNoCallerLeftGoesOnAndItsFailureIsNotKept()
    {
        await using var world = await NewWorldAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            WhoamiRoute,
            new Reply(401, Refused).After(release.Task),
            new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")));
        using var cancellation = new CancellationTokenSource();
        var leaving = world.Start.GetAsync(cancellation.Token);
        await world.Api.AwaitRequestAsync("GET", WhoamiRoute);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving.OrHang("the leaving caller"));
        release.TrySetResult();

        TestCore? core;
        try
        {
            core = await world.Start.GetAsync(CancellationToken.None).OrHang("the next start");
        }
        catch (CommunicationException failure) when (failure.Message == "Failed to init odds feed: the API refused the access token (401)")
        {
            // The call came as the failed start was still finishing; the next call starts again.
            core = await world.Start.GetAsync(CancellationToken.None).OrHang("the start after the failure");
        }

        Assert.NotNull(core);
        Assert.Equal(1, world.BuildCalls);
        Assert.Equal(2, world.Api.Requests().Count(r => r.Path == WhoamiRoute));
    }

    [Fact]
    public async Task WhenTheTimeLeftIsOneSecondItFailsWithoutAnotherRound()
    {
        await using var world = await NewWorldAsync(startupTimeout: TimeSpan.FromSeconds(1));
        world.Api.Respond(WhoamiRoute, new Reply(404, string.Empty));
        var getting = world.Start.GetAsync(CancellationToken.None);
        await world.Api.AwaitRequestAsync("GET", WhoamiRoute);

        var thrown = await Assert.ThrowsAsync<CommunicationException>(() => getting.OrHang("the start"));

        Assert.EndsWith("within 1000 ms, 1 rounds", thrown.Message, StringComparison.Ordinal);
        Assert.Equal(1, world.Api.Requests().Count(r => r.Path == WhoamiRoute));
        await world.Time.WhenNoTimersAsync().OrHang("the timers to end");
    }

    private static async Task LeaveAsync(FeedStart<TestCore> start, CancellationToken token)
    {
        try
        {
            await start.GetAsync(token).OrHang("the leaving caller");
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task AFailureWithNoCallerLeftDoesNotBecomeAnUnobservedTaskException()
    {
        var unobserved = 0;
        string host = "no world yet";
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
        {
            // the event is the process's: only what this test's server answered counts
            if (args.Exception.InnerExceptions.Any(e => e.ToString().Contains(Volatile.Read(ref host), StringComparison.Ordinal)
                || e is CommunicationException failure
                    && failure.Url?.ToString().Contains(Volatile.Read(ref host), StringComparison.Ordinal) == true))
            {
                Interlocked.Increment(ref unobserved);
                args.SetObserved();
            }
        };
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            await using var world = await NewWorldAsync();
            Volatile.Write(ref host, world.Api.ApiHost);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            world.Api.Respond(WhoamiRoute, new Reply(401, Refused).After(release.Task));
            using var cancellation = new CancellationTokenSource();
            var leaving = LeaveAsync(world.Start, cancellation.Token);
            await world.Api.AwaitRequestAsync("GET", WhoamiRoute);
            await cancellation.CancelAsync();
            await leaving.OrHang("the leaving caller");
            release.TrySetResult();
            await world.Time.WhenNoTimersAsync().OrHang("the failure");
            world.Start.Stop();
            await world.Start.Ended.OrHang("the end");

            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            Assert.Equal(0, Volatile.Read(ref unobserved));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    [Theory]
    [InlineData(WhoamiRoute, 401)]
    [InlineData(WhoamiRoute, 403)]
    [InlineData(ProducersRoute, 401)]
    [InlineData(ProducersRoute, 403)]
    public async Task ARefusedTokenOfEitherCallFailsAtOnce(string path, int status)
    {
        await using var world = await NewWorldAsync();
        world.Api.Respond(path, new Reply(status, Refused));

        var thrown = await Assert.ThrowsAsync<CommunicationException>(
            () => world.Start.GetAsync(CancellationToken.None).OrHang("the start"));

        Assert.Equal($"Failed to init odds feed: the API refused the access token ({status})", thrown.Message);
        Assert.Equal(1, world.Api.Requests().Count(r => r.Path == path));
        if (path == WhoamiRoute)
            Assert.DoesNotContain(world.Api.Requests(), r => r.Path == ProducersRoute);
        Assert.Equal(0, world.BuildCalls);
        await world.Time.WhenNoTimersAsync().OrHang("the timers to end");
    }
}
