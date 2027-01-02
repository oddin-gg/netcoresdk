using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Xml;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Xunit;
using static Oddin.OddsFeedSdk.Internal.Entity.ProfileFields;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>The competitor, player, tournament and sport caches over the real REST client, against the fake API.</summary>
public class ProfileCachesTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly URN Competitor = new("od:competitor:47214");
    private static readonly URN Player = new("od:player:9001");
    private static readonly URN Tournament = new("od:tournament:1042");
    private static readonly URN Lol = new("od:sport:1");
    private static readonly URN Cs2 = new("od:sport:2");
    private const string CompetitorProfileEn = "/v1/sports/en/competitors/od:competitor:47214/profile";
    private const string PlayerProfileEn = "/v1/sports/en/players/od:player:9001/profile";
    private const string TournamentInfoEn = "/v1/sports/en/tournaments/od:tournament:1042/info";
    private const string SportsEn = "/v1/sports/en/sports";
    private const string LolTournamentsEn = "/v1/sports/en/sports/od:sport:1/tournaments";

    [Fact]
    public async Task TheCompetitorsAndPlayersHeldAreWhatTheirOptionsSet()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        Assert.Equal(
            new long[] { 20_000, 50_000, 10_000, 10_000 },
            caches.Bounds); // 0.0.x's defaults, and the fixed bound of tournaments and sports
        var sized = new ProfileCaches(
            world.Client,
            CacheSizes.From(new FeedOptions
            {
                MaxMatchCacheSize = 11,
                MaxFixtureCacheSize = 22,
                MaxCompetitorCacheSize = 33,
                MaxPlayerCacheSize = 44,
            }),
            TimeSpan.FromSeconds(10),
            world.Clock);
        Assert.Equal(new long[] { 33, 44, 10_000, 10_000 }, sized.Bounds);
        var none = new ProfileCaches(
            world.Client,
            new CacheSizes(0, 0, 0, -1),
            TimeSpan.FromSeconds(10),
            world.Clock);
        Assert.Equal(new long[] { 1, 1, 10_000, 10_000 }, none.Bounds); // one each at least
    }

    [Fact]
    public async Task ACompetitorProfileWritesTheCompetitorAndFillsItsPlayersAndSport()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(CompetitorProfileEn, 200, Fixtures.Read("rest/competitor/competitor_profile.xml"));
        Entry competitor = await caches.CompetitorAsync(Competitor, En, cancellation: token);
        Assert.Equal("Team Alpha", competitor.Get(CompetitorName, En));
        Assert.Equal("TA", competitor.Get(CompetitorAbbreviation, En));
        Assert.Equal("Czechia", competitor.Get(Country, En));
        Assert.Equal("CZE", competitor.Get(CountryCode, null));
        Assert.Equal(false, competitor.Get(Virtual, null));
        Assert.Equal(-1, competitor.Get(Underage, null));
        Assert.Equal("/icons/alpha.svg", competitor.Get(IconPath, null));
        Assert.Equal(new[] { Player }, competitor.Get(Players, null));
        await caches.CompetitorAsync(Competitor, En, cancellation: token);
        Assert.Single(world.Requests("GET", CompetitorProfileEn)); // fresh

        Entry listed = caches.CachedPlayer(Player)!;
        Assert.Equal("Player One", listed.Get(PlayerName, En));
        Assert.Equal("Player One Full", listed.Get(FullName, En));
        Assert.Equal("League of Legends", caches.CachedSport(Lol)!.Get(SportName, En));

        world.Api.Respond(PlayerProfileEn, 200, Fixtures.Read("rest/player/player_profile.xml"));
        Entry player = await caches.PlayerAsync(Player, En, cancellation: token);
        Assert.Single(world.Requests("GET", PlayerProfileEn)); // the listing only filled: the profile is loaded
        Assert.Equal(1, player.Get(PlayerUnderage, null)); // the profile's
        Assert.Equal("Player One Full", player.Get(FullName, En)); // optional, and left out of the profile: kept
        Assert.Equal("od:sport:1", player.Get(PlayerSport, null));
    }

    [Fact]
    public async Task AProfileNeedsNoWarmUpWhileItIsFreshOrLoading()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var competitorRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playerRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            CompetitorProfileEn,
            new Reply(200, Fixtures.Read("rest/competitor/competitor_profile.xml")).After(competitorRelease.Task));
        world.Api.Respond(
            PlayerProfileEn,
            new Reply(200, Fixtures.Read("rest/player/player_profile.xml")).After(playerRelease.Task));
        Assert.False(caches.CompetitorWarm(Competitor, En)); // never loaded
        Assert.False(caches.PlayerWarm(Player, En));

        var competitor = caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", CompetitorProfileEn);
        Assert.True(caches.CompetitorWarm(Competitor, En)); // its load under way
        competitorRelease.TrySetResult();
        await competitor.OrHang("the competitor");
        Assert.True(caches.CompetitorWarm(Competitor, En)); // fresh
        Assert.False(caches.CompetitorWarm(Competitor, De)); // not in German
        Assert.False(caches.PlayerWarm(Player, En)); // only filled by the competitor's profile: its own is not loaded

        var player = caches.PlayerAsync(Player, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", PlayerProfileEn);
        Assert.True(caches.PlayerWarm(Player, En)); // its load under way
        playerRelease.TrySetResult();
        await player.OrHang("the player");
        Assert.True(caches.PlayerWarm(Player, En)); // fresh

        world.Time.Advance(ProfileCaches.ProfileAge + TimeSpan.FromMinutes(1));
        Assert.False(caches.CompetitorWarm(Competitor, En)); // out of date
        Assert.False(caches.PlayerWarm(Player, En));
    }

    [Fact]
    public async Task AProfileWithAnEmptyPlayerListHasNoPlayers()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(CompetitorProfileEn, 200, Fixtures.Read("rest/competitor/competitor_profile.xml"));
        await caches.CompetitorAsync(Competitor, En, cancellation: token);
        world.Time.Advance(ProfileCaches.ProfileAge + TimeSpan.FromMinutes(1));
        world.Api.Respond(CompetitorProfileEn, 200, Fixtures.Read("rest/competitor/competitor_profile_no_players.xml"));
        Entry competitor = await caches.CompetitorAsync(Competitor, En, cancellation: token);
        var players = competitor.Get(Players, null);
        Assert.NotNull(players);
        Assert.Empty(players); // always sent: the empty list replaces
        Assert.Equal(string.Empty, competitor.Get(CompetitorAbbreviation, En));
    }

    [Fact]
    public async Task ATournamentsInfoIsItsAuthorityOverWhatItsSportListed()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(LolTournamentsEn, 200, Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml"));
        Entry sport = await caches.SportTournamentsAsync(Lol, En, cancellation: token);
        Assert.Equal(new[] { Tournament, new URN("od:tournament:1043") }, sport.Get(SportTournaments, null));
        await caches.SportTournamentsAsync(Lol, En, cancellation: token);
        Assert.Single(world.Requests("GET", LolTournamentsEn));

        world.Api.Respond(TournamentInfoEn, 200, Fixtures.Read("rest/tournament_info/tournament_info.xml"));
        Entry tournament = await caches.TournamentAsync(Tournament, En, cancellation: token);
        Assert.Single(world.Requests("GET", TournamentInfoEn)); // listed only: loaded
        Assert.Equal("Test Tournament", tournament.Get(TournamentName, En)); // the info's, over the list's
        Assert.Equal(Lol, tournament.Get(TournamentSportId, null));
        Assert.Equal(1, tournament.Get(RiskTier, null));
        Assert.Equal(
            new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc),
            tournament.Get(TournamentScheduled, null));
        Assert.Equal(string.Empty, tournament.Get(TournamentAbbreviation, En));
    }

    [Fact]
    public async Task ASportListsEachTournamentOnceInTheOrderTheApiSent()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(
            LolTournamentsEn,
            200,
            Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml").Replace(
                "<tournaments>",
                "<tournaments>\n"
                + "        <tournament id=\"od:tournament:1043\" name=\"Second Tournament\" abbreviation=\"\" risk_tier=\"2\">\n"
                + "            <sport id=\"od:sport:1\" name=\"League of Legends\" abbreviation=\"LoL\"/>\n"
                + "        </tournament>",
                StringComparison.Ordinal));
        Entry sport = await caches.SportTournamentsAsync(Lol, En, cancellation: token);
        Assert.Equal(
            new[] { new URN("od:tournament:1043"), Tournament },
            sport.Get(SportTournaments, null)); // the repeat dropped, the first place kept
    }

    [Fact]
    public async Task TheSportListIsLoadedWholeOncePerLocaleAndAgain()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SportsEn, 200, Fixtures.Read("rest/sports/sports.xml"));
        Assert.Equal(new[] { Lol, Cs2 }, await caches.SportsAsync(En, cancellation: token));
        Entry cs2 = await caches.SportAsync(Cs2, En, cancellation: token);
        Assert.Equal("Counter-Strike 2", cs2.Get(SportName, En));
        Assert.Equal("/icons/cs2.svg", cs2.Get(SportIconPath, null));
        Assert.Equal(string.Empty, (await caches.SportAsync(Lol, En, cancellation: token)).Get(SportIconPath, null));
        Assert.Null((await caches.SportAsync(new URN("od:sport:99"), En, cancellation: token)).Get(SportName, En)); // not in the list
        Assert.Single(world.Requests("GET", SportsEn)); // one list for all of them

        world.Time.Advance(ProfileCaches.ProfileAge + TimeSpan.FromMinutes(1));
        await caches.SportsAsync(En, cancellation: token);
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
    }

    [Fact]
    public async Task WhatAMatchSaysOfItsCompetitorsAndTournamentOnlyFills()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var summary = RestDecoder.Decode<matchSummaryEndpoint>(
            Encoding.UTF8.GetBytes(Fixtures.Read("rest/match_summary/match_summary.xml")));
        var started = caches.StartMany(() => false);
        caches.FillCompetitors(summary.sport_event!.competitors!.competitor, En, started);
        caches.FillTournament(summary.sport_event.tournament!, En, started);
        Entry filled = caches.CachedCompetitor(Competitor)!;
        Assert.Equal("Team Alpha", filled.Get(CompetitorName, En));
        Assert.False(filled.IsAuthoritative(CompetitorName, En));
        Assert.Equal("PenaltyArena", caches.CachedSport(new URN("od:sport:23"))!.Get(SportName, En));
        Entry tournament = caches.CachedTournament(new URN("od:tournament:1042"))!;
        Assert.Equal("Test Tournament", tournament.Get(TournamentName, En));
        Assert.False(tournament.IsAuthoritative(TournamentName, En));
        Assert.Empty(world.Requests()); // a fill loads nothing

        world.Api.Respond(CompetitorProfileEn, 200, Fixtures.Read("rest/competitor/competitor_profile.xml"));
        Assert.Equal("Czechia", (await caches.CompetitorAsync(Competitor, En, cancellation: token)).Get(Country, En));
        Assert.Single(world.Requests("GET", CompetitorProfileEn));
    }

    [Fact]
    public async Task WhatAResponseSaidBeforeAClearFillsNothingAfterIt()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var summary = RestDecoder.Decode<matchSummaryEndpoint>(
            Encoding.UTF8.GetBytes(Fixtures.Read("rest/match_summary/match_summary.xml")));
        var teams = summary.sport_event!.competitors!.competitor;
        var tournament = summary.sport_event.tournament!;
        var away = new URN("od:competitor:47215");
        var penaltyArena = new URN("od:sport:23");
        // one competitor is loaded already: a fill must not make its tombstone say anything either
        world.Api.Respond(CompetitorProfileEn, 200, Fixtures.Read("rest/competitor/competitor_profile.xml"));
        await caches.CompetitorAsync(Competitor, En, cancellation: token);

        var started = caches.StartMany(() => false);
        caches.Clear();
        long discarded = caches.DiscardedFetches;
        caches.FillCompetitors(teams, En, started);
        caches.FillTournament(tournament, En, started);

        Assert.Null(caches.CachedCompetitor(away)); // no entry made
        Assert.Null(caches.CachedTournament(Tournament));
        Assert.Null(caches.CachedSport(penaltyArena));
        Entry? loaded = caches.CachedCompetitor(Competitor);
        // the tombstone of the one that was loaded, filled with nothing
        Assert.True(loaded is null || loaded.Get(CompetitorName, En) is null);
        Assert.Equal(4, caches.DiscardedFetches - discarded); // both competitors, the tournament and its sport

        // the same responses, handled by a fetch that started after the clear, do fill
        var later = caches.StartMany(() => false);
        caches.FillCompetitors(teams, En, later);
        caches.FillTournament(tournament, En, later);
        Assert.Equal("Team Beta", caches.CachedCompetitor(away)!.Get(CompetitorName, En));
        Assert.Equal("Team Alpha", caches.CachedCompetitor(Competitor)!.Get(CompetitorName, En));
        Assert.Equal("Test Tournament", caches.CachedTournament(Tournament)!.Get(TournamentName, En));
        Assert.Equal("PenaltyArena", caches.CachedSport(penaltyArena)!.Get(SportName, En));
        Assert.Equal(4, caches.DiscardedFetches - discarded); // none more
    }

    [Fact]
    public async Task ClearDropsEverythingCached()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SportsEn, 200, Fixtures.Read("rest/sports/sports.xml"));
        world.Api.Respond(CompetitorProfileEn, 200, Fixtures.Read("rest/competitor/competitor_profile.xml"));
        await caches.SportsAsync(En, cancellation: token);
        await caches.CompetitorAsync(Competitor, En, cancellation: token);
        caches.Clear();
        Assert.Equal(new[] { Lol, Cs2 }, await caches.SportsAsync(En, cancellation: token));
        await caches.CompetitorAsync(Competitor, En, cancellation: token);
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
        Assert.Equal(2, world.Requests("GET", CompetitorProfileEn).Count);
        Assert.NotNull(caches.CachedCompetitor(Competitor));
        // the list loaded after the clear writes its sports
        Assert.Equal("Counter-Strike 2", (await caches.SportAsync(Cs2, En, cancellation: token)).Get(SportName, En));
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
    }

    [Fact]
    public async Task ATournamentsCompetitorsAreItsOwnListsOrElseTheInfos()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string own = Fixtures.Read("rest/tournament_info/tournament_info.xml").Replace(
            "</tournament>",
            "<competitors><competitor id=\"od:competitor:2\" name=\"Two\" abbreviation=\"T2\" underage=\"0\"/>"
            + "<competitor id=\"od:competitor:1\" name=\"One\" abbreviation=\"T1\" underage=\"0\"/></competitors>"
            + "</tournament>\n"
            + "    <competitors><competitor id=\"od:competitor:9\" name=\"Nine\" abbreviation=\"T9\" underage=\"0\"/></competitors>",
            StringComparison.Ordinal);
        world.Api.Respond(TournamentInfoEn, 200, own);
        Assert.Equal(
            new[] { new URN("od:competitor:2"), new URN("od:competitor:1") },
            (await caches.TournamentAsync(Tournament, En, cancellation: token)).Get(TournamentCompetitors, null)); // the tournament element's, in its order
        foreach (string id in new[] { "od:competitor:2", "od:competitor:1" })
        {
            Entry fromElement = caches.CachedCompetitor(new URN(id))!;
            Assert.NotNull(fromElement.Get(CompetitorName, En));
            Assert.False(fromElement.IsAuthoritative(CompetitorName, En));
        }

        Entry listed = caches.CachedCompetitor(new URN("od:competitor:9"))!;
        Assert.Equal("Nine", listed.Get(CompetitorName, En)); // both lists fill
        Assert.False(listed.IsAuthoritative(CompetitorName, En));

        var other = new URN("od:tournament:7");
        world.Api.Respond(
            "/v1/sports/en/tournaments/od:tournament:7/info",
            200,
            Fixtures.Read("rest/tournament_info/tournament_info.xml")
                .Replace("od:tournament:1042", "od:tournament:7", StringComparison.Ordinal)
                .Replace(
                    "</tournament>",
                    "</tournament>\n"
                    + "    <competitors><competitor id=\"od:competitor:9\" name=\"Nine\" abbreviation=\"T9\" underage=\"0\"/></competitors>",
                    StringComparison.Ordinal));
        Assert.Equal(
            new[] { new URN("od:competitor:9") },
            (await caches.TournamentAsync(other, En, cancellation: token)).Get(TournamentCompetitors, null)); // none in the element: the info's own
    }

    [Fact]
    public async Task ASportListAClearOvertookIsNotReadFrom()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            SportsEn,
            new Reply(200, Fixtures.Read("rest/sports/sports.xml")).After(release.Task),
            new Reply(
                200,
                Fixtures.Read("rest/sports/sports.xml").Replace("Counter-Strike 2", "CS2 again", StringComparison.Ordinal)));
        var loading = caches.SportsAsync(En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SportsEn);
        caches.Clear();
        release.TrySetResult();
        await loading.OrHang("the loading sport list");
        // the list from before the clear wrote nothing, so it is loaded again
        Assert.Equal("CS2 again", (await caches.SportAsync(Cs2, En, cancellation: token)).Get(SportName, En));
    }

    [Fact]
    public async Task AnAlwaysSentFieldLeftOutIsClearedAndAnOptionalOneKept()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(CompetitorProfileEn, 200, Fixtures.Read("rest/competitor/competitor_profile.xml"));
        await caches.CompetitorAsync(Competitor, En, cancellation: token);
        // the newer profile, in another locale, without its player list or country code
        string bare = Regex.Replace(
                Fixtures.Read("rest/competitor/competitor_profile.xml"),
                "(?s)<players>.*</players>",
                string.Empty)
            .Replace(" country_code=\"CZE\"", string.Empty, StringComparison.Ordinal);
        world.Api.Respond("/v1/sports/de/competitors/od:competitor:47214/profile", 200, bare);
        Entry competitor = await caches.CompetitorAsync(Competitor, De, cancellation: token);
        Assert.Null(competitor.Get(Players, null)); // always sent: gone
        Assert.True(competitor.IsAuthoritative(Players, null));
        Assert.Equal("CZE", competitor.Get(CountryCode, null)); // optional: kept

        world.Api.Respond(SportsEn, 200, Fixtures.Read("rest/sports/sports.xml"));
        world.Api.Respond(
            "/v1/sports/de/sports",
            200,
            Fixtures.Read("rest/sports/sports.xml").Replace(
                " icon_path=\"/icons/cs2.svg\"",
                string.Empty,
                StringComparison.Ordinal));
        await caches.SportsAsync(En, cancellation: token);
        // the sport list always sends it: the newer list's leaving it out clears it
        Assert.Null((await caches.SportAsync(Cs2, De, cancellation: token)).Get(SportIconPath, null));
    }

    [Fact]
    public async Task ATournamentsIconPathIsItsInfosAndAnotherLocalesInfoWithoutItKeepsIt()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string info = Fixtures.Read("rest/tournament_info/tournament_info.xml");
        world.Api.Respond(
            TournamentInfoEn,
            200,
            info.Replace("risk_tier=\"1\"", "risk_tier=\"1\" icon_path=\"/icons/tt.svg\"", StringComparison.Ordinal));
        Entry entry = await caches.TournamentAsync(Tournament, En, cancellation: token);
        Assert.Equal("/icons/tt.svg", entry.Get(TournamentIconPath, null));
        Assert.True(entry.IsAuthoritative(TournamentIconPath, null));

        world.Api.Respond("/v1/sports/de/tournaments/od:tournament:1042/info", 200, info);
        // optional: the info that leaves it out keeps it
        Assert.Equal("/icons/tt.svg", (await caches.TournamentAsync(Tournament, De, cancellation: token)).Get(TournamentIconPath, null));
    }

    [Fact]
    public async Task ATournamentWhoseInfoSendsNoIconPathHasNone()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(TournamentInfoEn, 200, Fixtures.Read("rest/tournament_info/tournament_info.xml"));
        Assert.Null((await caches.TournamentAsync(Tournament, En, cancellation: token)).Get(TournamentIconPath, null));
    }

    [Fact]
    public async Task AnEmptyListInTheTournamentElementGivesWayToTheInfosOwn()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(
            TournamentInfoEn,
            200,
            Fixtures.Read("rest/tournament_info/tournament_info.xml").Replace(
                "</tournament>",
                "<competitors/></tournament>\n"
                + "    <competitors><competitor id=\"od:competitor:9\" name=\"Nine\" abbreviation=\"T9\" underage=\"0\"/></competitors>",
                StringComparison.Ordinal));
        Assert.Equal(
            new[] { new URN("od:competitor:9") },
            (await caches.TournamentAsync(Tournament, En, cancellation: token)).Get(TournamentCompetitors, null));
    }

    [Fact]
    public async Task AReadAfterAClearLoadsThoughALoadFromBeforeWasUnderWay()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string older = Fixtures.Read("rest/competitor/competitor_profile.xml");
        world.Api.Respond(
            CompetitorProfileEn,
            new Reply(200, older).After(release.Task),
            new Reply(200, older.Replace("Team Alpha", "Team Alpha Again", StringComparison.Ordinal)));
        var before = caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", CompetitorProfileEn);
        caches.Clear();
        Entry after = await caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask()
            .OrHang("the competitor read after the clear");
        Assert.Equal("Team Alpha Again", after.Get(CompetitorName, En));
        release.TrySetResult();
        Assert.Equal("Team Alpha Again", (await before.OrHang("the earlier read")).Get(CompetitorName, En));
        Assert.Equal(3, caches.DiscardedFetches); // the competitor, its player and its sport
    }

    [Fact]
    public async Task EachLocaleHasASportListOfItsOwn()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SportsEn, 200, Fixtures.Read("rest/sports/sports.xml"));
        world.Api.Respond(
            "/v1/sports/de/sports",
            200,
            Fixtures.Read("rest/sports/sports.xml").Replace("Counter-Strike 2", "Gegenschlag 2", StringComparison.Ordinal));
        await caches.SportsAsync(En, cancellation: token);
        Assert.Equal("Gegenschlag 2", (await caches.SportAsync(Cs2, De, cancellation: token)).Get(SportName, De));
        Assert.Single(world.Requests("GET", "/v1/sports/de/sports"));
        await caches.SportsAsync(En, cancellation: token);
        Assert.Single(world.Requests("GET", SportsEn));
        Assert.Equal("Counter-Strike 2", (await caches.SportAsync(Cs2, En, cancellation: token)).Get(SportName, En));
    }

    [Fact]
    public async Task ASportWhoseEntryWentWhileItsListIsFreshIsLoadedAgain()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        // a sport the size bound dropped, or one cleared, leaves a list that is fresh over a sport that is gone
        world.Api.Respond(SportsEn, 200, Fixtures.Read("rest/sports/sports.xml"));
        await caches.SportsAsync(En, cancellation: token);
        caches.ClearSport(Cs2);
        // the list names it, so it is loaded again
        Assert.Equal("Counter-Strike 2", (await caches.SportAsync(Cs2, En, cancellation: token)).Get(SportName, En));
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
        // one the list does not name loads nothing
        Assert.Null((await caches.SportAsync(new URN("od:sport:99"), En, cancellation: token)).Get(SportName, En));
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
    }

    [Fact]
    public async Task ASportListAndTheEntriesAreFreshByTheMonotonicClockWhateverTheWallClockSays()
    {
        await using var world = await EntityWorld.StartAsync();
        var split = new SplitClock();
        var token = TestContext.Current.CancellationToken;
        var caches = new ProfileCaches(
            world.Client,
            CacheSizes.Defaults,
            TimeSpan.FromSeconds(10),
            FeedClock.Of(split));
        world.Api.Respond(SportsEn, 200, Fixtures.Read("rest/sports/sports.xml"));
        await caches.SportsAsync(En, cancellation: token);

        split.StepWall(TimeSpan.FromDays(2));
        await caches.SportsAsync(En, cancellation: token);
        Assert.Equal("Counter-Strike 2", (await caches.SportAsync(Cs2, En, cancellation: token)).Get(SportName, En));
        // a step forward of the wall clock leaves the list and the sport fresh
        Assert.Single(world.Requests("GET", SportsEn));

        split.AdvanceMono(ProfileCaches.ProfileAge + TimeSpan.FromMinutes(1));
        split.StepWall(TimeSpan.FromDays(-2));
        await caches.SportsAsync(En, cancellation: token);
        Assert.Equal(2, world.Requests("GET", SportsEn).Count); // a day of the monotonic clock has passed
    }

    [Fact]
    public async Task AClearBetweenAReadsCheckAndItsReadDoesNotLeaveItEmpty()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(CompetitorProfileEn, 200, Fixtures.Read("rest/competitor/competitor_profile.xml"));
        world.Api.Respond(PlayerProfileEn, 200, Fixtures.Read("rest/player/player_profile.xml"));
        world.Api.Respond(TournamentInfoEn, 200, Fixtures.Read("rest/tournament_info/tournament_info.xml"));
        world.Api.Respond(SportsEn, 200, Fixtures.Read("rest/sports/sports.xml"));
        world.Api.Respond(LolTournamentsEn, 200, Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml"));

        await caches.CompetitorAsync(Competitor, En, cancellation: token);
        world.Time.OnNextInstant(caches.Clear, skip: 1);
        // the competitor as it was when the read looked
        Assert.Equal("Team Alpha", (await caches.CompetitorAsync(Competitor, En, cancellation: token)).Get(CompetitorName, En));
        Assert.Single(world.Requests("GET", CompetitorProfileEn));

        await caches.PlayerAsync(Player, En, cancellation: token);
        world.Time.OnNextInstant(caches.Clear, skip: 1);
        Assert.Equal("Player One", (await caches.PlayerAsync(Player, En, cancellation: token)).Get(PlayerName, En));
        Assert.Single(world.Requests("GET", PlayerProfileEn));

        await caches.TournamentAsync(Tournament, En, cancellation: token);
        world.Time.OnNextInstant(caches.Clear, skip: 1);
        Assert.Equal("Test Tournament", (await caches.TournamentAsync(Tournament, En, cancellation: token)).Get(TournamentName, En));
        Assert.Single(world.Requests("GET", TournamentInfoEn));

        await caches.SportTournamentsAsync(Lol, En, cancellation: token);
        world.Time.OnNextInstant(caches.Clear, skip: 1);
        Assert.Equal(2, (await caches.SportTournamentsAsync(Lol, En, cancellation: token)).Get(SportTournaments, null)!.Count);
        Assert.Single(world.Requests("GET", LolTournamentsEn));

        await caches.SportsAsync(En, cancellation: token);
        world.Time.OnNextInstant(caches.Clear);
        Assert.Equal(new[] { Lol, Cs2 }, await caches.SportsAsync(En, cancellation: token));

        await caches.SportsAsync(En, cancellation: token);
        world.Time.OnNextInstant(caches.Clear, skip: 1);
        Assert.Equal("Counter-Strike 2", (await caches.SportAsync(Cs2, En, cancellation: token)).Get(SportName, En));
    }

    [Fact]
    public async Task ALoadThatWroteSinceAReadLookedIsNotRepeated()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(CompetitorProfileEn, 200, Fixtures.Read("rest/competitor/competitor_profile.xml"));
        world.Api.Respond(PlayerProfileEn, 200, Fixtures.Read("rest/player/player_profile.xml"));
        world.Api.Respond(TournamentInfoEn, 200, Fixtures.Read("rest/tournament_info/tournament_info.xml"));
        world.Api.Respond(SportsEn, 200, Fixtures.Read("rest/sports/sports.xml"));
        world.Api.Respond(LolTournamentsEn, 200, Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml"));

        // each read has looked and found nothing when a load of the same key runs to its end, as a preload's does
        // the hook runs inside a synchronous clock read on the test thread and must wait for the load it starts;
        // the load runs on pool threads and waits for no lock the test thread holds
#pragma warning disable VSTHRD002 // Synchronously waiting for the load the hook starts, as the hook is a synchronous clock read.
        world.Time.OnNextInstant(() => caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask().OrHang("the load the hook runs").GetAwaiter().GetResult(), skip: 1);
#pragma warning restore VSTHRD002
        Assert.Equal("Team Alpha", (await caches.CompetitorAsync(Competitor, En, cancellation: token)).Get(CompetitorName, En));
#pragma warning disable VSTHRD002 // Synchronously waiting for the load the hook starts, as the hook is a synchronous clock read.
        world.Time.OnNextInstant(() => caches.PlayerAsync(Player, En, cancellation: token).AsTask().OrHang("the load the hook runs").GetAwaiter().GetResult(), skip: 1);
#pragma warning restore VSTHRD002
        Assert.Equal("Player One", (await caches.PlayerAsync(Player, En, cancellation: token)).Get(PlayerName, En));
#pragma warning disable VSTHRD002 // Synchronously waiting for the load the hook starts, as the hook is a synchronous clock read.
        world.Time.OnNextInstant(() => caches.TournamentAsync(Tournament, En, cancellation: token).AsTask().OrHang("the load the hook runs").GetAwaiter().GetResult(), skip: 1);
#pragma warning restore VSTHRD002
        Assert.Equal("Test Tournament", (await caches.TournamentAsync(Tournament, En, cancellation: token)).Get(TournamentName, En));
#pragma warning disable VSTHRD002 // Synchronously waiting for the load the hook starts, as the hook is a synchronous clock read.
        world.Time.OnNextInstant(() => caches.SportTournamentsAsync(Lol, En, cancellation: token).AsTask().OrHang("the load the hook runs").GetAwaiter().GetResult(), skip: 1);
#pragma warning restore VSTHRD002
        Assert.Equal(2, (await caches.SportTournamentsAsync(Lol, En, cancellation: token)).Get(SportTournaments, null)!.Count);
        // the clock is read only when there is a list to judge: an older one is there first
        world.Api.Respond(SportsEn, 200, Fixtures.Read("rest/sports/sports.xml"));
        Assert.Equal(new[] { Lol, Cs2 }, await caches.SportsAsync(En, cancellation: token));
        world.Time.Advance(ProfileCaches.ProfileAge + TimeSpan.FromMinutes(1));
#pragma warning disable VSTHRD002 // Synchronously waiting for the load the hook starts, as the hook is a synchronous clock read.
        world.Time.OnNextInstant(() => caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the load the hook runs").GetAwaiter().GetResult());
#pragma warning restore VSTHRD002
        Assert.Equal(new[] { Lol, Cs2 }, await caches.SportsAsync(En, cancellation: token));

        Assert.Single(world.Requests("GET", CompetitorProfileEn));
        Assert.Single(world.Requests("GET", PlayerProfileEn));
        Assert.Single(world.Requests("GET", TournamentInfoEn));
        Assert.Single(world.Requests("GET", LolTournamentsEn));
        // the older list and the load the hook ran; the read repeated neither
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
    }

    [Fact]
    public async Task ASportWhoseListLoadedSinceTheReadLookedIsNotLoadedAgain()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SportsEn, 200, Fixtures.Read("rest/sports/sports.xml"));
        // the clock is read only when there is a list to judge: an older one is there first
        await caches.SportsAsync(En, cancellation: token);
        world.Time.Advance(ProfileCaches.ProfileAge + TimeSpan.FromMinutes(1));
