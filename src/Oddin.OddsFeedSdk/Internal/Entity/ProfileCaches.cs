using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.Internal.Rest;
using static Oddin.OddsFeedSdk.Internal.Entity.ProfileFields;
using Stamp = Oddin.OddsFeedSdk.Internal.Cache.Stamp;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// The competitor, player, tournament and sport caches, and the loaders that fill them from the API.
/// A read loads what is missing or out of date in its locale and waits for it, joining a load under
/// way.
///
/// <para>A competitor's profile is its authority, per locale; the players it lists fill the player
/// cache, and a player's own profile is the authority on it.</para>
///
/// <para>A tournament's info is its authority; the competitors and the sport it names only fill.</para>
///
/// <para>The sport list is loaded whole, per locale, and is the authority on every sport in it; a
/// sport's tournament list is loaded on its own.</para>
///
/// <para>What a match, a schedule or a tournament says of a competitor, a tournament or a sport only
/// fills, and gives way to an invalidation since it was fetched.</para>
///
/// <para>Safe for concurrent use.</para>
/// </summary>
internal sealed class ProfileCaches
{
    /// <summary>Tournaments and sports each, which no option sizes.</summary>
    internal const int Size = 10_000;

    /// <summary>
    /// How long a competitor, a player or a sport is fresh: in 1.1.x a competitor was kept 24 hours
    /// and a player 12; here a player is kept 24 hours, as in the Java SDK. 1.1.x kept the sport list
    /// for good and asked for a sport's tournaments on every call.
    /// </summary>
    internal static readonly TimeSpan ProfileAge = TimeSpan.FromHours(24);

    /// <summary>How long a tournament is fresh: 12 hours, as in 1.1.x and in the Java SDK.</summary>
    internal static readonly TimeSpan TournamentAge = TimeSpan.FromHours(12);

    private readonly ApiClient _client;
    private readonly FeedClock _clock;
    private readonly EntityCache<URN> _competitors;
    private readonly EntityCache<URN> _players;
    private readonly EntityCache<URN> _tournaments;
    private readonly EntityCache<URN> _sports;
    private readonly Loader<Key, bool> _competitorLoads;
    private readonly Loader<Key, bool> _playerLoads;
    private readonly Loader<Key, bool> _tournamentLoads;
    private readonly Loader<Key, bool> _sportTournamentLoads;
    private readonly Loader<CultureInfo, bool> _sportListLoads;

    /// <summary>The sports each locale's list named, and when it was loaded. Written under <see cref="_sportListGate"/>.</summary>
    private readonly ConcurrentDictionary<CultureInfo, SportList> _sportLists = new();
    private readonly Lock _sportListGate = new();

