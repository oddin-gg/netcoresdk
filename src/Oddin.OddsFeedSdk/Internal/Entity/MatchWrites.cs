using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using static Oddin.OddsFeedSdk.Internal.Entity.MatchFields;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// What the API's responses and the feed's live status say about a match, as writes to its caches.
///
/// <para>An element the response leaves out is a field it does not carry, so the field keeps what it
/// had: the schemas make nearly all of them optional, and a missing optional value means "keep what
/// you have", never "reset". An id that is not a URN is left out the same way, rather than failing
/// the whole response. The exception is the scoreboard's clock flag: a status without a scoreboard
/// says nothing of whether the clock runs now, so the scoreboard it keeps has the flag unknown.</para>
/// </summary>
internal static class MatchWrites
{
    /// <summary>A summary's match fields; its status is the live state's.</summary>
    internal static Write Summary(API.Models.sportEvent sportEvent, CultureInfo locale) =>
        Match(Write.From(MatchFields.Summary, locale), sportEvent);

    /// <summary>What a fixture or a schedule says of the match: it only fills.</summary>
    internal static Write Fill(Endpoint endpoint, API.Models.sportEvent sportEvent, CultureInfo locale) =>
        Match(Write.From(endpoint, locale), sportEvent);

    /// <summary>The fixture's own fields.</summary>
    internal static Write Fixture(API.Models.fixture fixture, CultureInfo locale) =>
        Write.From(MatchFields.Fixture, locale)
            .Put(StartTime, ApiValues.Time(fixture.start_time, fixture.start_timeSpecified))
            .Put(FixtureExtraInfo, ExtraInfoOf(fixture.extra_info))
            .Put(
                TvChannels,
                TvChannelsOf(fixture.tv_channels) is { } channels ? (IReadOnlyList<ITvChannel>)channels : null);

    /// <summary>
    /// A summary's live status, its winner included: the summary sends the winner whenever there is
    /// one, so a status without it retracts it; a winner that is not a URN says nothing of it.
    /// </summary>
    internal static LiveWrite Live(API.Models.sportEventStatus status)
    {
        var periods = status.period_scores;
        var scoreboard = status.scoreboard;
        var write = LiveWrite.Of()
            .Put(Status, EnumLookup.EventStatusOfApi(status.status))
            .Put(MatchStatusId, Specified(status.match_status_code, status.match_status_codeSpecified))
            .Put(HomeScore, Specified(status.home_score, status.home_scoreSpecified))
            .Put(AwayScore, Specified(status.away_score, status.away_scoreSpecified))
            .Put(PeriodScores, periods is null ? null : RestPeriods(periods))
            .Put(MatchFields.Scoreboard, scoreboard is null ? null : ScoreboardOf(scoreboard))
            .Amend(MatchFields.Scoreboard, ClockUnknown)
            .Put(ScoreboardAvailable, Specified(status.scoreboard_available, status.scoreboard_availableSpecified));
        var winner = status.winner_id;
        return winner is null ? write.Clear(WinnerId) : write.Put(WinnerId, ApiValues.Urn(winner));
    }

    /// <summary>A summary's winner alone: what it fills while the feed owns the match.</summary>
    internal static LiveWrite Winner(API.Models.sportEventStatus status) =>
        LiveWrite.Of().Put(WinnerId, ApiValues.Urn(status.winner_id));

    /// <summary>
    /// A live message's status. The feed sends the winner once the match has one, and not on every
    /// message, so a message without it, or with one that is not a URN, keeps the winner held.
    /// </summary>
    internal static LiveWrite Live(AMQP.Messages.sportEventStatus status)
    {
        var periods = status.period_scores;
        var scoreboard = status.scoreboard;
        return LiveWrite.Of()
            // the schema requires the attribute: a message without it is Unknown, as in 0.0.x, not a failure
            .Put(Status, status.statusSpecified ? EnumLookup.EventStatusOfFeed(status.status) : EventStatus.Unknown)
            .Put(MatchStatusId, status.match_status)
            .Put(HomeScore, Specified(status.home_score, status.home_scoreSpecified))
            .Put(AwayScore, Specified(status.away_score, status.away_scoreSpecified))
            .Put(PeriodScores, periods is null ? null : FeedPeriods(periods))
            .Put(MatchFields.Scoreboard, scoreboard is null ? null : ScoreboardOf(scoreboard))
            .Amend(MatchFields.Scoreboard, ClockUnknown)
            .Put(ScoreboardAvailable, Specified(status.scoreboard_available, status.scoreboard_availableSpecified))
            .Put(WinnerId, ApiValues.Urn(status.winner_id));
    }

