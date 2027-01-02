using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Oddin.OddsFeedSdk.API.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Producers;
using ProducersStore = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>
/// Every endpoint the SDK calls, with the paths, parameters and pools of the Java SDK, over an
/// <see cref="ApiReader"/>. Recovery requests carry a request id the API deduplicates on, so they are
/// retried like reads. Replay control is repeated only after a 429, which did nothing: repeating a play
/// or a clear after the API had done it would do it twice.
/// </summary>
internal sealed class ApiClient : IApiClient
{
    private readonly ApiReader _reader;
    private readonly FeedSettings _settings;
    private readonly ApiResults _results;
    private readonly TokenMask _mask;

    internal ApiClient(ApiReader reader, FeedSettings settings, ApiResults results)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(results);
        _reader = reader;
        _settings = settings;
        _results = results;
        _mask = new TokenMask(settings.AccessToken);
    }

    /// <summary>Whether the client is closed: a lock-free read.</summary>
    internal bool IsClosed => _reader.IsClosed;

    internal async Task<producers> GetProducersAsync(CancellationToken cancellation)
    {
        var (result, decoded) = await _reader
            .ReadWithResultAsync<producers>(Pool.Producer, "/descriptions/producers", cancellation)
            .ConfigureAwait(false);
        Publish(result, decoded);
        return decoded;
    }

    internal async Task<bookmakerDetail> GetWhoAmIAsync(CancellationToken cancellation)
    {
        var (result, decoded) = await _reader
            .ReadWithResultAsync<bookmakerDetail>(Pool.Producer, "/users/whoami", cancellation)
            .ConfigureAwait(false);
        Publish(result, decoded);
        return decoded;
    }

    internal async Task<heroes> GetHeroesAsync(CancellationToken cancellation)
    {
        var (result, decoded) = await _reader
            .ReadWithResultAsync<heroes>(Pool.Catalog, "/descriptions/heroes", cancellation)
            .ConfigureAwait(false);
        Publish(result, decoded);
        return decoded;
    }

    internal async Task<matchSummaryEndpoint> GetMatchSummaryAsync(
        URN sportEventId,
        CultureInfo? culture,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(sportEventId);
        var path = SummaryPath(sportEventId, culture);
        var (result, decoded) = await _reader
            .ReadWithResultAsync<matchSummaryEndpoint>(Pool.Data, path, cancellation)
            .ConfigureAwait(false);
        PublishLocalized(result, decoded, culture);
        return decoded;
    }

    private string SummaryPath(URN sportEventId, CultureInfo? culture)
    {
        var language = Language(culture);
        return "/sports/" + language + "/sport_events/" + ApiPath.Segment(sportEventId.ToString()) + "/summary";
    }

    public IEnumerable<IProducer> GetProducers()
    {
        producers listed = Blocking.Wait(new ValueTask<producers>(GetProducersAsync(CancellationToken.None)));
        var list = new List<IProducer>();
        foreach (producer item in listed.producer)
        {
            ProducerDescription description = ProducerDescription.From(item);
            var state = new ProducerStateHolder(ProducerState.First(
                description,
                ProducersStore.Scopes(description.Scopes),
                description.Active));
            list.Add(new LiveProducer(state, _reader.Time));
        }

        return list;
    }

    public IBookmakerDetails GetBookmakerDetails()
    {
        bookmakerDetail details = Blocking.Wait(new ValueTask<bookmakerDetail>(GetWhoAmIAsync(CancellationToken.None)));
        return new BookmakerDetails(
            details.expire_at,
            BookmakerId(details.bookmaker_id),
            details.virtual_host ?? string.Empty);
    }

    private static int BookmakerId(string? text)
    {
        int? id = BookmakerIdOrProblem(text, out string? problem);
        if (id is { } value)
            return value;
        throw new MappingException(problem!, new FormatException(problem));
    }

    /// <summary>
    /// The bookmaker id as the API sent it, or null with the reason it cannot be read. The same reading
    /// and words for the public details and for whoami at startup.
    /// </summary>
    internal static int? BookmakerIdOrProblem(string? text, out string? problem)
    {
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
        {
            problem = null;
            return id;
        }

        problem = text is null
            ? "the bookmaker details have no bookmaker_id"
            : $"bookmaker_id '{Quoted.Short(text)}' is not a number the SDK can read";
        return null;
    }

    public Task<sportsEndpoint> GetSports(CultureInfo? culture = null) =>
        GetSportsAsync(culture, CancellationToken.None);

    internal async Task<sportsEndpoint> GetSportsAsync(CultureInfo? culture, CancellationToken cancellation)
    {
        var language = Language(culture);
        var (result, decoded) = await _reader
            .ReadWithResultAsync<sportsEndpoint>(Pool.Catalog, "/sports/" + language + "/sports", cancellation)
            .ConfigureAwait(false);
        PublishLocalized(result, decoded, culture);
        return decoded;
    }

