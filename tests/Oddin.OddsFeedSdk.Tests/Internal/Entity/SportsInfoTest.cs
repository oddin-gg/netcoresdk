using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;
using static Oddin.OddsFeedSdk.Tests.Internal.Entity.EntityTestData;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>The client's sports info manager over the caches and the fake API.</summary>
public class SportsInfoTest
{
    private static readonly URN Match = new("od:match:198314");
    private static readonly URN OtherMatch = new("od:match:198315");
    private static readonly URN SecondTournament = new("od:tournament:1043");
    private const string LolTournaments = "/v1/sports/en/sports/od:sport:1/tournaments";
    private const string Live = "/v1/sports/en/schedules/live/schedule";

    [Fact]
    public async Task TheSportsAreTheSportListsInTheDefaultLocaleOrTheOneAskedFor()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
        Assert.Equal(new[] { Lol, Cs2 }, (await sportsInfo.GetSportsAsync()).Select(sport => sport.Id));
        Assert.Equal("Counter-Strike 2", (await sportsInfo.GetSportsAsync()).ElementAt(1).GetName(En));
        Assert.Single(world.Requests("GET", SportsEn)); // one list
        Assert.Equal(2, (await sportsInfo.GetSportsAsync(De)).Count());
        Assert.Single(world.Requests("GET", SportsDe));
    }

    [Fact]
    public async Task TheActiveTournamentsAreEverySportsLoadedSideBySide()
    {
        await using var world = await EntityWorld.WarmAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            string list = Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml");
            world.Api.Respond(LolTournaments, new Reply(200, list).After(release.Task));
            world.Api.Respond(Cs2TournamentsEn, new Reply(200, list).After(release.Task));
            ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
            var active = Task.Run(() => sportsInfo.GetActiveTournaments().ToList());
            await world.Api.AwaitRequestAsync("GET", LolTournaments).OrHang("the first sport's list");
            await world.Api.AwaitRequestAsync("GET", Cs2TournamentsEn).OrHang("the second sport's list");
            Assert.Equal(2, world.Api.MostInFlight); // both at once
            release.TrySetResult();
            var tournaments = await active.OrHang("the active tournaments");
            // 1.1.39: each tournament id once, the first sport's.
            Assert.Equal(new[] { Tournament, SecondTournament }, tournaments.Select(tournament => tournament.Id));
            foreach (ITournament tournament in tournaments)
            {
                Assert.Equal(Lol, await tournament.GetSportIdAsync());
            }

            Assert.Single(world.Requests("GET", LolTournaments));
            Assert.Single(world.Requests("GET", Cs2TournamentsEn));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ASportWhoseTournamentsCannotLoadFailsTheActiveTournamentsUnderThrowAndIsLeftOutUnderCatch()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
            world.Api.Respond(Cs2TournamentsEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            var thrown = Assert.Throws<ItemNotFoundException>(() => sportsInfo.GetActiveTournaments());
            Assert.IsType<CommunicationException>(thrown.InnerException); // as 0.0.x threw it
            Assert.Throws<ItemNotFoundException>(() => sportsInfo.GetActiveTournaments("Counter-Strike 2"));
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.CATCH);
            world.Api.Respond(Cs2TournamentsEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            var active = sportsInfo.GetActiveTournaments().ToList();
            // the other sport's, as 0.0.x left the failed one out
            Assert.Equal(2, active.Count);
            foreach (ITournament tournament in active)
            {
                Assert.Equal(Lol, await tournament.GetSportIdAsync());
            }

            var none = sportsInfo.GetActiveTournaments("Counter-Strike 2");
            Assert.NotNull(none); // none, never null
            Assert.Empty(none);
        }
    }

    [Fact]
    public async Task WithTheSportListDownTheSportsAndTheActiveTournamentsAreNoneUnderEitherStrategy()
    {
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            await using var world = await EntityWorld.StartAsync();
            ISportDataProvider sportsInfo = world.Provider(strategy);
            world.Api.Respond(SportsEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            var sports = await sportsInfo.GetSportsAsync();
            Assert.NotNull(sports); // the sports
            Assert.Empty(sports);
            var active = sportsInfo.GetActiveTournaments();
            Assert.NotNull(active); // the active tournaments
            Assert.Empty(active);
            var named = sportsInfo.GetActiveTournaments("Counter-Strike 2");
            Assert.NotNull(named); // the active tournaments of a sport
            Assert.Empty(named);
        }
    }

    [Fact]
    public async Task AListTheApiIsAskedForDirectlyFailsWithTheApisOwnException()
    {
        var day = new DateTime(2026, 8, 26, 12, 0, 0, DateTimeKind.Utc);
        await using (var world = await EntityWorld.StartAsync())
        {
            ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
            world.Api.StartOutage(400);
            Assert.Throws<CommunicationException>(() => sportsInfo.GetLiveMatches());
            Assert.Throws<CommunicationException>(() => sportsInfo.GetMatchesFor(day));
            Assert.Throws<CommunicationException>(() => sportsInfo.GetListOfMatches(0, 10));
            Assert.Throws<CommunicationException>(() => sportsInfo.GetFixtureChanges());
            Assert.Throws<CommunicationException>(() => sportsInfo.GetAvailableTournaments(Lol, null));
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.CATCH);
            world.Api.StartOutage(400);
            Assert.Null(sportsInfo.GetLiveMatches());
            Assert.Null(sportsInfo.GetMatchesFor(day));
            Assert.Null(sportsInfo.GetListOfMatches(0, 10));
            Assert.Null(sportsInfo.GetFixtureChanges());
            Assert.Null(sportsInfo.GetAvailableTournaments(Lol, null));
        }
    }

    [Fact]
    public async Task EveryListIsANewOneTheCallerCanChange()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
        var sports = (await sportsInfo.GetSportsAsync()).ToList();
        sports.Sort((first, second) => string.CompareOrdinal(second.Id.ToString(), first.Id.ToString()));
        Assert.Equal(new[] { Cs2, Lol }, sports.Select(sport => sport.Id));
        Assert.IsType<List<ITournament>>(sportsInfo.GetActiveTournaments()).Clear();
        Assert.IsType<List<ITournament>>(sportsInfo.GetActiveTournaments("Counter-Strike 2")).Clear();
        Assert.IsType<List<ITournament>>(sportsInfo.GetAvailableTournaments(Lol, null)).Clear();
        var live = Assert.IsType<List<IMatch>>(sportsInfo.GetLiveMatches());
        live.RemoveAll(match => Match.Equals(match.Id));
        Assert.Equal(new[] { OtherMatch }, live.Select(match => match.Id));
        Assert.IsType<List<IFixtureChange>>(sportsInfo.GetFixtureChanges()).Clear();
        Assert.IsType<List<ITournament>>(sports.First().Tournaments).Clear();
        Assert.Equal(2, (await sportsInfo.GetSportsAsync()).Count()); // its own copy each time
    }

    [Fact]
    public async Task TheActiveTournamentsOfASportAreFoundByItsNameWhateverItsCase()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
        var active = sportsInfo.GetActiveTournaments("counter-strike 2").ToList();
        Assert.Equal(2, active.Count);
        foreach (ITournament tournament in active)
        {
            Assert.Equal(Cs2, await tournament.GetSportIdAsync());
        }

        Assert.Empty(world.Requests("GET", LolTournaments)); // only the sport asked for
        Assert.Empty(sportsInfo.GetActiveTournaments("chess", En)); // no such sport
    }

    [Fact]
    public async Task TheActiveTournamentsOfASportAreFoundByItsNameInTheLocaleAsked()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
        InGerman(world);
        var german = sportsInfo.GetActiveTournaments("zaehlstreik 2", De).ToList();
        Assert.Equal(new[] { Tournament, SecondTournament }, german.Select(tournament => tournament.Id));
        foreach (ITournament tournament in german)
        {
            Assert.Equal(Cs2, await tournament.GetSportIdAsync());
        }

        Assert.Single(world.Requests("GET", SportsDe));
        Assert.Single(world.Requests("GET", "/v1/sports/de/sports/od:sport:2/tournaments")); // the list of the locale asked for
        Assert.Empty(world.Requests("GET", Cs2TournamentsEn)); // not the default locale's
        Assert.Empty(world.Requests("GET", LolTournaments));
        var defaultNameInGerman = sportsInfo.GetActiveTournaments("Counter-Strike 2", De);
        Assert.NotNull(defaultNameInGerman); // the default locale's name for the sport is not its name in German
        Assert.Empty(defaultNameInGerman);
        var germanNameInEnglish = sportsInfo.GetActiveTournaments("Zaehlstreik 2", En);
        Assert.NotNull(germanNameInEnglish); // nor the German name in English
        Assert.Empty(germanNameInEnglish);
        var english = sportsInfo.GetActiveTournaments("Counter-Strike 2", En).ToList();
        Assert.Equal(new[] { Tournament, SecondTournament }, english.Select(tournament => tournament.Id));
        Assert.Single(world.Requests("GET", Cs2TournamentsEn));
    }

    [Fact]
    public async Task ASportsTournamentsAreThoseOfItsFirstLocaleAndEachNamesItselfInEveryLocale()
    {
        await using var world = await EntityWorld.StartAsync();
        InGerman(world);
        var sport = world.Entities(ExceptionHandlingStrategy.THROW).Sport(Cs2, [De, En]);
        AssertMap(new (CultureInfo, string)[] { (De, "Zaehlstreik 2"), (En, "Counter-Strike 2") }, sport.Names);
        var tournaments = Assert.IsType<List<ITournament>>(sport.Tournaments);
        Assert.Equal(new[] { Tournament, SecondTournament }, tournaments.Select(tournament => tournament.Id));
        Assert.Single(world.Requests("GET", "/v1/sports/de/sports/od:sport:2/tournaments"));
        Assert.Empty(world.Requests("GET", Cs2TournamentsEn)); // the first locale's list is the list
        var first = tournaments[0];
        Assert.Equal("Testturnier", await first.GetNameAsync(De));
        Assert.Equal("Test Tournament", await first.GetNameAsync(En));
        Assert.Single(world.Requests("GET", "/v1/sports/de/tournaments/od:tournament:1042/info"));
        Assert.Single(world.Requests("GET", TournamentEn));
    }

    /// <summary>The fake answers each language with the same fixture; German gets names of its own here.</summary>
    private static void InGerman(EntityWorld world)
    {
        world.Api.Respond(
            SportsDe,
            200,
            Fixtures.Read("rest/sports/sports.xml")
                .Replace("Counter-Strike 2", "Zaehlstreik 2", StringComparison.Ordinal));
        world.Api.Respond(
            "/v1/sports/de/sports/od:sport:2/tournaments",
            200,
            Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml")
                .Replace("First Tournament", "Erstes Turnier", StringComparison.Ordinal));
        foreach (URN tournament in new[] { Tournament, SecondTournament })
        {
            world.Api.Respond(
                "/v1/sports/de/tournaments/" + tournament + "/info",
                200,
                Fixtures.Read("rest/tournament_info/tournament_info.xml")
                    .Replace("Test Tournament", "Testturnier", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task TheSchedulesListTheirMatchesAndFillWhatTheySayOfThem()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
        Assert.Equal(
            new[] { Match, OtherMatch },
            sportsInfo.GetLiveMatches()!.Select(match => match.Id));
        Assert.Single(world.Requests("GET", Live));
        Entry filled = Assert.IsType<Entry>(world.Profiles.CachedCompetitor(new URN("od:competitor:47216")));
        Assert.Equal("Czechia", filled.Get(ProfileFields.Country, En)); // a schedule fills
        Assert.False(filled.IsAuthoritative(ProfileFields.Country, En));
        Assert.Equal(
            "Team Gamma vs Team Delta",
            world.Matches.CachedMatch(OtherMatch)!.Get(MatchFields.Name, En));

        var day = new DateTime(2026, 8, 26, 23, 30, 0, DateTimeKind.Utc);
        Assert.Equal(2, sportsInfo.GetMatchesFor(day, De)!.Count());
        Assert.Single(world.Requests("GET", "/v1/sports/de/schedules/2026-08-26/schedule")); // the day in UTC

        Assert.Equal(2, sportsInfo.GetListOfMatches(10, 100)!.Count());
        Assert.Equal(
            "start=10&limit=100",
            Assert.Single(world.Requests("GET", "/v1/sports/en/schedules/pre/schedule")).Query);
    }

    [Fact]
    public async Task APageOfMatchesIsOneToAThousandFromZeroUnderEitherStrategy()
    {
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            await using var world = await EntityWorld.StartAsync();
            ISportDataProvider sportsInfo = world.Provider(strategy);
            Assert.Throws<ArgumentException>(() => sportsInfo.GetListOfMatches(-1, 10));
            Assert.Throws<ArgumentException>(() => sportsInfo.GetListOfMatches(0, 0));
            Assert.Throws<ArgumentException>(() => sportsInfo.GetListOfMatches(0, 1001, En));
            Assert.Empty(world.Requests());
            Assert.Equal(2, sportsInfo.GetListOfMatches(0, 1000, En)!.Count());
            Assert.Equal(
                "start=0&limit=1000",
                Assert.Single(world.Requests("GET", "/v1/sports/en/schedules/pre/schedule")).Query);
        }
    }

    [Fact]
    public async Task AScheduleThatCannotLoadFollowsTheStrategy()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
            world.Api.Respond(Live, 404, Fixtures.Read("rest/error/not_found.xml"));
            Assert.Throws<CommunicationException>(() => sportsInfo.GetLiveMatches());
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.CATCH);
            world.Api.Respond(Live, 404, Fixtures.Read("rest/error/not_found.xml"));
            Assert.Null(sportsInfo.GetLiveMatches());
        }
    }

    [Fact]
    public async Task AnEntityByIdLoadsNothingUntilRead()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
        Assert.Equal(Match, sportsInfo.GetMatch(Match).Id);
        Assert.Equal(
            new URN("od:competitor:1"),
            sportsInfo.GetCompetitor(new URN("od:competitor:1"), De).Id);
        Assert.Equal(
            new URN("od:player:1"),
            sportsInfo.GetPlayer(new URN("od:player:1"), En).Id);
        Assert.Empty(world.Requests());
        Assert.Equal("Team Alpha vs Team Beta", await sportsInfo.GetMatch(Match, De).GetNameAsync(De));
        Assert.Single(world.Requests("GET", "/v1/sports/de/sport_events/od:match:198314/summary"));
    }

    [Fact]
    public async Task ASportByIdLoadsTheSportListAtOnceAndATournamentOrAPlayerNothingUntilRead()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
        var sport = await sportsInfo.GetSportAsync(Cs2);
        var tournament = world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, null, [En]);
        var player = sportsInfo.GetPlayer(new URN("od:player:1"));
        Assert.Equal(Cs2, sport!.Id);
        Assert.Equal(Tournament, tournament.Id);
        Assert.Equal(new URN("od:player:1"), player.Id);
        // 1.1.39: a sport by id loads the sport list at once; the others load nothing until read.
        Assert.Single(world.Requests());
        Assert.Single(world.Requests("GET", SportsEn));

        Assert.Equal("Counter-Strike 2", sport.GetName(En)); // from the sport list
        Assert.Single(world.Requests("GET", SportsEn));
        Assert.False(string.IsNullOrWhiteSpace(await tournament.GetNameAsync(En)));
        Assert.NotNull(await tournament.GetSportIdAsync()); // from the tournament's info, which names its sport
        Assert.Single(world.Requests("GET", TournamentEn));
        Assert.False(string.IsNullOrWhiteSpace(player.GetName(En)));
        Assert.Single(world.Requests("GET", "/v1/sports/en/players/od:player:1/profile")); // in the default locale

        Assert.False(string.IsNullOrWhiteSpace((await sportsInfo.GetSportAsync(Cs2, De))!.GetName(De)));
        Assert.Single(world.Requests("GET", SportsDe));
        Assert.False(string.IsNullOrWhiteSpace(
            await world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, null, [De]).GetNameAsync(De)));
        Assert.Single(world.Requests("GET", TournamentDe));
    }

    [Fact]
    public async Task ASportOnlyATournamentNamedIsNullByIdUnderEitherStrategy()
    {
        var unlisted = new URN("od:sport:99");
        const string info = "/v1/sports/en/tournaments/od:tournament:1042/info";
        string namingIt = Fixtures.Read("rest/tournament_info/tournament_info.xml").Replace(
            "<sport id=\"od:sport:1\" name=\"League of Legends\" abbreviation=\"LoL\"/>",
            "<sport id=\"od:sport:99\" name=\"Unlisted\" abbreviation=\"UL\"/>",
            StringComparison.Ordinal);
        await using (var world = await EntityWorld.StartAsync())
        {
            ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
            world.Api.Respond(info, 200, namingIt);
            var tournament = world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, null, [En]);
            var ofTournament = await tournament.GetSportAsync();
            Assert.Equal(
                "Unlisted",
                ofTournament!.GetName(En)); // the tournament's sport, as its info named it
            Assert.Null(await sportsInfo.GetSportAsync(unlisted)); // by id: the sport list does not have it
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.CATCH);
            world.Api.Respond(info, 200, namingIt);
            Assert.Equal(
                "Unlisted",
                (await world.Entities(ExceptionHandlingStrategy.CATCH).Tournament(Tournament, null, [En])
                    .GetSportAsync())!.GetName(En));
            Assert.Null(await sportsInfo.GetSportAsync(unlisted));
        }
    }

    [Fact]
    public async Task ASportTheListDoesNotHaveIsNullUnderEitherStrategy()
    {
        var unknown = new URN("od:sport:99");
        await using (var world = await EntityWorld.StartAsync())
        {
            ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
            // 1.1.39: a sport by id is null when the list does not name it, under either strategy.
            Assert.Null(await sportsInfo.GetSportAsync(unknown));
            Assert.Single(world.Requests("GET", SportsEn));
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.CATCH);
            Assert.Null(await sportsInfo.GetSportAsync(unknown));
            Assert.Single(world.Requests("GET", SportsEn));
        }
    }

    [Fact]
    public async Task TheFixtureChangesAreTheApis()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
            var changes = Assert.IsType<List<IFixtureChange>>(sportsInfo.GetFixtureChanges());
            Assert.Equal(
                new[]
                {
                    (Match, new DateTime(2026, 8, 26, 11, 59, 0, DateTimeKind.Utc)),
                    (Tournament, new DateTime(2026, 8, 26, 11, 58, 0, DateTimeKind.Utc)),
                },
                changes.Select(change => (change.SportEventId, change.UpdateTime)));
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.CATCH);
            world.Api.Respond("/v1/sports/de/fixtures/changes", 404, Fixtures.Read("rest/error/not_found.xml"));
            Assert.Null(sportsInfo.GetFixtureChanges(De));
        }
    }

    [Fact]
    public async Task TheAvailableTournamentsAreTheSportsOwnList()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
        Assert.Equal(
            new[] { Tournament, SecondTournament },
            sportsInfo.GetAvailableTournaments(Lol, null)!.Select(tournament => tournament.Id));
        sportsInfo.GetAvailableTournaments(Lol, En);
        Assert.Single(world.Requests("GET", LolTournaments)); // cached
    }

    [Fact]
    public async Task ClearingAMatchATournamentOrACompetitorLoadsItAgain()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
        var match = sportsInfo.GetMatch(Match);
        var competitor = sportsInfo.GetCompetitor(new URN("od:competitor:1"));
        var tournament = world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, Lol, [En]);
        await match.GetNameAsync(En);
        Assert.NotNull(match.Fixture.StartTime);
        competitor.GetName(En);
        await tournament.GetNameAsync(En);

        sportsInfo.DeleteMatchFromCache(Match);
        sportsInfo.DeleteTournamentFromCache(Tournament);
        sportsInfo.DeleteCompetitorFromCache(new URN("od:competitor:1"));
        await match.GetNameAsync(En);
        Assert.NotNull(match.Fixture.StartTime);
        competitor.GetName(En);
        await tournament.GetNameAsync(En);
        Assert.Equal(2, world.Requests("GET", "/v1/sports/en/sport_events/od:match:198314/summary").Count);
        Assert.Equal(2, world.Requests("GET", "/v1/sports/en/sport_events/od:match:198314/fixture").Count);
        Assert.Equal(2, world.Requests("GET", "/v1/sports/en/competitors/od:competitor:1/profile").Count);
        Assert.Equal(2, world.Requests("GET", TournamentEn).Count);
    }

    [Fact]
    public async Task ClearingAPlayerOrASportLoadsItAgainAndNothingElse()
    {
        var otherPlayer = new URN("od:player:2");
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sportsInfo = world.Provider(ExceptionHandlingStrategy.THROW);
        var player = sportsInfo.GetPlayer(new URN("od:player:1"));
        var other = sportsInfo.GetPlayer(otherPlayer);
        var sport = await sportsInfo.GetSportAsync(Cs2);
        var lol = await sportsInfo.GetSportAsync(Lol);
        var competitor = sportsInfo.GetCompetitor(new URN("od:competitor:1"));
        void ReadAll()
        {
            player.GetName(En);
            other.GetName(En);
            sport!.GetName(En);
            lol!.GetName(En);
            sportsInfo.GetAvailableTournaments(Cs2, null);
            sportsInfo.GetAvailableTournaments(Lol, null);
            competitor.GetName(En);
        }

        ReadAll();

        sportsInfo.DeletePlayerFromCache(new URN("od:player:1"));
        world.Profiles.ClearSport(Cs2);
        ReadAll();
        Assert.Equal(2, world.Requests("GET", "/v1/sports/en/players/od:player:1/profile").Count);
        Assert.Equal(2, world.Requests("GET", SportsEn).Count); // the sport list, read again for the sport
        Assert.Equal(2, world.Requests("GET", Cs2TournamentsEn).Count); // its tournament list, with it
        Assert.Single(world.Requests("GET", "/v1/sports/en/players/od:player:2/profile")); // another player's: not cleared
        Assert.Single(world.Requests("GET", LolTournaments)); // another sport's tournament list: not cleared
        Assert.Single(world.Requests("GET", "/v1/sports/en/competitors/od:competitor:1/profile")); // not cleared
    }
}
