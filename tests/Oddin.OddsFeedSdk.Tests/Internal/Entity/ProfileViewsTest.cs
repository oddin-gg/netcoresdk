using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;
using static Oddin.OddsFeedSdk.Internal.Entity.ProfileFields;
using static Oddin.OddsFeedSdk.Tests.Internal.Entity.EntityTestData;
using SportModel = Oddin.OddsFeedSdk.API.Models.sport;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>Competitors, players, tournaments and sports as the client reads them, over the caches and the fake API.</summary>
public class ProfileViewsTest
{

    [Fact]
    public async Task ACompetitorReadsItsProfileInEachOfItsLocales()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(ProfileDe, 200, German(Profile));
        var competitor = world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En, De]);
        Assert.Equal(Competitor, competitor.Id);
#pragma warning disable CS0618 // The reference id is read, to show it loads nothing.
        Assert.Null(competitor.RefId);
#pragma warning restore CS0618
        Assert.Empty(world.Requests()); // built, not loaded

        AssertMap(new (CultureInfo, string)[] { (En, "Team Alpha"), (De, "Mannschaft Alpha") }, competitor.Names);
        AssertMap(new (CultureInfo, string)[] { (En, "TA"), (De, "TA") }, competitor.Abbreviations);
        AssertMap(new (CultureInfo, string)[] { (En, "Czechia"), (De, "Tschechien") }, competitor.Countries);
        Assert.Equal("Mannschaft Alpha", competitor.GetName(De));
        Assert.Equal("Czechia", competitor.GetCountry(En));
        Assert.Equal("TA", competitor.GetAbbreviation(De));
        Assert.Equal("CZE", competitor.CountryCode);
        Assert.False(competitor.IsVirtual);
        Assert.Equal("-1", competitor.Underage);
        Assert.Equal("/icons/alpha.svg", competitor.IconPath);
        Assert.Single(world.Requests("GET", ProfileEn));
        Assert.Single(world.Requests("GET", ProfileDe));
    }

    [Fact]
    public async Task ACompetitorsPlayersLoadInTheBackground()
    {
        await using var world = await EntityWorld.StartAsync(sideLoadWorkers: 4);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            world.Api.Respond(
                PlayerEn,
                new Reply(200, Fixtures.Read("rest/player/player_profile.xml")).After(release.Task));
            var competitor = world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En]);
            Assert.Equal("Team Alpha", competitor.GetName(En));
            var players = Assert.IsType<List<IPlayer>>(
                await Task.Run(() => competitor.GetPlayers()).OrHang("the players"));
            Assert.False(release.Task.IsCompleted); // returned while the player's profile is still loading
            Assert.Equal(new[] { Player }, players.Select(player => player.Id));
            await world.Api.AwaitRequestAsync("GET", PlayerEn);
            release.TrySetResult();
            IPlayer player = players[0];
            Assert.Equal("Player One", player.GetName(En));
            Assert.Single(world.Requests("GET", PlayerEn)); // loaded already
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ACompetitorsPlayersLoadInTheBackgroundInEveryLocale()
    {
        await using var world = await EntityWorld.StartAsync(sideLoadWorkers: 4);
        world.Api.Respond(ProfileEn, 200, Profile);
        world.Api.Respond(ProfileDe, 200, German(Profile));
        var competitor = world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En, De]);
        var players = Assert.IsType<List<IPlayer>>(
            await Task.Run(() => competitor.GetPlayers()).OrHang("the players"));
        Assert.Equal(new[] { Player }, players.Select(player => player.Id));
        await world.Api.AwaitRequestAsync("GET", PlayerDe).OrHang("the German player profile warm-up");
    }

    [Fact]
    public async Task ACompetitorWithoutPlayersHasNoneAndIsNotLoadedAgainForThem()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(ProfileEn, 200, Fixtures.Read("rest/competitor/competitor_profile_no_players.xml"));
        var competitor = world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En]);
        Assert.Empty(competitor.GetPlayers());
        Assert.Empty(competitor.GetPlayers());
        Assert.Single(world.Requests("GET", ProfileEn)); // 0.0.x loaded it on every call

        await using var withoutList = await EntityWorld.StartAsync();
        withoutList.Api.Respond(
            ProfileEn,
            200,
            Regex.Replace(Profile, "(?s)<players>.*</players>", string.Empty));
        var bare = withoutList.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En]);
        Assert.Empty(bare.GetPlayers());
        Assert.Single(withoutList.Requests("GET", ProfileEn));
    }

    [Fact]
    public async Task APlayerWhoseProfileCannotLoadIsStillListedAndFailsOnItsOwn()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(PlayerEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            var players = Assert.IsType<List<IPlayer>>(
                world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En]).GetPlayers());
            Assert.Equal(new[] { Player }, players.Select(player => player.Id)); // the profile's ids, as 0.0.x listed them
            IPlayer player = players[0];
            var thrown = Assert.Throws<ItemNotFoundException>(() => player.GetName(En));
            Assert.IsType<CommunicationException>(thrown.InnerException);
            players.Add(player);
            Assert.Equal(2, players.Count); // the caller's own list
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(PlayerEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            var competitor = world.Entities(ExceptionHandlingStrategy.CATCH).Competitor(Competitor, [En]);
            var players = Assert.IsType<List<IPlayer>>(competitor.GetPlayers());
            Assert.Equal(new[] { Player }, players.Select(player => player.Id));
            Assert.Null(players[0].GetName(En));
            Assert.Equal("Team Alpha", competitor.GetName(En));
        }
    }

    [Fact]
    public async Task ALocaleThatCannotLoadFailsTheNamesAsAWhole()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(ProfileDe, 404, Fixtures.Read("rest/error/not_found.xml"));
            var competitor = world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En, De]);
            var thrown = Assert.Throws<ItemNotFoundException>(() => competitor.Names);
            Assert.IsType<CommunicationException>(thrown.InnerException);
            Assert.StartsWith("competitor od:competitor:47214 could not be loaded:", thrown.Message, StringComparison.Ordinal);
            Assert.Equal("Team Alpha", competitor.GetName(En));
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(ProfileDe, 404, Fixtures.Read("rest/error/not_found.xml"));
            var competitor = world.Entities(ExceptionHandlingStrategy.CATCH).Competitor(Competitor, [En, De]);
            Assert.Empty(competitor.Names); // empty, never the English half
            Assert.Null(competitor.CountryCode);
        }
    }

    [Fact]
    public async Task APlayerReadsItsProfile()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(
            PlayerDe,
            200,
            Fixtures.Read("rest/player/player_profile.xml")
                .Replace(
                    "name=\"Player One\"",
                    "name=\"Spieler Eins\" full_name=\"Spieler Eins Voll\"",
                    StringComparison.Ordinal));
        var player = world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En, De]);
        Assert.Equal(Player, player.Id);
        AssertMap(new (CultureInfo, string)[] { (En, "Player One"), (De, "Spieler Eins") }, player.Names);
        // .NET keeps the locale without a full name with a null value; Java left it out.
        AssertMap(new (CultureInfo, string?)[] { (En, null), (De, "Spieler Eins Voll") }, player.FullNames);
        Assert.Null(player.GetFullName(En));
        AssertMap(new (CultureInfo, string)[] { (En, "od:sport:1"), (De, "od:sport:1") }, player.SportIDs);
        Assert.Equal("od:sport:1", player.GetSportID(De));
    }

    [Fact]
    public async Task APlayersUnderageIsItsProfilesAndAProfileWithoutItKeepsIt()
    {
        string profile = Fixtures.Read("rest/player/player_profile.xml");
        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(PlayerEn, 200, profile);
            world.Api.Respond(PlayerDe, 200, profile.Replace(" underage=\"1\"", string.Empty, StringComparison.Ordinal));
            world.Api.Respond(PlayerFr, 200, profile.Replace("underage=\"1\"", "underage=\"-1\"", StringComparison.Ordinal));
            Assert.Equal(UnderageStatus.Yes, world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En]).Underage);
            Assert.Equal(
                UnderageStatus.Yes,
                world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [De]).Underage); // left out: the value an earlier profile sent, as 0.0.x kept it
            Assert.Equal(
                UnderageStatus.Unknown,
                world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [Fr]).Underage); // -1: unknown again
            Assert.Equal(
                UnderageStatus.Unknown,
                world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En]).Underage); // the English profile is fresh: not loaded again
            Assert.Single(world.Requests("GET", PlayerEn));
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(
                PlayerEn,
                200,
                profile.Replace("underage=\"1\"", "underage=\"0\"", StringComparison.Ordinal));
            Assert.Equal(UnderageStatus.No, world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En]).Underage);
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(PlayerEn, 200, profile.Replace(" underage=\"1\"", string.Empty, StringComparison.Ordinal));
            Assert.Equal(
                UnderageStatus.Unknown,
                world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En]).Underage); // never sent
        }
    }

    [Fact]
    public async Task APlayerOfSeveralLocalesHasOneUnderageTheNewestProfileSaid()
    {
        string profile = Fixtures.Read("rest/player/player_profile.xml");
        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(PlayerEn, 200, profile);
            world.Api.Respond(PlayerDe, 200, profile.Replace("underage=\"1\"", "underage=\"-1\"", StringComparison.Ordinal));
            Assert.Equal(UnderageStatus.Yes, world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En]).Underage);
            Assert.Equal(
                UnderageStatus.Unknown,
                world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En, De]).Underage); // the German profile, loaded after the English one, says -1
            Assert.Single(world.Requests("GET", PlayerDe));
            Assert.Single(world.Requests("GET", PlayerEn)); // fresh
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(PlayerEn, 200, profile);
            world.Api.Respond(PlayerDe, 200, profile.Replace(" underage=\"1\"", string.Empty, StringComparison.Ordinal));
            Assert.Equal(
                UnderageStatus.Yes,
                world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [De, En]).Underage); // loaded side by side, one of them leaving it out
        }
    }

    /// <summary>
    /// The English profile's fetch starts first and is answered last; the German one, started later,
    /// leaves the attribute out. Applied in the order they started, the English value stays.
    /// </summary>
    [Fact]
    public async Task AProfileAnsweredLateKeepsItsUnderageWhenALaterFetchLeftItOut()
    {
        string profile = Fixtures.Read("rest/player/player_profile.xml");
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(PlayerEn, new Reply(200, profile).After(release.Task));
        world.Api.Respond(PlayerDe, 200, profile.Replace(" underage=\"1\"", string.Empty, StringComparison.Ordinal));
        var english = Task.Run(() => world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En]).GetName(En));
        await world.Api.AwaitRequestAsync("GET", PlayerEn);
        Assert.Equal("Player One", world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [De]).GetName(De));
        Assert.False(english.IsCompleted); // the English answer still to come
        release.TrySetResult();
        await english.OrHang("the English profile");

        Assert.Equal(
            UnderageStatus.Yes,
            world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En, De]).Underage);
        Assert.Equal(2, world.Requests().Count); // both fresh: nothing loaded again
    }

    [Fact]
    public async Task ACompetitorsPlayerListNeitherSetsNorKeepsAPlayersUnderage()
    {
        string listingYes = Profile.Replace(
            "full_name=\"Player One Full\" underage=\"-1\"",
            "full_name=\"Player One Full\" underage=\"1\"",
            StringComparison.Ordinal);
        Assert.NotEqual(Profile, listingYes);
        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(ProfileEn, 200, listingYes);
            world.Api.Respond(
                PlayerEn,
                200,
                Fixtures.Read("rest/player/player_profile.xml").Replace(" underage=\"1\"", string.Empty, StringComparison.Ordinal));
            Assert.Equal(
                "Team Alpha",
                world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En]).GetName(En));
            Assert.Equal(
                UnderageStatus.Unknown,
                world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En]).Underage); // only the player's own profile says it, and it left it out
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(ProfileEn, 200, Profile);
            Assert.Equal(UnderageStatus.Yes, world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En]).Underage);
            Assert.Equal(
                "Team Alpha",
                world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En]).GetName(En));
            Assert.Equal(
                UnderageStatus.Yes,
                world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En]).Underage); // the list's -1 does not make it unknown
        }
    }

    [Fact]
    public async Task APlayersUnderageIsNotFoundOrNullAsItsOtherGetters()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(PlayerEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            Assert.Throws<ItemNotFoundException>(
                () => world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En]).Underage);
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(PlayerEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            var player = world.Entities(ExceptionHandlingStrategy.CATCH).Player(Player, [En]);
            Assert.Equal(UnderageStatus.Unknown, player.Underage); // no profile: unknown, as 0.0.x answered
            Assert.Empty(player.Names);
            Assert.Empty(player.FullNames);
            Assert.Empty(player.SportIDs);
            Assert.Null(player.GetName(En));
        }
    }

    [Fact]
    public async Task ACompetitorsUnderageStatusIsItsNumberMapped()
    {
        foreach (string wire in new[] { "-1", "0", "1", "7" })
        {
            await using var world = await EntityWorld.StartAsync();
            world.Api.Respond(
                ProfileEn,
                200,
                Profile.Replace("underage=\"-1\"", "underage=\"" + wire + "\"", StringComparison.Ordinal));
            var competitor = world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En]);
            Assert.Equal(wire, competitor.Underage);
            Assert.Equal(
                wire switch
                {
                    "0" => UnderageStatus.No,
                    "1" => UnderageStatus.Yes,
                    _ => UnderageStatus.Unknown,
                },
                EnumLookup.UnderageOf(int.Parse(competitor.Underage!, CultureInfo.InvariantCulture)));
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(ProfileEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            Assert.Null(world.Entities(ExceptionHandlingStrategy.CATCH).Competitor(Competitor, [En]).Underage);
        }
    }

    [Fact]
    public async Task APlayerTheApiDoesNotKnowIsNotFoundOrNull()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(PlayerEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            var player = world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En]);
            var thrown = Assert.Throws<ItemNotFoundException>(() => player.GetName(En));
            Assert.IsType<CommunicationException>(thrown.InnerException);
            Assert.Equal("od:player:9001", thrown.Id);
            Assert.StartsWith("player od:player:9001 could not be loaded:", thrown.Message, StringComparison.Ordinal);
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(PlayerEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            Assert.Null(world.Entities(ExceptionHandlingStrategy.CATCH).Player(Player, [En]).GetName(En));
        }
    }

    [Fact]
    public async Task ATournamentReadsItsInfo()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(TournamentEn, 200, WithLength(Fixtures.Read("rest/tournament_info/tournament_info.xml")));
        var tournament = world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, null, [En]);
