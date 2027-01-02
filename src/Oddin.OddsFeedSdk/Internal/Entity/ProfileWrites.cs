using System.Collections.Immutable;
using System.Globalization;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using static Oddin.OddsFeedSdk.Internal.Entity.ProfileFields;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// What the API's responses say about competitors, players, tournaments and sports, as writes to
/// their caches. As for a match, a value left out keeps what it had, unless the endpoint is the
/// field's authoritative one and always sends it.
/// </summary>
internal static class ProfileWrites
{
    /// <summary>A competitor profile's competitor; <c>players</c> is null when the profile had no list.</summary>
    internal static Write Competitor(API.Models.teamExtended team, IReadOnlyList<API.Models.player>? players, CultureInfo locale)
    {
        Write write = Team(Write.From(CompetitorProfile, locale), team).Put(IconPath, team.icon_path);
        write = write.Put(Players, players is null ? null : Ids(players.Select(player => player.id)));
        return write.Put(
            CompetitorSports,
            CompetitorSportsOf(team) is { } sports ? (IReadOnlyList<URN>)sports : null);
    }

    /// <summary>A competitor as a match, a tournament or a schedule lists it.</summary>
    internal static Write ListedTeam(API.Models.team team, CultureInfo locale) =>
        Team(Write.From(TeamListed, locale), team);

    /// <summary>A player profile's player.</summary>
    internal static Write Player(API.Models.player player, CultureInfo locale) =>
        Player(Write.From(PlayerProfile, locale), player).Put(PlayerUnderage, UnderageOf(player.underage));

    /// <summary>
    /// A player a competitor profile lists. Its underage is left out: as in the Java SDK, only the
    /// player's own profile says it, so the list neither sets it nor keeps it set.
    /// </summary>
    internal static Write ListedPlayer(API.Models.player player, CultureInfo locale) =>
        Player(Write.From(PlayerListed, locale), player);

    /// <summary>
    /// A tournament, from its info or as listed. The competitors are its info's: those of the
    /// tournament element, or, when the info sends none there, the info's own list.
    /// </summary>
    internal static Write Tournament(
        Endpoint endpoint,
        API.Models.tournament tournament,
        API.Models.competitors? competitors,
        CultureInfo locale)
    {
        var length = tournament.tournament_length;
        var sport = tournament.sport;
        return Write.From(endpoint, locale)
            .Put(TournamentName, tournament.name)
            .Put(TournamentAbbreviation, tournament.abbreviation)
            .Put(TournamentSportId, sport is null ? null : ApiValues.Urn(sport.id))
            .Put(TournamentScheduled, ApiValues.Time(tournament.scheduled, tournament.scheduledSpecified))
            .Put(TournamentScheduledEnd, ApiValues.Time(tournament.scheduled_end, tournament.scheduled_endSpecified))
            .Put(StartDate, length is null ? null : ApiValues.Time(length.start_date, length.start_dateSpecified))
            .Put(EndDate, length is null ? null : ApiValues.Time(length.end_date, length.end_dateSpecified))
            .Put(RiskTier, tournament.risk_tier)
            .Put(
                TournamentCompetitors,
                competitors is null
                    ? null
                    : Ids(competitors.competitor.Select(competitor => competitor.id)));
    }

    /// <summary>A tournament's info: the tournament as the other responses have it, and the icon only it sends.</summary>
    internal static Write TournamentInfo(
        API.Models.tournamentExtended tournament,
        API.Models.competitors? competitors,
        CultureInfo locale) =>
        Tournament(ProfileFields.TournamentInfo, tournament, competitors, locale)
            .Put(TournamentIconPath, tournament.icon_path);

    /// <summary>A sport, from the sport list.</summary>
    internal static Write Sport(API.Models.sportExtended sport, CultureInfo locale) =>
        ListedSport(Write.From(SportList, locale), sport).Put(SportIconPath, sport.icon_path);

    /// <summary>A sport as a tournament or a profile names it.</summary>
    internal static Write ListedSport(API.Models.sport sport, CultureInfo locale) =>
        ListedSport(Write.From(SportListed, locale), sport);

    /// <summary>
    /// A sport's tournaments, each once, in the order the API sent them. The old SDK's cache, the Go
    /// SDK's and the .NET SDK drop a repeat too.
    /// </summary>
    internal static Write SportTournaments(IEnumerable<API.Models.tournament> tournaments, CultureInfo locale)
    {
        var ids = Ids(tournaments.Select(tournament => tournament.id));
        IReadOnlyList<URN> distinct = ids.Distinct().ToImmutableArray();
        return Write.From(SportTournamentList, locale).Put(ProfileFields.SportTournaments, distinct);
    }

    private static Write Team(Write write, API.Models.team team) =>
        write.Put(CompetitorName, team.name)
            .Put(CompetitorAbbreviation, team.abbreviation)
            .Put(Country, team.country)
            .Put(CountryCode, team.country_code)
            .Put(Virtual, Specified(team._virtual, team._virtualSpecified))
            .Put(Underage, UnderageOf(team.underage));

    private static Write Player(Write write, API.Models.player player) =>
        write.Put(PlayerName, player.name)
            .Put(FullName, player.full_name)
            .Put(PlayerSport, player.sport);

    private static Write ListedSport(Write write, API.Models.sport sport) =>
        write.Put(SportName, sport.name).Put(SportAbbreviation, sport.abbreviation);

    private static ImmutableArray<URN>? CompetitorSportsOf(API.Models.teamExtended team)
    {
        if (team.sport is null)
        {
            return null;
        }

        return Ids([team.sport.id]);
    }

    /// <summary>The ids that are URNs, in their order.</summary>
    private static ImmutableArray<URN> Ids(IEnumerable<string?> ids)
    {
        var urns = ImmutableArray.CreateBuilder<URN>();
        foreach (var id in ids)
        {
            URN? urn = ApiValues.Urn(id);
            if (urn is not null)
            {
                urns.Add(urn);
            }
        }

        return urns.ToImmutable();
    }

    private static int? UnderageOf(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : null;

    private static bool? Specified(bool value, bool specified) => specified ? value : null;
}
