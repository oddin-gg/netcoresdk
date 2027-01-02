using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Internal.Xml;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;
using static Oddin.OddsFeedSdk.Internal.Entity.MatchFields;
using FeedStatus = Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>
/// The match caches when something goes wrong or runs out: one REST permit, one place in the queue, a
/// feed message or a change in the middle of a load, a failure that several wait for, odd input.
/// </summary>
public class MatchCachesFaultsTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly URN Match = new("od:match:198314");
    private static readonly URN Other = new("od:match:198315");
    private const string SummaryEn = "/v1/sports/en/sport_events/od:match:198314/summary";
    private const string SummaryDe = "/v1/sports/de/sport_events/od:match:198314/summary";
    private const string OtherSummaryEn = "/v1/sports/en/sport_events/od:match:198315/summary";
    private static readonly string Summary = Fixtures.Read("rest/match_summary/match_summary.xml");
    private static readonly string Older = Summary.Replace(" home_score=\"3\"", " home_score=\"1\"", StringComparison.Ordinal);
    private static readonly Reply Refused = new(404, "<error/>");

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static MatchCaches Caches(EntityWorld world, SideLoads sideLoads, CacheSizes? sizes = null, ApiClient? client = null) =>
        new(
            client ?? world.Client,
            world.Profiles,
            sideLoads,
            sizes ?? CacheSizes.Defaults,
            En,
            EntityWorld.Timeout,
            world.Clock,
            NullLoggerFactory.Instance);

    private static scheduleEndpoint Schedule(string body) =>
        RestDecoder.Decode<scheduleEndpoint>(Encoding.UTF8.GetBytes(body));

    private static FeedStatus Live(int home) =>
        new() { status = (int)EventStatus.Live, statusSpecified = true, home_score = home, home_scoreSpecified = true };

    /// <summary>The one permit is held by an answer that does not come.</summary>
    [Fact]
    public async Task WithOneRestPermitHeldASecondReadEndsAndAFeedMessageDoesNotWait()
    {
        await using var world = await EntityWorld.StartAsync();
        var token = TestContext.Current.CancellationToken;
        var settings = RestTestSupport.Settings(world.Api.ApiHost, EntityWorld.Timeout, restConcurrencyLimit: 1);
        using var transport = RestTestSupport.Transport(settings, world.Clock);
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var client = new ApiClient(new ApiReader(transport, settings, new LastSuccess()), settings, results);
        var caches = Caches(world, world.SideLoads, client: client);
        var never = Signal();
        var joined = Signal();
        world.Api.Respond(SummaryEn, new Reply(200, Summary).After(never.Task));
        world.Api.Respond(OtherSummaryEn, 200, Summary.Replace("198314", "198315", StringComparison.Ordinal));
        try
        {
            var first = caches.MatchAsync(Match, En, cancellation: token).AsTask();
            await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the held request");
            var second = caches.MatchAsync(Other, En, cancellation: token).AsTask();
            caches.OddsChange(Match, 1, 1_000, 0, world.Clock.MonoMillis(), true, Live(2));
            caches.MatchFixtureChange(new URN("od:match:1"));
            caches.Preload(Other, [En]);
            Assert.Equal(2, caches.CachedLive(Match)!.Get(HomeScore));
            Assert.False(second.IsCompleted);
            Assert.Empty(world.Requests("GET", OtherSummaryEn));

            world.Time.Advance(TimeSpan.FromMinutes(1));
            await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the first read"));
            await Assert.ThrowsAsync<CommunicationException>(() => second.OrHang("the second read"));
            Assert.Null(caches.CachedMatch(Match)?.Get(Name, En));

            // the permit is back
            Entry third = await caches.MatchAsync(Other, En, cancellation: token).AsTask().OrHang("the third read");
            Assert.NotNull(third.Get(Name, En));
        }
        finally
        {
            never.TrySetResult();
        }
    }

    [Fact]
    public async Task ASecondPreloadIsRefusedByAFullQueueAndAcceptedWhenThePlaceIsFree()
    {
        await using var world = await EntityWorld.StartAsync();
        var sideLoads = new SideLoads(1, 1, EntityWorld.Timeout, world.Clock);
        var holding = Signal();
        var release = Signal();
        try
        {
            var caches = Caches(world, sideLoads);
            Assert.True(sideLoads.Offer(async (_, _) =>
            {
                holding.TrySetResult();
                await release.Task.OrHang("the held worker");
            }));
            await holding.Task.OrHang("the worker held");
            world.Api.Respond(SummaryEn, Refused);
            world.Api.Respond(OtherSummaryEn, Refused);
            caches.Preload(Match, [En]);
            caches.Preload(Other, [En]);
            caches.Preload(Other, [En]);
            Assert.Equal(1, caches.Preloading);
            Assert.Equal(2, sideLoads.Dropped);
            release.TrySetResult();
            await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the queued preload");
            caches.Preload(Other, [En]);
            await world.Api.AwaitRequestAsync("GET", OtherSummaryEn).OrHang("the preload accepted again");
        }
        finally
        {
            release.TrySetResult();
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the side-loads");
        }

        Assert.Empty(world.Requests("GET", SummaryDe));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFeedOrReplayMessageDuringASummaryKeepsItsValuesAndTheWinnerIsFilled(bool replay)
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var release = Signal();
        world.Api.Respond(SummaryEn, new Reply(200, Summary).After(release.Task));
        var reading = caches.LiveAsync(Match, token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the request");
        if (replay)
        {
            caches.Replayed(Match, 1, 1_000, world.Clock.MonoMillis(), Live(2));
        }
        else
        {
            caches.OddsChange(Match, 1, 1_000, 0, world.Clock.MonoMillis(), true, Live(2));
        }

        caches.Clear(Other);
        release.TrySetResult();
        var live = await reading.OrHang("the live state");
        Assert.Equal(2, live!.Get(HomeScore));
        Assert.Equal(new URN("od:competitor:47214"), live.Get(WinnerId));
        Assert.Single(world.Requests("GET", SummaryEn));
        Assert.Equal(0, caches.DiscardedFetches);
    }

    [Fact]
    public async Task ASummaryThatLandsAfterANewerOneOfAnotherLanguageLeavesItsLiveValues()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var release = Signal();
        world.Api.Respond(SummaryEn, new Reply(200, Older).After(release.Task));
        world.Api.Respond(SummaryDe, 200, Summary.Replace(" winner_id=\"od:competitor:47214\"", string.Empty, StringComparison.Ordinal));
        var older = caches.MatchAsync(Match, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the older request");
        await caches.MatchAsync(Match, De, cancellation: token).AsTask().OrHang("the newer summary");
        release.TrySetResult();
        await older.OrHang("the older read");
        Assert.Equal(3, caches.CachedLive(Match)!.Get(HomeScore));
        Assert.Null(caches.CachedLive(Match)!.Get(WinnerId));
    }

    [Fact]
    public async Task CancellingTheFirstWaiterAndAFailureReachingAllShareOneRequest()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var release = Signal();
        world.Api.Respond(SummaryEn, Refused.After(release.Task));
        using var first = CancellationTokenSource.CreateLinkedTokenSource(token);
        var cancelled = caches.MatchAsync(Match, En, cancellation: first.Token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the request");
        var second = caches.MatchAsync(Match, En, cancellation: token).AsTask();
        var third = caches.LiveAsync(Match, token).AsTask();
        await first.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.OrHang("the cancelled read"));
        Assert.False(second.IsCompleted);
        release.TrySetResult();
        await Assert.ThrowsAsync<CommunicationException>(() => second.OrHang("the second read"));
        await Assert.ThrowsAsync<CommunicationException>(() => third.OrHang("the live read"));
        Assert.Single(world.Requests("GET", SummaryEn));
    }

    [Fact]
    public async Task OddSchedulesAndASummaryWithoutCompetitorsOrStatusDoNotThrow()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        Assert.Empty(await caches.ScheduleAsync(_ => Task.FromResult(Schedule("<schedule/>")), En, token));
        string odd = "<schedule><sport_event id=\"od:match:198314\" name=\"a\"><competitors/></sport_event>"
                     + "<sport_event id=\"od:match:198314\" name=\"b\"/><sport_event id=\"nonsense\" name=\"c\"/></schedule>";
        var ids = await caches.ScheduleAsync(_ => Task.FromResult(Schedule(odd)), En, token);
        Assert.Equal(new[] { Match, Match }, ids);
        await Assert.ThrowsAsync<InvalidOperationException>(() => caches.ScheduleAsync(
            _ => Task.FromException<scheduleEndpoint>(new InvalidOperationException()), En, token));
        world.Api.Respond(
            SummaryEn,
            200,
            "<match_summary><sport_event id=\"od:match:198314\" name=\"x\"><competitors/></sport_event></match_summary>");
        Assert.Equal("x", (await caches.MatchAsync(Match, En, cancellation: token)).Get(Name, En));
        Assert.True(caches.MatchAsync(Match, En, cancellation: token).AsTask().IsCompletedSuccessfully);
        Assert.True(caches.LiveAsync(Match, token).AsTask().IsCompletedSuccessfully);
        Assert.Single(world.Requests("GET", SummaryEn));
    }

    [Fact]
    public async Task PreloadsOfOddKeysAndAfterTheCloseNeitherThrowNorKeepAMark()
    {
        await using var world = await EntityWorld.StartAsync();
        var sideLoads = new SideLoads(10, 1, EntityWorld.Timeout, world.Clock);
        var caches = Caches(world, sideLoads);
        var asked = new List<URN>();
        var preload = new MessagePreload((id, _) => asked.Add(id), [En]);
        foreach (string key in new[]
                 {
                     string.Empty, ".", "...", "......", "hi.pre.-.odds_change.1.od:match.-.-",
                     "hi.pre.-.odds_change.1.-.5.-", "hi.pre.-.odds_change.99999999999999999999.od:match.99999999999999999999.-",
                     "hi.pre.-.odds_change.1.od:match.0.-", "hi.pre.-.odds_change.1.od:tournament.5.-",
                 })
        {
            preload.Accept(key);
        }

        Assert.Empty(asked);
        preload.Accept("hi.pre.-.odds_change.1.od:match.198314.-");
        Assert.Equal(new[] { Match }, asked);
        sideLoads.Close();
        await sideLoads.Ended.OrHang("the side-loads");
        caches.Preload(Match, [En, De]);
        Assert.Equal(0, caches.Preloading);
        world.CloseClient();
        caches.OddsChange(Match, 1, 1_000, 0, world.Clock.MonoMillis(), true, new FeedStatus());
        caches.MatchFixtureChange(Match);
        caches.TournamentFixtureChange(new URN("od:tournament:1"));
    }

    [Fact]
    public async Task APreloadWhoseMatchChangedWhileItWaitedLoadsItAnew()
    {
        await using var world = await EntityWorld.StartAsync();
        var token = TestContext.Current.CancellationToken;
        var sideLoads = new SideLoads(100, 1, EntityWorld.Timeout, world.Clock);
        var holding = Signal();
        var release = Signal();
        try
        {
            var caches = Caches(world, sideLoads);
            world.Api.Respond(SummaryEn, 200, Summary);
            world.Api.Respond(SummaryDe, 200, Summary);
            await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match");
            sideLoads.Offer(async (_, _) =>
            {
                holding.TrySetResult();
                await release.Task.OrHang("the held worker");
            });
            await holding.Task.OrHang("the worker held");
            caches.Preload(Match, [En, De]);
            caches.MatchFixtureChange(Match);
            release.TrySetResult();
            await world.Api.AwaitRequestAsync("GET", SummaryDe).OrHang("the preload in de");
            await world.Api.AwaitRequestsAsync("GET", SummaryEn, 2).OrHang("the preload in en");
        }
        finally
        {
            release.TrySetResult();
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the side-loads");
        }
    }
}
