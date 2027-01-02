using System.Globalization;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Managers.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// The client's <see cref="ISportDataProvider"/>: the entities by id, the sports with their
/// tournaments, and the schedules, over the caches. An entity it returns loads nothing until a
/// getter is called, as in 0.0.x; a list loads what it needs to know its members - the sport list, a
/// sport's tournament list, a schedule - and what a schedule says of its matches fills the caches.
///
/// <para>A method that cannot load what it needs follows the exception strategy, as an entity's
/// getters do: <c>THROW</c> throws, <c>CATCH</c> returns null. What is thrown is what 0.0.x threw:
/// the API's own exception for a list the API is asked for directly, such as a schedule or a sport's
/// available tournaments, and an <see cref="ItemNotFoundException"/> for a list built from the
/// caches. The sports and the active tournaments keep 0.0.x's answer to an outage, an empty list
/// under either strategy, and a sport whose tournaments cannot be loaded is left out of the active
/// ones under <c>CATCH</c>. Every list is a new one, the caller's own.</para>
///
/// <para>Safe for concurrent use.</para>
/// </summary>
internal sealed partial class SportDataProvider : ISportDataProvider, IAsyncSportDataProvider
{
    private readonly Entities _entities;
    private readonly ApiClient _client;
    private readonly CultureInfo _defaultLocale;
    private readonly ILogger _logger;

    internal SportDataProvider(Entities entities, ApiClient client, CultureInfo defaultLocale, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(entities);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(defaultLocale);
        ArgumentNullException.ThrowIfNull(logger);
        _entities = entities;
        _client = client;
        _defaultLocale = defaultLocale;
        _logger = logger;
    }

    Task<IEnumerable<ISport>> ISportDataProvider.GetSportsAsync(CultureInfo? culture) =>
        SportsCoreAsync(culture, CancellationToken.None).AsTask();

    Task<IEnumerable<ISport>> IAsyncSportDataProvider.GetSportsAsync(
        CultureInfo? culture,
        CancellationToken cancellationToken) =>
        SportsCoreAsync(culture, cancellationToken).AsTask();

    /// <summary>
    /// The sports of the sport list in <paramref name="culture"/>, in its order; none when the list
    /// cannot be loaded, under either strategy, as in 0.0.x.
    /// </summary>
    private async ValueTask<IEnumerable<ISport>> SportsCoreAsync(CultureInfo? culture, CancellationToken cancellation)
    {
        CultureInfo locale = culture ?? _defaultLocale;
        IReadOnlyList<URN> ids = await SportsOrNoneAsync(locale, cancellation).ConfigureAwait(false);
        var sports = new List<ISport>(ids.Count);
        foreach (URN id in ids)
        {
            sports.Add(_entities.Sport(id, [locale]));
        }

        return sports;
    }

    Task<ISport?> ISportDataProvider.GetSportAsync(URN id, CultureInfo? culture)
    {
        ArgumentNullException.ThrowIfNull(id);
        return SportCoreAsync(id, culture, CancellationToken.None).AsTask();
    }

    Task<ISport?> IAsyncSportDataProvider.GetSportAsync(
        URN id,
        CultureInfo? culture,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        return SportCoreAsync(id, culture, cancellationToken).AsTask();
    }

    /// <summary>A sport the sport list names; one only a tournament or a competitor named is not found.</summary>
    private async ValueTask<ISport?> SportCoreAsync(URN id, CultureInfo? culture, CancellationToken cancellation)
    {
        CultureInfo locale = culture ?? _defaultLocale;
        return await _entities.Strategy.QuietlyAsync<ISport>(
            async () =>
            {
                IReadOnlyList<URN> ids = await _entities.Profiles.SportsAsync(locale, cancellation: cancellation)
                    .ConfigureAwait(false);
                return ids.Contains(id) ? _entities.ListedSport(id, [locale]) : null;
            },
            "sport",
            id).ConfigureAwait(false);
    }

    public IEnumerable<ITournament> GetActiveTournaments(CultureInfo? culture = null) =>
        Blocking.Wait(ActiveTournamentsCoreAsync(culture, CancellationToken.None));

    public Task<IEnumerable<ITournament>> GetActiveTournamentsAsync(
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default) =>
        ActiveTournamentsCoreAsync(culture, cancellationToken).AsTask();

