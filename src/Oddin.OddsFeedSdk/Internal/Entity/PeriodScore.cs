using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>One period's score, as the feed or the summary sent it.</summary>
internal sealed record PeriodScore : IPeriodScore
{
    public double HomeScore { get; init; }

    public double AwayScore { get; init; }

    public int PeriodNumber { get; init; }

    public int MatchStatusCode { get; init; }

    public string Type { get; init; } = string.Empty;

    public int? HomeWonRounds { get; init; }

    public int? AwayWonRounds { get; init; }

    public int? HomeKills { get; init; }

    public int? AwayKills { get; init; }

    public int? HomeGoals { get; init; }

    public int? AwayGoals { get; init; }

    public int? HomePoints { get; init; }

    public int? AwayPoints { get; init; }

    public int? HomeRuns { get; init; }

    public int? AwayRuns { get; init; }

    public int? HomeWicketsFallen { get; init; }

    public int? AwayWicketsFallen { get; init; }

    public int? HomeOversPlayed { get; init; }

    public int? AwayOversPlayed { get; init; }

    public int? HomeBallsPlayed { get; init; }

    public int? AwayBallsPlayed { get; init; }

    public bool? HomeWonCoinToss { get; init; }

    /// <summary>The games the home side won in the period; Java only, not in the public interface.</summary>
    internal int? HomeGames { get; init; }

    /// <summary>The games the away side won in the period; Java only, not in the public interface.</summary>
    internal int? AwayGames { get; init; }
}