#pragma warning disable CS0618 // The reference id is read, to show it loads nothing.
        Assert.Null(tournament.RefId);
#pragma warning restore CS0618
        Assert.Empty(world.Requests());

        Assert.Equal("Test Tournament", await tournament.GetNameAsync(En));
        Assert.Equal(
            string.Empty,
            await Assert.IsType<TournamentView>(tournament).AbbreviationAsync(En, TestContext.Current.CancellationToken));
        Assert.Empty(
            (await Assert.IsType<TournamentView>(tournament).CompetitorIdsAsync(TestContext.Current.CancellationToken))!);
        Assert.Equal(Lol, await tournament.GetSportIdAsync()); // the info's
        Assert.Equal(Utc(2026, 8, 26, 18, 0, 0), await tournament.GetScheduledTimeAsync());
        Assert.Equal(Utc(2026, 8, 27, 18, 0, 0), await tournament.GetScheduledEndTimeAsync());
        Assert.Equal(Utc(2026, 8, 16, 0, 0, 0), tournament.GetStartDate());
        Assert.Equal(Utc(2026, 9, 5, 0, 0, 0), tournament.GetEndDate());
        Assert.Equal(1, tournament.RiskTier());
        Assert.Empty(tournament.GetCompetitors()!); // the info lists none
        var sport = await tournament.GetSportAsync();
        Assert.Equal("League of Legends", sport!.GetName(En));
        Assert.Single(world.Requests("GET", TournamentEn));
    }

    [Fact]
    public async Task ATournamentBuiltWithItsSportReadsItWithoutLoadingAndLoadsItsCompetitorsInTheBackground()
    {
        await using var world = await EntityWorld.StartAsync(sideLoadWorkers: 4);
        world.Api.Respond(
            TournamentEn,
            200,
            Fixtures.Read("rest/tournament_info/tournament_info.xml").Replace(
                "</tournament>",
                "<competitors><competitor id=\"od:competitor:2\" name=\"Two\" abbreviation=\"T2\""
                + " underage=\"0\"/><competitor id=\"od:competitor:1\" name=\"One\""
                + " abbreviation=\"T1\" underage=\"0\"/></competitors></tournament>",
                StringComparison.Ordinal));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            world.Api.Respond(
                "/v1/sports/en/competitors/od:competitor:2/profile",
                new Reply(200, Profile.Replace("Team Alpha", "Two", StringComparison.Ordinal)).After(release.Task));
            world.Api.Respond(
                "/v1/sports/en/competitors/od:competitor:1/profile",
                new Reply(200, Profile.Replace("Team Alpha", "One", StringComparison.Ordinal)).After(release.Task));
            var tournament = world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, Cs2, [En]);
            Assert.Equal(Cs2, await tournament.GetSportIdAsync());
            Assert.Equal(Cs2, (await tournament.GetSportAsync())!.Id);
            Assert.Empty(world.Requests());

            var competitors = Assert.IsType<List<ICompetitor>>(
                await Task.Run(() => tournament.GetCompetitors()).OrHang("the competitors"));
            Assert.Equal(
                new[] { new URN("od:competitor:2"), new URN("od:competitor:1") },
                competitors.Select(competitor => competitor.Id));
            await world.Api.AwaitRequestAsync("GET", "/v1/sports/en/competitors/od:competitor:2/profile");
            await world.Api.AwaitRequestAsync("GET", "/v1/sports/en/competitors/od:competitor:1/profile");
            Assert.Equal(2, world.Api.MostInFlight); // side by side
            release.TrySetResult();
            Assert.Equal("Two", competitors[0].GetName(En));
            Assert.Equal(new[] { En }, competitors[0].Names.Keys);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ATournamentsCompetitorsLoadInTheBackgroundInEveryLocale()
    {
        await using var world = await EntityWorld.StartAsync(sideLoadWorkers: 4);
        world.Api.Respond(TournamentEn, 200, TournamentListing(2));
        world.Api.Respond(TournamentDe, 200, TournamentListing(2));
        var tournament = world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, Cs2, [En, De]);
        var competitors = Assert.IsType<List<ICompetitor>>(
            await Task.Run(() => tournament.GetCompetitors()).OrHang("the competitors"));
        Assert.Equal(2, competitors.Count);
        await world.Api.AwaitRequestAsync("GET", "/v1/sports/de/competitors/od:competitor:1/profile")
            .OrHang("the German competitor profile warm-up");
    }

    [Fact]
    public async Task ATournamentCompetitorWhoseProfileCannotLoadIsStillListedAndFailsOnItsOwn()
    {
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            await using var world = await EntityWorld.StartAsync();
            world.Api.Respond(TournamentEn, 200, TournamentListing(2));
            world.Api.Respond(
                CompetitorProfileUrl(1),
                200,
                Profile.Replace("Team Alpha", "One", StringComparison.Ordinal));
            world.Api.Respond(CompetitorProfileUrl(2), 404, Fixtures.Read("rest/error/not_found.xml"));
            var tournament = world.Entities(strategy).Tournament(Tournament, Cs2, [En]);
            var competitors = Assert.IsType<List<ICompetitor>>(tournament.GetCompetitors());
            Assert.Equal(
                new[] { new URN("od:competitor:1"), new URN("od:competitor:2") },
                competitors.Select(competitor => competitor.Id)); // the info's ids, as 0.0.x listed them
            competitors.Add(competitors[0]);
            Assert.Equal(3, competitors.Count); // the caller's own list
            Assert.Equal("One", competitors[0].GetName(En));
            ICompetitor failing = competitors[1];
            if (strategy == ExceptionHandlingStrategy.THROW)
            {
                var thrown = Assert.Throws<ItemNotFoundException>(() => failing.GetName(En));
                Assert.IsType<CommunicationException>(thrown.InnerException);
            }
            else
            {
                Assert.Null(failing.GetName(En));
            }
        }
    }

    [Fact]
    public async Task ACompetitorsAsyncTwinsGiveTheSameValuesAndPassTheirToken()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            var token = TestContext.Current.CancellationToken;
            world.Api.Respond(ProfileDe, 200, German(Profile));
            var competitor = world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En, De]);
            var async = Assert.IsAssignableFrom<IAsyncCompetitor>(competitor);
            AssertMap(competitor.Names, await async.GetNamesAsync(token));
            AssertMap(competitor.Countries, await async.GetCountriesAsync(token));
            AssertMap(competitor.Abbreviations, await async.GetAbbreviationsAsync(token));
            Assert.Equal(competitor.IsVirtual, await async.GetIsVirtualAsync(token));
            Assert.Equal(competitor.CountryCode, await async.GetCountryCodeAsync(token));
            Assert.Equal(competitor.Underage, await async.GetUnderageAsync(token));
            Assert.Equal(competitor.IconPath, await async.GetIconPathAsync(token));
            Assert.Equal(competitor.GetName(De), await async.GetNameAsync(De, token));
            Assert.Equal(competitor.GetCountry(En), await async.GetCountryAsync(En, token));
            Assert.Equal(competitor.GetAbbreviation(De), await async.GetAbbreviationAsync(De, token));
            Assert.Equal(
                competitor.GetSports()!.Select(sport => sport.Id),
                (await async.GetSportsAsync(token))!.Select(sport => sport.Id));
            Assert.Equal(
                competitor.GetPlayers().Select(player => player.Id),
                (await async.GetPlayersAsync(token)).Select(player => player.Id));
            var players = Assert.IsType<List<IPlayer>>(competitor.GetPlayers());
            Assert.Equal(competitor.Names.Keys, players[0].Names.Keys);
            Assert.Equal("competitor od:competitor:47214", competitor.ToString());
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            var competitor = world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En]);
            var async = Assert.IsAssignableFrom<IAsyncCompetitor>(competitor);
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => async.GetNamesAsync(cancellation.Token));
            Assert.Equal(cancellation.Token, thrown.CancellationToken);
            Assert.Empty(world.Requests());
        }
    }

    [Fact]
    public async Task APlayersAsyncTwinsGiveTheSameValuesAndPassTheirToken()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            var token = TestContext.Current.CancellationToken;
            world.Api.Respond(
                PlayerDe,
                200,
                Fixtures.Read("rest/player/player_profile.xml")
                    .Replace(
                        "name=\"Player One\"",
                        "name=\"Spieler Eins\" full_name=\"Spieler Eins Voll\"",
                        StringComparison.Ordinal));
            var player = world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En, De]);
            var async = Assert.IsAssignableFrom<IAsyncPlayer>(player);
            AssertMap(player.Names, await async.GetNamesAsync(token));
            AssertMap(player.FullNames, await async.GetFullNamesAsync(token));
            AssertMap(player.SportIDs, await async.GetSportIDsAsync(token));
            Assert.Equal(player.Underage, await async.GetUnderageAsync(token));
            Assert.Equal(player.GetName(De), await async.GetNameAsync(De, token));
            Assert.Equal(player.GetFullName(De), await async.GetFullNameAsync(De, token));
            Assert.Equal(player.GetSportID(De), await async.GetSportIDAsync(De, token));
            Assert.Equal("player od:player:9001", player.ToString());
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            var player = world.Entities(ExceptionHandlingStrategy.THROW).Player(Player, [En]);
            var async = Assert.IsAssignableFrom<IAsyncPlayer>(player);
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => async.GetNamesAsync(cancellation.Token));
            Assert.Equal(cancellation.Token, thrown.CancellationToken);
            Assert.Empty(world.Requests());
        }
    }

    [Fact]
    public async Task ATournamentsAsyncTwinsGiveTheSameValuesAndPassTheirToken()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            var token = TestContext.Current.CancellationToken;
            world.Api.Respond(
                TournamentEn,
                200,
                WithLength(Fixtures.Read("rest/tournament_info/tournament_info.xml"))
                    .Replace("risk_tier=\"1\"", "risk_tier=\"1\" icon_path=\"/icons/tt.svg\"", StringComparison.Ordinal));
            var tournament = world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, null, [En]);
            var async = Assert.IsAssignableFrom<IAsyncTournament>(tournament);
            Assert.Equal(await tournament.GetNameAsync(En), await async.GetNameAsync(En, token));
            Assert.Equal(await tournament.GetSportIdAsync(), await async.GetSportIdAsync(token));
            Assert.Equal((await tournament.GetSportAsync())!.Id, (await async.GetSportAsync(token))!.Id);
            Assert.Equal(await tournament.GetScheduledTimeAsync(), await async.GetScheduledTimeAsync(token));
            Assert.Equal(await tournament.GetScheduledEndTimeAsync(), await async.GetScheduledEndTimeAsync(token));
            Assert.Equal("/icons/tt.svg", tournament.IconPath);
            Assert.Equal(tournament.IconPath, await async.GetIconPathAsync(token));
            Assert.Equal(
                tournament.GetCompetitors()!.Select(competitor => competitor.Id),
                (await async.GetCompetitorsAsync(token))!.Select(competitor => competitor.Id));
            Assert.Equal(tournament.GetStartDate(), await async.GetStartDateAsync(token));
            Assert.Equal(tournament.GetEndDate(), await async.GetEndDateAsync(token));
            Assert.Equal(tournament.RiskTier(), await async.GetRiskTierAsync(token));
            Assert.Equal("tournament od:tournament:1042", tournament.ToString());
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            var tournament = world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, null, [En]);
            var async = Assert.IsAssignableFrom<IAsyncTournament>(tournament);
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => async.GetNameAsync(En, cancellation.Token));
            Assert.Equal(cancellation.Token, thrown.CancellationToken);
            Assert.Empty(world.Requests());
        }
    }

    [Fact]
    public async Task ASportsAsyncTwinsGiveTheSameValuesAndPassTheirToken()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            var token = TestContext.Current.CancellationToken;
            world.Api.Respond(SportsEn, 200, Fixtures.Read("rest/sports/sports.xml"));
            world.Api.Respond(
                SportsDe,
                200,
                Fixtures.Read("rest/sports/sports.xml")
                    .Replace("/icons/cs2.svg", "/icons/cs2-de.svg", StringComparison.Ordinal));
            world.Api.Respond(Cs2TournamentsEn, 200, Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml"));
            var sport = world.Entities(ExceptionHandlingStrategy.THROW).Sport(Cs2, [En, De]);
            var async = Assert.IsAssignableFrom<IAsyncSport>(sport);
            Assert.Equal("/icons/cs2.svg", sport.IconPath); // the first locale's list, only it loaded
            Assert.Single(world.Requests("GET", SportsEn));
            Assert.Empty(world.Requests("GET", SportsDe));
            Assert.Equal(sport.IconPath, await async.GetIconPathAsync(token));
            AssertMap(sport.Names, await async.GetNamesAsync(token));
            Assert.Equal(sport.GetName(En), await async.GetNameAsync(En, token));
            Assert.Equal(
                sport.Tournaments!.Select(tournament => tournament.Id),
                (await async.GetTournamentsAsync(token))!.Select(tournament => tournament.Id));
            Assert.Equal(Cs2, await sport.Tournaments!.First().GetSportIdAsync());
            Assert.Equal(1, sport.Tournaments!.First().RiskTier());
            Assert.Equal("sport od:sport:2", sport.ToString());
#pragma warning disable CS0618 // The reference id is read, to show it loads nothing.
            Assert.Null(sport.RefId);
#pragma warning restore CS0618
            Assert.Equal("CS2", await Assert.IsType<SportView>(sport).AbbreviationAsync(En, token));
            Assert.Single(world.Requests("GET", Cs2TournamentsEn));
            Assert.Empty(world.Requests("GET", Cs2TournamentsDe));
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            var sport = world.Entities(ExceptionHandlingStrategy.THROW).Sport(Cs2, [En]);
            var async = Assert.IsAssignableFrom<IAsyncSport>(sport);
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => async.GetNamesAsync(cancellation.Token));
            Assert.Equal(cancellation.Token, thrown.CancellationToken);
            Assert.Empty(world.Requests());
        }
    }

    [Fact]
    public async Task ANullCultureIsRefusedAtTheCallUnderEitherStrategy()
    {
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            await using var world = await EntityWorld.StartAsync();
            var token = TestContext.Current.CancellationToken;
            var entities = world.Entities(strategy);
            var competitor = entities.Competitor(Competitor, [En]);
            var player = entities.Player(Player, [En]);
            var tournament = entities.Tournament(Tournament, null, [En]);
            var sport = entities.Sport(Lol, [En]);

            Assert.Throws<ArgumentNullException>(() => competitor.GetName(null!));
            Assert.Throws<ArgumentNullException>(() => competitor.GetCountry(null!));
            Assert.Throws<ArgumentNullException>(() => competitor.GetAbbreviation(null!));
            Assert.Throws<ArgumentNullException>(() =>
            {
                _ = ((IAsyncCompetitor)competitor).GetNameAsync(null!, token);
            });
            Assert.Throws<ArgumentNullException>(() =>
            {
                _ = ((IAsyncCompetitor)competitor).GetCountryAsync(null!, token);
            });
            Assert.Throws<ArgumentNullException>(() =>
            {
                _ = ((IAsyncCompetitor)competitor).GetAbbreviationAsync(null!, token);
            });

            Assert.Throws<ArgumentNullException>(() => player.GetName(null!));
            Assert.Throws<ArgumentNullException>(() => player.GetFullName(null!));
            Assert.Throws<ArgumentNullException>(() => player.GetSportID(null!));
            Assert.Throws<ArgumentNullException>(() =>
            {
                _ = ((IAsyncPlayer)player).GetNameAsync(null!, token);
            });
            Assert.Throws<ArgumentNullException>(() =>
            {
                _ = ((IAsyncPlayer)player).GetFullNameAsync(null!, token);
            });
            Assert.Throws<ArgumentNullException>(() =>
            {
                _ = ((IAsyncPlayer)player).GetSportIDAsync(null!, token);
            });

            Assert.Throws<ArgumentNullException>(() =>
            {
                _ = ((ISportEvent)tournament).GetNameAsync(null!);
            });
            Assert.Throws<ArgumentNullException>(() =>
            {
                _ = ((IAsyncTournament)tournament).GetNameAsync(null!, token);
            });
            Assert.Throws<ArgumentNullException>(() =>
            {
                Discard(((TournamentView)tournament).AbbreviationAsync(null!, token));
            });

            Assert.Throws<ArgumentNullException>(() => sport.GetName(null!));
            Assert.Throws<ArgumentNullException>(() =>
            {
                _ = ((IAsyncSport)sport).GetNameAsync(null!, token);
            });
            Assert.Throws<ArgumentNullException>(() =>
            {
                Discard(((SportView)sport).AbbreviationAsync(null!, token));
            });

            Assert.Empty(world.Requests());
        }
    }

    [Fact]
    public async Task EntitiesRefuseNoLocalesAndMissingParts()
    {
        await using var world = await EntityWorld.StartAsync();
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        Assert.Throws<ArgumentException>(() => entities.Competitor(Competitor, []));
        Assert.Throws<ArgumentNullException>(() => entities.Competitor(Competitor, null!));
        Assert.Throws<ArgumentNullException>(() => entities.Competitor(Competitor, [null!]));
        Assert.Throws<ArgumentNullException>(() => entities.Player(Player, null!));
        Assert.Throws<ArgumentNullException>(() => entities.Tournament(Tournament, null, null!));
        Assert.Throws<ArgumentNullException>(() => entities.Sport(Lol, null!));
        Assert.Throws<ArgumentNullException>(() => entities.ListedSport(Lol, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => world.Entities(ExceptionHandlingStrategy.THROW, 0));
        var strategy = new Strategy(ExceptionHandlingStrategy.THROW, NullLogger.Instance);
        Assert.Throws<ArgumentNullException>(() => new Entities(null!, world.Profiles, world.Statuses, strategy, 1));
        Assert.Throws<ArgumentNullException>(() => new Entities(world.Matches, null!, world.Statuses, strategy, 1));
        Assert.Throws<ArgumentNullException>(() => new Entities(world.Matches, world.Profiles, null!, strategy, 1));
        Assert.Throws<ArgumentNullException>(() => new Entities(world.Matches, world.Profiles, world.Statuses, null!, 1));
        var match = new URN("od:match:198314");
        Assert.Throws<ArgumentException>(() => entities.Match(match, []));
        Assert.Throws<ArgumentNullException>(() => entities.Match(match, null!));
        Assert.Throws<ArgumentNullException>(() => entities.Match(match, [null!]));
    }

    [Fact]
    public async Task CulturesThatAreEqualAreOneLocale()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(ProfileEn, 200, Profile);
        var first = new CultureInfo("en");
        var second = new CultureInfo("en");
        Assert.True(first.Equals(second));
        var competitor = world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [first, second]);
        var names = competitor.Names;
        Assert.Single(names);
        Assert.Equal("Team Alpha", names[first]);
        Assert.True(names.ContainsKey(second));
        Assert.Single(world.Requests("GET", ProfileEn));
        Assert.Equal("Team Alpha", competitor.GetName(second));
        Assert.Single(world.Requests("GET", ProfileEn));
    }

    [Fact]
    public async Task AnIdFromTheWireIsQuotedInTheTextOfAnEntityThatIsNotFound()
    {
        await using var world = await EntityWorld.StartAsync();
        var id = new URN("o\nd:sport:99");
        var sport = world.Entities(ExceptionHandlingStrategy.THROW).ListedSport(id, [En]);
        var notListed = Assert.Throws<ItemNotFoundException>(() => sport.GetName(En));
        Assert.Equal("sport o?d:sport:99 not found in en", notListed.Message);
        Assert.Equal("sport " + id, notListed.Id); // as the feed sent it

        var notFound = Assert.Throws<ItemNotFoundException>(
            () => Entities.Found(Entry.Empty(1), CompetitorProfile, En, "competitor o\nd:competitor:1"));
        Assert.Equal("competitor o?d:competitor:1 not found in en", notFound.Message);
    }

    [Fact]
    public async Task ACompetitorsSportsAreItsProfilesIdsWithoutLoadingThem()
    {
        await using var world = await EntityWorld.StartAsync();
        world.WriteCompetitor(
            Competitor,
            Write.From(CompetitorProfile, En)
                .Put(CompetitorName, "Team Alpha")
                .Put(CompetitorAbbreviation, "TA")
                .Put(ProfileFields.Underage, -1)
                .Put(Players, (IReadOnlyList<URN>)new List<URN>())
                .Put(CompetitorSports, (IReadOnlyList<URN>)new List<URN> { Lol, Cs2 }));
        world.WriteSport(
            Cs2,
            ProfileWrites.ListedSport(
                new SportModel { id = "od:sport:2", name = "Counter-Strike 2", abbreviation = "CS2" },
                En));
        string onlyLol = Regex.Replace(
            Fixtures.Read("rest/sports/sports.xml"),
            "\\s*<sport id=\"od:sport:2\"[^>]*/>",
            string.Empty);
        world.Api.Respond(SportsEn, 200, onlyLol);
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        var competitor = entities.Competitor(Competitor, [En]);
        var sports = Assert.IsType<List<ISport>>(competitor.GetSports());
        Assert.Equal(new[] { Lol, Cs2 }, sports.Select(sport => sport.Id));
        Assert.All(sports, sport => Assert.IsType<SportView>(sport));
        Assert.Empty(world.Requests()); // loads no sport
#pragma warning disable CS0618 // The first sport is the deprecated member's answer.
        Assert.Equal(Lol, (await competitor.GetSportAsync())!.Id);
#pragma warning restore CS0618
        Assert.Empty(world.Requests());

        // a sport only the profile named is found by the competitor's sport, not by the sport list
        Assert.Equal("Counter-Strike 2", sports[1].GetName(En));
        Assert.Single(world.Requests("GET", SportsEn));
        var notListed = Assert.Throws<ItemNotFoundException>(() => entities.ListedSport(Cs2, [En]).GetName(En));
        Assert.Equal("sport od:sport:2 not found in en", notListed.Message);
        Assert.Equal("League of Legends", entities.ListedSport(Lol, [En]).GetName(En));
    }

    [Fact]
    public async Task ACompetitorWithoutASportHasNoSports()
    {
        await using var world = await EntityWorld.StartAsync();
        string withoutSport = Regex.Replace(Profile, "\\s*<sport [^>]*/>", string.Empty);
        world.Api.Respond(ProfileEn, 200, withoutSport);
        var competitor = world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En]);
        Assert.Null(competitor.GetSports());
