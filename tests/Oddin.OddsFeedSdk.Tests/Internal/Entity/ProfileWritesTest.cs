using System.Globalization;
using System.Xml;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Xunit;
using static Oddin.OddsFeedSdk.Internal.Entity.ProfileFields;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

public class ProfileWritesTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");

    [Fact]
    public void ACompetitorProfileKeepsItsSportAsAnUrn()
    {
        var write = ProfileWrites.Competitor(Team("od:sport:1"), null, En);
        Assert.Equal(new[] { new URN("od:sport:1") }, SportsOf(write));
    }

    [Fact]
    public void ASportIdThatIsNotAUrnIsLeftOut()
    {
        var write = ProfileWrites.Competitor(Team("not a urn"), null, En);
        Assert.Empty(SportsOf(write)!);
    }

    [Fact]
    public void ACompetitorProfileWithoutASportDoesNotPutTheSports()
    {
        var write = ProfileWrites.Competitor(Team(null), null, En);
        Assert.False(write.Values().ContainsKey(CompetitorSports.Slot(null)));
    }

    [Fact]
    public void TheCompetitorProfileOwnsTheSportsAndKeepsThemWhenItNamesNone()
    {
        var clock = FeedClock.Of(new SplitClock());
        var cache = new EntityCache<URN>("competitor", 10, TimeSpan.FromHours(24), TimeSpan.FromMinutes(1), clock);
        var competitor = new URN("od:competitor:47214");
        cache.WriteAuthoritative(
            competitor, ProfileWrites.Competitor(Team("od:sport:1"), null, En), cache.Stamp(competitor));
        var entry = cache.Get(competitor)!;
        Assert.Equal(new[] { new URN("od:sport:1") }, entry.Get(CompetitorSports, null));
        Assert.True(entry.IsAuthoritative(CompetitorSports, null));

        cache.WriteAuthoritative(competitor, ProfileWrites.Competitor(Team(null), null, En), cache.Stamp(competitor));
        Assert.Equal(new[] { new URN("od:sport:1") }, cache.Get(competitor)!.Get(CompetitorSports, null));
    }

    [Fact]
    public void ASportsTournamentsAreEachOnceInTheOrderTheApiSent()
    {
        var tournaments = new[]
        {
            new tournament { id = "od:tournament:2" },
            new tournament { id = "od:tournament:1" },
            new tournament { id = "od:tournament:2" },
        };
        var write = ProfileWrites.SportTournaments(tournaments, En);
        var ids = (IReadOnlyList<URN>)write.Values()[SportTournaments.Slot(null)];
        Assert.Equal(new[] { new URN("od:tournament:2"), new URN("od:tournament:1") }, ids);
    }

    [Fact]
    public void ACompetitorProfileWritesEveryFieldAndItsListingAllButTheIconTheSportsAndThePlayers()
    {
        var team = new teamExtended
        {
            id = "od:competitor:47214",
            name = "Team Alpha",
            abbreviation = "TA",
            country = "Czechia",
            country_code = "CZE",
            _virtual = true,
            _virtualSpecified = true,
            underage = "1",
            icon_path = "/icons/alpha.svg",
            sport = new sport { id = "od:sport:1" },
        };
        player[] players = [new() { id = "od:player:9001" }, new() { id = "not a urn" }, new() { id = "od:player:9002" }];
        var listed = new (Field Field, CultureInfo? Locale, object Value)[]
        {
            (CompetitorName, En, "Team Alpha"),
            (CompetitorAbbreviation, En, "TA"),
            (Country, En, "Czechia"),
            (CountryCode, null, "CZE"),
            (Virtual, null, true),
            (Underage, null, 1),
        };
        AssertWrites(
            CompetitorProfile,
            [
                .. listed,
                (IconPath, null, "/icons/alpha.svg"),
                (CompetitorSports, null, "od:sport:1"),
                (Players, null, "od:player:9001 od:player:9002"),
            ],
            ProfileWrites.Competitor(team, players, En));
        AssertWrites(TeamListed, listed, ProfileWrites.ListedTeam(team, En));
    }

    [Fact]
    public void ACompetitorSaysNothingOfWhatItsResponseLeavesOut()
    {
        var bare = new teamExtended { id = "od:competitor:47214", name = "Team Alpha", underage = "no number" };
        AssertWrites(CompetitorProfile, [(CompetitorName, En, "Team Alpha")], ProfileWrites.Competitor(bare, null, En));
    }

    [Fact]
    public void OnlyThePlayersOwnProfileWritesItsUnderage()
    {
        var player = new player
        {
            id = "od:player:9001",
            name = "Player One",
            full_name = "Player One Full",
            sport = "od:sport:1",
            underage = "0",
        };
        var listed = new (Field Field, CultureInfo? Locale, object Value)[]
        {
            (PlayerName, En, "Player One"),
            (FullName, En, "Player One Full"),
            (PlayerSport, null, "od:sport:1"),
        };
        AssertWrites(PlayerProfile, [.. listed, (PlayerUnderage, null, 0)], ProfileWrites.Player(player, En));
        AssertWrites(PlayerListed, listed, ProfileWrites.ListedPlayer(player, En));
    }

    [Fact]
    public void ATournamentInfoWritesEveryFieldAndAListingAllButTheIcon()
    {
        var tournament = new tournamentExtended
        {
            id = "od:tournament:1042",
            name = "Test Tournament",
            abbreviation = "TT",
            risk_tier = 3,
            scheduled = new DateTime(2026, 8, 26, 18, 0, 0),
            scheduledSpecified = true,
            scheduled_end = new DateTime(2026, 8, 27, 18, 0, 0),
            scheduled_endSpecified = true,
            tournament_length = new tournamentLength
            {
                start_date = new DateTime(2026, 8, 25),
                start_dateSpecified = true,
                end_date = new DateTime(2026, 8, 28),
                end_dateSpecified = true,
            },
            icon_path = "/icons/tt.svg",
            sport = new sport { id = "od:sport:1" },
        };
        var competitors = new competitors();
        competitors.competitor.Add(new team { id = "od:competitor:47214" });
        competitors.competitor.Add(new team { id = "od:competitor:47215" });
        var listed = new (Field Field, CultureInfo? Locale, object Value)[]
        {
            (TournamentName, En, "Test Tournament"),
            (TournamentAbbreviation, En, "TT"),
            (TournamentSportId, null, "od:sport:1"),
            (TournamentScheduled, null, new DateTime(2026, 8, 26, 18, 0, 0)),
            (TournamentScheduledEnd, null, new DateTime(2026, 8, 27, 18, 0, 0)),
            (StartDate, null, new DateTime(2026, 8, 25)),
            (EndDate, null, new DateTime(2026, 8, 28)),
            (RiskTier, null, 3),
            (TournamentCompetitors, null, "od:competitor:47214 od:competitor:47215"),
        };
        AssertWrites(
            TournamentInfo,
            [.. listed, (TournamentIconPath, null, "/icons/tt.svg")],
            ProfileWrites.TournamentInfo(tournament, competitors, En));
        AssertWrites(
            TournamentListed, listed, ProfileWrites.Tournament(TournamentListed, tournament, competitors, En));
    }

    [Fact]
    public void TheSportListWritesTheIconAndAListingDoesNot()
    {
        var sport = new sportExtended { id = "od:sport:2", name = "Sport", abbreviation = "S", icon_path = "/icons/s.svg" };
        var listed = new (Field Field, CultureInfo? Locale, object Value)[]
        {
            (SportName, En, "Sport"),
            (SportAbbreviation, En, "S"),
        };
        AssertWrites(SportList, [.. listed, (SportIconPath, null, "/icons/s.svg")], ProfileWrites.Sport(sport, En));
        AssertWrites(SportListed, listed, ProfileWrites.ListedSport(sport, En));
    }

    [Fact]
    public void ABareTournamentPutsOnlyWhatItHas()
    {
        var bare = new tournamentExtended { id = "od:tournament:1042", name = "Bare" };
        AssertWrites(
            TournamentInfo,
            [(TournamentName, En, "Bare"), (RiskTier, null, 0)],
            ProfileWrites.TournamentInfo(bare, null, En));
    }

    [Fact]
    public void EveryTimeATournamentWritesIsUtc()
    {
        var tournament = new tournamentExtended
        {
            id = "od:tournament:1042",
            name = "Test Tournament",
            scheduled = new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Unspecified),
            scheduledSpecified = true,
            scheduled_end = new DateTime(2026, 8, 27, 18, 0, 0, DateTimeKind.Unspecified),
            scheduled_endSpecified = true,
            tournament_length = new tournamentLength
            {
                start_date = new DateTime(2026, 8, 25, 0, 0, 0, DateTimeKind.Unspecified),
                start_dateSpecified = true,
                end_date = new DateTime(2026, 8, 28, 0, 0, 0, DateTimeKind.Unspecified),
                end_dateSpecified = true,
            },
        };
        var write = ProfileWrites.TournamentInfo(tournament, null, En);
        AssertUtc(write, TournamentScheduled, new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc));
        AssertUtc(write, TournamentScheduledEnd, new DateTime(2026, 8, 27, 18, 0, 0, DateTimeKind.Utc));
        AssertUtc(write, StartDate, new DateTime(2026, 8, 25, 0, 0, 0, DateTimeKind.Utc));
        AssertUtc(write, EndDate, new DateTime(2026, 8, 28, 0, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void ATournamentTimeWithAnOffsetIsConvertedToUtc()
    {
        var offset = XmlConvert.ToDateTime("2026-08-26T18:00:00+02:00", XmlDateTimeSerializationMode.RoundtripKind);
        var tournament = new tournamentExtended
        {
            id = "od:tournament:1042",
            name = "Test Tournament",
            scheduled = offset,
            scheduledSpecified = true,
        };
        var write = ProfileWrites.TournamentInfo(tournament, null, En);
        AssertUtc(write, TournamentScheduled, new DateTime(2026, 8, 26, 16, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void ACompetitorKeepsItsLocalizedFieldsPerLanguageAndItsSharedFieldsForBoth()
    {
        var cache = Cache();
        var key = new URN("od:competitor:47214");
        var en = new teamExtended
        {
            id = key.ToString(),
            name = "Team Alpha",
            abbreviation = "TA",
            country = "Czechia",
            country_code = "CZE",
            underage = "0",
        };
        var de = new teamExtended
        {
            id = key.ToString(),
            name = "Team Alpha DE",
            abbreviation = "TA DE",
            country = "Tschechien",
            country_code = "DEU",
            underage = "1",
        };
        Assert.True(cache.WriteAuthoritative(key, ProfileWrites.Competitor(en, null, En), cache.Stamp(key)));
        Assert.True(cache.WriteAuthoritative(key, ProfileWrites.Competitor(de, null, De), cache.Stamp(key)));
        var entry = cache.Get(key)!;
        Assert.Equal("Team Alpha", entry.Get(CompetitorName, En));
        Assert.Equal("Team Alpha DE", entry.Get(CompetitorName, De));
        Assert.Equal("TA", entry.Get(CompetitorAbbreviation, En));
        Assert.Equal("TA DE", entry.Get(CompetitorAbbreviation, De));
        Assert.Equal("Czechia", entry.Get(Country, En));
        Assert.Equal("Tschechien", entry.Get(Country, De));
        Assert.Equal("DEU", entry.Get(CountryCode, En));
        Assert.Equal("DEU", entry.Get(CountryCode, De));
        Assert.Equal(1, entry.Get(Underage, En));
        Assert.Equal(1, entry.Get(Underage, De));
    }

    [Fact]
    public void APlayerKeepsItsLocalizedFieldsPerLanguageAndItsSharedFieldsForBoth()
    {
        var cache = Cache();
        var key = new URN("od:player:9001");
        var en = new player
        {
            id = key.ToString(),
            name = "Player One",
            full_name = "Player One Full",
            sport = "od:sport:1",
            underage = "0",
        };
        var de = new player
        {
            id = key.ToString(),
            name = "Spieler Eins",
            full_name = "Spieler Eins Voll",
            sport = "od:sport:2",
            underage = "1",
        };
        Assert.True(cache.WriteAuthoritative(key, ProfileWrites.Player(en, En), cache.Stamp(key)));
        Assert.True(cache.WriteAuthoritative(key, ProfileWrites.Player(de, De), cache.Stamp(key)));
        var entry = cache.Get(key)!;
        Assert.Equal("Player One", entry.Get(PlayerName, En));
        Assert.Equal("Spieler Eins", entry.Get(PlayerName, De));
        Assert.Equal("Player One Full", entry.Get(FullName, En));
        Assert.Equal("Spieler Eins Voll", entry.Get(FullName, De));
        Assert.Equal("od:sport:2", entry.Get(PlayerSport, En));
        Assert.Equal("od:sport:2", entry.Get(PlayerSport, De));
        Assert.Equal(1, entry.Get(PlayerUnderage, En));
        Assert.Equal(1, entry.Get(PlayerUnderage, De));
    }

    [Fact]
    public void ATournamentKeepsItsLocalizedFieldsPerLanguageAndItsSharedFieldsForBoth()
    {
        var cache = Cache();
        var key = new URN("od:tournament:1042");
        var en = new tournamentExtended
        {
            id = key.ToString(),
            name = "Test Tournament",
            abbreviation = "TT",
            risk_tier = 1,
            sport = new sport { id = "od:sport:1" },
        };
        var de = new tournamentExtended
        {
            id = key.ToString(),
            name = "Testturnier",
            abbreviation = "TT DE",
            risk_tier = 2,
            sport = new sport { id = "od:sport:2" },
        };
        Assert.True(cache.WriteAuthoritative(key, ProfileWrites.TournamentInfo(en, null, En), cache.Stamp(key)));
        Assert.True(cache.WriteAuthoritative(key, ProfileWrites.TournamentInfo(de, null, De), cache.Stamp(key)));
        var entry = cache.Get(key)!;
        Assert.Equal("Test Tournament", entry.Get(TournamentName, En));
        Assert.Equal("Testturnier", entry.Get(TournamentName, De));
        Assert.Equal("TT", entry.Get(TournamentAbbreviation, En));
        Assert.Equal("TT DE", entry.Get(TournamentAbbreviation, De));
        Assert.Equal(new URN("od:sport:2"), entry.Get(TournamentSportId, En));
        Assert.Equal(new URN("od:sport:2"), entry.Get(TournamentSportId, De));
        Assert.Equal(2, entry.Get(RiskTier, En));
        Assert.Equal(2, entry.Get(RiskTier, De));
    }

    [Fact]
    public void ASportKeepsItsLocalizedFieldsPerLanguageAndItsSharedFieldsForBoth()
    {
        var cache = Cache();
        var key = new URN("od:sport:1");
        var en = new sportExtended
        {
            id = key.ToString(),
            name = "Sport",
            abbreviation = "S",
            icon_path = "/icons/s-en.svg",
        };
        var de = new sportExtended
        {
            id = key.ToString(),
            name = "Sport DE",
            abbreviation = "S DE",
            icon_path = "/icons/s-de.svg",
        };
        Assert.True(cache.WriteAuthoritative(key, ProfileWrites.Sport(en, En), cache.Stamp(key)));
        Assert.True(cache.WriteAuthoritative(key, ProfileWrites.Sport(de, De), cache.Stamp(key)));
        var entry = cache.Get(key)!;
        Assert.Equal("Sport", entry.Get(SportName, En));
        Assert.Equal("Sport DE", entry.Get(SportName, De));
        Assert.Equal("S", entry.Get(SportAbbreviation, En));
        Assert.Equal("S DE", entry.Get(SportAbbreviation, De));
        Assert.Equal("/icons/s-de.svg", entry.Get(SportIconPath, En));
        Assert.Equal("/icons/s-de.svg", entry.Get(SportIconPath, De));
    }

    private static EntityCache<URN> Cache() =>
        new("profile", 10, TimeSpan.FromHours(24), TimeSpan.FromMinutes(1), FeedClock.Of(new SplitClock()));

    private static void AssertUtc(Write write, Field<DateTime?> field, DateTime expected)
    {
        var time = (DateTime?)write.Values()[field.Slot(null)];
        Assert.Equal(DateTimeKind.Utc, time!.Value.Kind);
        Assert.Equal(expected, time.Value);
    }

    private static void AssertWrites(
        Endpoint endpoint,
        IEnumerable<(Field Field, CultureInfo? Locale, object Value)> expected,
        Write write)
    {
        Assert.Same(endpoint, write.Endpoint());
        Assert.Equal(
            expected.ToDictionary(item => item.Field.Slot(item.Locale), item => Text(item.Value)),
            write.Values().ToDictionary(item => item.Key, item => Text(item.Value)));
    }

    private static string Text(object value) => value switch
    {
        IEnumerable<URN> ids => string.Join(' ', ids),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()!,
    };

    private static teamExtended Team(string? sportId) => new()
    {
        id = "od:competitor:47214",
        name = "Team Alpha",
        abbreviation = "TA",
        underage = "0",
        sport = sportId is null ? null : new sport { id = sportId, name = "Sport", abbreviation = "S" },
    };

    private static IReadOnlyList<URN>? SportsOf(Write write) =>
        (IReadOnlyList<URN>?)write.Values().GetValueOrDefault(CompetitorSports.Slot(null));
}
