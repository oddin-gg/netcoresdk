using System.Globalization;
using System.Net;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.API.Abstractions;

public interface IApiClient
{
    IEnumerable<IProducer> GetProducers();

    IBookmakerDetails GetBookmakerDetails();

    Task<sportsEndpoint> GetSports(CultureInfo? culture = null);

    sportTournaments GetTournaments(URN sportId, CultureInfo? culture = null);

    Task<market_descriptions> GetMarketDescriptionsAsync(CultureInfo? culture = null);

    Task<market_descriptions> GetMarketDescriptionsWithDynamicOutcomesAsync(int marketTypeId, string marketVariant,
        CultureInfo? desiredCulture = null);

    Task<HttpStatusCode> PostEventRecoveryRequest(string producerName, URN sportEventId, long requestId, int? nodeId);

    Task<void_reasons> GetMarketVoidReasonsAsync();

    Task<HttpStatusCode> PostEventStatefulRecoveryRequest(string producerName, URN sportEventId, long requestId,
        int? nodeId);

    Task<bool> PostRecoveryRequest(string producerName, long requestId, int? nodeId, long timestamp = default);

    tournamentInfo GetTournament(URN id, CultureInfo? culture = null);

    teamExtended GetCompetitorProfile(URN id, CultureInfo? culture);

    competitorProfileEndpoint GetCompetitorProfileWithPlayers(URN id, CultureInfo? culture);

    player GetPlayerProfile(URN id, CultureInfo? culture = null);

    Task<IMatchSummary> GetMatchSummaryAsync(URN sportEventId, CultureInfo? culture = null);

    matchSummaryEndpoint GetMatchSummary(URN sportEventId, CultureInfo? desiredCulture);

    fixturesEndpoint GetFixture(URN id, CultureInfo? culture);

    match_status_descriptions GetMatchStatusDescriptions(CultureInfo? culture);

    scheduleEndpoint GetLiveMatches(CultureInfo? culture);

    scheduleEndpoint GetMatches(DateTime dateToGet, CultureInfo? culture);

    scheduleEndpoint GetSchedule(int startIndex, int limit, CultureInfo? culture);

    fixtureChangesEndpoint GetFixtureChanges(CultureInfo? culture);

    Task<bool> PostReplayClear(int? nodeId);

    Task<bool> PostReplayStop(int? nodeId);

    Task<replayEndpoint> GetReplaySetContent(int? nodeId);

    Task<bool> PutReplayEvent(URN eventId, int? nodeId);

    Task<bool> DeleteReplayEvent(URN eventId, int? nodeId);

    Task<replayStatusEndpoint> GetStatusOfReplay();

    Task<bool> PostReplayStart(
        int? nodeId,
        int? speed = null,
        int? maxDelay = null,
        bool? useReplayTimestamp = null,
        string? product = null,
        bool? runParallel = null);

    IObservable<T> SubscribeForClass<T>();
}