#pragma warning disable CS0618 // The deprecated member answers from GetSports.
        Assert.Null(await competitor.GetSportAsync());
#pragma warning restore CS0618
        Assert.Single(world.Requests());

        await using var invalid = await EntityWorld.StartAsync();
        invalid.Api.Respond(ProfileEn, 200, Profile.Replace("od:sport:1", "not a urn", StringComparison.Ordinal));
        var withoutValidSport = invalid.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En]);
        Assert.Null(withoutValidSport.GetSports());
        Assert.Single(invalid.Requests());
    }

    [Fact]
    public async Task ACompetitorsSportsAreNullWhenTheProfileCannotLoad()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(ProfileEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            var competitor = world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En]);
            Assert.Throws<ItemNotFoundException>(() => competitor.GetSports());
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(ProfileEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            var competitor = world.Entities(ExceptionHandlingStrategy.CATCH).Competitor(Competitor, [En]);
            Assert.Null(competitor.GetSports());
#pragma warning disable CS0618 // The deprecated member answers from GetSports.
            Assert.Null(await competitor.GetSportAsync());
#pragma warning restore CS0618
        }
    }

    [Fact]
    public async Task ACompetitorsGettersUnderCatchAfterAFailedLoad()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(ProfileEn, 404, Fixtures.Read("rest/error/not_found.xml"));
        var competitor = world.Entities(ExceptionHandlingStrategy.CATCH).Competitor(Competitor, [En]);
        Assert.Empty(competitor.Names);
        Assert.Empty(competitor.Countries);
        Assert.Empty(competitor.Abbreviations);
        Assert.Null(competitor.IsVirtual);
        Assert.Null(competitor.CountryCode);
        Assert.Null(competitor.Underage);
        Assert.Null(competitor.IconPath);
        Assert.Null(competitor.GetName(En));
        Assert.Null(competitor.GetCountry(En));
        Assert.Null(competitor.GetAbbreviation(En));
        Assert.Empty(competitor.GetPlayers());
        Assert.Null(competitor.GetSports());
