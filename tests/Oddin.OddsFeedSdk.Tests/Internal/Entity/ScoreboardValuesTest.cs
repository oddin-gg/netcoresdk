using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Xunit;
using static Oddin.OddsFeedSdk.Internal.Entity.MatchFields;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>
/// Every scoreboard and period score value, set to a number of its own, so that two values swapped in
/// the mapping fail.
/// </summary>
public class ScoreboardValuesTest
{
    private static readonly URN Match = new("od:match:198314");

    private readonly SplitClock _time = new();
    private readonly FeedClock _clock;
    private readonly LiveState<URN> _live;

    public ScoreboardValuesTest()
    {
        _clock = FeedClock.Of(_time);
        _live = new LiveState<URN>(100, _clock);
    }

    [Fact]
    public void EveryScoreboardValueIsKeptFromEitherSide()
    {
        var rest = new Oddin.OddsFeedSdk.API.Models.sportEventStatus
        {
            status = "live",
            scoreboard = new Oddin.OddsFeedSdk.API.Models.scoreboard
            {
                current_ct_team = 1,
                current_ct_teamSpecified = true,
                home_won_rounds = 2,
                home_won_roundsSpecified = true,
                away_won_rounds = 3,
                away_won_roundsSpecified = true,
                current_round = 4,
                current_roundSpecified = true,
                home_kills = 5,
                home_killsSpecified = true,
                away_kills = 6,
                away_killsSpecified = true,
                home_destroyed_turrets = 7,
                home_destroyed_turretsSpecified = true,
                away_destroyed_turrets = 8,
                away_destroyed_turretsSpecified = true,
                home_gold = 9,
                home_goldSpecified = true,
                away_gold = 10,
                away_goldSpecified = true,
                home_destroyed_towers = 11,
                home_destroyed_towersSpecified = true,
                away_destroyed_towers = 12,
                away_destroyed_towersSpecified = true,
                home_goals = 13,
                home_goalsSpecified = true,
                away_goals = 14,
                away_goalsSpecified = true,
                time = 15,
                timeSpecified = true,
                game_time = 16,
                game_timeSpecified = true,
                elapsed_time = 17,
                elapsed_timeSpecified = true,
                current_def_team = 18,
                current_def_teamSpecified = true,
                home_points = 19,
                home_pointsSpecified = true,
                away_points = 20,
                away_pointsSpecified = true,
                home_games = 21,
                home_gamesSpecified = true,
                away_games = 22,
                away_gamesSpecified = true,
                remaining_game_time = 23,
                remaining_game_timeSpecified = true,
                home_runs = 24,
                home_runsSpecified = true,
                away_runs = 25,
                away_runsSpecified = true,
                home_wickets_fallen = 26,
                home_wickets_fallenSpecified = true,
                away_wickets_fallen = 27,
                away_wickets_fallenSpecified = true,
                home_overs_played = 28,
                home_overs_playedSpecified = true,
                home_balls_played = 29,
                home_balls_playedSpecified = true,
                away_overs_played = 30,
                away_overs_playedSpecified = true,
                away_balls_played = 31,
                away_balls_playedSpecified = true,
                home_won_coin_toss = true,
                home_won_coin_tossSpecified = true,
                home_batting = false,
                home_battingSpecified = true,
                away_batting = true,
                away_battingSpecified = true,
                inning = 32,
                inningSpecified = true,
                clock_running = false,
                clock_runningSpecified = true,
            },
        };
        _live.RestWriteIfQuiet(Match, MatchWrites.Live(rest), () => false);
        Assert.Equal(ExpectedScoreboard(), _live.Get(Match)!.Get(MatchFields.Scoreboard));

        var feed = new Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus
        {
            status = 1,
            statusSpecified = true,
            scoreboard = new Oddin.OddsFeedSdk.AMQP.Messages.scoreboard
            {
                current_ct_team = 1,
                current_ct_teamSpecified = true,
                home_won_rounds = 2,
                home_won_roundsSpecified = true,
                away_won_rounds = 3,
                away_won_roundsSpecified = true,
                current_round = 4,
                current_roundSpecified = true,
                home_kills = 5,
                home_killsSpecified = true,
                away_kills = 6,
                away_killsSpecified = true,
                home_destroyed_turrets = 7,
                home_destroyed_turretsSpecified = true,
                away_destroyed_turrets = 8,
                away_destroyed_turretsSpecified = true,
                home_gold = 9,
                home_goldSpecified = true,
                away_gold = 10,
                away_goldSpecified = true,
                home_destroyed_towers = 11,
                home_destroyed_towersSpecified = true,
                away_destroyed_towers = 12,
                away_destroyed_towersSpecified = true,
                home_goals = 13,
                home_goalsSpecified = true,
                away_goals = 14,
                away_goalsSpecified = true,
                time = 15,
                timeSpecified = true,
                game_time = 16,
                game_timeSpecified = true,
                elapsed_time = 17,
                elapsed_timeSpecified = true,
                current_def_team = 18,
                current_def_teamSpecified = true,
                home_points = 19,
                home_pointsSpecified = true,
                away_points = 20,
                away_pointsSpecified = true,
                home_games = 21,
                home_gamesSpecified = true,
                away_games = 22,
                away_gamesSpecified = true,
                remaining_game_time = 23,
                remaining_game_timeSpecified = true,
                home_runs = 24,
                home_runsSpecified = true,
                away_runs = 25,
                away_runsSpecified = true,
                home_wickets_fallen = 26,
                home_wickets_fallenSpecified = true,
                away_wickets_fallen = 27,
                away_wickets_fallenSpecified = true,
                home_overs_played = 28,
                home_overs_playedSpecified = true,
                home_balls_played = 29,
                home_balls_playedSpecified = true,
                away_overs_played = 30,
                away_overs_playedSpecified = true,
                away_balls_played = 31,
                away_balls_playedSpecified = true,
                home_won_coin_toss = true,
                home_won_coin_tossSpecified = true,
                home_batting = false,
                home_battingSpecified = true,
                away_batting = true,
                away_battingSpecified = true,
                inning = 32,
                inningSpecified = true,
                clock_running = false,
                clock_runningSpecified = true,
            },
        };
        var other = new LiveState<URN>(100, _clock);
        other.FeedWriteIfNewer(Match, 1, 1, 0, _clock.MonoMillis(), MatchWrites.Live(feed));
        Assert.Equal(ExpectedScoreboard(), other.Get(Match)!.Get(MatchFields.Scoreboard));
    }

