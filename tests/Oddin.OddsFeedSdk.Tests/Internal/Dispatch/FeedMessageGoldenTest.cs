using System.Globalization;
using System.Reflection;
using System.Text;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Entity;
using Oddin.OddsFeedSdk.Tests.Internal.Messages;
using Oddin.OddsFeedSdk.Tests.Xml;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// Every vendored feed fixture of a message the client gets, taken through a session the way the feed
/// delivers it, and every field of what the client then reads: the message, its markets and outcomes,
/// and for an odds change that carries a match status, the match's status in the callback - each
/// period score and the scoreboard field by field, so a field that lands in the wrong place, or in
/// none, fails here. The fixtures carry a fixed timestamp; each is stamped now, so the live state
/// takes it as current.
/// </summary>
public class FeedMessageGoldenTest : IAsyncLifetime
{
    private const string Match = SessionDispatchWorld.Match;
    private static readonly string[] AllGroups = ["all"];

    private readonly List<LiveState<URN>.LiveValues?> _statuses = new();
    private EntityWorld _entities = null!;
    private SessionDispatchWorld _world = null!;
    private long _now;

    public async ValueTask InitializeAsync()
    {
        _entities = await EntityWorld.StartAsync();
        _world = new SessionDispatchWorld(entities: _entities);
    }