    /// <param name="client">the REST client the fetches call</param>
    /// <param name="sizes">how many competitors and players are cached</param>
    /// <param name="timeout">the HTTP client timeout, each load's deadline</param>
    /// <param name="clock">the feed's clock: every age and every duration here is read on its monotonic side</param>
    internal ProfileCaches(ApiClient client, CacheSizes sizes, TimeSpan timeout, FeedClock clock)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(sizes);
        ArgumentNullException.ThrowIfNull(clock);
        _client = client;
        _clock = clock;
        TimeSpan margin = FeedOptionDefaults.LoadMargin;
        TimeSpan longestFetch = timeout + margin;
        _competitors = new EntityCache<URN>("competitor", sizes.Competitors, ProfileAge, longestFetch, clock);
        _players = new EntityCache<URN>("player", sizes.Players, ProfileAge, longestFetch, clock);
        _tournaments = new EntityCache<URN>("tournament", Size, TournamentAge, longestFetch, clock);
        _sports = new EntityCache<URN>("sport", Size, ProfileAge, longestFetch, clock);
        _competitorLoads = new Loader<Key, bool>("competitor", FetchCompetitorAsync, timeout, margin, clock);
        _playerLoads = new Loader<Key, bool>("player", FetchPlayerAsync, timeout, margin, clock);
        _tournamentLoads = new Loader<Key, bool>("tournament", FetchTournamentAsync, timeout, margin, clock);
        _sportTournamentLoads =
            new Loader<Key, bool>("sport tournaments", FetchSportTournamentsAsync, timeout, margin, clock);
        _sportListLoads = new Loader<CultureInfo, bool>("sports", FetchSportListAsync, timeout, margin, clock);
    }

    /// <summary>The competitor as its profile in <paramref name="locale"/> describes it, loaded when missing or out of date.</summary>
    internal ValueTask<Entry> CompetitorAsync(
        URN id,
        CultureInfo locale,
        Deadline? within = null,
        CancellationToken cancellation = default) =>
        ReadAsync(_competitors, id, CompetitorProfile, locale, _competitorLoads, new Key(id, locale), _clock, within, cancellation);

    /// <summary>The player as its profile in <paramref name="locale"/> describes it, loaded when missing or out of date.</summary>
    internal ValueTask<Entry> PlayerAsync(
        URN id,
        CultureInfo locale,
        Deadline? within = null,
        CancellationToken cancellation = default) =>
        ReadAsync(_players, id, PlayerProfile, locale, _playerLoads, new Key(id, locale), _clock, within, cancellation);

    /// <summary>The tournament as its info in <paramref name="locale"/> describes it, loaded when missing or out of date.</summary>
    internal ValueTask<Entry> TournamentAsync(
        URN id,
        CultureInfo locale,
        Deadline? within = null,
        CancellationToken cancellation = default) =>
        ReadAsync(_tournaments, id, ProfileFields.TournamentInfo, locale, _tournamentLoads, new Key(id, locale), _clock, within, cancellation);

    /// <summary>
    /// The sport as the sport list in <paramref name="locale"/> describes it, the list loaded when out of date -
    /// or when it names the sport and the sport's own entry is gone or out of date, which the size
    /// bound or a clear under way can leave behind a list still fresh.
    /// </summary>
    internal async ValueTask<Entry> SportAsync(
        URN id,
        CultureInfo locale,
        Deadline? within = null,
        CancellationToken cancellation = default)
    {
        Entry entry = EntryOf(_sports, id);
        // twice at most: a read just after a clear can join a load from before it, which writes nothing
        for (int tries = 0; tries < 2 && !SportFresh(id, entry, locale); tries++)
        {
            Held<bool> fresh = (out bool value) =>
            {
                value = true;
                return SportFresh(id, EntryOf(_sports, id), locale);
            };
            await _sportListLoads.LoadAsync(locale, within, fresh, cancellation).ConfigureAwait(false);
            entry = EntryOf(_sports, id);
        }

        return entry;
    }

    /// <summary>The sports the list in <paramref name="locale"/> names, in its order, the list loaded when out of date.</summary>
    internal async ValueTask<IReadOnlyList<URN>> SportsAsync(
        CultureInfo locale,
        Deadline? within = null,
        CancellationToken cancellation = default)
    {
        SportList? list = FreshList(locale);
        for (int tries = 0; tries < 2 && list is null; tries++)
        {
            Held<bool> fresh = (out bool value) =>
            {
                value = true;
                return FreshList(locale) is not null;
            };
            await _sportListLoads.LoadAsync(locale, within, fresh, cancellation).ConfigureAwait(false);
            list = FreshList(locale);
        }

        return list?.Ids ?? [];
    }

    /// <summary>The sport with its tournament list in <paramref name="locale"/>, loaded when missing or out of date.</summary>
    internal ValueTask<Entry> SportTournamentsAsync(
        URN sportId,
        CultureInfo locale,
        Deadline? within = null,
        CancellationToken cancellation = default) =>
        ReadAsync(_sports, sportId, SportTournamentList, locale, _sportTournamentLoads, new Key(sportId, locale), _clock, within, cancellation);

    /// <summary>Whether the competitor's profile in <paramref name="locale"/> needs no load: fresh, or a load of it under way.</summary>
    internal bool CompetitorWarm(URN id, CultureInfo locale) =>
        Warm(_competitors, id, CompetitorProfile, locale, _competitorLoads);

    /// <summary>Whether the player's profile in <paramref name="locale"/> needs no load: fresh, or a load of it under way.</summary>
    internal bool PlayerWarm(URN id, CultureInfo locale) =>
        Warm(_players, id, PlayerProfile, locale, _playerLoads);

    /// <summary>What a fetch of a match, a schedule or a list takes before it starts, to hand to the fills.</summary>
    internal Stamps StartMany(Func<bool> abandoned) =>
        new(
            _competitors.StampForMany(abandoned),
            _players.StampForMany(abandoned),
            _tournaments.StampForMany(abandoned),
            _sports.StampForMany(abandoned));

    /// <summary>What a response said of competitors, as fills.</summary>
    internal void FillCompetitors(IEnumerable<team> teams, CultureInfo locale, Stamps started)
    {
        foreach (team team in teams)
        {
            URN? id = ApiValues.Urn(team.id);
            if (id is not null)
            {
                _competitors.Fill(id, ProfileWrites.ListedTeam(team, locale), started.Competitors);
            }
        }
    }

    /// <summary>What a response said of a tournament, and of the sport it names, as fills.</summary>
    internal void FillTournament(tournament tournament, CultureInfo locale, Stamps started)
    {
        URN? id = ApiValues.Urn(tournament.id);
        if (id is not null)
        {
            _tournaments.Fill(
                id, ProfileWrites.Tournament(TournamentListed, tournament, null, locale), started.Tournaments);
        }

        FillSport(tournament.sport, locale, started.Sports);
    }

    /// <summary>Drops what is cached of the competitor, as the public clear of one competitor does.</summary>
    internal void ClearCompetitor(URN id)
    {
        _competitorLoads.Forget(key => key.Id.Equals(id), () => _competitors.Invalidate(id));
    }

    /// <summary>Drops what is cached of the player, as the public clear of one player does.</summary>
    internal void ClearPlayer(URN id)
    {
        _playerLoads.Forget(key => key.Id.Equals(id), () => _players.Invalidate(id));
    }

    /// <summary>Drops what is cached of the tournament, as the public clear of one tournament does.</summary>
    internal void ClearTournament(URN id)
    {
        _tournamentLoads.Forget(key => key.Id.Equals(id), () => _tournaments.Invalidate(id));
    }

    /// <summary>
    /// Drops what is cached of the sport, its tournament list with it, and the sport list of every
    /// locale: what a change of one sport does.
    /// </summary>
    internal void ClearSport(URN id) => ClearSports(key => key.Id.Equals(id), () => _sports.Invalidate(id));

    /// <summary>Drops every cached competitor, player, tournament and sport.</summary>
    internal void Clear()
    {
        _competitorLoads.Forget(_ => true, _competitors.Clear);
        _playerLoads.Forget(_ => true, _players.Clear);
        _tournamentLoads.Forget(_ => true, _tournaments.Clear);
        ClearSports(_ => true, _sports.Clear);
    }

    /// <summary>
    /// The one step of every clear of sports, which two loaders write: under both their gates, always
    /// taken in this order, so that no load of either starts between the forget and the invalidation.
    /// Such a load would be forgotten after it started, and cost its reader the second of its two tries.
    /// </summary>
    private void ClearSports(Func<Key, bool> which, Action invalidate)
    {
        _sportListLoads.Forget(
            _ => true,
            () => _sportTournamentLoads.Forget(
                which,
                () =>
                {
                    invalidate();
                    // the loads of a list are abandoned by now: one that has not kept its list yet will not
                    lock (_sportListGate)
                    {
                        _sportLists.Clear();
                    }
                }));
    }

    /// <summary>
    /// Fetch results of competitors, players, tournaments and sports thrown away as stale; for
    /// <c>GetHealth()</c>.
    /// </summary>
    internal long DiscardedFetches =>
        _competitors.Discarded + _players.Discarded + _tournaments.Discarded + _sports.Discarded;

    /// <summary>
    /// Invalidations of competitors, players, tournaments and sports the size bound forgot while a
    /// fetch could still run; for <c>GetHealth()</c>.
    /// </summary>
    internal long InvalidationsForgotten =>
        _competitors.ForgottenForRoom
        + _players.ForgottenForRoom
        + _tournaments.ForgottenForRoom
        + _sports.ForgottenForRoom;

    /// <summary>How many competitors, players, tournaments and sports are held at most, in that order; for a test.</summary>
    internal IReadOnlyList<long> Bounds =>
        [_competitors.MaximumSize, _players.MaximumSize, _tournaments.MaximumSize, _sports.MaximumSize];

    /// <summary>What is cached of the competitor, loading nothing; for a test.</summary>
    internal Entry? CachedCompetitor(URN id) => _competitors.Get(id);

    /// <summary>What is cached of the player, loading nothing: for a test, and for a player's shared fields once loaded.</summary>
    internal Entry? CachedPlayer(URN id) => _players.Get(id);

    /// <summary>What is cached of the tournament, loading nothing; for a test.</summary>
    internal Entry? CachedTournament(URN id) => _tournaments.Get(id);

    /// <summary>What is cached of the sport, loading nothing; for a test.</summary>
    internal Entry? CachedSport(URN id) => _sports.Get(id);

    /// <summary>
    /// The entry once <paramref name="endpoint"/> is fresh for it in <paramref name="locale"/>, loaded twice at most: a read
    /// just after a clear can join a load from before it, which writes nothing. Freshness is told from
    /// the entry returned, so a clear after the check cannot leave the read with a tombstone. The
    /// load is handed the freshness check to make again as it finds no load to join: a load that
    /// wrote since the read looked is not repeated, and one that a clear made stale is, since the
    /// entry is then not fresh.
    /// </summary>
    internal static async ValueTask<Entry> ReadAsync<TKey>(
        EntityCache<URN> cache,
        URN id,
        Endpoint endpoint,
        CultureInfo locale,
        Loader<TKey, bool> loads,
        TKey key,
        FeedClock clock,
        Deadline? within,
        CancellationToken cancellation)
        where TKey : notnull
    {
        Entry entry = EntryOf(cache, id);
        for (int tries = 0; tries < 2 && !entry.IsFresh(endpoint, locale, clock.MonoNanos(), cache.Age); tries++)
        {
            Held<bool> fresh = (out bool value) =>
            {
                value = true;
                return EntryOf(cache, id).IsFresh(endpoint, locale, clock.MonoNanos(), cache.Age);
            };
            await loads.LoadAsync(key, within, fresh, cancellation).ConfigureAwait(false);
            entry = EntryOf(cache, id);
        }

        return entry;
    }

    private bool Warm(EntityCache<URN> cache, URN id, Endpoint endpoint, CultureInfo locale, Loader<Key, bool> loads)
    {
        return EntryOf(cache, id).IsFresh(endpoint, locale, _clock.MonoNanos(), cache.Age)
               || loads.Keys().Contains(new Key(id, locale));
    }

    /// <summary>Whether the locale's list is fresh, and so is the sport's entry when the list names it.</summary>
    private bool SportFresh(URN id, Entry entry, CultureInfo locale)
    {
        SportList? list = FreshList(locale);
        return list is not null
               && (!list.Ids.Contains(id)
                   || entry.IsFresh(ProfileFields.SportList, locale, _clock.MonoNanos(), _sports.Age));
    }

    /// <summary>The locale's sport list, unless it is missing or out of date.</summary>
    private SportList? FreshList(CultureInfo locale)
    {
        if (!_sportLists.TryGetValue(locale, out SportList? list))
        {
            return null;
        }

        return _clock.MonoMillis() - list.LoadedAt <= (long)ProfileAge.TotalMilliseconds ? list : null;
    }

    private async Task<bool> FetchCompetitorAsync(Key key, LoadScope scope)
    {
        Stamp started = _competitors.Stamp(key.Id, scope.Abandoned);
        Stamp listed = _players.StampForMany(scope.Abandoned);
        Stamp sportsListed = _sports.StampForMany(scope.Abandoned);
        competitorProfileEndpoint profile = await _client
            .GetCompetitorProfileWithPlayersAsync(key.Id, key.Locale, scope.Token)
            .ConfigureAwait(false);
        teamExtended? team = profile.competitor;
        if (team is null)
        {
            return false;
        }

        IReadOnlyList<player>? listedPlayers = profile.players?.player;
        if (listedPlayers is not null)
        {
            foreach (player player in listedPlayers)
            {
                URN? id = ApiValues.Urn(player.id);
                if (id is not null)
                {
                    _players.Fill(id, ProfileWrites.ListedPlayer(player, key.Locale), listed);
                }
            }
        }

        FillSport(team.sport, key.Locale, sportsListed);
        return _competitors.WriteAuthoritative(
            key.Id, ProfileWrites.Competitor(team, listedPlayers, key.Locale), started);
    }

    private async Task<bool> FetchPlayerAsync(Key key, LoadScope scope)
    {
        Stamp started = _players.Stamp(key.Id, scope.Abandoned);
        player profile = await _client
            .GetPlayerProfileAsync(key.Id, key.Locale, scope.Token)
            .ConfigureAwait(false);
        return _players.WriteAuthoritative(key.Id, ProfileWrites.Player(profile, key.Locale), started);
    }

    private async Task<bool> FetchTournamentAsync(Key key, LoadScope scope)
    {
        Stamp started = _tournaments.Stamp(key.Id, scope.Abandoned);
        Stamps listed = StartMany(scope.Abandoned);
        tournamentInfo info = await _client
            .GetTournamentAsync(key.Id, key.Locale, scope.Token)
            .ConfigureAwait(false);
        tournamentExtended? tournament = info.tournament;
        if (tournament is null)
        {
            return false;
        }

        competitors? own = tournament.competitors;
        // the element's own list, unless it lists none: then the info's, as in the Java SDK; 1.1.x read only the first
        competitors? competitorList = (own is not null && own.competitor.Count > 0) || info.competitors is null
            ? own
            : info.competitors;
        if (own is not null)
        {
            FillCompetitors(own.competitor, key.Locale, listed);
        }

        if (info.competitors is not null)
        {
            FillCompetitors(info.competitors.competitor, key.Locale, listed);
        }

        FillSport(tournament.sport, key.Locale, listed.Sports);
        return _tournaments.WriteAuthoritative(
            key.Id, ProfileWrites.TournamentInfo(tournament, competitorList, key.Locale), started);
    }

    private async Task<bool> FetchSportTournamentsAsync(Key key, LoadScope scope)
    {
        Stamp started = _sports.Stamp(key.Id, scope.Abandoned);
        Stamp listed = _tournaments.StampForMany(scope.Abandoned);
        sportTournaments response = await _client
            .GetTournamentsAsync(key.Id, key.Locale, scope.Token)
            .ConfigureAwait(false);
        tournaments? listElement = response.tournaments;
        List<tournament> list = listElement?.tournament ?? [];
        foreach (tournament tournament in list)
        {
            URN? id = ApiValues.Urn(tournament.id);
            if (id is not null)
            {
                _tournaments.Fill(
                    id, ProfileWrites.Tournament(TournamentListed, tournament, null, key.Locale), listed);
            }
        }

        // a sport without the list's element still counts as loaded, with nothing in it
        return _sports.WriteAuthoritative(key.Id, ProfileWrites.SportTournaments(list, key.Locale), started);
    }

    private async Task<bool> FetchSportListAsync(CultureInfo locale, LoadScope scope)
    {
        Stamp started = _sports.StampForMany(scope.Abandoned);
        long at = _clock.MonoMillis();
        var ids = new List<URN>();
        bool allWritten = true;
        sportsEndpoint response = await _client.GetSportsAsync(locale, scope.Token).ConfigureAwait(false);
        foreach (sportExtended sport in response.sport)
        {
            URN? id = ApiValues.Urn(sport.id);
            if (id is not null)
            {
                ids.Add(id);
                allWritten &= _sports.WriteAuthoritative(id, ProfileWrites.Sport(sport, locale), started);
            }
        }

        // a list a clear overtook is not the one to read from
        return allWritten && KeepSportList(locale, ids, at, scope.Abandoned);
    }

    /// <summary>
    /// Keeps the list, unless its load was abandoned: asked under the lock a clear drops the lists
    /// under, after it abandoned their loads, so a list from before the clear is either dropped by it
    /// or not kept. A later load of the locale's list starts only once this one is abandoned, so the
    /// list kept last is the newest.
    /// </summary>
    /// <returns>whether it was kept</returns>
    internal bool KeepSportList(CultureInfo locale, IEnumerable<URN> ids, long loadedAt, Func<bool> abandoned)
    {
        var made = new SportList(ids.ToImmutableArray(), loadedAt);
        lock (_sportListGate)
        {
            if (abandoned())
            {
                return false;
            }

            _sportLists[locale] = made;
            return true;
        }
    }

    private void FillSport(sport? sport, CultureInfo locale, Stamp started)
    {
        if (sport is null)
        {
            return;
        }

        URN? id = ApiValues.Urn(sport.id);
        if (id is not null)
        {
            _sports.Fill(id, ProfileWrites.ListedSport(sport, locale), started);
        }
    }

    private static Entry EntryOf(EntityCache<URN> cache, URN id) => cache.Get(id) ?? Entry.None;

    /// <summary>What a fetch of many entities took of each cache before it started.</summary>
    internal sealed record Stamps(Stamp Competitors, Stamp Players, Stamp Tournaments, Stamp Sports);

    /// <summary>An entity in a locale: what its profile is loaded for.</summary>
    private sealed record Key(URN Id, CultureInfo Locale);

    /// <summary>A locale's sport list: the sports it named, and when it was loaded, on the feed's monotonic clock.</summary>
    private sealed record SportList(IReadOnlyList<URN> Ids, long LoadedAt);
}
