using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>The match summary the API answered.</summary>
internal sealed record MatchSummary(
    string? Name,
    DateTime? ScheduledTime,
    DateTime? ScheduledEndTime,
    URN? SportId) : IMatchSummary;