    public async ValueTask DisposeAsync()
    {
        await _world.DisposeAsync();
        await _entities.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>A fixture added upstream must get its golden test here, not pass unseen.</summary>
    [Fact]
    public void EveryFixtureOfADeliveredMessageHasItsGoldenTest()
    {
        string root = Path.Combine(XmlFixtures.Vendored(), "test", "fixtures", "feed");
        var fixtures = Directory.GetFiles(root, "*.xml", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
            .Where(name => !name.StartsWith("alive", StringComparison.Ordinal)
                && !name.StartsWith("snapshot_complete", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
        var tested = typeof(FeedMessageGoldenTest)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(method => method.GetCustomAttribute<GoldenAttribute>()?.Value)
            .Where(value => value is not null)
            .Select(value => value!)
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(fixtures, tested);
    }

    // ---- odds changes

    [Fact]
    [Golden("odds_change/odds_change_markets_only.xml")]
    public void OddsChangeMarketsOnly()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_markets_only.xml");
        AssertMessage(change, 2049987833L);
        List<IMarketWithOdds> markets = change.Markets!.ToList();
        Assert.Equal(3, markets.Count);
        AssertMarket(markets[0], 1, MarketStatus.ACTIVE, true);
        AssertSpecifiers(markets[0]);
        AssertMarket(markets[1], 89, MarketStatus.SUSPENDED, false);
        AssertSpecifiers(markets[1], ("threshold", "113.5"));
        AssertMarket(markets[2], 1, MarketStatus.ACTIVE, false);
        AssertSpecifiers(markets[2], ("variant", "way:two"), ("way", "two"));
        AssertOutcomes(markets[0].OutcomeOdds, ("1", 1.5, 0.65, true), ("2", 2.5, 0.35, true));
        AssertOutcomes(markets[1].OutcomeOdds, ("4", 0.0, 0.0, false), ("5", 0.0, 0.0, false));
        AssertOutcomes(markets[2].OutcomeOdds, ("od:player:1234", 1.85, 0.0, true));
        AssertOutcomesWithoutWhatTheFeedNeverSends(markets);
        Assert.All(_statuses, status => Assert.Null(status));
    }

    [Fact]
    [Golden("odds_change/odds_change_soccer_scoreboard.xml")]
    public void OddsChangeSoccerScoreboard()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_soccer_scoreboard.xml");
        AssertMessage(change, 101L);
        IMarketWithOdds market = Assert.Single(change.Markets!);
        AssertMarket(market, 1, MarketStatus.ACTIVE, false);
        AssertSpecifiers(market, ("variant", "way:two"), ("way", "two"));
        AssertOutcomes(market.OutcomeOdds, ("1", 1.85, 0.0, true), ("2", 1.85, 0.0, true));
        AssertOutcomesWithoutWhatTheFeedNeverSends(change.Markets!);
        LiveState<URN>.LiveValues status = Status(EventStatus.Live, 0, 1.0, 0.0, true);
        AssertPeriods(
            status,
            Period(
                "half",
                1,
                0,
                1.0,
                0.0,
                (nameof(IPeriodScore.HomeGoals), 1),
                (nameof(IPeriodScore.AwayGoals), 0)),
            Period("half", 2, 0, 0.0, 0.0));
        AssertScoreboard(
            status,
            Map(
                (nameof(Scoreboard.HomeGoals), 1),
                (nameof(Scoreboard.AwayGoals), 0),
                (nameof(Scoreboard.Time), 65),
                (nameof(Scoreboard.GameTime), 120),
                (nameof(Scoreboard.ElapsedTime), 0)));
    }

    [Fact]
    [Golden("odds_change/odds_change_closed_with_winner.xml")]
    public void OddsChangeClosedWithWinner()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_closed_with_winner.xml");
        AssertMessage(change, null);
        Assert.Null(change.Markets);
        // the feed's winner (KD-21)
        LiveState<URN>.LiveValues status = Status(
            EventStatus.Finished,
            1,
            3.0,
            2.0,
            false,
            new URN("od:competitor:47214"));
        AssertPeriods(
            status,
            Period("round", 1, 0, 1.0, 0.0),
            Period("round", 2, 0, 0.0, 1.0));
        Assert.Null(status.Get(MatchFields.Scoreboard));
    }

    [Fact]
    [Golden("odds_change/odds_change_cricket_scoreboard.xml")]
    public void OddsChangeCricketScoreboard()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_cricket_scoreboard.xml");
        AssertMessage(change, null);
        Assert.Null(change.Markets);
        LiveState<URN>.LiveValues status = Status(EventStatus.Live, 0, 0.0, 0.0, true);
        AssertPeriods(
            status,
            Period(
                "inning",
                1,
                0,
                156.0,
                120.0,
                (nameof(IPeriodScore.HomeRuns), 156),
                (nameof(IPeriodScore.AwayRuns), 120),
                (nameof(IPeriodScore.HomeWicketsFallen), 4),
                (nameof(IPeriodScore.AwayWicketsFallen), 6),
                (nameof(IPeriodScore.HomeOversPlayed), 15),
                (nameof(IPeriodScore.AwayOversPlayed), 18),
                (nameof(IPeriodScore.HomeBallsPlayed), 3),
                (nameof(IPeriodScore.AwayBallsPlayed), 2),
                (nameof(IPeriodScore.HomeWonCoinToss), true)));
        AssertScoreboard(
            status,
            Map(
                (nameof(Scoreboard.HomeRuns), 156),
                (nameof(Scoreboard.AwayRuns), 120),
                (nameof(Scoreboard.HomeWicketsFallen), 4),
                (nameof(Scoreboard.AwayWicketsFallen), 6),
                (nameof(Scoreboard.HomeOversPlayed), 15),
                (nameof(Scoreboard.HomeBallsPlayed), 3),
                (nameof(Scoreboard.AwayOversPlayed), 18),
                (nameof(Scoreboard.AwayBallsPlayed), 2),
                (nameof(Scoreboard.HomeWonCoinToss), true),
                (nameof(Scoreboard.HomeBatting), true),
                (nameof(Scoreboard.AwayBatting), false),
                (nameof(Scoreboard.Inning), 1)));
    }