    private static Write Match(Write write, API.Models.sportEvent sportEvent)
    {
        var tournament = sportEvent.tournament;
        var sport = tournament?.sport;
        return write.Put(Name, sportEvent.name)
            .Put(SportId, sport is null ? null : ApiValues.Urn(sport.id))
            .Put(Scheduled, ApiValues.Time(sportEvent.scheduled, sportEvent.scheduledSpecified))
            .Put(ScheduledEnd, ApiValues.Time(sportEvent.scheduled_end, sportEvent.scheduled_endSpecified))
            .Put(LiveOdds, sportEvent.liveodds)
            .Put(
                Competitors,
                CompetitorsOf(sportEvent.competitors) is { } competitors
                    ? (IReadOnlyList<CompetitorRef>)competitors
                    : null)
            .Put(TournamentId, tournament is null ? null : ApiValues.Urn(tournament.id))
            .Put(ExtraInfo, ExtraInfoOf(sportEvent.extra_info));
    }

    private static ImmutableArray<CompetitorRef>? CompetitorsOf(API.Models.sportEventCompetitors? competitors)
    {
        if (competitors is null)
        {
            return null;
        }

        var refs = ImmutableArray.CreateBuilder<CompetitorRef>();
        foreach (var competitor in competitors.competitor)
        {
            URN? id = ApiValues.Urn(competitor.id);
            if (id is not null)
            {
                refs.Add(new CompetitorRef(id, competitor.qualifier));
            }
        }

        return refs.ToImmutable();
    }

    private static ReadOnlyDictionary<string, string>? ExtraInfoOf(API.Models.extraInfo? extraInfo)
    {
        if (extraInfo is null)
        {
            return null;
        }

        var info = new Dictionary<string, string>();
        foreach (var entry in extraInfo.info)
        {
            if (entry.key is not null && entry.value is not null)
            {
                info[entry.key] = entry.value;
            }
        }

        return new ReadOnlyDictionary<string, string>(info);
    }

    private static ImmutableArray<ITvChannel>? TvChannelsOf(API.Models.tvChannels? channels)
    {
        if (channels is null)
        {
            return null;
        }

        var list = ImmutableArray.CreateBuilder<ITvChannel>();
        foreach (var channel in channels.tv_channel)
        {
            if (channel.name is null)
            {
                continue;
            }

            // 0.0.x failed the whole fixture on a channel without its optional stream URL; 1.1.x kept it null
            list.Add(new TvChannelData(
                channel.name,
                channel.stream_url,
                channel.language,
                ApiValues.Time(channel.start_time, channel.start_timeSpecified)));
        }

        return list.ToImmutable();
    }

    /// <summary>In period order, as 0.0.x kept them, whatever order the response sent them in.</summary>
    private static ImmutableArray<IPeriodScore> ByNumber(List<IPeriodScore> periods) =>
        periods.OrderBy(period => period.PeriodNumber).ToImmutableArray();

    private static ImmutableArray<IPeriodScore> RestPeriods(API.Models.periodScores periods)
    {
        var list = new List<IPeriodScore>();
        foreach (var p in periods.period_score)
        {
            if (p.type is null)
            {
                continue;
            }

            list.Add(new PeriodScore
            {
                Type = p.type,
                PeriodNumber = p.number,
                MatchStatusCode = p.match_status_code,
                HomeScore = p.home_score,
                AwayScore = p.away_score,
                HomeWonRounds = Specified(p.home_won_rounds, p.home_won_roundsSpecified),
                AwayWonRounds = Specified(p.away_won_rounds, p.away_won_roundsSpecified),
                HomeKills = Specified(p.home_kills, p.home_killsSpecified),
                AwayKills = Specified(p.away_kills, p.away_killsSpecified),
                HomeGoals = Specified(p.home_goals, p.home_goalsSpecified),
                AwayGoals = Specified(p.away_goals, p.away_goalsSpecified),
                HomePoints = Specified(p.home_points, p.home_pointsSpecified),
                AwayPoints = Specified(p.away_points, p.away_pointsSpecified),
                HomeGames = Specified(p.home_games, p.home_gamesSpecified),
                AwayGames = Specified(p.away_games, p.away_gamesSpecified),
                HomeRuns = Specified(p.home_runs, p.home_runsSpecified),
                AwayRuns = Specified(p.away_runs, p.away_runsSpecified),
                HomeWicketsFallen = Specified(p.home_wickets_fallen, p.home_wickets_fallenSpecified),
                AwayWicketsFallen = Specified(p.away_wickets_fallen, p.away_wickets_fallenSpecified),
                HomeOversPlayed = Specified(p.home_overs_played, p.home_overs_playedSpecified),
                AwayOversPlayed = Specified(p.away_overs_played, p.away_overs_playedSpecified),
                HomeBallsPlayed = Specified(p.home_balls_played, p.home_balls_playedSpecified),
                AwayBallsPlayed = Specified(p.away_balls_played, p.away_balls_playedSpecified),
                HomeWonCoinToss = Specified(p.home_won_coin_toss, p.home_won_coin_tossSpecified),
            });
        }

        return ByNumber(list);
    }