    /// <summary>
    /// The tournaments of every sport, each sport's list loaded side by side. As in 0.0.x, never null:
    /// none when the sport list cannot be loaded, under either strategy; a sport whose tournaments
    /// cannot be loaded fails it under <c>THROW</c>, and is left out under <c>CATCH</c>. Each
    /// tournament id once, the first sport's, as in 1.1.39.
    /// </summary>
    private async ValueTask<IEnumerable<ITournament>> ActiveTournamentsCoreAsync(
        CultureInfo? culture,
        CancellationToken cancellation)
    {
        CultureInfo locale = culture ?? _defaultLocale;
        List<ITournament>? active = await _entities.Strategy
            .ReadAsync(
                async () =>
                {
                    IReadOnlyList<URN> sports = await SportsOrNoneAsync(locale, cancellation).ConfigureAwait(false);
                    IReadOnlyList<List<ITournament>> perSport = await _entities.EachAsync(
                        sports,
                        async (sport, token) =>
                        {
                            List<ITournament>? ofSport = await _entities.Strategy
                                .ReadAsync(
                                    async () => await TournamentsOfAsync(sport, locale, token).ConfigureAwait(false),
                                    "sport",
                                    sport)
                                .ConfigureAwait(false);
                            return ofSport ?? new List<ITournament>();
                        },
                        cancellation).ConfigureAwait(false);
                    var tournaments = new List<ITournament>();
                    var seen = new HashSet<URN>();
                    foreach (List<ITournament> ofSport in perSport)
                    {
                        foreach (ITournament tournament in ofSport)
                        {
                            if (seen.Add(tournament.Id))
                            {
                                tournaments.Add(tournament);
                            }
                        }
                    }

                    return tournaments;
                },
                "active tournaments",
                locale)
            .ConfigureAwait(false);
        return active ?? new List<ITournament>();
    }

    public IEnumerable<ITournament> GetActiveTournaments(string name, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Blocking.Wait(ActiveTournamentsCoreAsync(name, culture, CancellationToken.None));
    }

    public Task<IEnumerable<ITournament>> GetActiveTournamentsAsync(
        string name,
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        return ActiveTournamentsCoreAsync(name, culture, cancellationToken).AsTask();
    }

    /// <summary>
    /// The tournaments of the sport with this name in <paramref name="culture"/>, whatever its case.
    /// As in 0.0.x, never null: none when the sport list has no such sport or cannot be loaded; under
    /// <c>THROW</c> a sport whose name or tournaments cannot be loaded fails with an
    /// <see cref="ItemNotFoundException"/> for that sport, and under <c>CATCH</c> none is returned.
    /// </summary>
    private async ValueTask<IEnumerable<ITournament>> ActiveTournamentsCoreAsync(
        string name,
        CultureInfo? culture,
        CancellationToken cancellation)
    {
        CultureInfo locale = culture ?? _defaultLocale;
        IReadOnlyList<URN> sports = await SportsOrNoneAsync(locale, cancellation).ConfigureAwait(false);
        var none = new List<ITournament>();
        foreach (URN sport in sports)
        {
            List<ITournament>? tournaments = await _entities.Strategy
                .ReadAsync(
                    async () =>
                    {
                        Entry entry = await _entities.Profiles.SportAsync(sport, locale, cancellation: cancellation)
                            .ConfigureAwait(false);
                        string? sportName = entry.Get(ProfileFields.SportName, locale);
                        if (!string.Equals(name, sportName, StringComparison.OrdinalIgnoreCase))
                        {
                            return none;
                        }

                        return await TournamentsOfAsync(sport, locale, cancellation).ConfigureAwait(false);
                    },
                    "active tournaments of " + Quoted.Short(name) + ", sport",
                    sport)
                .ConfigureAwait(false);
            if (tournaments is null)
            {
                return new List<ITournament>();
            }

            if (!ReferenceEquals(tournaments, none))
            {
                return tournaments;
            }
        }

        return new List<ITournament>();
    }

    public IEnumerable<ITournament>? GetAvailableTournaments(URN sportId, CultureInfo? culture)
    {
        ArgumentNullException.ThrowIfNull(sportId);
        return Blocking.Wait(AvailableTournamentsCoreAsync(sportId, culture, CancellationToken.None));
    }

