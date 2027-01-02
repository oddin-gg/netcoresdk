using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.Internal.Rest;
using static Oddin.OddsFeedSdk.Internal.Entity.MatchFields;
using Stamp = Oddin.OddsFeedSdk.Internal.Cache.Stamp;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// The match and fixture caches, the live state of matches, and the loaders that fill them from the
/// API. A read loads what is missing or out of date and waits for it, joining a load under way; the
/// feed's live status and its fixture changes come in from the dispatchers.
///
/// <list type="bullet">
///   <item>A match's summary is loaded per locale: the name is the locale's, the rest is shared. The
///       same response offers the live status to the live state, which takes it only while the feed
///       is quiet on the match.</item>
///   <item>A fixture is loaded once, in the default locale, as 0.0.x did; it fills what the match has
///       not had from a summary.</item>
///   <item>The live state is loaded again, from the summary, once the feed and REST have both left it
///       alone for the match status age. The winner is in it: the feed's when a message carries one,
///       the summary's once the feed is quiet, and while it is not, the summary's when the feed has
///       sent none.</item>
///   <item>A fixture change invalidates the match and its fixture; a load under way then writes nothing.</item>
///   <item>What a summary or a fixture says of the match's competitors, tournament and sport fills the
///       profile caches. After a summary, the competitors' profiles in its locale are side-loaded, as
///       0.0.x loaded them after every summary, so a reader of the competitors finds them warm; a
///       full side-load queue drops them, and the reader loads them itself.</item>
/// </list>
///
/// <para>Safe for concurrent use.</para>
/// </summary>
internal sealed class MatchCaches : IMessageCaches
{
    /// <summary>How long a match or a fixture is fresh, as in 0.0.x.</summary>
    internal static readonly TimeSpan Age = TimeSpan.FromHours(12);

    private readonly ApiClient _client;
    private readonly ProfileCaches _profiles;
    private readonly SideLoads _sideLoads;
    private readonly CultureInfo _defaultLocale;
    private readonly FeedClock _clock;
    private readonly EntityCache<URN> _matches;
    private readonly EntityCache<URN> _fixtures;
    private readonly LiveState<URN> _live;
    private readonly Loader<MatchKey, bool> _summaries;
    private readonly Loader<URN, bool> _fixtureLoads;

    /// <summary>The match and locale of each preload queued or under way, so a burst of messages queues one.</summary>
    private readonly ConcurrentDictionary<MatchKey, byte> _preloading = new();

    /// <summary>Preloads that failed, for the log's count.</summary>
    private long _preloadsFailed;

    private readonly MatchCachesLog _log;

    /// <param name="client">the REST client the fetches call</param>
    /// <param name="profiles">what a match's responses fill, and where its competitors are side-loaded</param>
    /// <param name="sideLoads">where the competitors' profiles are loaded after a summary</param>
    /// <param name="sizes">how many matches and fixtures are cached; the live state holds as many matches</param>
    /// <param name="defaultLocale">the locale the fixtures are loaded in</param>
    /// <param name="timeout">the HTTP client timeout, each load's deadline</param>
    /// <param name="clock">the feed's clock: every age and every duration here is read on its monotonic side</param>
    /// <param name="loggers">where the preload's failures are logged</param>
    /// <param name="takeover">the margins of the live state's exception to the watermark's order</param>
    internal MatchCaches(
        ApiClient client,
        ProfileCaches profiles,
        SideLoads sideLoads,
        CacheSizes sizes,
        CultureInfo defaultLocale,
        TimeSpan timeout,
        FeedClock clock,
        ILoggerFactory loggers,
        Takeover? takeover = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(sideLoads);
        ArgumentNullException.ThrowIfNull(sizes);
        ArgumentNullException.ThrowIfNull(defaultLocale);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(loggers);
        _client = client;
        _profiles = profiles;
        _sideLoads = sideLoads;
        _defaultLocale = defaultLocale;
        _clock = clock;
        TimeSpan margin = FeedOptionDefaults.LoadMargin;
        TimeSpan longestFetch = timeout + margin;
        _matches = new EntityCache<URN>("match", sizes.Matches, Age, longestFetch, clock);
        _fixtures = new EntityCache<URN>("fixture", sizes.Fixtures, Age, longestFetch, clock);
        // one record per match, read with it
        _live = new LiveState<URN>(sizes.Matches, clock, takeover ?? Takeover.Defaults);
        _summaries = new Loader<MatchKey, bool>("match", FetchSummaryAsync, timeout, margin, clock);
        _fixtureLoads = new Loader<URN, bool>("fixture", FetchFixtureAsync, timeout, margin, clock);
        _log = new MatchCachesLog(loggers.CreateLogger(MatchCachesLog.Category));
    }