    [Fact]
    [Golden("odds_change/odds_change_moba_scoreboard.xml")]
    public void OddsChangeMobaScoreboard()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_moba_scoreboard.xml");
        AssertMessage(change, null);
        Assert.Null(change.Markets);
        LiveState<URN>.LiveValues status = Status(EventStatus.Live, 0, 0.0, 0.0, true);
        AssertPeriods(status);
        AssertScoreboard(
            status,
            Map(
                (nameof(Scoreboard.HomeKills), 20),
                (nameof(Scoreboard.AwayKills), 18),
                (nameof(Scoreboard.HomeDestroyedTurrets), 3),
                (nameof(Scoreboard.AwayDestroyedTurrets), 1),
                (nameof(Scoreboard.HomeDestroyedTowers), 4),
                (nameof(Scoreboard.AwayDestroyedTowers), 2),
                (nameof(Scoreboard.HomeGold), 52000),
                (nameof(Scoreboard.AwayGold), 48000)));
    }

    [Fact]
    [Golden("odds_change/odds_change_ehockey_scoreboard.xml")]
    public void OddsChangeEhockeyScoreboard()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_ehockey_scoreboard.xml");
        AssertMessage(change, 102L, "od:match:198330");
        IMarketWithOdds market = Assert.Single(change.Markets!);
        AssertMarket(market, 1, MarketStatus.ACTIVE, false);
        AssertSpecifiers(market, ("variant", "way:two"), ("way", "two"));
        AssertOutcomes(market.OutcomeOdds, ("1", 1.85, 0.0, true), ("2", 1.85, 0.0, true));
        LiveState<URN>.LiveValues status = Status(EventStatus.Live, 0, 1.0, 0.0, true);
        AssertPeriods(
            status,
            Period(
                "period",
                1,
                0,
                1.0,
                0.0,
                (nameof(IPeriodScore.HomeGoals), 1),
                (nameof(IPeriodScore.AwayGoals), 0)));
        AssertScoreboard(
            status,
            Map(
                (nameof(Scoreboard.HomeGoals), 1),
                (nameof(Scoreboard.AwayGoals), 0),
                (nameof(Scoreboard.Time), 754),
                (nameof(Scoreboard.GameTime), 754),
                (nameof(Scoreboard.ClockRunning), false)));
    }

    [Fact]
    [Golden("odds_change/odds_change_points_scoreboard.xml")]
    public void OddsChangePointsScoreboard()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_points_scoreboard.xml");
        AssertMessage(change, null);
        Assert.Null(change.Markets);
        LiveState<URN>.LiveValues status = Status(EventStatus.Live, 0, 92.0, 88.0, true);
        AssertPeriods(
            status,
            Period(
                "quarter",
                4,
                0,
                21.0,
                14.0,
                (nameof(IPeriodScore.HomePoints), 21),
                (nameof(IPeriodScore.AwayPoints), 14)));
        AssertScoreboard(
            status,
            Map(
                (nameof(Scoreboard.HomePoints), 92),
                (nameof(Scoreboard.AwayPoints), 88),
                (nameof(Scoreboard.RemainingGameTime), 45),
                (nameof(Scoreboard.ElapsedTime), 675)));
    }

    [Fact]
    [Golden("odds_change/odds_change_rounds_scoreboard.xml")]
    public void OddsChangeRoundsScoreboard()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_rounds_scoreboard.xml");
        AssertMessage(change, null);
        Assert.Null(change.Markets);
        LiveState<URN>.LiveValues status = Status(EventStatus.Live, 0, 1.0, 0.0, true);
        AssertPeriods(
            status,
            Period(
                "map",
                1,
                0,
                1.0,
                0.0,
                (nameof(IPeriodScore.HomeWonRounds), 16),
                (nameof(IPeriodScore.AwayWonRounds), 9)),
            Period("map", 2, 0, 0.0, 0.0));
        AssertScoreboard(
            status,
            Map(
                (nameof(Scoreboard.CurrentCtTeam), 1),
                (nameof(Scoreboard.CurrentDefenderTeam), 2),
                (nameof(Scoreboard.HomeWonRounds), 10),
                (nameof(Scoreboard.AwayWonRounds), 5),
                (nameof(Scoreboard.CurrentRound), 16)));
    }

    [Fact]
    [Golden("odds_change/odds_change_set_based_classic_sport.xml")]
    public void OddsChangeSetBasedClassicSport()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_set_based_classic_sport.xml");
        AssertMessage(change, null);
        Assert.Null(change.Markets);
        LiveState<URN>.LiveValues status = Status(EventStatus.Live, 1, 1.0, 1.0, false);
        AssertPeriods(
            status,
            Period(
                "set",
                1,
                1,
                1.0,
                0.0,
                (nameof(Oddin.OddsFeedSdk.Internal.Entity.PeriodScore.HomeGames), 6),
                (nameof(Oddin.OddsFeedSdk.Internal.Entity.PeriodScore.AwayGames), 4)),
            Period(
                "set",
                2,
                1,
                0.0,
                1.0,
                (nameof(Oddin.OddsFeedSdk.Internal.Entity.PeriodScore.HomeGames), 3),
                (nameof(Oddin.OddsFeedSdk.Internal.Entity.PeriodScore.AwayGames), 6)),
            Period(
                "set",
                3,
                1,
                0.0,
                0.0,
                (nameof(Oddin.OddsFeedSdk.Internal.Entity.PeriodScore.HomeGames), 2),
                (nameof(Oddin.OddsFeedSdk.Internal.Entity.PeriodScore.AwayGames), 1)));
        Assert.Null(status.Get(MatchFields.Scoreboard));
    }

    [Fact]
    [Golden("odds_change/odds_change_table_tennis_scoreboard.xml")]
    public void OddsChangeTableTennisScoreboard()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_table_tennis_scoreboard.xml");
        AssertMessage(change, null);
        Assert.Null(change.Markets);
        LiveState<URN>.LiveValues status = Status(EventStatus.Live, 0, 2.0, 1.0, true);
        AssertPeriods(
            status,
            Period(
                "game",
                1,
                0,
                11.0,
                7.0,
                (nameof(IPeriodScore.HomePoints), 11),
                (nameof(IPeriodScore.AwayPoints), 7)),
            Period(
                "game",
                2,
                0,
                9.0,
                11.0,
                (nameof(IPeriodScore.HomePoints), 9),
                (nameof(IPeriodScore.AwayPoints), 11)),
            Period(
                "game",
                3,
                0,
                11.0,
                4.0,
                (nameof(IPeriodScore.HomePoints), 11),
                (nameof(IPeriodScore.AwayPoints), 4)));
        AssertScoreboard(
            status,
            Map(
                (nameof(Scoreboard.HomeGames), 2),
                (nameof(Scoreboard.AwayGames), 1)));
    }

    // ---- the other messages

    [Fact]
    [Golden("bet_stop/bet_stop_all_groups.xml")]
    public void BetStopAllGroups()
    {
        var stop = (IBetStop<ISportEvent>)Deliver("bet_stop/bet_stop_all_groups.xml");
        AssertMessage(stop, null);
        Assert.Equal(AllGroups, stop.Groups);
        Assert.Equal(MarketStatus.SUSPENDED, stop.MarketStatus);
    }

    [Fact]
    [Golden("bet_stop/bet_stop_minimal.xml")]
    public void BetStopMinimal()
    {
        var stop = (IBetStop<ISportEvent>)Deliver("bet_stop/bet_stop_minimal.xml");
        AssertMessage(stop, null);
        Assert.Null(stop.Groups);
        Assert.Equal(MarketStatus.SUSPENDED, stop.MarketStatus);
    }

    [Fact]
    [Golden("bet_settlement/bet_settlement.xml")]
    public void BetSettlement()
    {
        var settlement = (IBetSettlement<ISportEvent>)Deliver("bet_settlement/bet_settlement.xml");
        AssertMessage(settlement, null);
#pragma warning disable CS0618 // The getters the feed never sends are part of the golden.
        Assert.Equal(BetSettlementCertainty.Unknown, settlement.Certainty);
#pragma warning restore CS0618
        List<IMarketWithSettlement> markets = settlement.Markets!.ToList();
        Assert.Equal(2, markets.Count);
        Assert.Equal(1, markets[0].Id);
        AssertSpecifiers(markets[0]);
        Assert.Equal(0, markets[0].VoidReason);
        Assert.Equal(0, markets[0].VoidReasonId);
        Assert.Null(markets[0].VoidReasonParams);
        Assert.Equal(MarketStatus.DEACTIVATED, markets[0].MarketStatus);
        Assert.Equal(42, markets[1].Id);
        AssertSpecifiers(markets[1], ("setnr", "1"));
        List<IOutcomeSettlement> first = markets[0].OutcomeSettlements.ToList();
        Assert.Equal(2, first.Count);
        AssertOutcomeSettlement(first[0], "1", OutcomeResult.Won, null, null);
        AssertOutcomeSettlement(first[1], "2", OutcomeResult.Lost, null, null);
        IOutcomeSettlement second = Assert.Single(markets[1].OutcomeSettlements);
        AssertOutcomeSettlement(second, "1", OutcomeResult.Won, VoidFactor.Half, null);
    }

    [Fact]
    [Golden("rollback_bet_settlement/rollback_bet_settlement.xml")]
    public void RollbackBetSettlement()
    {
        var rollback = (IRollbackBetSettlement<ISportEvent>)Deliver(
            "rollback_bet_settlement/rollback_bet_settlement.xml");
        AssertMessage(rollback, null);
        List<IMarket> markets = rollback.Markets!.ToList();
        Assert.Equal(2, markets.Count);
        Assert.Equal(1, markets[0].Id);
        AssertSpecifiers(markets[0]);
        Assert.Equal(2, markets[1].Id);
        AssertSpecifiers(markets[1], ("mapnr", "2"));
    }

    [Fact]
    [Golden("bet_cancel/bet_cancel.xml")]
    public void BetCancel()
    {
        var cancel = (IBetCancel<ISportEvent>)Deliver("bet_cancel/bet_cancel.xml");
        AssertMessage(cancel, null);
        Assert.Equal(1777800000000L, cancel.StartTime!.Value);
        Assert.Equal(1777832981000L, cancel.EndTime!.Value);
        Assert.Null(cancel.SupersededBy);
        List<IMarketCancel> markets = cancel.Markets!.ToList();
        Assert.Equal(3, markets.Count);
        Assert.Equal(1, markets[0].Id);
        AssertSpecifiers(markets[0]);
        Assert.Equal(0, markets[0].VoidReason);
        Assert.Equal(0, markets[0].VoidReasonId);
        Assert.Null(markets[0].VoidReasonParams);
        Assert.Equal(42, markets[1].Id);
        AssertSpecifiers(markets[1], ("setnr", "1"));
        Assert.Equal(0, markets[1].VoidReason);
        Assert.Equal(0, markets[1].VoidReasonId);
        Assert.Null(markets[1].VoidReasonParams);
        Assert.Equal(17, markets[2].Id);
        AssertSpecifiers(markets[2], ("mapnr", "2"));
        Assert.Equal(1, markets[2].VoidReason);
        Assert.Equal(4, markets[2].VoidReasonId);
        Assert.Equal("minutes=5", markets[2].VoidReasonParams);
    }

    [Fact]
    [Golden("rollback_bet_cancel/rollback_bet_cancel.xml")]
    public void RollbackBetCancel()
    {
        var rollback = (IRollbackBetCancel<ISportEvent>)Deliver("rollback_bet_cancel/rollback_bet_cancel.xml");
        AssertMessage(rollback, null);
        Assert.Equal(1777800000000L, rollback.StartTime!.Value);
        Assert.Equal(1777832981000L, rollback.EndTime!.Value);
        IMarket market = Assert.Single(rollback.Markets!);
        Assert.Equal(1, market.Id);
        AssertSpecifiers(market);
    }

    [Fact]
    [Golden("fixture_change/fixture_change.xml")]
    public void FixtureChange()
    {
        var change = (IFixtureChange<ISportEvent>)Deliver("fixture_change/fixture_change.xml");
        AssertMessage(change, null);
        Assert.Equal(FixtureChangeType.NEW, change.ChangeType);
        Assert.Null(change.NextLiveTime);
#pragma warning disable CS0618 // The getter the feed never sends is part of the golden.
        Assert.Equal(0L, change.StartTime);
#pragma warning restore CS0618
    }

    private object Deliver(string fixture)
    {
        _now = _world.Clock.WallMillis();
        string xml = SessionDispatchWorld.Stamped(
            SessionDispatchWorld.FromLiveProducer(Fixtures.Read("feed/" + fixture)),
            _now);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Listener.OnOdds = message =>
        {
            // read only when the message carries a status: else the read loads the summary
            bool carriesStatus = Encoding.UTF8.GetString(message.RawMessage)
                .Contains("<sport_event_status", StringComparison.Ordinal);
            _statuses.Add(carriesStatus ? _world.Matches!.CachedLive(message.Event.Id) : null);
        };
        _world.Handle(dispatcher, xml);
        var received = Assert.Single(_world.Listener.Messages);
        Assert.Empty(_world.Listener.Unparsable);
        Assert.Equal(0, dispatcher.SdkFailures + dispatcher.CallbackFailures);
        return received.Message!;
    }

    /// <summary>
    /// The match's status as the callback read it, its own fields asserted as the period scores' are: a
    /// field not given here must be null. The period scores and the scoreboard are asserted apart, and
    /// nothing in this world describes a match status, so the match status description is not held.
    /// </summary>
    private LiveState<URN>.LiveValues Status(
        EventStatus expected,
        int matchStatusId,
        double home,
        double away,
        bool scoreboard,
        URN? winner = null)
    {
        LiveState<URN>.LiveValues status = _statuses[0]
            ?? throw new InvalidOperationException("the match's status in the callback");
        Assert.Equal(expected, status.Get(MatchFields.Status));
        Assert.Equal(matchStatusId, status.Get(MatchFields.MatchStatusId));
        Assert.Equal(home, status.Get(MatchFields.HomeScore));
        Assert.Equal(away, status.Get(MatchFields.AwayScore));
        Assert.Equal(scoreboard, status.Get(MatchFields.ScoreboardAvailable));
        Assert.Equal(winner, status.Get(MatchFields.WinnerId));
        return status;
    }

    private static void AssertPeriods(
        LiveState<URN>.LiveValues status,
        params SortedDictionary<string, object?>[] expected)
    {
        IReadOnlyList<IPeriodScore> periods = status.Get(MatchFields.PeriodScores) ?? [];
        Assert.Equal(expected.Length, periods.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            AssertValues(expected[i], PeriodValues(periods[i]));
        }
    }

    private static void AssertScoreboard(
        LiveState<URN>.LiveValues status,
        SortedDictionary<string, object?> expected)
    {
        Scoreboard scoreboard = status.Get(MatchFields.Scoreboard)
            ?? throw new InvalidOperationException("a scoreboard");
        AssertValues(expected, ScoreboardValues(scoreboard));
    }

    private static SortedDictionary<string, object?> Period(
        string type,
        int number,
        int code,
        double home,
        double away,
        params (string Key, object? Value)[] extra)
    {
        var map = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            [nameof(IPeriodScore.Type)] = type,
            [nameof(IPeriodScore.PeriodNumber)] = number,
            [nameof(IPeriodScore.MatchStatusCode)] = code,
            [nameof(IPeriodScore.HomeScore)] = home,
            [nameof(IPeriodScore.AwayScore)] = away,
        };
        foreach ((string key, object? value) in extra)
        {
            map[key] = value;
        }

        return map;
    }

    private static SortedDictionary<string, object?> Map(params (string Key, object? Value)[] entries)
    {
        var map = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach ((string key, object? value) in entries)
        {
            map[key] = value;
        }

        return map;
    }

    /// <summary>Every field of the period score that has a value, by name: what is not here is null.</summary>
    private static SortedDictionary<string, object?> PeriodValues(IPeriodScore period)
    {
        var values = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        Add(values, nameof(IPeriodScore.Type), period.Type);
        Add(values, nameof(IPeriodScore.PeriodNumber), period.PeriodNumber);
        Add(values, nameof(IPeriodScore.MatchStatusCode), period.MatchStatusCode);
        Add(values, nameof(IPeriodScore.HomeScore), period.HomeScore);
        Add(values, nameof(IPeriodScore.AwayScore), period.AwayScore);
        Add(values, nameof(IPeriodScore.HomeWonRounds), period.HomeWonRounds);
        Add(values, nameof(IPeriodScore.AwayWonRounds), period.AwayWonRounds);
        Add(values, nameof(IPeriodScore.HomeKills), period.HomeKills);
        Add(values, nameof(IPeriodScore.AwayKills), period.AwayKills);
        Add(values, nameof(IPeriodScore.HomeGoals), period.HomeGoals);
        Add(values, nameof(IPeriodScore.AwayGoals), period.AwayGoals);
        Add(values, nameof(IPeriodScore.HomePoints), period.HomePoints);
        Add(values, nameof(IPeriodScore.AwayPoints), period.AwayPoints);
        Add(values, nameof(IPeriodScore.HomeRuns), period.HomeRuns);
        Add(values, nameof(IPeriodScore.AwayRuns), period.AwayRuns);
        Add(values, nameof(IPeriodScore.HomeWicketsFallen), period.HomeWicketsFallen);
        Add(values, nameof(IPeriodScore.AwayWicketsFallen), period.AwayWicketsFallen);
        Add(values, nameof(IPeriodScore.HomeOversPlayed), period.HomeOversPlayed);
        Add(values, nameof(IPeriodScore.AwayOversPlayed), period.AwayOversPlayed);
        Add(values, nameof(IPeriodScore.HomeBallsPlayed), period.HomeBallsPlayed);
        Add(values, nameof(IPeriodScore.AwayBallsPlayed), period.AwayBallsPlayed);
        Add(values, nameof(IPeriodScore.HomeWonCoinToss), period.HomeWonCoinToss);
        if (period is Oddin.OddsFeedSdk.Internal.Entity.PeriodScore score)
        {
            Add(values, nameof(Oddin.OddsFeedSdk.Internal.Entity.PeriodScore.HomeGames), score.HomeGames);
            Add(values, nameof(Oddin.OddsFeedSdk.Internal.Entity.PeriodScore.AwayGames), score.AwayGames);
        }

        return values;
    }

    /// <summary>Every field of the scoreboard that has a value, by name: what is not here is null.</summary>
    private static SortedDictionary<string, object?> ScoreboardValues(Scoreboard scoreboard)
    {
        var values = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        Add(values, nameof(Scoreboard.CurrentCtTeam), scoreboard.CurrentCtTeam);
        Add(values, nameof(Scoreboard.HomeWonRounds), scoreboard.HomeWonRounds);
        Add(values, nameof(Scoreboard.AwayWonRounds), scoreboard.AwayWonRounds);
        Add(values, nameof(Scoreboard.CurrentRound), scoreboard.CurrentRound);
        Add(values, nameof(Scoreboard.HomeKills), scoreboard.HomeKills);
        Add(values, nameof(Scoreboard.AwayKills), scoreboard.AwayKills);
        Add(values, nameof(Scoreboard.HomeDestroyedTurrets), scoreboard.HomeDestroyedTurrets);
        Add(values, nameof(Scoreboard.AwayDestroyedTurrets), scoreboard.AwayDestroyedTurrets);
        Add(values, nameof(Scoreboard.HomeGold), scoreboard.HomeGold);
        Add(values, nameof(Scoreboard.AwayGold), scoreboard.AwayGold);
        Add(values, nameof(Scoreboard.HomeDestroyedTowers), scoreboard.HomeDestroyedTowers);
        Add(values, nameof(Scoreboard.AwayDestroyedTowers), scoreboard.AwayDestroyedTowers);
        Add(values, nameof(Scoreboard.HomeGoals), scoreboard.HomeGoals);
        Add(values, nameof(Scoreboard.AwayGoals), scoreboard.AwayGoals);
        Add(values, nameof(Scoreboard.Time), scoreboard.Time);
        Add(values, nameof(Scoreboard.GameTime), scoreboard.GameTime);
        Add(values, nameof(Scoreboard.ElapsedTime), scoreboard.ElapsedTime);
        Add(values, nameof(Scoreboard.CurrentDefenderTeam), scoreboard.CurrentDefenderTeam);
        Add(values, nameof(Scoreboard.HomePoints), scoreboard.HomePoints);
        Add(values, nameof(Scoreboard.AwayPoints), scoreboard.AwayPoints);
        Add(values, nameof(Scoreboard.HomeGames), scoreboard.HomeGames);
        Add(values, nameof(Scoreboard.AwayGames), scoreboard.AwayGames);
        Add(values, nameof(Scoreboard.RemainingGameTime), scoreboard.RemainingGameTime);
        Add(values, nameof(Scoreboard.HomeRuns), scoreboard.HomeRuns);
        Add(values, nameof(Scoreboard.AwayRuns), scoreboard.AwayRuns);
        Add(values, nameof(Scoreboard.HomeWicketsFallen), scoreboard.HomeWicketsFallen);
        Add(values, nameof(Scoreboard.AwayWicketsFallen), scoreboard.AwayWicketsFallen);
        Add(values, nameof(Scoreboard.HomeOversPlayed), scoreboard.HomeOversPlayed);
        Add(values, nameof(Scoreboard.HomeBallsPlayed), scoreboard.HomeBallsPlayed);
        Add(values, nameof(Scoreboard.AwayOversPlayed), scoreboard.AwayOversPlayed);
        Add(values, nameof(Scoreboard.AwayBallsPlayed), scoreboard.AwayBallsPlayed);
        Add(values, nameof(Scoreboard.HomeWonCoinToss), scoreboard.HomeWonCoinToss);
        Add(values, nameof(Scoreboard.HomeBatting), scoreboard.HomeBatting);
        Add(values, nameof(Scoreboard.AwayBatting), scoreboard.AwayBatting);
        Add(values, nameof(Scoreboard.Inning), scoreboard.Inning);
        Add(values, nameof(Scoreboard.ClockRunning), scoreboard.ClockRunning);
        return values;
    }

    private static void Add(SortedDictionary<string, object?> values, string name, object? value)
    {
        if (value is not null)
        {
            values[name] = value;
        }
    }

    private static void AssertValues(
        SortedDictionary<string, object?> expected,
        SortedDictionary<string, object?> actual)
    {
        Assert.Equal(expected.Keys, actual.Keys);
        foreach ((string key, object? value) in expected)
        {
            Assert.Equal(value, actual[key]);
        }
    }

    private void AssertMessage(IEventMessage<ISportEvent> message, long? requestId, string match = Match)
    {
        Assert.Equal(new URN(match), message.Event.Id);
        Assert.IsType<FakeEvent>(message.Event);
        Assert.Equal(2, message.Producer.Id);
        Assert.Equal(requestId, message.RequestId);
        Assert.Equal(_now, message.Timestamps.Created);
        Assert.Contains(
            "timestamp=\"" + _now.ToString(CultureInfo.InvariantCulture) + "\"",
            Encoding.UTF8.GetString(message.RawMessage),
            StringComparison.Ordinal);
    }

    private static void AssertMarket(IMarketWithOdds market, int id, MarketStatus status, bool favourite)
    {
        Assert.Equal(id, market.Id);
        Assert.Equal(status, market.Status);
        Assert.Equal(favourite, market.IsFavorite);
    }

    private static void AssertSpecifiers(IMarket market, params (string Key, string Value)[] expected)
    {
        (string Key, string Value)[] actual = market.Specifiers
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => (pair.Key, pair.Value))
            .ToArray();
        Assert.Equal(expected.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(), actual);
    }

    private static void AssertOutcomes(
        IEnumerable<IOutcomeOdds>? outcomes,
        params (string Id, double Odds, double Probabilities, bool Active)[] expected)
    {
        List<IOutcomeOdds> actual = outcomes!.ToList();
        Assert.Equal(expected.Length, actual.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].Id, actual[i].Id);
            Assert.Equal(expected[i].Odds, actual[i].GetOdds());
            Assert.Equal(expected[i].Probabilities, actual[i].Probabilities);
            Assert.Equal(expected[i].Active, actual[i].Active);
        }
    }

    private static void AssertOutcomeSettlement(
        IOutcomeSettlement outcome,
        string id,
        OutcomeResult result,
        VoidFactor? voidFactor,
        double? deadHeatFactor)
    {
        Assert.Equal(id, outcome.Id);
        Assert.Equal(result, outcome.OutcomeResult);
        Assert.Equal(voidFactor, outcome.VoidFactor);
        Assert.Equal(deadHeatFactor, outcome.DeadHeatFactor);
#pragma warning disable CS0618 // The getter the feed never sends is part of the golden.
        Assert.Equal(0, outcome.RefId);
#pragma warning restore CS0618
    }

    private static void AssertOutcomesWithoutWhatTheFeedNeverSends(IEnumerable<IMarketWithOdds> markets)
    {
        foreach (IMarketWithOdds market in markets)
        {
#pragma warning disable CS0618 // The getter the feed never sends is part of the golden.
            Assert.Equal(0, market.RefId);
#pragma warning restore CS0618
            foreach (IOutcomeOdds outcome in market.OutcomeOdds ?? [])
            {
#pragma warning disable CS0618 // The getter the feed never sends is part of the golden.
                Assert.Equal(0, outcome.RefId);
#pragma warning restore CS0618
                Assert.Null(outcome.AdditionalProbabilities);
            }
        }
    }

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class GoldenAttribute : Attribute
    {
        internal GoldenAttribute(string value) => Value = value;

        internal string Value { get; }
    }
}
