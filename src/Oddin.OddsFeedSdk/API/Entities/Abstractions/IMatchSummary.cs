using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>The summary of a match.</summary>
public interface IMatchSummary
{
    /// <summary>The name of the match.</summary>
    string? Name { get; }

    /// <summary>When the match is scheduled to start.</summary>
    DateTime? ScheduledTime { get; }

    /// <summary>When the match is scheduled to end.</summary>
    DateTime? ScheduledEndTime { get; }

    /// <summary>The id of the sport of the match.</summary>
    URN? SportId { get; }
}
