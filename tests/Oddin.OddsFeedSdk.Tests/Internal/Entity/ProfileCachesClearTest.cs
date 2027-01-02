using System.Globalization;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;
using static Oddin.OddsFeedSdk.Internal.Entity.ProfileFields;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>
/// What one clear does and what it leaves alone: it forgets the loads and drops the entries in one
/// step, a clear of one id touches no other id, and a forgotten load leaves nothing behind.
/// </summary>
public class ProfileCachesClearTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly URN Competitor = new("od:competitor:47214");
    private static readonly URN Player = new("od:player:9001");
    private static readonly URN Tournament = new("od:tournament:1042");
    private static readonly URN Lol = new("od:sport:1");
    private static readonly URN Cs2 = new("od:sport:2");
    private const string SportsEn = "/v1/sports/en/sports";
    private const string SportsDe = "/v1/sports/de/sports";

    [Fact]
    public async Task OneClearCostsAWaitingReaderOneLoadOnly()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string path = CompetitorPath(Competitor);
        var (release, releaseSecond) = (Signal(), Signal());
        world.Api.Respond(
            path,
            new Reply(200, CompetitorXml(Competitor)).After(release.Task),
            new Reply(200, CompetitorXml(Competitor)).After(releaseSecond.Task));
        var reading = caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", path);

        // the load from before ends while the clear is at the tournaments, which no competitor load
        // touches: its reader loads again at once, and the rest of the clear must not forget that load
        var hooked = false;
        world.Time.OnNextInstant(
            () =>
            {
                hooked = true;
                release.TrySetResult();
                AwaitRequests(world, path, 2);
            },
            skip: 2);
        caches.Clear();
        Assert.True(hooked);
        releaseSecond.TrySetResult();

        Assert.Equal("Team Alpha", (await reading.OrHang("the competitor read")).Get(CompetitorName, En));
        Assert.Equal(2, world.Requests("GET", path).Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneClearCostsAWaitingSportListReaderOneLoadOnly(bool all)
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string fresh = SportsXml();
        string stale = SportListNewer(fresh);
        var release = Signal();
        world.Api.Respond(
            SportsEn,
            new Reply(200, fresh).After(release.Task),
            new Reply(200, stale));
        Task<IReadOnlyList<URN>>? reading = null;

        // a load starts in the middle of the clear of sports: the clear must not forget it
        var hooked = false;
        world.Time.OnNextInstant(
            () =>
            {
                hooked = true;
                reading = caches.SportsAsync(En, cancellation: token).AsTask();
            },
            skip: all ? 3 : 0);
        if (all)
        {
            caches.Clear();
        }
        else
        {
            caches.ClearSport(Lol);
        }

        Assert.True(hooked);
        release.TrySetResult();

        Assert.Equal(new[] { Lol, Cs2 }, await reading!.OrHang("the load started in the clear"));
        Assert.Single(world.Requests("GET", SportsEn));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneClearCostsAWaitingSportTournamentsReaderOneLoadOnly(bool all)
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string path = SportTournamentsPath(Lol);
        string fresh = SportTournamentsXml(Lol);
        string stale = fresh.Replace("od:tournament:1042", "od:tournament:7", StringComparison.Ordinal);
        var release = Signal();
        world.Api.Respond(
            path,
            new Reply(200, fresh).After(release.Task),
            new Reply(200, stale));
        Task<Entry>? reading = null;

        // a load starts in the middle of the clear of sports: the clear must not forget it
        var hooked = false;
        world.Time.OnNextInstant(
            () =>
            {
                hooked = true;
                reading = caches.SportTournamentsAsync(Lol, En, cancellation: token).AsTask();
            },
            skip: all ? 3 : 0);
        if (all)
        {
            caches.Clear();
        }
        else
        {
            caches.ClearSport(Lol);
        }

        Assert.True(hooked);
        release.TrySetResult();

        Assert.Equal(
            new[] { new URN("od:tournament:1042"), new URN("od:tournament:1043") },
            (await reading!.OrHang("the load started in the clear")).Get(SportTournaments, null));
        Assert.Single(world.Requests("GET", path));
    }

    [Fact]
    public async Task AnEmptySportListOfAForgottenLoadIsNotKept()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var release = Signal();
        world.Api.Respond(SportsEn, new Reply(200, "<sports/>").After(release.Task), new Reply(200, SportsXml()));
        var reading = caches.SportsAsync(En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SportsEn);
        caches.ClearSport(Lol);
        release.TrySetResult();
        Assert.Equal(new[] { Lol, Cs2 }, await reading.OrHang("the sport list"));
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
    }

    [Fact]
    public async Task ASportListIsKeptOnlyWhenItsLoadIsNotForgottenByThen()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SportsEn, 200, SportsXml());
        Assert.False(caches.KeepSportList(En, [Cs2], world.Clock.MonoMillis(), () => true));
        Assert.Equal(new[] { Lol, Cs2 }, await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the sport list"));
        Assert.True(caches.KeepSportList(En, [Cs2], world.Clock.MonoMillis(), () => false));
        Assert.Equal(new[] { Cs2 }, await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the list kept last"));
        Assert.Single(world.Requests("GET", SportsEn));
    }

    [Fact]
    public async Task AClearOfOneSportDropsTheSportListOfEveryLanguageOnce()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SportsEn, 200, SportsXml());
        world.Api.Respond(SportsDe, 200, SportsXml());
        await ReadBoth();
        caches.ClearSport(Cs2);
        await ReadBoth();
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
        Assert.Equal(2, world.Requests("GET", SportsDe).Count);

        // long after every load from before the clear is over, the lists loaded since are still fresh
        world.Time.Advance(TimeSpan.FromHours(2));
        await ReadBoth();
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
        Assert.Equal(2, world.Requests("GET", SportsDe).Count);

        async Task ReadBoth()
        {
            Assert.Equal(new[] { Lol, Cs2 }, await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the list, en"));
            Assert.Equal(new[] { Lol, Cs2 }, await caches.SportsAsync(De, cancellation: token).AsTask().OrHang("the list, de"));
        }
    }

    [Fact]
    public async Task AClearOfOneCompetitorLeavesTheOthersAlone()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        URN cached = new("od:competitor:501");
        URN running = new("od:competitor:502");
        var release = Signal();
        world.Api.Respond(CompetitorPath(cached), 200, CompetitorXml(cached));
        world.Api.Respond(CompetitorPath(running), new Reply(200, CompetitorXml(running)).After(release.Task));
        await caches.CompetitorAsync(cached, En, cancellation: token).AsTask().OrHang("the cached competitor");
        var first = caches.CompetitorAsync(running, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", CompetitorPath(running));

        caches.ClearCompetitor(Competitor);

        Entry kept = await caches.CompetitorAsync(cached, En, cancellation: token).AsTask().OrHang("the cached competitor again");
        Assert.NotNull(kept.Get(CompetitorName, En));
        var second = caches.CompetitorAsync(running, En, cancellation: token).AsTask();
        release.TrySetResult();
        Assert.NotNull((await first.OrHang("the running competitor")).Get(CompetitorName, En));
        Assert.NotNull((await second.OrHang("the competitor joined")).Get(CompetitorName, En));
        Assert.Single(world.Requests("GET", CompetitorPath(cached)));
        Assert.Single(world.Requests("GET", CompetitorPath(running)));
    }

    [Fact]
    public async Task AClearOfOnePlayerLeavesTheOthersAlone()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        URN cached = new("od:player:501");
        URN running = new("od:player:502");
        var release = Signal();
        world.Api.Respond(PlayerPath(cached), 200, PlayerXml(cached));
        world.Api.Respond(PlayerPath(running), new Reply(200, PlayerXml(running)).After(release.Task));
        await caches.PlayerAsync(cached, En, cancellation: token).AsTask().OrHang("the cached player");
        var first = caches.PlayerAsync(running, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", PlayerPath(running));

        caches.ClearPlayer(Player);

        Entry kept = await caches.PlayerAsync(cached, En, cancellation: token).AsTask().OrHang("the cached player again");
        Assert.NotNull(kept.Get(PlayerName, En));
        var second = caches.PlayerAsync(running, En, cancellation: token).AsTask();
        release.TrySetResult();
        Assert.NotNull((await first.OrHang("the running player")).Get(PlayerName, En));
        Assert.NotNull((await second.OrHang("the player joined")).Get(PlayerName, En));
        Assert.Single(world.Requests("GET", PlayerPath(cached)));
        Assert.Single(world.Requests("GET", PlayerPath(running)));
    }

    [Fact]
    public async Task AClearOfOneTournamentLeavesTheOthersAlone()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        URN cached = new("od:tournament:501");
        URN running = new("od:tournament:502");
        var release = Signal();
        world.Api.Respond(TournamentPath(cached), 200, TournamentXml(cached));
        world.Api.Respond(TournamentPath(running), new Reply(200, TournamentXml(running)).After(release.Task));
        await caches.TournamentAsync(cached, En, cancellation: token).AsTask().OrHang("the cached tournament");
        var first = caches.TournamentAsync(running, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", TournamentPath(running));

        caches.ClearTournament(Tournament);

        Entry kept = await caches.TournamentAsync(cached, En, cancellation: token).AsTask().OrHang("the cached tournament again");
        Assert.NotNull(kept.Get(TournamentName, En));
        var second = caches.TournamentAsync(running, En, cancellation: token).AsTask();
        release.TrySetResult();
        Assert.NotNull((await first.OrHang("the running tournament")).Get(TournamentName, En));
        Assert.NotNull((await second.OrHang("the tournament joined")).Get(TournamentName, En));
        Assert.Single(world.Requests("GET", TournamentPath(cached)));
        Assert.Single(world.Requests("GET", TournamentPath(running)));
    }

    [Fact]
    public async Task AClearOfOneSportLeavesTheOthersAlone()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        URN cached = new("od:sport:501");
        URN running = new("od:sport:502");
        var release = Signal();
        world.Api.Respond(SportTournamentsPath(cached), 200, SportTournamentsXml(cached));
        world.Api.Respond(SportTournamentsPath(running), new Reply(200, SportTournamentsXml(running)).After(release.Task));
        await caches.SportTournamentsAsync(cached, En, cancellation: token).AsTask().OrHang("the cached sport");
        var first = caches.SportTournamentsAsync(running, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SportTournamentsPath(running));

        caches.ClearSport(Lol);

        Entry kept = await caches.SportTournamentsAsync(cached, En, cancellation: token).AsTask().OrHang("the cached sport again");
        Assert.NotNull(kept.Get(SportTournaments, null));
        var second = caches.SportTournamentsAsync(running, En, cancellation: token).AsTask();
        release.TrySetResult();
        Assert.NotNull((await first.OrHang("the running sport")).Get(SportTournaments, null));
        Assert.NotNull((await second.OrHang("the sport joined")).Get(SportTournaments, null));
        Assert.Single(world.Requests("GET", SportTournamentsPath(cached)));
        Assert.Single(world.Requests("GET", SportTournamentsPath(running)));
    }

    [Fact]
    public async Task ASportWithoutATournamentListIsLoadedWithNone()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(
            SportTournamentsPath(Lol),
            200,
            "<sport_tournaments><sport id=\"od:sport:1\" name=\"League of Legends\" abbreviation=\"LoL\"/></sport_tournaments>");
        for (int read = 0; read < 2; read++)
        {
            Entry sport = await caches.SportTournamentsAsync(Lol, En, cancellation: token).AsTask()
                .OrHang("the sport without tournaments");
            Assert.Empty(sport.Get(SportTournaments, null)!);
        }

        Assert.Single(world.Requests("GET", SportTournamentsPath(Lol)));
    }

    [Fact]
    public async Task AForgottenCompetitorLoadFillsNeitherItsPlayersNorItsSport()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string path = CompetitorPath(Competitor);
        var release = Signal();
        world.Api.Respond(
            path,
            new Reply(200, CompetitorXml(Competitor)).After(release.Task),
            new Reply(200, "<competitor_profile><competitor id=\"od:competitor:47214\" name=\"Alone\"/></competitor_profile>"));
        var reading = caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", path);
        caches.ClearCompetitor(Competitor);
        release.TrySetResult();
        Assert.Equal("Alone", (await reading.OrHang("the competitor")).Get(CompetitorName, En));
        Assert.Null(caches.CachedPlayer(Player));
        Assert.Null(caches.CachedSport(Lol));
    }

    [Fact]
    public async Task AForgottenTournamentLoadFillsNeitherItsCompetitorsNorItsSport()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string path = TournamentPath(Tournament);
        string older = TournamentXml(Tournament).Replace(
            "</tournament>",
            "<competitors><competitor id=\"od:competitor:47214\" name=\"Team Alpha\" abbreviation=\"TA\"/></competitors></tournament>",
            StringComparison.Ordinal);
        var release = Signal();
        world.Api.Respond(
            path,
            new Reply(200, older).After(release.Task),
            new Reply(200, "<tournament_info><tournament id=\"od:tournament:1042\" name=\"Alone\"/></tournament_info>"));
        var reading = caches.TournamentAsync(Tournament, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", path);
        caches.ClearTournament(Tournament);
        release.TrySetResult();
        Assert.Equal("Alone", (await reading.OrHang("the tournament")).Get(TournamentName, En));
        Assert.Null(caches.CachedCompetitor(Competitor));
        Assert.Null(caches.CachedSport(Lol));
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Holds the calling thread, which is in the middle of a clear, until the requests have come.</summary>
    private static void AwaitRequests(EntityWorld world, string path, int count)
    {
#pragma warning disable VSTHRD002 // the clear is synchronous, and the wait is over within the fake's own time limit
        world.Api.AwaitRequestsAsync("GET", path, count).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
    }

    private static string CompetitorPath(URN id) => $"/v1/sports/en/competitors/{id}/profile";

    private static string PlayerPath(URN id) => $"/v1/sports/en/players/{id}/profile";

    private static string TournamentPath(URN id) => $"/v1/sports/en/tournaments/{id}/info";

    private static string SportTournamentsPath(URN id) => $"/v1/sports/en/sports/{id}/tournaments";

    private static string CompetitorXml(URN id) => Of("rest/competitor/competitor_profile.xml", Competitor, id);

    private static string PlayerXml(URN id) => Of("rest/player/player_profile.xml", Player, id);

    private static string TournamentXml(URN id) => Of("rest/tournament_info/tournament_info.xml", Tournament, id);

    private static string SportTournamentsXml(URN id) => Of("rest/sport_tournaments/sport_tournaments.xml", Lol, id);

    private static string SportsXml() => Fixtures.Read("rest/sports/sports.xml");

    private static string SportListNewer(string older) =>
        older
            .Replace(
                "<sport id=\"od:sport:2\" name=\"Counter-Strike 2\" abbreviation=\"CS2\" icon_path=\"/icons/cs2.svg\"/>",
                string.Empty,
                StringComparison.Ordinal)
            .Replace("League of Legends", "League of Legends Again", StringComparison.Ordinal);

    private static string Of(string fixture, URN named, URN id) =>
        Fixtures.Read(fixture).Replace($"\"{named}\"", $"\"{id}\"", StringComparison.Ordinal);
}
