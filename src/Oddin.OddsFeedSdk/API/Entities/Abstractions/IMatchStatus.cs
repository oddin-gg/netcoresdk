using System.Globalization;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>The status of a match.</summary>
public interface IMatchStatus : ICompetitionStatus
{
    /// <summary>The scores of the periods of the match.</summary>
    IEnumerable<IPeriodScore>? PeriodScores { get; }

    /// <summary>The id of the match status.</summary>
    int? MatchStatusId { get; }

    /// <summary>The description of the match status.</summary>
    ILocalizedNamedValue? MatchStatus { get; }

    /// <summary>The home score of the match.</summary>
    double? HomeScore { get; }

    /// <summary>The away score of the match.</summary>
    double? AwayScore { get; }

    /// <summary>Whether a scoreboard is available for the match.</summary>
    bool IsScoreboardAvailable { get; }

    /// <summary>The scoreboard of the match.</summary>
    IScoreboard? Scoreboard { get; }

    /// <summary>The description of the match status in the given culture.</summary>
    ILocalizedNamedValue? GetMatchStatus(CultureInfo culture);
}