    /// <summary>
    /// The match as its summary in <paramref name="locale"/> describes it, loaded when that is missing or older
    /// than <see cref="Age"/>. An entry with nothing in it is a match the API has not described, or one
    /// invalidated again while it loaded.
    /// </summary>
    internal ValueTask<Entry> MatchAsync(
        URN id,
        CultureInfo locale,
        Deadline? within = null,
        CancellationToken cancellation = default) =>
        ProfileCaches.ReadAsync(
            _matches, id, Summary, locale, _summaries, new MatchKey(id, locale), _clock, within, cancellation);

    /// <summary>The match's fixture, loaded in the default locale when it is missing or out of date.</summary>
    internal ValueTask<Entry> FixtureAsync(URN id, CancellationToken cancellation = default) =>
        ProfileCaches.ReadAsync(
            _fixtures, id, Fixture, _defaultLocale, _fixtureLoads, id, _clock, null, cancellation);

    /// <summary>
    /// The match's live state, its summary loaded again when neither the feed nor REST wrote it within
    /// the match status age. A summary without a status leaves a live state without values, fresh as
    /// any. Loaded once more when a change since refused the reload's write; null when even then it
    /// has none, as for a match the API does not describe.
    /// </summary>
    internal async ValueTask<LiveState<URN>.LiveValues?> LiveAsync(
        URN id,
        CancellationToken cancellation = default)
    {
        LiveState<URN>.LiveValues? values = _live.Get(id);
        if (values is not null && values.IsFresh(_clock.MonoMillis()))
        {
            return values;
        }

        var key = new MatchKey(id, _defaultLocale);
        // a summary loaded since the check above is not loaded again
        Held<bool> fresh = (out bool value) =>
        {
            LiveState<URN>.LiveValues? now = _live.Get(id);
            value = true;
            return now is not null && now.IsFresh(_clock.MonoMillis());
        };
        for (int tries = 0; tries < 2 && (values is null || !values.IsFresh(_clock.MonoMillis())); tries++)
        {
            await _summaries.LoadAsync(key, null, fresh, cancellation).ConfigureAwait(false);
            values = _live.Get(id);
        }

        return values;
    }

    /// <summary>
    /// A live message's status for the match, its winner included when it carries one: written unless
    /// older than the last one from its producer, with the exception of <see cref="Takeover"/>, or too
    /// old to be live; written before the message reaches the client, so its callback reads what the
    /// message carried.
    /// </summary>
    public void OddsChange(
        URN matchId,
        long producerId,
        long generatedAt,
        long ageMillis,
        long receivedAt,
        bool mayTakeOver,
        Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus status)
    {
        _live.FeedWriteIfNewer(
            matchId, producerId, generatedAt, ageMillis, receivedAt, mayTakeOver, MatchWrites.Live(status));
    }

    /// <summary>
    /// A replayed message's status for the match, written whatever its timestamp and its age, in the
    /// order the replay sends them: a run played again repeats the timestamps of the one before.
    /// </summary>
    public void Replayed(
        URN matchId,
        long producerId,
        long generatedAt,
        long receivedAt,
        Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus status)
    {
        _live.FeedWriteReplayed(matchId, producerId, generatedAt, receivedAt, MatchWrites.Live(status));
    }

    /// <summary>The match changed: what is cached of it and of its fixture is out of date.</summary>
    public void MatchFixtureChange(URN matchId) => Clear(matchId);

    /// <summary>A tournament changed: what is cached of it is out of date.</summary>
    public void TournamentFixtureChange(URN tournamentId) => _profiles.ClearTournament(tournamentId);

    /// <summary>
    /// Drops what is cached of the match and of its fixture, as the public clear of one match does. Each
    /// kind's loads are forgotten and its entry dropped in one step, so no load can begin in between.
    /// </summary>
    internal void Clear(URN id)
    {
        _summaries.Forget(key => key.Id.Equals(id), () => _matches.Invalidate(id));
        _fixtureLoads.Forget(key => key.Equals(id), () => _fixtures.Invalidate(id));
    }

    /// <summary>Drops every cached match and fixture; the live state is the feed's, and stays.</summary>
    internal void Clear()
    {
        _summaries.Forget(_ => true, _matches.Clear);
        _fixtureLoads.Forget(_ => true, _fixtures.Clear);
    }

