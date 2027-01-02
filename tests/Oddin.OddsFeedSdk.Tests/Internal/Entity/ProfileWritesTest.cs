using System.Globalization;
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