#pragma warning disable VSTHRD002 // Synchronously waiting for the load the hook starts, as the hook is a synchronous clock read.
        world.Time.OnNextInstant(() => caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the load the hook runs").GetAwaiter().GetResult(), skip: 1);
#pragma warning restore VSTHRD002
        Assert.Equal("Counter-Strike 2", (await caches.SportAsync(Cs2, En, cancellation: token)).Get(SportName, En));
        // the older list and the load the hook ran; the read repeated neither
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
    }

    [Fact]
    public async Task AClearAfterTheLoadThatWroteSinceAReadLookedStillLoadsAgain()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(CompetitorProfileEn, 200, Fixtures.Read("rest/competitor/competitor_profile.xml"));
        world.Api.Respond(SportsEn, 200, Fixtures.Read("rest/sports/sports.xml"));
        world.Time.OnNextInstant(() =>
        {
#pragma warning disable VSTHRD002 // Synchronously waiting for the load the hook starts, as the hook is a synchronous clock read.
            caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask().OrHang("the load the hook runs").GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
            caches.Clear();
        }, skip: 1);
        // loaded again, not the tombstone
        Assert.Equal("Team Alpha", (await caches.CompetitorAsync(Competitor, En, cancellation: token)).Get(CompetitorName, En));
        Assert.Equal(2, world.Requests("GET", CompetitorProfileEn).Count);

        // the clock is read only when there is a list to judge: an older one is there first
        Assert.Equal(new[] { Lol, Cs2 }, await caches.SportsAsync(En, cancellation: token));
        world.Time.Advance(ProfileCaches.ProfileAge + TimeSpan.FromMinutes(1));
        world.Time.OnNextInstant(() =>
        {
#pragma warning disable VSTHRD002 // Synchronously waiting for the load the hook starts, as the hook is a synchronous clock read.
            caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the load the hook runs").GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
            caches.Clear();
        });
        Assert.Equal(new[] { Lol, Cs2 }, await caches.SportsAsync(En, cancellation: token));
        // the older list, the load the hook ran and the load after the clear
        Assert.Equal(3, world.Requests("GET", SportsEn).Count);
    }

    [Fact]
    public async Task ClearingOneCompetitorOrTournamentDropsOnlyIt()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(CompetitorProfileEn, 200, Fixtures.Read("rest/competitor/competitor_profile.xml"));
        world.Api.Respond(TournamentInfoEn, 200, Fixtures.Read("rest/tournament_info/tournament_info.xml"));
        world.Api.Respond(PlayerProfileEn, 200, Fixtures.Read("rest/player/player_profile.xml"));
        await caches.CompetitorAsync(Competitor, En, cancellation: token);
        await caches.TournamentAsync(Tournament, En, cancellation: token);
        await caches.PlayerAsync(Player, En, cancellation: token);

        caches.ClearCompetitor(Competitor);
        await caches.CompetitorAsync(Competitor, En, cancellation: token);
        await caches.TournamentAsync(Tournament, En, cancellation: token);
        Assert.Equal(2, world.Requests("GET", CompetitorProfileEn).Count);
        Assert.Single(world.Requests("GET", TournamentInfoEn));

        caches.ClearTournament(Tournament);
        await caches.TournamentAsync(Tournament, En, cancellation: token);
        await caches.CompetitorAsync(Competitor, En, cancellation: token);
        await caches.PlayerAsync(Player, En, cancellation: token);
        Assert.Equal(2, world.Requests("GET", TournamentInfoEn).Count);
        Assert.Equal(2, world.Requests("GET", CompetitorProfileEn).Count);
        Assert.Single(world.Requests("GET", PlayerProfileEn));
    }

    [Fact]
    public async Task AReadAfterAClearLoadsAPlayerAgainThoughALoadFromBeforeWasUnderWay()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        await AClearDuringALoadMakesTheReaderLoadAgain(
            world,
            caches,
            PlayerProfileEn,
            Fixtures.Read("rest/player/player_profile.xml"),
            Fixtures.Read("rest/player/player_profile.xml").Replace("Player One", "Player Uno", StringComparison.Ordinal),
            async () => (await caches.PlayerAsync(Player, En, cancellation: token)).Get(PlayerName, En)!,
            "Player Uno");
        Assert.Equal(1, caches.DiscardedFetches); // the player
    }

    [Fact]
    public async Task AReadAfterAClearLoadsATournamentAgainThoughALoadFromBeforeWasUnderWay()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        await AClearDuringALoadMakesTheReaderLoadAgain(
            world,
            caches,
            TournamentInfoEn,
            Fixtures.Read("rest/tournament_info/tournament_info.xml"),
            Fixtures.Read("rest/tournament_info/tournament_info.xml")
                .Replace("Test Tournament", "Test Again", StringComparison.Ordinal),
            async () => (await caches.TournamentAsync(Tournament, En, cancellation: token)).Get(TournamentName, En)!,
            "Test Again");
    }

    [Fact]
    public async Task AReadAfterAClearLoadsASportsTournamentsAgainThoughALoadFromBeforeWasUnderWay()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        await AClearDuringALoadMakesTheReaderLoadAgain<IReadOnlyList<URN>>(
            world,
            caches,
            LolTournamentsEn,
            Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml"),
            Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml")
                .Replace("od:tournament:1042", "od:tournament:7", StringComparison.Ordinal),
            async () => (await caches.SportTournamentsAsync(Lol, En, cancellation: token)).Get(SportTournaments, null)!,
            new[] { new URN("od:tournament:7"), new URN("od:tournament:1043") });
        // the answer from before also filled the tournaments it listed, before it wrote the list
        Assert.Null(caches.CachedTournament(new URN("od:tournament:1042"))); // the tournament only the discarded answer listed
        Assert.NotNull(caches.CachedTournament(new URN("od:tournament:7"))); // a tournament the newer answer listed
        Assert.Equal(3, caches.DiscardedFetches); // the fills of the two tournaments the answer from before listed, and its write of the list
    }

    /// <summary>
    /// A load held in the middle of its answer while the caches are cleared, then let go: its answer
    /// is thrown away, so the reader loads again and gets the newer one - the same one a read after
    /// the clear gets, with no third request.
    /// </summary>
    private static async Task AClearDuringALoadMakesTheReaderLoadAgain<T>(
        EntityWorld world,
        ProfileCaches caches,
        string path,
        string older,
        string newer,
        Func<Task<T>> read,
        T expected)
    {
        world.Api.Respond(path, new Reply(200, older).StallingMidBody(), new Reply(200, newer));
        var before = Task.Run(read);
        try
        {
            await world.Api.AwaitRequestAsync("GET", path);
            caches.Clear();
        }
        finally
        {
            world.Api.ReleaseStalls();
        }

        Assert.Equal(expected, await before.OrHang("the reader that was under way"));
        Assert.Equal(expected, await read()); // a read after the clear
        Assert.Equal(2, world.Requests("GET", path).Count); // the load, and its repeat
        Assert.True(caches.DiscardedFetches > 0); // the answer from before
    }
}