    private static ImmutableArray<IPeriodScore> FeedPeriods(AMQP.Messages.periodscoresType periods)
    {
        var list = new List<IPeriodScore>();
        foreach (var p in periods.period_score)
        {
            if (p.type is null)
            {
                continue;
            }

            list.Add(new PeriodScore
            {
                Type = p.type,
                PeriodNumber = p.number,
                MatchStatusCode = p.match_status_code,
                HomeScore = p.home_score,
                AwayScore = p.away_score,
                HomeWonRounds = Specified(p.home_won_rounds, p.home_won_roundsSpecified),
                AwayWonRounds = Specified(p.away_won_rounds, p.away_won_roundsSpecified),
                HomeKills = Specified(p.home_kills, p.home_killsSpecified),
                AwayKills = Specified(p.away_kills, p.away_killsSpecified),
                HomeGoals = Specified(p.home_goals, p.home_goalsSpecified),
                AwayGoals = Specified(p.away_goals, p.away_goalsSpecified),
                HomePoints = Specified(p.home_points, p.home_pointsSpecified),
                AwayPoints = Specified(p.away_points, p.away_pointsSpecified),
                HomeGames = Specified(p.home_games, p.home_gamesSpecified),
                AwayGames = Specified(p.away_games, p.away_gamesSpecified),
                HomeRuns = Specified(p.home_runs, p.home_runsSpecified),
                AwayRuns = Specified(p.away_runs, p.away_runsSpecified),
                HomeWicketsFallen = Specified(p.home_wickets_fallen, p.home_wickets_fallenSpecified),
                AwayWicketsFallen = Specified(p.away_wickets_fallen, p.away_wickets_fallenSpecified),
                HomeOversPlayed = Specified(p.home_overs_played, p.home_overs_playedSpecified),
                AwayOversPlayed = Specified(p.away_overs_played, p.away_overs_playedSpecified),
                HomeBallsPlayed = Specified(p.home_balls_played, p.home_balls_playedSpecified),
                AwayBallsPlayed = Specified(p.away_balls_played, p.away_balls_playedSpecified),
                HomeWonCoinToss = Specified(p.home_won_coin_toss, p.home_won_coin_tossSpecified),
            });
        }

        return ByNumber(list);
    }

    private static Scoreboard ScoreboardOf(API.Models.scoreboard s) => new()
    {
        CurrentCtTeam = Specified(s.current_ct_team, s.current_ct_teamSpecified),
        HomeWonRounds = Specified(s.home_won_rounds, s.home_won_roundsSpecified),
        AwayWonRounds = Specified(s.away_won_rounds, s.away_won_roundsSpecified),
        CurrentRound = Specified(s.current_round, s.current_roundSpecified),
        HomeKills = Specified(s.home_kills, s.home_killsSpecified),
        AwayKills = Specified(s.away_kills, s.away_killsSpecified),
        HomeDestroyedTurrets = Specified(s.home_destroyed_turrets, s.home_destroyed_turretsSpecified),
        AwayDestroyedTurrets = Specified(s.away_destroyed_turrets, s.away_destroyed_turretsSpecified),
        HomeGold = Specified(s.home_gold, s.home_goldSpecified),
        AwayGold = Specified(s.away_gold, s.away_goldSpecified),
        HomeDestroyedTowers = Specified(s.home_destroyed_towers, s.home_destroyed_towersSpecified),
        AwayDestroyedTowers = Specified(s.away_destroyed_towers, s.away_destroyed_towersSpecified),
        HomeGoals = Specified(s.home_goals, s.home_goalsSpecified),
        AwayGoals = Specified(s.away_goals, s.away_goalsSpecified),
        Time = Specified(s.time, s.timeSpecified),
        GameTime = Specified(s.game_time, s.game_timeSpecified),
        ElapsedTime = Specified(s.elapsed_time, s.elapsed_timeSpecified),
        CurrentDefenderTeam = Specified(s.current_def_team, s.current_def_teamSpecified),
        HomePoints = Specified(s.home_points, s.home_pointsSpecified),
        AwayPoints = Specified(s.away_points, s.away_pointsSpecified),
        HomeGames = Specified(s.home_games, s.home_gamesSpecified),
        AwayGames = Specified(s.away_games, s.away_gamesSpecified),
        RemainingGameTime = Specified(s.remaining_game_time, s.remaining_game_timeSpecified),
        HomeRuns = Specified(s.home_runs, s.home_runsSpecified),
        AwayRuns = Specified(s.away_runs, s.away_runsSpecified),
        HomeWicketsFallen = Specified(s.home_wickets_fallen, s.home_wickets_fallenSpecified),
        AwayWicketsFallen = Specified(s.away_wickets_fallen, s.away_wickets_fallenSpecified),
        HomeOversPlayed = Specified(s.home_overs_played, s.home_overs_playedSpecified),
        HomeBallsPlayed = Specified(s.home_balls_played, s.home_balls_playedSpecified),
        AwayOversPlayed = Specified(s.away_overs_played, s.away_overs_playedSpecified),
        AwayBallsPlayed = Specified(s.away_balls_played, s.away_balls_playedSpecified),
        HomeWonCoinToss = Specified(s.home_won_coin_toss, s.home_won_coin_tossSpecified),
        HomeBatting = Specified(s.home_batting, s.home_battingSpecified),
        AwayBatting = Specified(s.away_batting, s.away_battingSpecified),
        Inning = Specified(s.inning, s.inningSpecified),
        ClockRunning = Specified(s.clock_running, s.clock_runningSpecified),
    };