    /// <summary>
    /// Fetches a schedule or a list of matches, fills what it says of each, and returns their ids in
    /// the response's order: an id that is not a URN is left out, repeats are kept. What it fills gives
    /// way to any change since it was asked for.
    /// </summary>
    internal async Task<IReadOnlyList<URN>> ScheduleAsync(
        Func<CancellationToken, Task<scheduleEndpoint>> fetch,
        CultureInfo locale,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        Stamp matchesStarted = _matches.StampForMany(static () => false);
        ProfileCaches.Stamps profilesStarted = _profiles.StartMany(static () => false);
        scheduleEndpoint schedule = await fetch(cancellation).ConfigureAwait(false);
        var ids = new List<URN>();
        foreach (sportEvent sportEvent in schedule.sport_event)
        {
            URN? id = ApiValues.Urn(sportEvent.id);
            if (id is not null)
            {
                ids.Add(id);
                _matches.Fill(id, MatchWrites.Fill(Schedule, sportEvent, locale), matchesStarted);
            }

            FillProfiles(sportEvent, locale, profilesStarted);
        }

        return ids;
    }

    /// <summary>
    /// Loads the match in the background in each of <paramref name="locales"/>, and with it its
    /// competitors: the eager preload a message's match can get, so that its callback reads it warm.
    /// Never waits, and makes no call itself: a load of the match in a locale already queued or under
    /// way is not queued again, a full side-load queue drops it and counts it, and a reader loads what
    /// it needs itself. A load that fails is logged, the first and every thousandth, and counted with
    /// the side-loads; one the feed's close cuts short is neither.
    /// </summary>
    internal void Preload(URN id, IReadOnlyList<CultureInfo> locales)
    {
        ArgumentNullException.ThrowIfNull(locales);
        foreach (CultureInfo locale in locales)
        {
            var key = new MatchKey(id, locale);
            if (!_preloading.TryAdd(key, 0))
            {
                continue;
            }

            if (!_sideLoads.Offer((deadline, cancellation) => PreloadNowAsync(key, deadline, cancellation)))
            {
                _preloading.TryRemove(key, out _);
            }
        }
    }

