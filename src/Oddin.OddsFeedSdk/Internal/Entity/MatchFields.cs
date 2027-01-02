using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// The fields of a match, of its fixture and of its live state, and the endpoints that write them,
/// as <c>CACHE-FIELDS.md</c> has them. The values are kept as the API sends them where the façade
/// gives them a meaning - the live odds availability, the extra info a sport format comes from - so
/// the façade, not the cache, keeps 0.0.x's reading of them.
/// </summary>
internal static class MatchFields
{
    // the match, by its summary
    internal static readonly Field<string> Name = Field<string>.Localized("name");
    internal static readonly Field<URN> SportId = Field<URN>.Shared("sport id");
    internal static readonly Field<DateTime?> Scheduled = Field<DateTime?>.Shared("scheduled time");
    internal static readonly Field<DateTime?> ScheduledEnd = Field<DateTime?>.Shared("scheduled end time");

    /// <summary>The <c>liveodds</c> attribute as sent; the façade reads its absence as 0.0.x did.</summary>
    internal static readonly Field<string> LiveOdds = Field<string>.Shared("live odds availability");

    internal static readonly Field<IReadOnlyList<CompetitorRef>> Competitors =
        Field<IReadOnlyList<CompetitorRef>>.Shared("competitors");

    internal static readonly Field<URN> TournamentId = Field<URN>.Shared("tournament id");
    internal static readonly Field<IReadOnlyDictionary<string, string>> ExtraInfo =
        Field<IReadOnlyDictionary<string, string>>.Shared("extra info");

    /// <summary>
    /// The match summary: the authoritative source of every match field but the live state. Every
    /// one is optional in the schema, so a summary that leaves one out keeps it.
    /// </summary>
    internal static readonly Endpoint Summary = new(
        "match summary",
        [Name, SportId, Scheduled, ScheduledEnd, LiveOdds, Competitors, TournamentId, ExtraInfo],
        []);

    /// <summary>The fixture and the schedules describe the match too, and only fill what the summary has not.</summary>
    internal static readonly Endpoint FixtureOfMatch = new("fixture", [], []);

    internal static readonly Endpoint Schedule = new("schedule", [], []);

    // the fixture, a cache of its own
    internal static readonly Field<DateTime?> StartTime = Field<DateTime?>.Shared("start time");

    /// <summary>The fixture's own extra info, which can differ from the match's; 0.0.x kept both too.</summary>
    internal static readonly Field<IReadOnlyDictionary<string, string>> FixtureExtraInfo =
        Field<IReadOnlyDictionary<string, string>>.Shared("fixture extra info");

    internal static readonly Field<IReadOnlyList<ITvChannel>> TvChannels =
        Field<IReadOnlyList<ITvChannel>>.Shared("tv channels");

    /// <summary>The fixture endpoint, authoritative for the fixture's fields; none of them is always sent.</summary>
    internal static readonly Endpoint Fixture = new(
        "fixture",
        [StartTime, FixtureExtraInfo, TvChannels],
        []);

    // the live state: the feed's while it is live, the summary's once it is quiet
    internal static readonly Field<EventStatus?> Status = Field<EventStatus?>.Shared("status");
    internal static readonly Field<int?> MatchStatusId = Field<int?>.Shared("match status id");
    internal static readonly Field<double?> HomeScore = Field<double?>.Shared("home score");
    internal static readonly Field<double?> AwayScore = Field<double?>.Shared("away score");
    internal static readonly Field<IReadOnlyList<IPeriodScore>> PeriodScores =
        Field<IReadOnlyList<IPeriodScore>>.Shared("period scores");

    internal static readonly Field<Scoreboard> Scoreboard = Field<Scoreboard>.Shared("scoreboard");
    internal static readonly Field<bool?> ScoreboardAvailable = Field<bool?>.Shared("scoreboard available");

    /// <summary>
    /// With the live status, as both the feed and the summary send it: the feed's is taken when it
    /// has one, and never cleared by a message without; a summary retracts it once the feed is
    /// quiet, and while it is not, fills one the feed has not sent.
    /// </summary>
    internal static readonly Field<URN> WinnerId = Field<URN>.Shared("winner id");

    /// <summary>A competitor of a match, in the order the match lists them.</summary>
    internal sealed record CompetitorRef(URN Id, string? Qualifier);

    /// <summary>A TV channel of a fixture; a channel sent without its stream URL has none.</summary>
    internal sealed record TvChannelData(string Name, string? StreamUrl, string? Language, DateTime? StartTime)
        : ITvChannel
    {
        CultureInfo? ITvChannel.Language => CultureOf(Language);

        private static CultureInfo? CultureOf(string? language)
        {
            if (string.IsNullOrWhiteSpace(language))
            {
                return null;
            }

            try
            {
                return CultureInfo.GetCultureInfo(language);
            }
            catch (CultureNotFoundException)
            {
                return null;
            }
        }
    }
}