    [Fact]
    public void EveryPeriodScoreValueIsKeptFromEitherSide()
    {
        var restPeriods = new Oddin.OddsFeedSdk.API.Models.periodScores();
        restPeriods.period_score.Add(new Oddin.OddsFeedSdk.API.Models.periodScore
        {
            type = "inning",
            number = 1,
            match_status_code = 2,
            home_score = 3.5,
            away_score = 4.5,
            home_won_rounds = 5,
            home_won_roundsSpecified = true,
            away_won_rounds = 6,
            away_won_roundsSpecified = true,
            home_kills = 7,
            home_killsSpecified = true,
            away_kills = 8,
            away_killsSpecified = true,
            home_goals = 9,
            home_goalsSpecified = true,
            away_goals = 10,
            away_goalsSpecified = true,
            home_points = 11,
            home_pointsSpecified = true,
            away_points = 12,
            away_pointsSpecified = true,
            home_games = 13,
            home_gamesSpecified = true,
            away_games = 14,
            away_gamesSpecified = true,
            home_runs = 15,
            home_runsSpecified = true,
            away_runs = 16,
            away_runsSpecified = true,
            home_wickets_fallen = 17,
            home_wickets_fallenSpecified = true,
            away_wickets_fallen = 18,
            away_wickets_fallenSpecified = true,
            home_overs_played = 19,
            home_overs_playedSpecified = true,
            away_overs_played = 20,
            away_overs_playedSpecified = true,
            home_balls_played = 21,
            home_balls_playedSpecified = true,
            away_balls_played = 22,
            away_balls_playedSpecified = true,
            home_won_coin_toss = true,
            home_won_coin_tossSpecified = true,
        });
        var rest = new Oddin.OddsFeedSdk.API.Models.sportEventStatus { status = "live", period_scores = restPeriods };
        _live.RestWriteIfQuiet(Match, MatchWrites.Live(rest), () => false);
        Assert.Equal(ExpectedPeriodScore(), _live.Get(Match)!.Get(PeriodScores)![0]);

        var feedPeriods = new Oddin.OddsFeedSdk.AMQP.Messages.periodscoresType();
        feedPeriods.period_score.Add(new Oddin.OddsFeedSdk.AMQP.Messages.periodScoreType
        {
            type = "inning",
            number = 1,
            match_status_code = 2,
            home_score = 3.5,
            away_score = 4.5,
            home_won_rounds = 5,
            home_won_roundsSpecified = true,
            away_won_rounds = 6,
            away_won_roundsSpecified = true,
            home_kills = 7,
            home_killsSpecified = true,
            away_kills = 8,
            away_killsSpecified = true,
            home_goals = 9,
            home_goalsSpecified = true,
            away_goals = 10,
            away_goalsSpecified = true,
            home_points = 11,
            home_pointsSpecified = true,
            away_points = 12,
            away_pointsSpecified = true,
            home_games = 13,
            home_gamesSpecified = true,
            away_games = 14,
            away_gamesSpecified = true,
            home_runs = 15,
            home_runsSpecified = true,
            away_runs = 16,
            away_runsSpecified = true,
            home_wickets_fallen = 17,
            home_wickets_fallenSpecified = true,
            away_wickets_fallen = 18,
            away_wickets_fallenSpecified = true,
            home_overs_played = 19,
            home_overs_playedSpecified = true,
            away_overs_played = 20,
            away_overs_playedSpecified = true,
            home_balls_played = 21,
            home_balls_playedSpecified = true,
            away_balls_played = 22,
            away_balls_playedSpecified = true,
            home_won_coin_toss = true,
            home_won_coin_tossSpecified = true,
        });
        var feed = new Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus
        {
            status = 1,
            statusSpecified = true,
            period_scores = feedPeriods,
        };
        var other = new LiveState<URN>(100, _clock);
        other.FeedWriteIfNewer(Match, 1, 1, 0, _clock.MonoMillis(), MatchWrites.Live(feed));
        Assert.Equal(ExpectedPeriodScore(), other.Get(Match)!.Get(PeriodScores)![0]);
    }

