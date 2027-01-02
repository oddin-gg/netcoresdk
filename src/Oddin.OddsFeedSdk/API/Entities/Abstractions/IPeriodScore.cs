namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>The score of one period of a match.</summary>
public interface IPeriodScore
{
    /// <summary>The home score of the period.</summary>
    double HomeScore { get; }

    /// <summary>The away score of the period.</summary>
    double AwayScore { get; }

    /// <summary>The number of the period.</summary>
    int PeriodNumber { get; }

    /// <summary>The code of the match status in the period.</summary>
    int MatchStatusCode { get; }

    /// <summary>The type of the period.</summary>
    string Type { get; }

    /// <summary>The rounds the home side won in the period.</summary>
    int? HomeWonRounds { get; }

    /// <summary>The rounds the away side won in the period.</summary>
    int? AwayWonRounds { get; }

    /// <summary>The kills of the home side in the period.</summary>
    int? HomeKills { get; }

    /// <summary>The kills of the away side in the period.</summary>
    int? AwayKills { get; }

    /// <summary>The goals of the home side in the period.</summary>
    int? HomeGoals { get; }

    /// <summary>The goals of the away side in the period.</summary>
    int? AwayGoals { get; }

    /// <summary>The points of the home side in the period.</summary>
    int? HomePoints { get; }

    /// <summary>The points of the away side in the period.</summary>
    int? AwayPoints { get; }

    /// <summary>The runs of the home side in the period.</summary>
    int? HomeRuns { get; }

    /// <summary>The runs of the away side in the period.</summary>
    int? AwayRuns { get; }

    /// <summary>The wickets the home side lost in the period.</summary>
    int? HomeWicketsFallen { get; }

    /// <summary>The wickets the away side lost in the period.</summary>
    int? AwayWicketsFallen { get; }

    /// <summary>The overs the home side played in the period.</summary>
    int? HomeOversPlayed { get; }

    /// <summary>The overs the away side played in the period.</summary>
    int? AwayOversPlayed { get; }

    /// <summary>The balls the home side played in the period.</summary>
    int? HomeBallsPlayed { get; }

    /// <summary>The balls the away side played in the period.</summary>
    int? AwayBallsPlayed { get; }

    /// <summary>Whether the home side won the coin toss.</summary>
    bool? HomeWonCoinToss { get; }
}
