using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Composition;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Configuration;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Oddin.OddsFeedSdk.Tests.Internal.Loader;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Oddin.OddsFeedSdk.Tests.Internal.Session;
using Xunit;
using FeedStatus = Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus;
using LoaderDeadline = Oddin.OddsFeedSdk.Internal.Loader.Deadline;
using static Oddin.OddsFeedSdk.Internal.Entity.MatchFields;

#pragma warning disable VSTHRD002 // The tests block on loads and on the fake server's request threads, as the hooks require.
#pragma warning disable VSTHRD103 // The synchronous getters are not under test here.

namespace Oddin.OddsFeedSdk.Tests.Internal.Composition;

/// <summary>
/// The core the feed builds from its parts: the side-load workers, the clock every part counts by,
/// the live state's margin and the loaders' flights.
/// </summary>
public class FeedCoreTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly URN Match = new("od:match:198314");

    public static TheoryData<string> LoaderReads => new()
    {
        "match summary",
        "match fixture",
        "competitor",
        "player",
        "tournament",
        "sport tournaments",
        "sports",
        "void reasons",
        "match statuses",
        "market descriptions",
    };

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    [InlineData(4, 2)]
    [InlineData(16, 8)]
    [InlineData(32, 16)]
    [InlineData(40, 16)]
    [InlineData(1000000, 16)]
    public void SideLoadWorkersAreHalfTheLimitFromOneToSixteen(int limit, int workers)
    {
        Assert.Equal(workers, FeedParts.SideLoadWorkers(limit));
    }

    [Fact]
    public async Task TheCoreIsBuiltOnTheFeedsClock()
    {
        var split = new SplitClock();
        await using var api = await FakeRestServer.StartAsync();
        var parts = NewParts(api, split);
        var lifecycle = new FeedLifecycle(parts);
        try
        {
            CancellationToken token = TestContext.Current.CancellationToken;
            await parts.VoidReasons.AllAsync(cancellation: token).AsTask().OrHang("the void reasons");
            var live = new FeedStatus { status = (int)EventStatus.Live, statusSpecified = true };
            parts.Matches.OddsChange(Match, 1, 1_000, 0, parts.Clock.MonoMillis(), true, live);

            split.StepWall(TimeSpan.FromHours(3));
            await parts.VoidReasons.AllAsync(cancellation: token).AsTask()
                .OrHang("the void reasons after the wall step");
            Assert.All(Catalogs(parts), catalog => Assert.Equal(0, catalog.ServedStale));
            Assert.NotNull(await parts.Matches.LiveAsync(Match, token).AsTask().OrHang("the live state"));
            Assert.DoesNotContain(api.Requests(), request =>
                request.Method == "GET"
                && request.Path == "/v1/sports/en/sport_events/od:match:198314/summary");
            var given = new TaskCompletionSource<LoaderDeadline>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(parts.SideLoads.Offer((deadline, _) =>
            {
                given.TrySetResult(deadline);
                return Task.CompletedTask;
            }));
            LoaderDeadline offered = await given.Task.OrHang("the side load's deadline");
            Assert.Equal(parts.Settings.HttpClientTimeout, offered.Remaining);

            split.AdvanceMono(TimeSpan.FromHours(3));
            split.StepWall(TimeSpan.FromHours(-3));
            await parts.VoidReasons.AllAsync(cancellation: token).AsTask()
                .OrHang("the void reasons after the mono step");
            Assert.Contains(Catalogs(parts), catalog => catalog.ServedStale == 1);
        }
        finally
        {
            await lifecycle.CloseAsync().OrHang("the close");
        }
    }

    [Theory]
    [InlineData(30, true)]
    [InlineData(60, false)]
    public async Task TheFutureStampMarginTheConfigurationSetsIsTheOneTheLiveStateRuleUses(
        int marginSeconds,
        bool writes)
    {
        await using var api = await FakeRestServer.StartAsync();
        var configuration = Configuration(api, TimeSpan.FromSeconds(marginSeconds));
        var parts = NewParts(api, new SplitClock(), configuration);
        var lifecycle = new FeedLifecycle(parts);
        try
        {
            var live = new FeedStatus { status = (int)EventStatus.Live, statusSpecified = true };
            var finished = new FeedStatus { status = (int)EventStatus.Finished, statusSpecified = true };
            parts.Matches.OddsChange(Match, 1, 100_000, 0, 1_000, true, live);
            Assert.Equal(EventStatus.Live, parts.Matches.CachedLive(Match)!.Get(Status));
            parts.Matches.OddsChange(Match, 1, 60_000, 0, 2_000, true, finished);
            Assert.Equal(
                writes ? EventStatus.Finished : EventStatus.Live,
                parts.Matches.CachedLive(Match)!.Get(Status));
        }
        finally
        {
            await lifecycle.CloseAsync().OrHang("the close");
        }
    }

    [Fact]
    public async Task ASideLoadIsWaitedForByTheTimeItHasLeftWhateverTheClocksReading()
    {
        var time = new HarnessClock(split: true);
        time.AdvanceMono(TimeSpan.FromHours(5));
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var api = await FakeRestServer.StartAsync();
        api.RespondWith(request =>
        {
            if (request.Path.Contains("/competitors/", StringComparison.Ordinal))
            {
                arrived.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }
            return null;
        });
        var parts = NewParts(api, time);
        var lifecycle = new FeedLifecycle(parts);
        try
        {
            // the side-load's token fires at the same instant as the deadline; the Java load has no
            // token, so the deadline is what the loader keeps to here too
            Assert.True(parts.SideLoads.Offer(async (deadline, _) =>
            {
                time.AdvanceMono(parts.Settings.HttpClientTimeout - TimeSpan.FromMilliseconds(50));
                try
                {
                    await parts.Profiles.CompetitorAsync(
                            new URN("od:competitor:47214"),
                            En,
                            deadline,
                            CancellationToken.None)
                        .AsTask()
                        .ConfigureAwait(false);
                    Assert.Fail("loaded");
                }
                catch (Exception exception)
                {
                    failure.TrySetResult(exception);
                }
            }));
            await arrived.Task.OrHang("the competitor request");
            time.AdvanceMono(TimeSpan.FromMilliseconds(50));
            Exception thrown = await failure.Task.OrHang("the side load");
            Assert.IsType<CommunicationException>(thrown);
            Assert.Contains("its caller's deadline", thrown.Message, StringComparison.Ordinal);
        }
        finally
        {
            release.TrySetResult();
            await lifecycle.CloseAsync().OrHang("the close");
        }
    }

    [Theory]
    [MemberData(nameof(LoaderReads))]
    public async Task EveryLoaderOfTheCoreEndsItsFlightsByTheFeedsClock(string name)
    {
        (Func<string, bool> matches, Func<FeedParts, CancellationToken, Task> read) = LoaderRead(name);
        var split = new SplitClock();
        var requests = new Counter();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var api = await FakeRestServer.StartAsync();
        api.RespondWith(request =>
        {
            if (matches(request.Path))
            {
                requests.Increment();
                release.Task.GetAwaiter().GetResult();
            }
            return null;
        });
        var parts = NewParts(api, split);
        var lifecycle = new FeedLifecycle(parts);
        var readers = new List<Task>();
        try
        {
            CancellationToken token = TestContext.Current.CancellationToken;
            readers.Add(Task.Run(() => read(parts, token), token));
            await requests.WaitAsync(1).OrHang(name + ": the first fetch");

            split.AdvanceMono(TimeSpan.FromMinutes(1));
            readers.Add(Task.Run(() => read(parts, token), token));
            await requests.WaitAsync(2).OrHang(name + ": a fetch of the second read's own");
        }
        finally
        {
            release.TrySetResult();
            await lifecycle.CloseAsync().OrHang("the close");
            foreach (Task reader in readers)
            {
                try
                {
                    await reader.OrHang("a reader");
                }
                catch (Exception)
                {
                    // the close may end a reader's load; the test is what the requests show
                }
            }
        }
    }

    [Fact]
    public async Task TheHeroesAreOnTheFeedsClockAndInTheCatalogsOfTheHealth()
    {
        var split = new SplitClock();
        await using var api = await FakeRestServer.StartAsync();
        var parts = NewParts(api, split);
        var lifecycle = new FeedLifecycle(parts);
        try
        {
            CancellationToken token = TestContext.Current.CancellationToken;
            await parts.Heroes.AllAsync(cancellation: token).AsTask().OrHang("the heroes");

            split.StepWall(TimeSpan.FromHours(3));
            await parts.Heroes.AllAsync(cancellation: token).AsTask().OrHang("the heroes after the wall step");
            Assert.Equal(0, parts.Heroes.Health().ServedStale);

            split.AdvanceMono(TimeSpan.FromHours(3));
            split.StepWall(TimeSpan.FromHours(-3));
            await parts.Heroes.AllAsync(cancellation: token).AsTask().OrHang("the heroes after the mono step");
            Assert.Equal(1, parts.Heroes.Health().ServedStale);
        }
        finally
        {
            await lifecycle.CloseAsync().OrHang("the close");
        }
    }

    [Fact]
    public async Task AFailedFetchOfTheHeroesIsCountedInTheCatalogsOfTheHealth()
    {
        await using var api = await FakeRestServer.StartAsync();
        var parts = NewParts(api, new SplitClock());
        var lifecycle = new FeedLifecycle(parts);
        try
        {
            CancellationToken token = TestContext.Current.CancellationToken;
            Assert.Equal(0, parts.Heroes.Health().FailedFetches);
            api.Respond("/v1/descriptions/heroes", 404, Fixtures.Read("rest/error/not_found.xml"));
            await Assert.ThrowsAsync<CommunicationException>(
                () => parts.Heroes.AllAsync(cancellation: token).AsTask().OrHang("the heroes"));
            Assert.Equal(1, parts.Heroes.Health().FailedFetches);
            Assert.Equal(1, parts.Heroes.Health().Failing);
        }
        finally
        {
            await lifecycle.CloseAsync().OrHang("the close");
        }
    }

    private static (Func<string, bool> Matches, Func<FeedParts, CancellationToken, Task> Read) LoaderRead(
        string name) =>
        name switch
        {
            "match summary" => (
                path => path.EndsWith("/summary", StringComparison.Ordinal),
                (parts, token) => parts.Matches.MatchAsync(Match, En, cancellation: token).AsTask()),
            "match fixture" => (
                path => path.EndsWith("/fixture", StringComparison.Ordinal),
                (parts, token) => parts.Matches.FixtureAsync(Match, token).AsTask()),
            "competitor" => (
                path => path.Contains("/competitors/", StringComparison.Ordinal),
                (parts, token) => parts.Profiles.CompetitorAsync(
                    new URN("od:competitor:47214"), En, cancellation: token).AsTask()),
            "player" => (
                path => path.Contains("/players/", StringComparison.Ordinal),
                (parts, token) => parts.Profiles.PlayerAsync(
                    new URN("od:player:9001"), En, cancellation: token).AsTask()),
            "tournament" => (
                path => path.EndsWith("/info", StringComparison.Ordinal),
                (parts, token) => parts.Profiles.TournamentAsync(
                    new URN("od:tournament:1042"), En, cancellation: token).AsTask()),
            "sport tournaments" => (
                path => path.EndsWith("/tournaments", StringComparison.Ordinal),
                (parts, token) => parts.Profiles.SportTournamentsAsync(
                    new URN("od:sport:1"), En, cancellation: token).AsTask()),
            "sports" => (
                path => path.EndsWith("/en/sports", StringComparison.Ordinal),
                (parts, token) => parts.Profiles.SportsAsync(En, cancellation: token).AsTask()),
            "void reasons" => (
                path => path.EndsWith("/void_reasons", StringComparison.Ordinal),
                (parts, token) => parts.VoidReasons.AllAsync(cancellation: token).AsTask()),
            "match statuses" => (
                path => path.EndsWith("/match_status", StringComparison.Ordinal),
                (parts, token) => parts.MatchStatuses.DescriptionAsync(1, En, cancellation: token).AsTask()),
            "market descriptions" => (
                path => path.EndsWith("/en/markets", StringComparison.Ordinal),
                (parts, token) => parts.Markets.MarketAsync(1, null, En, cancellation: token).AsTask()),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "unknown loader read"),
        };

    private static IEnumerable<CatalogHealth> Catalogs(FeedParts parts) =>
        parts.Markets.Health().Concat(
            [parts.VoidReasons.Health(), parts.MatchStatuses.Health(), parts.Heroes.Health()]);

    private static FeedParts NewParts(
        FakeRestServer api,
        TimeProvider time,
        TestFeedOptionsConfiguration? configuration = null) =>
        new(configuration ?? Configuration(api), null, new FakeFeed(), time, RestTestSupport.FakeHandler());

    private static TestFeedOptionsConfiguration Configuration(FakeRestServer api, TimeSpan? futureStampMargin = null)
    {
        FeedOptions options = new();
        if (futureStampMargin is { } margin)
            options = options with { FutureStampMargin = margin };
        return new TestFeedOptionsConfiguration
        {
            AccessToken = "token",
            ApiHost = api.ApiHost,
            Options = options,
        };
    }
}
