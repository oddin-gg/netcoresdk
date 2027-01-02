namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>The scoreboard of a match.</summary>
public interface IScoreboard
{
    /// <summary>The team that is currently counter-terrorist.</summary>
    int? CurrentCtTeam { get; }

    /// <summary>The rounds the home side won.</summary>
    int? HomeWonRounds { get; }

    /// <summary>The rounds the away side won.</summary>
    int? AwayWonRounds { get; }

    /// <summary>The current round.</summary>
    int? CurrentRound { get; }

    /// <summary>The kills of the home side.</summary>
    int? HomeKills { get; }

    /// <summary>The kills of the away side.</summary>
    int? AwayKills { get; }

    /// <summary>The turrets the home side destroyed.</summary>
    int? HomeDestroyedTurrets { get; }

    /// <summary>The turrets the away side destroyed.</summary>
    int? AwayDestroyedTurrets { get; }

    /// <summary>The gold of the home side.</summary>
    int? HomeGold { get; }

    /// <summary>The gold of the away side.</summary>
    int? AwayGold { get; }

    /// <summary>The towers the home side destroyed.</summary>
    int? HomeDestroyedTowers { get; }

    /// <summary>The towers the away side destroyed.</summary>
    int? AwayDestroyedTowers { get; }

    /// <summary>The goals of the home side.</summary>
    int? HomeGoals { get; }

    /// <summary>The goals of the away side.</summary>
    int? AwayGoals { get; }

    /// <summary>The time of the match.</summary>
    int? Time { get; }

    /// <summary>The game time of the match.</summary>
    int? GameTime { get; }

    /// <summary>The elapsed time of the match.</summary>
    int? ElapsedTime { get; }

    /// <summary>The team that is currently defending.</summary>
    int? CurrentDefenderTeam { get; }

    // VirtualBasketballScoreboard
    /// <summary>The points of the home side.</summary>
    int? HomePoints { get; }

    /// <summary>The points of the away side.</summary>
    int? AwayPoints { get; }

    /// <summary>The remaining game time of the match.</summary>
    int? RemainingGameTime { get; }

    // TableTennis
    /// <summary>The games of the home side.</summary>
    int? HomeGames { get; }

    /// <summary>The games of the away side.</summary>
    int? AwayGames { get; }

    // eCricket
    /// <summary>The runs of the home side.</summary>
    int? HomeRuns { get; }

    /// <summary>The runs of the away side.</summary>
    int? AwayRuns { get; }

    /// <summary>The wickets the home side lost.</summary>
    int? HomeWicketsFallen { get; }

    /// <summary>The wickets the away side lost.</summary>
    int? AwayWicketsFallen { get; }

    /// <summary>The overs the home side played.</summary>
    int? HomeOversPlayed { get; }

    /// <summary>The overs the away side played.</summary>
    int? AwayOversPlayed { get; }

    /// <summary>The balls the home side played.</summary>
    int? HomeBallsPlayed { get; }

    /// <summary>The balls the away side played.</summary>
    int? AwayBallsPlayed { get; }

    /// <summary>Whether the home side won the coin toss.</summary>
    bool? HomeWonCoinToss { get; }

    /// <summary>Whether the home side is batting.</summary>
    bool? HomeBatting { get; }

    /// <summary>Whether the away side is batting.</summary>
    bool? AwayBatting { get; }

    /// <summary>The inning of the match.</summary>
    int? Inning { get; }

    /// <summary>
    /// Whether the in-game clock is running. <c>true</c> while the clock runs, <c>false</c> while it
    /// stands (a pause within a period, between periods, before the start, after the end).
    /// <c>null</c> means the feed or the API did not say, or the latest status carried no scoreboard
    /// (the other fields are then the last known values); it must never be read as <c>false</c>.
    /// </summary>
    bool? ClockRunning { get; }
}
