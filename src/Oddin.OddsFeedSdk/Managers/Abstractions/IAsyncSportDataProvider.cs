using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Managers.Abstractions;

/// <summary>
/// The same values as <see cref="ISportDataProvider"/>, loaded without blocking a thread; an object the
/// SDK returns as <see cref="ISportDataProvider"/> can be cast to it.
/// </summary>
public interface IAsyncSportDataProvider
{
    /// <summary>The sports of the feed in the given culture.</summary>
    Task<IEnumerable<ISport>> GetSportsAsync(
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default);

    /// <summary>The sport with the given id in the given culture.</summary>
    Task<ISport?> GetSportAsync(
        URN id,
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default);

    /// <summary>The active tournaments of the feed in the given culture.</summary>
    Task<IEnumerable<ITournament>> GetActiveTournamentsAsync(
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default);

    /// <summary>The active tournaments whose sport has the given name in the given culture.</summary>
    Task<IEnumerable<ITournament>> GetActiveTournamentsAsync(
        string name,
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default);

    /// <summary>The tournaments of the sport that are available in the given culture.</summary>
    Task<IEnumerable<ITournament>?> GetAvailableTournamentsAsync(
        URN sportId,
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default);

    /// <summary>The matches of the given day in the given culture.</summary>
    Task<IEnumerable<IMatch>?> GetMatchesForAsync(
        DateTime dateTime,
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default);

    /// <summary>The matches that are live in the given culture.</summary>
    Task<IEnumerable<IMatch>?> GetLiveMatchesAsync(
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default);

    /// <summary>A page of matches in the given culture.</summary>
    Task<IEnumerable<IMatch>?> GetListOfMatchesAsync(
        int startIndex,
        int limit,
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default);

    /// <summary>The fixture changes in the given culture.</summary>
    Task<IEnumerable<IFixtureChange>?> GetFixtureChangesAsync(
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default);
}