    private static Scoreboard ExpectedScoreboard() => new()
    {
        CurrentCtTeam = 1,
        HomeWonRounds = 2,
        AwayWonRounds = 3,
        CurrentRound = 4,
        HomeKills = 5,
        AwayKills = 6,
        HomeDestroyedTurrets = 7,
        AwayDestroyedTurrets = 8,
        HomeGold = 9,
        AwayGold = 10,
        HomeDestroyedTowers = 11,
        AwayDestroyedTowers = 12,
        HomeGoals = 13,
        AwayGoals = 14,
        Time = 15,
        GameTime = 16,
        ElapsedTime = 17,
        CurrentDefenderTeam = 18,
        HomePoints = 19,
        AwayPoints = 20,
        HomeGames = 21,
        AwayGames = 22,
        RemainingGameTime = 23,
        HomeRuns = 24,
        AwayRuns = 25,
        HomeWicketsFallen = 26,
        AwayWicketsFallen = 27,
        HomeOversPlayed = 28,
        HomeBallsPlayed = 29,
        AwayOversPlayed = 30,
        AwayBallsPlayed = 31,
        HomeWonCoinToss = true,
        HomeBatting = false,
        AwayBatting = true,
        Inning = 32,
        ClockRunning = false,
    };

    private static PeriodScore ExpectedPeriodScore() => new()
    {
        Type = "inning",
        PeriodNumber = 1,
        MatchStatusCode = 2,
        HomeScore = 3.5,
        AwayScore = 4.5,
        HomeWonRounds = 5,
        AwayWonRounds = 6,
        HomeKills = 7,
        AwayKills = 8,
        HomeGoals = 9,
        AwayGoals = 10,
        HomePoints = 11,
        AwayPoints = 12,
        HomeGames = 13,
        AwayGames = 14,
        HomeRuns = 15,
        AwayRuns = 16,
        HomeWicketsFallen = 17,
        AwayWicketsFallen = 18,
        HomeOversPlayed = 19,
        AwayOversPlayed = 20,
        HomeBallsPlayed = 21,
        AwayBallsPlayed = 22,
        HomeWonCoinToss = true,
    };
}
