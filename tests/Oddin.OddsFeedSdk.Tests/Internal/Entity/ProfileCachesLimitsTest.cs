using System.Globalization;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;
using static Oddin.OddsFeedSdk.Internal.Entity.ProfileFields;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>Reads when the API never answers, when no request slot is free, and when an entry goes while its load runs.</summary>
public class ProfileCachesLimitsTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr");
    private static readonly URN Competitor = new("od:competitor:47214");
    private static readonly URN OtherCompetitor = new("od:competitor:47215");
    private static readonly URN Player = new("od:player:9001");
    private static readonly URN Tournament = new("od:tournament:1042");
    private static readonly URN Lol = new("od:sport:1");
    private static readonly URN Cs2 = new("od:sport:2");
    private const string CompetitorProfileDe = "/v1/sports/de/competitors/od:competitor:47214/profile";
    private const string SportsEn = "/v1/sports/en/sports";
    private const string SportsDe = "/v1/sports/de/sports";

    private static TimeSpan LoadBound => EntityWorld.Timeout + FeedOptionDefaults.LoadMargin;

    // just past the bound: at the very instant a load still counts as running, and a read joins it
    private static TimeSpan PastLoadBound => LoadBound + TimeSpan.FromMilliseconds(1);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheSportListInThreeLanguagesWithBothCatalogPermitsHeldEndsAndLeavesThePermitsFree()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        world.Api.RespondWith(_ =>
        {
            if (Interlocked.Increment(ref sent) == 2)
            {
                both.TrySetResult();
            }

            return new Reply(200, Sports()).NeverComes();
        });
        Task<IReadOnlyList<URN>>[] reads =
            new[] { En, De, Fr }.Select(l => caches.SportsAsync(l, cancellation: Token).AsTask()).ToArray();
        await both.Task.OrHang("two requests");
        Assert.All(reads, read => Assert.False(read.IsCompleted));

        world.Time.Advance(PastLoadBound);
        foreach (var read in reads)
        {
            await Assert.ThrowsAsync<CommunicationException>(() => read.OrHang("a held read"));
        }

        world.Api.RespondWith(null);
        foreach (var locale in new[] { En, De, Fr })
        {
            Assert.Equal(
                new[] { Lol, Cs2 },
                await caches.SportsAsync(locale, cancellation: Token).AsTask().OrHang("the list once the API answers"));
        }
    }

    [Fact]
    public async Task AReadAfterAClearWhileForgottenLoadsHoldBothCatalogPermitsGetsOneWhenTheyEnd()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        world.Api.Respond(SportsEn, new Reply(200, Sports()).NeverComes(), new Reply(200, Sports()));
        world.Api.Respond(SportsDe, new Reply(200, Sports()).NeverComes());
        var en = caches.SportsAsync(En, cancellation: Token).AsTask();
        var de = caches.SportsAsync(De, cancellation: Token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SportsEn);
        await world.Api.AwaitRequestAsync("GET", SportsDe);
        world.Time.Advance(EntityWorld.Timeout / 2);
        caches.Clear();
        var after = caches.SportsAsync(En, cancellation: Token).AsTask();
        world.Time.Advance(EntityWorld.Timeout / 2); // the old loads' deadline
        Assert.Equal(new[] { Lol, Cs2 }, await after.OrHang("the read after the clear"));
        world.Time.Advance(LoadBound);
        await Assert.ThrowsAsync<CommunicationException>(() => en.OrHang("en from before"));
        await Assert.ThrowsAsync<CommunicationException>(() => de.OrHang("de from before"));
    }

    [Fact]
    public async Task EveryReadEndsAtItsBoundAndWritesNothingWhenTheApiNeverAnswers()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        Func<Task>[] reads =
        [
            () => caches.CompetitorAsync(Competitor, En, cancellation: Token).AsTask(),
            () => caches.PlayerAsync(Player, En, cancellation: Token).AsTask(),
            () => caches.TournamentAsync(Tournament, En, cancellation: Token).AsTask(),
            () => caches.SportAsync(Lol, En, cancellation: Token).AsTask(),
            () => caches.SportsAsync(En, cancellation: Token).AsTask(),
            () => caches.SportTournamentsAsync(Lol, En, cancellation: Token).AsTask(),
        ];
        foreach (var read in reads)
        {
            var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            world.Api.RespondWith(_ =>
            {
                arrived.TrySetResult();
                return new Reply(200, "<response/>").NeverComes();
            });
            var first = read();
            var second = read();
            await arrived.Task.OrHang("the request");
            world.Time.Advance(PastLoadBound);
            await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the first reader"));
            await Assert.ThrowsAsync<CommunicationException>(() => second.OrHang("the second reader"));
        }

        Assert.Null(caches.CachedCompetitor(Competitor));
        Assert.Null(caches.CachedPlayer(Player));
        Assert.Null(caches.CachedTournament(Tournament));
        Assert.Null(caches.CachedSport(Lol));
    }

    [Fact]
    public async Task AnEntryEvictedWhileItsLoadRunsIsLoadedAgain()
    {
        await using var world = await EntityWorld.StartAsync(sizes: new CacheSizes(1, 1, 1, 1));
        var caches = world.Profiles;
        await caches.CompetitorAsync(Competitor, En, cancellation: Token).AsTask().OrHang("en");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string profile = Fixtures.Read("rest/competitor/competitor_profile.xml");
        world.Api.Respond(CompetitorProfileDe, new Reply(200, profile).After(release.Task), new Reply(200, profile));
        var reading = caches.CompetitorAsync(Competitor, De, cancellation: Token).AsTask();
        await world.Api.AwaitRequestAsync("GET", CompetitorProfileDe);
        await caches.CompetitorAsync(OtherCompetitor, En, cancellation: Token).AsTask().OrHang("the evicting read");
        release.TrySetResult();
        Assert.Equal("Team Alpha", (await reading.OrHang("de")).Get(CompetitorName, De));
        Assert.Equal(2, world.Requests("GET", CompetitorProfileDe).Count);
    }

    [Fact]
    public async Task AnEntryAgedOutWhileItsLoadRunsIsLoadedAgain()
    {
        await using var world = await EntityWorld.StartAsync(timeout: TimeSpan.FromDays(2));
        var caches = world.Profiles;
        string profile = Fixtures.Read("rest/competitor/competitor_profile.xml");
        await caches.CompetitorAsync(Competitor, En, cancellation: Token).AsTask().OrHang("en");
        world.Time.Advance(ProfileCaches.ProfileAge - TimeSpan.FromMinutes(1));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(CompetitorProfileDe, new Reply(200, profile).After(release.Task), new Reply(200, profile));
        var reading = caches.CompetitorAsync(Competitor, De, cancellation: Token).AsTask();
        await world.Api.AwaitRequestAsync("GET", CompetitorProfileDe);
        world.Time.Advance(TimeSpan.FromMinutes(2));
        release.TrySetResult();
        Assert.Equal("Team Alpha", (await reading.OrHang("de")).Get(CompetitorName, De));
        Assert.Equal(2, world.Requests("GET", CompetitorProfileDe).Count);
    }

    private static string Sports() => Fixtures.Read("rest/sports/sports.xml");
}
