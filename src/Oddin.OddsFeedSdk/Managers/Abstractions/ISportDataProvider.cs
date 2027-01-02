using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Managers.Abstractions;

/// <summary>Provides the sports data of the feed.</summary>
public interface ISportDataProvider
{
    /// <summary>The sports of the feed in the given culture.</summary>
    Task<IEnumerable<ISport>> GetSportsAsync(CultureInfo? culture = null);

    /// <summary>The sport with the given id in the given culture.</summary>
    Task<ISport?> GetSportAsync(URN id, CultureInfo? culture = null);

    /// <summary>The active tournaments of the feed in the given culture.</summary>
    IEnumerable<ITournament> GetActiveTournaments(CultureInfo? culture = null);

    /// <summary>The active tournaments whose sport has the given name in the given culture.</summary>
    IEnumerable<ITournament> GetActiveTournaments(string name, CultureInfo? culture = null);

    /// <summary>The tournaments of the sport that are available in the given culture.</summary>
    IEnumerable<ITournament>? GetAvailableTournaments(URN sportId, CultureInfo? culture);

    /// <summary>The matches of the given day in the given culture.</summary>
    IEnumerable<IMatch>? GetMatchesFor(DateTime dateTime, CultureInfo? culture = null);

    /// <summary>The matches that are live in the given culture.</summary>
    IEnumerable<IMatch>? GetLiveMatches(CultureInfo? culture = null);

    /// <summary>The match with the given id in the given culture.</summary>
    IMatch GetMatch(URN id, CultureInfo? culture = null);

    /// <summary>The competitor with the given id in the given culture.</summary>
    ICompetitor GetCompetitor(URN id, CultureInfo? culture = null);

    /// <summary>The player with the given id in the given culture.</summary>
    IPlayer GetPlayer(URN id, CultureInfo? culture = null);

    /// <summary>The fixture changes in the given culture.</summary>
    IEnumerable<IFixtureChange>? GetFixtureChanges(CultureInfo? culture = null);

    /// <summary>A page of matches in the given culture.</summary>
    IEnumerable<IMatch>? GetListOfMatches(int startIndex, int limit, CultureInfo? culture = null);

    /// <summary>Removes the tournament with the given id from the cache.</summary>
    void DeleteTournamentFromCache(URN id);

    /// <summary>Removes the competitor with the given id from the cache.</summary>
    void DeleteCompetitorFromCache(URN id);

    /// <summary>Removes the player with the given id from the cache.</summary>
    void DeletePlayerFromCache(URN id);

    /// <summary>Removes the match with the given id from the cache.</summary>
    void DeleteMatchFromCache(URN id);
}