    public Task<IEnumerable<ITournament>?> GetAvailableTournamentsAsync(
        URN sportId,
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sportId);
        return AvailableTournamentsCoreAsync(sportId, culture, cancellationToken).AsTask();
    }

    private async ValueTask<IEnumerable<ITournament>?> AvailableTournamentsCoreAsync(
        URN sportId,
        CultureInfo? culture,
        CancellationToken cancellation)
    {
        CultureInfo locale = culture ?? _defaultLocale;
        List<ITournament>? tournaments = await _entities.Strategy
            .CallAsync(
                async () => await TournamentsOfAsync(sportId, locale, cancellation).ConfigureAwait(false),
                "tournaments of sport " + Quoted.Short(sportId.ToString()),
                locale)
            .ConfigureAwait(false);
        return tournaments;
    }

    public IEnumerable<IMatch>? GetMatchesFor(DateTime dateTime, CultureInfo? culture = null) =>
        Blocking.Wait(MatchesForCoreAsync(dateTime, culture, CancellationToken.None));

    public Task<IEnumerable<IMatch>?> GetMatchesForAsync(
        DateTime dateTime,
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default) =>
        MatchesForCoreAsync(dateTime, culture, cancellationToken).AsTask();

    /// <summary>The matches scheduled on that day, as 0.0.x asked for them.</summary>
    private async ValueTask<IEnumerable<IMatch>?> MatchesForCoreAsync(
        DateTime dateTime,
        CultureInfo? culture,
        CancellationToken cancellation)
    {
        CultureInfo locale = culture ?? _defaultLocale;
        List<IMatch>? matches = await _entities.Strategy
            .CallAsync(
                async () => await ScheduledAsync(
                    locale,
                    token => _client.GetMatchesAsync(dateTime, locale, token),
                    cancellation).ConfigureAwait(false),
                "matches for " + DateOnly.FromDateTime(dateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                locale)
            .ConfigureAwait(false);
        return matches;
    }

    public IEnumerable<IMatch>? GetLiveMatches(CultureInfo? culture = null) =>
        Blocking.Wait(LiveMatchesCoreAsync(culture, CancellationToken.None));

    public Task<IEnumerable<IMatch>?> GetLiveMatchesAsync(
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default) =>
        LiveMatchesCoreAsync(culture, cancellationToken).AsTask();

    private async ValueTask<IEnumerable<IMatch>?> LiveMatchesCoreAsync(CultureInfo? culture, CancellationToken cancellation)
    {
        CultureInfo locale = culture ?? _defaultLocale;
        List<IMatch>? matches = await _entities.Strategy
            .CallAsync(
                async () => await ScheduledAsync(
                    locale,
                    token => _client.GetLiveMatchesAsync(locale, token),
                    cancellation).ConfigureAwait(false),
                "live matches",
                locale)
            .ConfigureAwait(false);
        return matches;
    }

    public IMatch GetMatch(URN id, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(id);
        CultureInfo locale = culture ?? _defaultLocale;
        return _entities.Match(id, [locale]);
    }

    public ICompetitor GetCompetitor(URN id, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(id);
        CultureInfo locale = culture ?? _defaultLocale;
        return _entities.Competitor(id, [locale]);
    }

    public IPlayer GetPlayer(URN id, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(id);
        CultureInfo locale = culture ?? _defaultLocale;
        return _entities.Player(id, [locale]);
    }

    public IEnumerable<IFixtureChange>? GetFixtureChanges(CultureInfo? culture = null) =>
        Blocking.Wait(FixtureChangesCoreAsync(culture, CancellationToken.None));

    public Task<IEnumerable<IFixtureChange>?> GetFixtureChangesAsync(
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default) =>
        FixtureChangesCoreAsync(culture, cancellationToken).AsTask();

    /// <summary>The changes the API lists; one without an id that is a URN, or without its time, is left out.</summary>
    private async ValueTask<IEnumerable<IFixtureChange>?> FixtureChangesCoreAsync(
        CultureInfo? culture,
        CancellationToken cancellation)
    {
        CultureInfo locale = culture ?? _defaultLocale;
        List<IFixtureChange>? changes = await _entities.Strategy
            .CallAsync(
                async () =>
                {
                    fixtureChangesEndpoint response = await _client.GetFixtureChangesAsync(locale, cancellation)
                        .ConfigureAwait(false);
                    var list = new List<IFixtureChange>();
                    foreach (fixtureChange change in response.fixture_change)
                    {
                        URN? id = ApiValues.Urn(change.sport_event_id);
                        bool timed = DateOnly.FromDateTime(change.update_time) != DateOnly.MinValue;
                        DateTime? at = ApiValues.Time(change.update_time, timed);
                        if (id is not null && at is not null)
                        {
                            list.Add(new Change(id, at.Value));
                        }
                    }

                    return list;
                },
                "fixture changes",
                locale)
            .ConfigureAwait(false);
        return changes;
    }

    public IEnumerable<IMatch>? GetListOfMatches(int startIndex, int limit, CultureInfo? culture = null)
    {
        CheckPage(startIndex, limit);
        return Blocking.Wait(ListOfMatchesCoreAsync(startIndex, limit, culture, CancellationToken.None));
    }

    public Task<IEnumerable<IMatch>?> GetListOfMatchesAsync(
        int startIndex,
        int limit,
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default)
    {
        CheckPage(startIndex, limit);
        return ListOfMatchesCoreAsync(startIndex, limit, culture, cancellationToken).AsTask();
    }

    /// <summary>
    /// A page of the matches with prematch odds. Throws <see cref="ArgumentException"/> under either
    /// strategy, as in 0.0.x, unless <paramref name="startIndex"/> is 0 or more and
    /// <paramref name="limit"/> 1 to 1000.
    /// </summary>
    private static void CheckPage(int startIndex, int limit)
    {
        if (startIndex < 0)
            throw new ArgumentException("Requires startIndex >= 0", nameof(startIndex));
        if (limit is < 1 or > 1000)
            throw new ArgumentException("Requires limit <= 1000 && limit >= 1", nameof(limit));
    }

    private async ValueTask<IEnumerable<IMatch>?> ListOfMatchesCoreAsync(
        int startIndex,
        int limit,
        CultureInfo? culture,
        CancellationToken cancellation)
    {
        CultureInfo locale = culture ?? _defaultLocale;
        List<IMatch>? matches = await _entities.Strategy
            .CallAsync(
                async () => await ScheduledAsync(
                    locale,
                    token => _client.GetScheduleAsync(startIndex, limit, locale, token),
                    cancellation).ConfigureAwait(false),
                "list of matches",
                locale)
            .ConfigureAwait(false);
        return matches;
    }

    /// <summary>
    /// The matches of a schedule, in its order. What it says of each fills the caches, given way to
    /// any change since it was asked for; a match with an id that is not a URN is left out.
    /// </summary>
    private async ValueTask<List<IMatch>> ScheduledAsync(
        CultureInfo locale,
        Func<CancellationToken, Task<scheduleEndpoint>> fetch,
        CancellationToken cancellation)
    {
        IReadOnlyList<URN> ids = await _entities.Matches.ScheduleAsync(fetch, locale, cancellation)
            .ConfigureAwait(false);
        var matches = new List<IMatch>(ids.Count);
        foreach (URN id in ids)
        {
            matches.Add(_entities.Match(id, [locale]));
        }

        return matches;
    }

    /// <summary>Drops what is cached of the match and of its fixture; the next read loads them again.</summary>
    public void DeleteMatchFromCache(URN id)
    {
        ArgumentNullException.ThrowIfNull(id);
        _entities.Matches.Clear(id);
    }

    public void DeleteTournamentFromCache(URN id)
    {
        ArgumentNullException.ThrowIfNull(id);
        _entities.Profiles.ClearTournament(id);
    }

    public void DeleteCompetitorFromCache(URN id)
    {
        ArgumentNullException.ThrowIfNull(id);
        _entities.Profiles.ClearCompetitor(id);
    }

    public void DeletePlayerFromCache(URN id)
    {
        ArgumentNullException.ThrowIfNull(id);
        _entities.Profiles.ClearPlayer(id);
    }

    /// <summary>The sport list in <paramref name="locale"/>; none when it cannot be loaded, as 0.0.x answered then.</summary>
    private async ValueTask<IReadOnlyList<URN>> SportsOrNoneAsync(CultureInfo locale, CancellationToken cancellation)
    {
        try
        {
            return await _entities.Profiles.SportsAsync(locale, cancellation: cancellation).ConfigureAwait(false);
        }
        catch (Exception failed) when (Strategy.Decides(failed))
        {
            LogSportsNotLoaded(_logger, locale.Name, failed);
            return [];
        }
    }

    /// <summary>The tournaments of the sport's own list in <paramref name="locale"/>.</summary>
    private async ValueTask<List<ITournament>> TournamentsOfAsync(
        URN sport,
        CultureInfo locale,
        CancellationToken cancellation)
    {
        Entry entry = await _entities.Profiles.SportTournamentsAsync(sport, locale, cancellation: cancellation)
            .ConfigureAwait(false);
        IReadOnlyList<URN>? ids = Entities.Found(entry, ProfileFields.SportTournamentList, locale, "sport " + sport)
            .Get(ProfileFields.SportTournaments, null);
        var tournaments = new List<ITournament>();
        if (ids is not null)
        {
            foreach (URN id in ids)
            {
                tournaments.Add(_entities.Tournament(id, sport, [locale]));
            }
        }

        return tournaments;
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "The sports in {Locale} could not be loaded; none, as in 0.0.x")]
    private static partial void LogSportsNotLoaded(ILogger logger, string locale, Exception? exception);

    /// <summary>A fixture change as the API lists it.</summary>
    private sealed record Change(URN SportEventId, DateTime UpdateTime) : IFixtureChange;
}
