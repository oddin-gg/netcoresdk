using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>Live scoreboard of a match. Every value is optional: the feed sends only what the sport has.</summary>
internal sealed record Scoreboard : IScoreboard
{
    public int? CurrentCtTeam { get; init; }

    public int? HomeWonRounds { get; init; }

    public int? AwayWonRounds { get; init; }

    public int? CurrentRound { get; init; }

    public int? HomeKills { get; init; }

    public int? AwayKills { get; init; }

    public int? HomeDestroyedTurrets { get; init; }

    public int? AwayDestroyedTurrets { get; init; }

    public int? HomeGold { get; init; }

    public int? AwayGold { get; init; }

    public int? HomeDestroyedTowers { get; init; }

    public int? AwayDestroyedTowers { get; init; }

    public int? HomeGoals { get; init; }

    public int? AwayGoals { get; init; }

    public int? Time { get; init; }

    public int? GameTime { get; init; }

    public int? ElapsedTime { get; init; }

    public int? CurrentDefenderTeam { get; init; }

    public int? HomePoints { get; init; }

    public int? AwayPoints { get; init; }

    public int? RemainingGameTime { get; init; }

    public int? HomeGames { get; init; }

    public int? AwayGames { get; init; }

    public int? HomeRuns { get; init; }

    public int? AwayRuns { get; init; }

    public int? HomeWicketsFallen { get; init; }

    public int? AwayWicketsFallen { get; init; }

    public int? HomeOversPlayed { get; init; }

    public int? AwayOversPlayed { get; init; }

    public int? HomeBallsPlayed { get; init; }

    public int? AwayBallsPlayed { get; init; }

    public bool? HomeWonCoinToss { get; init; }

    public bool? HomeBatting { get; init; }

    public bool? AwayBatting { get; init; }

    public int? Inning { get; init; }

    public bool? ClockRunning { get; init; }
}