#pragma warning disable CS0618 // The deprecated member answers from GetSports.
        Assert.Null(await competitor.GetSportAsync());
#pragma warning restore CS0618
    }

    [Fact]
    public async Task ATournamentsGettersUnderCatchAfterAFailedLoad()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(TournamentEn, 404, Fixtures.Read("rest/error/not_found.xml"));
        var tournament = world.Entities(ExceptionHandlingStrategy.CATCH).Tournament(Tournament, null, [En]);
        Assert.Null(await tournament.GetNameAsync(En));
        Assert.Null(await tournament.GetSportIdAsync());
        Assert.Null(await tournament.GetSportAsync());
        Assert.Null(await tournament.GetScheduledTimeAsync());
        Assert.Null(await tournament.GetScheduledEndTimeAsync());
        Assert.Null(tournament.IconPath);
        Assert.Null(tournament.GetCompetitors());
        Assert.Null(tournament.GetStartDate());
        Assert.Null(tournament.GetEndDate());
        Assert.Null(tournament.RiskTier());
        var view = Assert.IsType<TournamentView>(tournament);
        var token = TestContext.Current.CancellationToken;
        Assert.Null(await view.AbbreviationAsync(En, token));
        Assert.Null(await view.CompetitorIdsAsync(token));
    }

    [Fact]
    public async Task ASportsGettersUnderCatchAfterAFailedLoad()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(SportsEn, 404, Fixtures.Read("rest/error/not_found.xml"));
        world.Api.Respond(Cs2TournamentsEn, 404, Fixtures.Read("rest/error/not_found.xml"));
        var sport = world.Entities(ExceptionHandlingStrategy.CATCH).Sport(Cs2, [En]);
        Assert.Empty(sport.Names);
        Assert.Null(sport.GetName(En));
        Assert.Null(sport.IconPath);
        Assert.Null(sport.Tournaments);
        var view = Assert.IsType<SportView>(sport);
        var token = TestContext.Current.CancellationToken;
        Assert.Null(await view.AbbreviationAsync(En, token));
        Assert.Null(await view.TournamentIdsAsync(token));
    }

    [Fact]
    public async Task InternalMembersReadIdsAndAbbreviationsWithoutLoadingMembers()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(TournamentEn, 200, TournamentListing(2));
        world.Api.Respond(SportsEn, 200, Fixtures.Read("rest/sports/sports.xml"));
        world.Api.Respond(Cs2TournamentsEn, 200, Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml"));
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        var token = TestContext.Current.CancellationToken;
        var tournament = Assert.IsType<TournamentView>(entities.Tournament(Tournament, Cs2, [En]));
        var ids = Assert.IsType<List<URN>>(await tournament.CompetitorIdsAsync(token));
        Assert.Equal(new[] { new URN("od:competitor:1"), new URN("od:competitor:2") }, ids);
        Assert.DoesNotContain(
            world.Requests(),
            request => request.Path.Contains("/competitors/", StringComparison.Ordinal));
        ids.Add(new URN("od:competitor:9"));
        Assert.Equal(2, (await tournament.CompetitorIdsAsync(token))!.Count); // a new list per call
        Assert.Equal(string.Empty, await tournament.AbbreviationAsync(En, token));

        var sport = Assert.IsType<SportView>(entities.Sport(Cs2, [En]));
        var tournamentIds = Assert.IsType<List<URN>>(await sport.TournamentIdsAsync(token));
        Assert.Equal(new[] { Tournament, new URN("od:tournament:1043") }, tournamentIds);
        tournamentIds.Add(new URN("od:tournament:9"));
        Assert.Equal(2, (await sport.TournamentIdsAsync(token))!.Count); // a new list per call
        Assert.Equal("CS2", await sport.AbbreviationAsync(En, token));
        Assert.Single(world.Requests("GET", Cs2TournamentsEn));
    }

    [Fact]
    public async Task ATeamCompetitorHasItsQualifierAndReadsItsProfile()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(ProfileEn, 200, Profile);
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        var token = TestContext.Current.CancellationToken;
        var team = new TeamCompetitorView(entities, Competitor, "home", [En]);
        Assert.Equal("home", team.Qualifier);
        Assert.Equal("home", ((ITeamCompetitor)team).Qualifier);
        Assert.Equal("Team Alpha", ((ICompetitor)team).GetName(En));
        Assert.IsAssignableFrom<ICompetitor>(team);
        Assert.IsAssignableFrom<IAsyncCompetitor>(team);
        Assert.Equal("Team Alpha", await ((IAsyncCompetitor)team).GetNameAsync(En, token));
        Assert.Equal("competitor od:competitor:47214", team.ToString());
        var withoutQualifier = new TeamCompetitorView(entities, Competitor, null, [En]);
        Assert.Null(withoutQualifier.Qualifier);
    }

    [Fact]
    public async Task ReturnedMapsAndListsAreNewPerCallAndLeaveOutMissingValues()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(
            ProfileDe,
            200,
            German(Profile).Replace(" country=\"Tschechien\"", string.Empty, StringComparison.Ordinal));
        var competitor = world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En, De]);
        var first = competitor.Names;
        var second = competitor.Names;
        Assert.NotSame(first, second);
        Assert.Equal(new[] { En, De }, first.Keys);
        Assert.Equal(new[] { En, De }, second.Keys);
        var countries = competitor.Countries;
        Assert.Equal(new[] { En }, countries.Keys); // the German profile has no country
        var players = Assert.IsType<List<IPlayer>>(competitor.GetPlayers());
        Assert.NotSame(players, competitor.GetPlayers());
        var sports = Assert.IsType<List<ISport>>(competitor.GetSports());
        Assert.NotSame(sports, competitor.GetSports());
    }

    [Fact]
    public async Task APlayersSharedReadTakesTheCacheEntryOfNowWhenItHasTheSameGeneration()
    {
        await using var world = await EntityWorld.StartAsync();
        string profile = Fixtures.Read("rest/player/player_profile.xml");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(PlayerEn, 200, profile);
        world.Api.Respond(
            PlayerDe,
            new Reply(200, profile.Replace("underage=\"1\"", "underage=\"0\"", StringComparison.Ordinal))
                .After(release.Task));
        var player = world.Entities(ExceptionHandlingStrategy.THROW, fanOutLimit: 1).Player(Player, [En, De]);
        var underage = ((IAsyncPlayer)player).GetUnderageAsync(TestContext.Current.CancellationToken);
        await world.Api.AwaitRequestAsync("GET", PlayerDe);
        Entry english = await world.Profiles.PlayerAsync(
            Player,
            En,
            cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(1, english.Get(PlayerUnderage, null)); // the English load finished first
        release.TrySetResult();
        Assert.Equal(UnderageStatus.No, await underage.OrHang("the player's underage"));
    }

    [Fact]
    public async Task APlayersSharedReadKeepsWhatItLoadedWhenThePlayerWasCleared()
    {
        await using var world = await EntityWorld.StartAsync();
        string profile = Fixtures.Read("rest/player/player_profile.xml");
        string replacement = profile.Replace("underage=\"1\"", "underage=\"0\"", StringComparison.Ordinal);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(PlayerEn, new Reply(200, profile), new Reply(200, replacement));
        world.Api.Respond(PlayerDe, new Reply(200, replacement).After(release.Task));
        var player = world.Entities(ExceptionHandlingStrategy.THROW, fanOutLimit: 1).Player(Player, [En, De]);
        var underage = ((IAsyncPlayer)player).GetUnderageAsync(TestContext.Current.CancellationToken);
        await world.Api.AwaitRequestAsync("GET", PlayerDe);
        world.Profiles.ClearPlayer(Player);
        Entry loaded = await world.Profiles.PlayerAsync(
            Player,
            En,
            cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(0, loaded.Get(PlayerUnderage, null)); // the replacement
        release.TrySetResult();
        Assert.Equal(UnderageStatus.Yes, await underage.OrHang("the running getter")); // what it loaded
        Assert.Equal(UnderageStatus.No, player.Underage); // the replacement
    }

    [Fact]
    public async Task ACompetitorsSharedReadTakesTheCacheEntryOfNowWhenItHasTheSameGeneration()
    {
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(ProfileEn, 200, Profile);
        world.Api.Respond(
            ProfileDe,
            new Reply(
                200,
                German(Profile).Replace("underage=\"-1\"", "underage=\"1\"", StringComparison.Ordinal))
                .After(release.Task));
        var competitor = world.Entities(ExceptionHandlingStrategy.THROW, fanOutLimit: 1).Competitor(Competitor, [En, De]);
        var underage = ((IAsyncCompetitor)competitor).GetUnderageAsync(TestContext.Current.CancellationToken);
        await world.Api.AwaitRequestAsync("GET", ProfileDe);
        Entry english = await world.Profiles.CompetitorAsync(
            Competitor,
            En,
            cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(-1, english.Get(Underage, null)); // the English load finished first
        release.TrySetResult();
        Assert.Equal("1", await underage.OrHang("the competitor's underage"));
    }

    [Fact]
    public async Task ATournamentsSharedReadTakesTheCacheEntryOfNowWhenItHasTheSameGeneration()
    {
        await using var world = await EntityWorld.StartAsync();
        string info = Fixtures.Read("rest/tournament_info/tournament_info.xml");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(TournamentEn, 200, info);
        world.Api.Respond(
            TournamentDe,
            new Reply(200, info.Replace("risk_tier=\"1\"", "risk_tier=\"2\"", StringComparison.Ordinal))
                .After(release.Task));
        var tournament = world.Entities(ExceptionHandlingStrategy.THROW, fanOutLimit: 1).Tournament(Tournament, Cs2, [En, De]);
        var riskTier = ((IAsyncTournament)tournament).GetRiskTierAsync(TestContext.Current.CancellationToken);
        await world.Api.AwaitRequestAsync("GET", TournamentDe);
        Entry english = await world.Profiles.TournamentAsync(
            Tournament,
            En,
            cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(1, english.Get(RiskTier, null)); // the English load finished first
        release.TrySetResult();
        Assert.Equal(2, await riskTier.OrHang("the tournament's risk tier"));
    }

    [Fact]
    public async Task AProfileWithoutItsEntityIsNotFound()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(ProfileEn, 200, "<competitor_profile><players/></competitor_profile>");
            var competitor = world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En]);
            var thrown = Assert.Throws<ItemNotFoundException>(() => competitor.GetName(En));
            Assert.Equal("competitor od:competitor:47214", thrown.Id);
            Assert.Equal("competitor od:competitor:47214 not found in en", thrown.Message);
            Assert.Null(thrown.InnerException);
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(ProfileEn, 200, "<competitor_profile><players/></competitor_profile>");
            var competitor = world.Entities(ExceptionHandlingStrategy.CATCH).Competitor(Competitor, [En]);
            Assert.Null(competitor.GetName(En));
            Assert.Empty(competitor.Names);
        }
    }

    [Fact]
    public async Task WarmEachQueuesEachMemberOncePerLocaleUntilItsLoadEnds()
    {
        await using var world = await EntityWorld.StartAsync(sideLoadWorkers: 1);
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        var member = new URN("od:competitor:1");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int loads = 0;
        entities.WarmEach(
            new[] { member },
            new[] { En, De },
            (_, _) => false,
            (_, _, _, _) =>
            {
                Interlocked.Increment(ref loads);
                started.TrySetResult();
                return release.Task;
            });
        await started.Task.OrHang("the warm load to start");
        entities.WarmEach(new[] { member }, new[] { En, De }, (_, _) => false, (_, _, _, _) => Task.CompletedTask);
        Assert.Equal(1, Volatile.Read(ref loads)); // the second locale waits for the one worker; both are queued already
        release.SetResult();
        var probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        entities.WarmEach(
            new[] { new URN("od:competitor:7") },
            new[] { En },
            (_, _) => false,
            (_, _, _, _) =>
            {
                probe.TrySetResult();
                return Task.CompletedTask;
            });
        await probe.Task.OrHang("the queued loads to end");
        Assert.Equal(2, Volatile.Read(ref loads)); // each locale once, the second call queued nothing

        var again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int againCount = 0;
        entities.WarmEach(
            new[] { member },
            new[] { En, De },
            (_, _) => false,
            (_, _, _, _) =>
            {
                if (Interlocked.Increment(ref againCount) == 2)
                {
                    again.TrySetResult();
                }

                return Task.CompletedTask;
            });
        await again.Task.OrHang("the warm loads to run again");
        Assert.Equal(2, Volatile.Read(ref againCount));

        // a member that needs no load is not queued: the probe runs before any load of it
        int warmed = 0;
        entities.WarmEach(
            new[] { new URN("od:competitor:8") },
            new[] { En },
            (_, _) => true,
            (_, _, _, _) =>
            {
                Interlocked.Increment(ref warmed);
                return Task.CompletedTask;
            });
        var probeAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        entities.WarmEach(
            new[] { new URN("od:competitor:7") },
            new[] { En },
            (_, _) => false,
            (_, _, _, _) =>
            {
                probeAgain.TrySetResult();
                return Task.CompletedTask;
            });
        await probeAgain.Task.OrHang("the probe load to run");
        Assert.Equal(0, Volatile.Read(ref warmed));

        // a load that throws fails nothing and reaches no caller
        entities.WarmEach(
            new[] { new URN("od:competitor:9") },
            new[] { En },
            (_, _) => false,
            (_, _, _, _) => throw new InvalidOperationException("boom"));
    }

    [Fact]
    public async Task WarmEachForgetsAMemberTheQueueRefused()
    {
        await using var world = await EntityWorld.StartAsync(sideLoadCapacity: 1, sideLoadWorkers: 1);
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        var a = new URN("od:competitor:1");
        var b = new URN("od:competitor:2");
        var c = new URN("od:competitor:3");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource();
        entities.WarmEach(
            new[] { a },
            new[] { En },
            (_, _) => false,
            (_, _, _, _) =>
            {
                started.TrySetResult();
                return release.Task;
            });
        await started.Task.OrHang("the first warm load to start");
        var bRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        entities.WarmEach(
            new[] { b },
            new[] { En },
            (_, _) => false,
            (_, _, _, _) =>
            {
                bRan.TrySetResult();
                return Task.CompletedTask;
            });
        entities.WarmEach(new[] { c }, new[] { En }, (_, _) => false, (_, _, _, _) => Task.CompletedTask);
        Assert.Equal(1, world.SideLoads.Dropped); // c was refused
        release.SetResult();
        await bRan.Task.OrHang("the queued load to run");
        var again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        entities.WarmEach(
            new[] { c },
            new[] { En },
            (_, _) => false,
            (_, _, _, _) =>
            {
                again.TrySetResult();
                return Task.CompletedTask;
            });
        await again.Task.OrHang("the refused member to be queued again");
    }

    [Fact]
    public async Task ACancelledAsyncReadEndsItsWaitButNotTheSharedLoad()
    {
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(ProfileEn, new Reply(200, Profile).After(release.Task));
        var competitor = world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En]);
        using var cancellation = new CancellationTokenSource();
        var reading = ((IAsyncCompetitor)competitor).GetNameAsync(En, cancellation.Token);
        await world.Api.AwaitRequestAsync("GET", ProfileEn);
        await cancellation.CancelAsync();
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => reading.OrHang("the cancelled read"));
        Assert.Equal(cancellation.Token, thrown.CancellationToken);
        release.TrySetResult();
        Assert.Equal("Team Alpha", competitor.GetName(En));
        Assert.Single(world.Requests("GET", ProfileEn));
    }

    [Fact]
    public async Task AClosedClientPassesUnderCatch()
    {
        await using var world = await EntityWorld.StartAsync();
        var competitor = world.Entities(ExceptionHandlingStrategy.CATCH).Competitor(Competitor, [En]);
        world.CloseClient();
        Assert.Throws<ObjectDisposedException>(() => competitor.GetName(En));
    }

    private static void Discard<T>(ValueTask<T> valueTask) => _ = valueTask.IsCompleted;
}