    private static Scoreboard ScoreboardOf(AMQP.Messages.scoreboard s) => new()
    {
        CurrentCtTeam = Specified(s.current_ct_team, s.current_ct_teamSpecified),
        HomeWonRounds = Specified(s.home_won_rounds, s.home_won_roundsSpecified),
        AwayWonRounds = Specified(s.away_won_rounds, s.away_won_roundsSpecified),
        CurrentRound = Specified(s.current_round, s.current_roundSpecified),
        HomeKills = Specified(s.home_kills, s.home_killsSpecified),
        AwayKills = Specified(s.away_kills, s.away_killsSpecified),
        HomeDestroyedTurrets = Specified(s.home_destroyed_turrets, s.home_destroyed_turretsSpecified),
        AwayDestroyedTurrets = Specified(s.away_destroyed_turrets, s.away_destroyed_turretsSpecified),
        HomeGold = Specified(s.home_gold, s.home_goldSpecified),
        AwayGold = Specified(s.away_gold, s.away_goldSpecified),
        HomeDestroyedTowers = Specified(s.home_destroyed_towers, s.home_destroyed_towersSpecified),
        AwayDestroyedTowers = Specified(s.away_destroyed_towers, s.away_destroyed_towersSpecified),
        HomeGoals = Specified(s.home_goals, s.home_goalsSpecified),
        AwayGoals = Specified(s.away_goals, s.away_goalsSpecified),
        Time = Specified(s.time, s.timeSpecified),
        GameTime = Specified(s.game_time, s.game_timeSpecified),
        ElapsedTime = Specified(s.elapsed_time, s.elapsed_timeSpecified),
        CurrentDefenderTeam = Specified(s.current_def_team, s.current_def_teamSpecified),
        HomePoints = Specified(s.home_points, s.home_pointsSpecified),
        AwayPoints = Specified(s.away_points, s.away_pointsSpecified),
        HomeGames = Specified(s.home_games, s.home_gamesSpecified),
        AwayGames = Specified(s.away_games, s.away_gamesSpecified),
        RemainingGameTime = Specified(s.remaining_game_time, s.remaining_game_timeSpecified),
        HomeRuns = Specified(s.home_runs, s.home_runsSpecified),
        AwayRuns = Specified(s.away_runs, s.away_runsSpecified),
        HomeWicketsFallen = Specified(s.home_wickets_fallen, s.home_wickets_fallenSpecified),
        AwayWicketsFallen = Specified(s.away_wickets_fallen, s.away_wickets_fallenSpecified),
        HomeOversPlayed = Specified(s.home_overs_played, s.home_overs_playedSpecified),
        HomeBallsPlayed = Specified(s.home_balls_played, s.home_balls_playedSpecified),
        AwayOversPlayed = Specified(s.away_overs_played, s.away_overs_playedSpecified),
        AwayBallsPlayed = Specified(s.away_balls_played, s.away_balls_playedSpecified),
        HomeWonCoinToss = Specified(s.home_won_coin_toss, s.home_won_coin_tossSpecified),
        HomeBatting = Specified(s.home_batting, s.home_battingSpecified),
        AwayBatting = Specified(s.away_batting, s.away_battingSpecified),
        Inning = Specified(s.inning, s.inningSpecified),
        ClockRunning = Specified(s.clock_running, s.clock_runningSpecified),
    };

    /// <summary>
    /// The scoreboard with the clock flag unknown: a status without a scoreboard does not say whether
    /// the clock runs now, whatever the last scoreboard said, so the rest of it stays as the last known.
    /// </summary>
    private static Scoreboard ClockUnknown(Scoreboard s) =>
        s.ClockRunning is null ? s : s with { ClockRunning = null };

    private static int? Specified(int value, bool specified) => specified ? value : null;

    private static double? Specified(double value, bool specified) => specified ? value : null;

    private static bool? Specified(bool value, bool specified) => specified ? value : null;
}