    private async Task PreloadNowAsync(MatchKey key, Deadline deadline, CancellationToken cancellation)
    {
        try
        {
            await MatchAsync(key.Id, key.Locale, deadline, cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (e is ObjectDisposedException
                                  || (e is OperationCanceledException && _sideLoads.IsClosed))
        {
            // the feed is closing: no failure of the API's, nothing to count or tell
            return;
        }
        catch (Exception e)
        {
            long failed = Interlocked.Increment(ref _preloadsFailed);
            if (failed == 1 || failed % 1_000 == 0)
            {
                _log.PreloadFailed(Quoted.Short(key.Id.ToString()), key.Locale.Name, failed, Describe(e));
            }

            // the side-loads count it
            throw;
        }
        finally
        {
            _preloading.TryRemove(key, out _);
        }
    }

    /// <summary>Sets how many preloads have failed so far, for a test to reach the thousandth.</summary>
    internal void PreloadsFailedSoFar(long failed) => Interlocked.Exchange(ref _preloadsFailed, failed);

    /// <summary>The preloads queued or under way; for a test.</summary>
    internal int Preloading => _preloading.Count;

    /// <summary>
    /// Queues a load that only warms what a reader may want later, such as the members of a list, to
    /// run on the side-loads the others leave idle: it never takes the room, or every worker, that a
    /// summary's competitors and a message's preload need. Never waits; a full queue drops it.
    /// </summary>
    internal bool WarmUp(SideLoad load) => _sideLoads.OfferWhenIdle(load);

    /// <summary>The locale the fixtures are loaded in.</summary>
    internal CultureInfo DefaultLocale => _defaultLocale;

    /// <summary>Fetch results of matches and fixtures thrown away as stale; for <c>GetHealth()</c>.</summary>
    internal long DiscardedFetches => _matches.Discarded + _fixtures.Discarded;

    /// <summary>
    /// Invalidations of matches and fixtures the size bound forgot while a fetch could still run; for
    /// <c>GetHealth()</c>.
    /// </summary>
    internal long InvalidationsForgotten => _matches.ForgottenForRoom + _fixtures.ForgottenForRoom;

    /// <summary>Live states the feed wrote that the size bound dropped; for <c>GetHealth()</c>.</summary>
    internal long LiveStatesDropped => _live.Dropped();

    /// <summary>What is cached of the match, loading nothing; for a test.</summary>
    internal Entry? CachedMatch(URN id) => _matches.Get(id);

    /// <summary>What is cached of the fixture, loading nothing; for a test.</summary>
    internal Entry? CachedFixture(URN id) => _fixtures.Get(id);

    /// <summary>The match's live state as it is, loading nothing; for a test.</summary>
    internal LiveState<URN>.LiveValues? CachedLive(URN id) => _live.Get(id);

    /// <summary>How many matches, fixtures and live states are held at most, in that order; for a test.</summary>
    internal IReadOnlyList<long> Bounds => [_matches.MaximumSize, _fixtures.MaximumSize, _live.MaximumSize()];

    private async Task<bool> FetchSummaryAsync(MatchKey key, LoadScope scope)
    {
        Stamp started = _matches.Stamp(key.Id, scope.Abandoned);
        ProfileCaches.Stamps listed = _profiles.StartMany(scope.Abandoned);
        matchSummaryEndpoint summary = await _client
            .GetMatchSummaryAsync(key.Id, key.Locale, scope.Token)
            .ConfigureAwait(false);
        sportEvent? sportEvent = summary.sport_event;
        sportEventStatus? status = summary.sport_event_status;
        // a summary that describes no match writes no live state either: the match is not found
        if (sportEvent is null)
        {
            return false;
        }

        bool written = _matches.WriteAuthoritative(key.Id, MatchWrites.Summary(sportEvent, key.Locale), started);
        FillProfiles(sportEvent, key.Locale, listed);
        if (written)
        {
            WarmCompetitors(sportEvent, key.Locale);
        }

        // the live state too gives way to a fixture change, or to a summary of another locale fetched
        // since; a summary without a status still says REST was asked, so it is not asked again
        Func<bool> outdated = () => !_matches.IsNewest(key.Id, Summary, started);
        bool taken = _live.RestWriteIfQuiet(
            key.Id, status is null ? LiveWrite.Of() : MatchWrites.Live(status), outdated);
        // while the feed owns the match, a winner the summary has and the feed has not sent still fills
        if (!taken && status is not null)
        {
            _live.RestFill(key.Id, MatchWrites.Winner(status), outdated);
        }

        return written;
    }

    private async Task<bool> FetchFixtureAsync(URN id, LoadScope scope)
    {
        Stamp fixtureStarted = _fixtures.Stamp(id, scope.Abandoned);
        Stamp matchStarted = _matches.Stamp(id, scope.Abandoned);
        ProfileCaches.Stamps listed = _profiles.StartMany(scope.Abandoned);
        fixturesEndpoint response = await _client
            .GetFixtureAsync(id, _defaultLocale, scope.Token)
            .ConfigureAwait(false);
        fixture? fixture = response.fixture;
        if (fixture is null)
        {
            return false;
        }

        _matches.Fill(id, MatchWrites.Fill(FixtureOfMatch, fixture, _defaultLocale), matchStarted);
        FillProfiles(fixture, _defaultLocale, listed);
        return _fixtures.WriteAuthoritative(id, MatchWrites.Fixture(fixture, _defaultLocale), fixtureStarted);
    }

    /// <summary>What a match's response says of its competitors, its tournament and its sport, as fills.</summary>
    private void FillProfiles(sportEvent sportEvent, CultureInfo locale, ProfileCaches.Stamps listed)
    {
        sportEventCompetitors? competitors = sportEvent.competitors;
        if (competitors is not null)
        {
            _profiles.FillCompetitors(competitors.competitor, locale, listed);
        }

        tournament? tournament = sportEvent.tournament;
        if (tournament is not null)
        {
            _profiles.FillTournament(tournament, locale, listed);
        }
    }

    /// <summary>Side-loads the profiles of the summary's competitors in its locale; never waits.</summary>
    private void WarmCompetitors(sportEvent sportEvent, CultureInfo locale)
    {
        sportEventCompetitors? competitors = sportEvent.competitors;
        if (competitors is null)
        {
            return;
        }

        foreach (teamCompetitor competitor in competitors.competitor)
        {
            URN? id = ApiValues.Urn(competitor.id);
            if (id is not null)
            {
                _sideLoads.Offer((deadline, cancellation) => WarmCompetitorAsync(id, locale, deadline, cancellation));
            }
        }
    }

    private async Task WarmCompetitorAsync(
        URN id,
        CultureInfo locale,
        Deadline deadline,
        CancellationToken cancellation)
    {
        await _profiles.CompetitorAsync(id, locale, deadline, cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// A failure as Java's <c>Throwable.toString</c> gives it, its type and message, in one line: the
    /// message may hold words of the API.
    /// </summary>
    private static string Describe(Exception failure)
        => Quoted.Short((failure.GetType().FullName ?? failure.GetType().Name) + ": " + failure.Message, Quoted.MaxTextLength);

    /// <summary>A match in a locale: what a summary is loaded for.</summary>
    private sealed record MatchKey(URN Id, CultureInfo Locale);
}

/// <summary>The match caches' log lines.</summary>
internal sealed partial class MatchCachesLog
{
    internal const string Category = "Oddin.OddsFeedSdk.MatchCaches";

    private readonly ILogger _logger;

    internal MatchCachesLog(ILogger logger) => _logger = logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "The eager preload could not load match {Id} in {Locale}, {Failed} so far: {Why}")]
    internal partial void PreloadFailed(string id, string locale, long failed, string why);
}