#pragma warning disable VSTHRD002 // Every await below uses ConfigureAwait(false), so no continuation waits for the caller's context.
    public sportTournaments GetTournaments(URN sportId, CultureInfo? culture = null) =>
        GetTournamentsAsync(sportId, culture, CancellationToken.None).GetAwaiter().GetResult();

    public Task<market_descriptions> GetMarketDescriptionsAsync(CultureInfo? culture = null) =>
        GetMarketDescriptionsCoreAsync(culture, CancellationToken.None);

    internal async Task<market_descriptions> GetMarketDescriptionsCoreAsync(
        CultureInfo? culture,
        CancellationToken cancellation)
    {
        var language = Language(culture);
        var (result, decoded) = await _reader.ReadWithResultAsync<market_descriptions>(
            Pool.Catalog, "/descriptions/" + language + "/markets", cancellation).ConfigureAwait(false);
        Publish(result, decoded);
        return decoded;
    }

    public Task<market_descriptions> GetMarketDescriptionsWithDynamicOutcomesAsync(
        int marketTypeId,
        string marketVariant,
        CultureInfo? desiredCulture = null) =>
        GetMarketDescriptionsWithDynamicOutcomesCoreAsync(marketTypeId, marketVariant, desiredCulture, CancellationToken.None);

    internal async Task<market_descriptions> GetMarketDescriptionsWithDynamicOutcomesCoreAsync(
        int marketTypeId,
        string marketVariant,
        CultureInfo? desiredCulture,
        CancellationToken cancellation)
    {
        ThrowIfNotASegment(marketVariant);
        var language = Language(desiredCulture);
        var path = "/descriptions/" + language + "/markets/"
            + marketTypeId.ToString(CultureInfo.InvariantCulture)
            + "/variants/" + ApiPath.Segment(marketVariant);
        var (result, decoded) = await _reader
            .ReadWithResultAsync<market_descriptions>(Pool.Catalog, path, cancellation)
            .ConfigureAwait(false);
        Publish(result, decoded);
        return decoded;
    }

    public async Task<HttpStatusCode> PostEventRecoveryRequest(
        string producerName,
        URN sportEventId,
        long requestId,
        int? nodeId)
    {
        ThrowIfNotASegment(producerName);
        ArgumentNullException.ThrowIfNull(sportEventId);
        var result = await _reader.SendForStatusAsync(
            HttpMethod.Post,
            Pool.Recovery,
            ApiPath.EventRecoveryPath(producerName, sportEventId, requestId, nodeId, stateful: false),
            idempotent: true,
            CancellationToken.None).ConfigureAwait(false);
        PublishNoData(result);
        return (HttpStatusCode)result.Status;
    }

    public Task<void_reasons> GetMarketVoidReasonsAsync() =>
        GetMarketVoidReasonsCoreAsync(CancellationToken.None);

    internal async Task<void_reasons> GetMarketVoidReasonsCoreAsync(CancellationToken cancellation)
    {
        var (result, decoded) = await _reader.ReadWithResultAsync<void_reasons>(
            Pool.Catalog, "/descriptions/void_reasons", cancellation).ConfigureAwait(false);
        Publish(result, decoded);
        return decoded;
    }

    public async Task<HttpStatusCode> PostEventStatefulRecoveryRequest(
        string producerName,
        URN sportEventId,
        long requestId,
        int? nodeId)
    {
        ThrowIfNotASegment(producerName);
        ArgumentNullException.ThrowIfNull(sportEventId);
        var result = await _reader.SendForStatusAsync(
            HttpMethod.Post,
            Pool.Recovery,
            ApiPath.EventRecoveryPath(producerName, sportEventId, requestId, nodeId, stateful: true),
            idempotent: true,
            CancellationToken.None).ConfigureAwait(false);
        PublishNoData(result);
        return (HttpStatusCode)result.Status;
    }

    public async Task<bool> PostRecoveryRequest(
        string producerName,
        long requestId,
        int? nodeId,
        long timestamp = default)
    {
        ThrowIfNotASegment(producerName);
        var path = ApiPath.SnapshotRecoveryPath(
            producerName,
            requestId,
            nodeId,
            timestamp == default ? null : timestamp);
        var result = await _reader
            .SendAsync(HttpMethod.Post, Pool.Producer, path, idempotent: true, CancellationToken.None)
            .ConfigureAwait(false);
        PublishNoData(result);
        return true;
    }

    public tournamentInfo GetTournament(URN id, CultureInfo? culture = null) =>
        GetTournamentAsync(id, culture, CancellationToken.None).GetAwaiter().GetResult();

    public teamExtended GetCompetitorProfile(URN id, CultureInfo? culture) =>
        GetCompetitorProfileAsync(id, culture, CancellationToken.None).GetAwaiter().GetResult();

    public competitorProfileEndpoint GetCompetitorProfileWithPlayers(URN id, CultureInfo? culture) =>
        GetCompetitorProfileWithPlayersAsync(id, culture, CancellationToken.None).GetAwaiter().GetResult();

    public player GetPlayerProfile(URN id, CultureInfo? culture = null) =>
        GetPlayerProfileAsync(id, culture, CancellationToken.None).GetAwaiter().GetResult();

    public async Task<IMatchSummary> GetMatchSummaryAsync(URN sportEventId, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(sportEventId);
        var path = SummaryPath(sportEventId, culture);
        var (result, decoded, summary) = await _reader
            .ReadPartWithResultAsync<matchSummaryEndpoint, IMatchSummary>(
                Pool.Data, path, Summary, "sport_event", CancellationToken.None)
            .ConfigureAwait(false);
        PublishLocalized(result, decoded, culture);
        return summary;
    }

    private static IMatchSummary Summary(matchSummaryEndpoint summary)
    {
        API.Models.sportEvent sportEvent = summary.sport_event
            ?? throw new MappingException(
                "the match summary has no sport_event",
                new ArgumentException("sport_event is missing"));
        API.Models.sport? sport = sportEvent.tournament?.sport;
        return new MatchSummary(
            sportEvent.name,
            ApiValues.Time(sportEvent.scheduled, sportEvent.scheduledSpecified),
            ApiValues.Time(sportEvent.scheduled_end, sportEvent.scheduled_endSpecified),
            sport is null ? null : ApiValues.Urn(sport.id));
    }

    public matchSummaryEndpoint GetMatchSummary(URN sportEventId, CultureInfo? desiredCulture) =>
        GetMatchSummaryAsync(sportEventId, desiredCulture, CancellationToken.None).GetAwaiter().GetResult();

    public fixturesEndpoint GetFixture(URN id, CultureInfo? culture) =>
        GetFixtureAsync(id, culture, CancellationToken.None).GetAwaiter().GetResult();

    public match_status_descriptions GetMatchStatusDescriptions(CultureInfo? culture) =>
        GetMatchStatusDescriptionsAsync(culture).GetAwaiter().GetResult();

    public scheduleEndpoint GetLiveMatches(CultureInfo? culture) =>
        GetLiveMatchesAsync(culture, CancellationToken.None).GetAwaiter().GetResult();

    public scheduleEndpoint GetMatches(DateTime dateToGet, CultureInfo? culture) =>
        GetMatchesAsync(dateToGet, culture, CancellationToken.None).GetAwaiter().GetResult();

    public scheduleEndpoint GetSchedule(int startIndex, int limit, CultureInfo? culture) =>
        GetScheduleAsync(startIndex, limit, culture, CancellationToken.None).GetAwaiter().GetResult();

    public fixtureChangesEndpoint GetFixtureChanges(CultureInfo? culture) =>
        GetFixtureChangesAsync(culture, CancellationToken.None).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002

    public async Task<bool> PostReplayClear(int? nodeId)
    {
        var path = "/replay/clear" + ApiPath.Query(("node_id", ApiPath.Number(nodeId)));
        var result = await _reader
            .SendAsync(HttpMethod.Post, Pool.Data, path, idempotent: false, CancellationToken.None)
            .ConfigureAwait(false);
        PublishNoData(result);
        return true;
    }

    public async Task<bool> PostReplayStop(int? nodeId)
    {
        var path = "/replay/stop" + ApiPath.Query(("node_id", ApiPath.Number(nodeId)));
        var result = await _reader
            .SendAsync(HttpMethod.Post, Pool.Data, path, idempotent: false, CancellationToken.None)
            .ConfigureAwait(false);
        PublishNoData(result);
        return true;
    }

    public async Task<replayEndpoint> GetReplaySetContent(int? nodeId)
    {
        var path = "/replay" + ApiPath.Query(("node_id", ApiPath.Number(nodeId)));
        var (result, decoded) = await _reader
            .ReadWithResultAsync<replayEndpoint>(Pool.Data, path, CancellationToken.None)
            .ConfigureAwait(false);
        Publish(result, decoded);
        return decoded;
    }

    public async Task<bool> PutReplayEvent(URN eventId, int? nodeId)
    {
        ArgumentNullException.ThrowIfNull(eventId);
        var path = "/replay/events/" + ApiPath.Segment(eventId.ToString())
            + ApiPath.Query(("node_id", ApiPath.Number(nodeId)));
        var result = await _reader
            .SendAsync(HttpMethod.Put, Pool.Data, path, idempotent: false, CancellationToken.None)
            .ConfigureAwait(false);
        PublishNoData(result);
        return true;
    }

    public async Task<bool> DeleteReplayEvent(URN eventId, int? nodeId)
    {
        ArgumentNullException.ThrowIfNull(eventId);
        var path = "/replay/events/" + ApiPath.Segment(eventId.ToString())
            + ApiPath.Query(("node_id", ApiPath.Number(nodeId)));
        var result = await _reader
            .SendAsync(HttpMethod.Delete, Pool.Data, path, idempotent: false, CancellationToken.None)
            .ConfigureAwait(false);
        PublishNoData(result);
        return true;
    }

    public async Task<replayStatusEndpoint> GetStatusOfReplay()
    {
        var path = "/replay/status" + ApiPath.Query(("node_id", ApiPath.Number(_settings.NodeId)));
        var (result, decoded) = await _reader
            .ReadWithResultAsync<replayStatusEndpoint>(Pool.Data, path, CancellationToken.None)
            .ConfigureAwait(false);
        Publish(result, decoded);
        return decoded;
    }

    public async Task<bool> PostReplayStart(
        int? nodeId,
        int? speed = null,
        int? maxDelay = null,
        bool? useReplayTimestamp = null,
        string? product = null,
        bool? runParallel = null)
    {
        var path = "/replay/play" + ApiPath.Query(
            ("node_id", ApiPath.Number(nodeId)),
            ("speed", ApiPath.Number(speed)),
            ("max_delay", ApiPath.Number(maxDelay)),
            ("use_replay_timestamp", ApiPath.Boolean(useReplayTimestamp)),
            ("run_parallel", ApiPath.Boolean(runParallel)),
            ("product", product));
        var result = await _reader
            .SendAsync(HttpMethod.Post, Pool.Data, path, idempotent: false, CancellationToken.None)
            .ConfigureAwait(false);
        PublishNoData(result);
        return true;
    }

    public IObservable<T> SubscribeForClass<T>() => _results.SubscribeForClass<T>();

    internal async Task<sportTournaments> GetTournamentsAsync(
        URN sportId,
        CultureInfo? culture,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(sportId);
        var language = Language(culture);
        var path = "/sports/" + language + "/sports/" + ApiPath.Segment(sportId.ToString()) + "/tournaments";
        var (result, decoded) = await _reader
            .ReadWithResultAsync<sportTournaments>(Pool.Data, path, cancellation)
            .ConfigureAwait(false);
        PublishLocalized(result, decoded, culture);
        return decoded;
    }

    internal async Task<tournamentInfo> GetTournamentAsync(URN id, CultureInfo? culture, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(id);
        var language = Language(culture);
        var path = "/sports/" + language + "/tournaments/" + ApiPath.Segment(id.ToString()) + "/info";
        var (result, decoded) = await _reader
            .ReadWithResultAsync<tournamentInfo>(Pool.Data, path, cancellation)
            .ConfigureAwait(false);
        PublishLocalized(result, decoded, culture);
        return decoded;
    }

    internal async Task<teamExtended> GetCompetitorProfileAsync(
        URN id,
        CultureInfo? culture,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(id);
        var language = Language(culture);
        var path = "/sports/" + language + "/competitors/" + ApiPath.Segment(id.ToString()) + "/profile";
        var (result, decoded, selected) = await _reader
            .ReadPartWithResultAsync<competitorProfileEndpoint, teamExtended>(
                Pool.Data,
                path,
                profile => profile.competitor,
                "competitor",
                cancellation)
            .ConfigureAwait(false);
        PublishLocalized(result, decoded, culture);
        return selected;
    }

    internal async Task<competitorProfileEndpoint> GetCompetitorProfileWithPlayersAsync(
        URN id,
        CultureInfo? culture,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(id);
        var language = Language(culture);
        var path = "/sports/" + language + "/competitors/" + ApiPath.Segment(id.ToString()) + "/profile";
        var (result, decoded) = await _reader
            .ReadWithResultAsync<competitorProfileEndpoint>(Pool.Data, path, cancellation)
            .ConfigureAwait(false);
        PublishLocalized(result, decoded, culture);
        return decoded;
    }

    internal async Task<player> GetPlayerProfileAsync(URN id, CultureInfo? culture, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(id);
        var language = Language(culture);
        var path = "/sports/" + language + "/players/" + ApiPath.Segment(id.ToString()) + "/profile";
        var (result, decoded, selected) = await _reader
            .ReadPartWithResultAsync<playerProfileEndpoint, player>(
                Pool.Data,
                path,
                profile => profile.player,
                "player",
                cancellation)
            .ConfigureAwait(false);
        PublishLocalized(result, decoded, culture);
        return selected;
    }

    internal async Task<fixturesEndpoint> GetFixtureAsync(URN id, CultureInfo? culture, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(id);
        var language = Language(culture);
        var path = "/sports/" + language + "/sport_events/" + ApiPath.Segment(id.ToString()) + "/fixture";
        var (result, decoded) = await _reader
            .ReadWithResultAsync<fixturesEndpoint>(Pool.Data, path, cancellation)
            .ConfigureAwait(false);
        PublishLocalized(result, decoded, culture);
        return decoded;
    }

    internal async Task<match_status_descriptions> GetMatchStatusDescriptionsCoreAsync(
        CultureInfo? culture,
        CancellationToken cancellation)
    {
        var language = Language(culture);
        var (result, decoded) = await _reader.ReadWithResultAsync<match_status_descriptions>(
            Pool.Catalog, "/descriptions/" + language + "/match_status", cancellation).ConfigureAwait(false);
        PublishLocalized(result, decoded, culture);
        return decoded;
    }

    private Task<match_status_descriptions> GetMatchStatusDescriptionsAsync(CultureInfo? culture) =>
        GetMatchStatusDescriptionsCoreAsync(culture, CancellationToken.None);

    internal async Task<scheduleEndpoint> GetLiveMatchesAsync(CultureInfo? culture, CancellationToken cancellation)
    {
        var language = Language(culture);
        var (result, decoded) = await _reader.ReadWithResultAsync<scheduleEndpoint>(
            Pool.Data, "/sports/" + language + "/schedules/live/schedule", cancellation)
            .ConfigureAwait(false);
        PublishLocalized(result, decoded, culture);
        return decoded;
    }

    internal async Task<scheduleEndpoint> GetMatchesAsync(
        DateTime dateToGet,
        CultureInfo? culture,
        CancellationToken cancellation)
    {
        var language = Language(culture);
        var date = dateToGet.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var (result, decoded) = await _reader.ReadWithResultAsync<scheduleEndpoint>(
            Pool.Data, "/sports/" + language + "/schedules/" + date + "/schedule", cancellation)
            .ConfigureAwait(false);
        PublishLocalized(result, decoded, culture);
        return decoded;
    }

    internal async Task<scheduleEndpoint> GetScheduleAsync(
        int startIndex,
        int limit,
        CultureInfo? culture,
        CancellationToken cancellation)
    {
        var language = Language(culture);
        var query = ApiPath.Query(
            ("start", ApiPath.Number(startIndex)),
            ("limit", ApiPath.Number(limit)));
        var (result, decoded) = await _reader.ReadWithResultAsync<scheduleEndpoint>(
            Pool.Data, "/sports/" + language + "/schedules/pre/schedule" + query, cancellation)
            .ConfigureAwait(false);
        PublishLocalized(result, decoded, culture);
        return decoded;
    }

    internal async Task<fixtureChangesEndpoint> GetFixtureChangesAsync(
        CultureInfo? culture,
        CancellationToken cancellation)
    {
        var language = Language(culture);
        var (result, decoded) = await _reader.ReadWithResultAsync<fixtureChangesEndpoint>(
            Pool.Data, "/sports/" + language + "/fixtures/changes", cancellation).ConfigureAwait(false);
        PublishLocalized(result, decoded, culture);
        return decoded;
    }

    /// <summary>The language of the request goes with the result, also when the call left it to the default.</summary>
    private void PublishLocalized<TData>(RestResult result, TData data, CultureInfo? culture)
        where TData : class =>
        PublishResult(result, data, culture ?? _settings.DefaultLocale);

    /// <summary>A result without a language; the market descriptions never carried theirs either.</summary>
    private void Publish<TData>(RestResult result, TData data)
        where TData : class =>
        PublishResult(result, data, null);

    private void PublishNoData(RestResult result) => PublishResult<object>(result, null, null);

    private void PublishResult<TData>(RestResult result, TData? data, CultureInfo? culture)
        where TData : class
    {
        if (!_results.HasSubscribers)
            return;
        var text = Text(result.Body);
        // Only a refused answer is masked: an error text may echo the request, while data must stay as the API sent it.
        if (result.Status is < 200 or > 299)
            text = _mask.Text(text);
        _results.Publish(RequestResult<TData>.Success(
            data,
            (HttpStatusCode)result.Status,
            text,
            culture,
            result.Body.Length));
    }

    /// <summary>The body as text, without the byte order mark it may start with.</summary>
    private static string Text(byte[] body)
    {
        using var reader = new StreamReader(new MemoryStream(body, writable: false), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// <see cref="Uri"/> takes <c>.</c> and <c>..</c> out of a path, also when they are percent-encoded:
    /// the request would go to another endpoint.
    /// </summary>
    private static void ThrowIfNotASegment(
        string value,
        [CallerArgumentExpression(nameof(value))] string? paramName = null)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        if (value is "." or "..")
            throw new ArgumentException("\"" + value + "\" cannot be a part of a path.", paramName);
    }

    private string Language(CultureInfo? culture)
    {
        var resolved = culture ?? _settings.DefaultLocale;
        ValidateCulture(resolved);
        return resolved.TwoLetterISOLanguageName;
    }

    private static void ValidateCulture(CultureInfo culture)
    {
        if (Feed.AvailableLanguages().Any(c => c.Equals(culture)) == false)
            throw new InvalidOperationException(
                $"Provided culture: {culture.DisplayName} is not supported! Supported cultures are: {string.Join(", ", Feed.AvailableLanguages().Select(c => c.DisplayName))}");
    }
}
