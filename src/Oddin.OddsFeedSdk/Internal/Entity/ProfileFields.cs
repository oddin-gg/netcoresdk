using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// The fields of a competitor, a player, a tournament and a sport, and the endpoints that write
/// them, as <c>CACHE-FIELDS.md</c> has them. Where the schema sends a field whenever it exists, an
/// authoritative response that leaves it out clears it; every other field it leaves out is kept.
/// </summary>
internal static class ProfileFields
{
    // a competitor, by its profile
    internal static readonly Field<string> CompetitorName = Field<string>.Localized("competitor name");
    internal static readonly Field<string> CompetitorAbbreviation = Field<string>.Localized("competitor abbreviation");
    internal static readonly Field<string> Country = Field<string>.Localized("country");
    internal static readonly Field<string> CountryCode = Field<string>.Shared("country code");
    internal static readonly Field<bool?> Virtual = Field<bool?>.Shared("virtual");
    internal static readonly Field<int?> Underage = Field<int?>.Shared("underage");
    internal static readonly Field<string> IconPath = Field<string>.Shared("icon path");
    internal static readonly Field<IReadOnlyList<URN>> Players = Field<IReadOnlyList<URN>>.Shared("players");

    /// <summary>The sports the competitor's profile names; 1.1.39 only, Java has no such field.</summary>
    internal static readonly Field<IReadOnlyList<URN>> CompetitorSports =
        Field<IReadOnlyList<URN>>.Shared("competitor sports");

    /// <summary>The competitor profile: name, abbreviation, underage and the player list are always sent.</summary>
    internal static readonly Endpoint CompetitorProfile = new(
        "competitor profile",
        [
            CompetitorName,
            CompetitorAbbreviation,
            Country,
            CountryCode,
            Virtual,
            Underage,
            IconPath,
            Players,
            CompetitorSports,
        ],
        [CompetitorName, CompetitorAbbreviation, Underage, Players]);

    /// <summary>A competitor as a match, a tournament or a schedule lists it: it only fills.</summary>
    internal static readonly Endpoint TeamListed = new("competitor, as listed", [], []);

    // a player, by its profile
    internal static readonly Field<string> PlayerName = Field<string>.Localized("player name");
    internal static readonly Field<string> FullName = Field<string>.Localized("full name");

    /// <summary>The sport's id as the player profile sends it: per locale in the API, the same in every one.</summary>
    internal static readonly Field<string> PlayerSport = Field<string>.Shared("player sport");

    internal static readonly Field<int?> PlayerUnderage = Field<int?>.Shared("player underage");

    /// <summary>The player profile: the name and the sport are always sent.</summary>
    internal static readonly Endpoint PlayerProfile = new(
        "player profile",
        [PlayerName, FullName, PlayerSport, PlayerUnderage],
        [PlayerName, PlayerSport]);

    /// <summary>A player as a competitor profile lists it: it only fills.</summary>
    internal static readonly Endpoint PlayerListed = new("player, as listed", [], []);

    // a tournament, by its info
    internal static readonly Field<string> TournamentName = Field<string>.Localized("tournament name");
    internal static readonly Field<string> TournamentAbbreviation = Field<string>.Localized("tournament abbreviation");
    internal static readonly Field<URN> TournamentSportId = Field<URN>.Shared("tournament sport id");
    internal static readonly Field<DateTime?> TournamentScheduled = Field<DateTime?>.Shared("tournament scheduled time");
    internal static readonly Field<DateTime?> TournamentScheduledEnd =
        Field<DateTime?>.Shared("tournament scheduled end time");

    internal static readonly Field<DateTime?> StartDate = Field<DateTime?>.Shared("start date");
    internal static readonly Field<DateTime?> EndDate = Field<DateTime?>.Shared("end date");
    internal static readonly Field<int?> RiskTier = Field<int?>.Shared("risk tier");
    internal static readonly Field<string> TournamentIconPath = Field<string>.Shared("tournament icon path");
    internal static readonly Field<IReadOnlyList<URN>> TournamentCompetitors =
        Field<IReadOnlyList<URN>>.Shared("tournament competitors");

    /// <summary>
    /// The tournament info: name, sport and risk tier are always sent. The icon path is optional and
    /// only this response carries it, so a response without it keeps what an earlier one said.
    /// </summary>
    internal static readonly Endpoint TournamentInfo = new(
        "tournament info",
        [
            TournamentName,
            TournamentAbbreviation,
            TournamentSportId,
            TournamentScheduled,
            TournamentScheduledEnd,
            StartDate,
            EndDate,
            RiskTier,
            TournamentIconPath,
            TournamentCompetitors,
        ],
        [TournamentName, TournamentSportId, RiskTier]);

    /// <summary>A tournament as a sport's list or a match lists it: it only fills.</summary>
    internal static readonly Endpoint TournamentListed = new("tournament, as listed", [], []);

    // a sport, by the sport list and by its tournaments
    internal static readonly Field<string> SportName = Field<string>.Localized("sport name");
    internal static readonly Field<string> SportAbbreviation = Field<string>.Localized("sport abbreviation");
    internal static readonly Field<string> SportIconPath = Field<string>.Shared("sport icon path");
    internal static readonly Field<IReadOnlyList<URN>> SportTournaments =
        Field<IReadOnlyList<URN>>.Shared("sport tournaments");

    /// <summary>The sport list: everything it sends of a sport is always sent.</summary>
    internal static readonly Endpoint SportList = new(
        "sport list",
        [SportName, SportAbbreviation, SportIconPath],
        [SportName, SportAbbreviation, SportIconPath]);

    /// <summary>A sport's tournaments: the one source of its tournament list, none of which need be there.</summary>
    internal static readonly Endpoint SportTournamentList = new("sport tournaments", [SportTournaments], []);

    /// <summary>A sport as a tournament or a profile names it: it only fills.</summary>
    internal static readonly Endpoint SportListed = new("sport, as listed", [], []);
}
