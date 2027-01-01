using System.Globalization;
using System.Reflection;
using System.Text;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Messages;
using Oddin.OddsFeedSdk.Tests.Xml;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// Every vendored feed fixture of a message the client gets, taken through a session the way the feed
/// delivers it, and every field of what the client then reads: the message, its markets and outcomes.
/// The fixtures carry a fixed timestamp; each is stamped now, so the live state takes it as current.
/// The Java tests of an odds change also read the match's status, periods and scoreboard from the live
/// state. That half comes with the sports data, so the map leaves those tests to that part.
/// </summary>
public class FeedMessageGoldenTest : IAsyncLifetime
{
    private const string Match = SessionDispatchWorld.Match;
    private static readonly string[] AllGroups = ["all"];

    private readonly SessionDispatchWorld _world = new();
    private long _now;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _world.DisposeAsync();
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
    }

    [Fact]
    [Golden("odds_change/odds_change_closed_with_winner.xml")]
    public void OddsChangeClosedWithWinner()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_closed_with_winner.xml");
        AssertMessage(change, null);
        Assert.Null(change.Markets);
    }

    [Fact]
    [Golden("odds_change/odds_change_cricket_scoreboard.xml")]
    public void OddsChangeCricketScoreboard()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_cricket_scoreboard.xml");
        AssertMessage(change, null);
        Assert.Null(change.Markets);
    }

    [Fact]
    [Golden("odds_change/odds_change_moba_scoreboard.xml")]
    public void OddsChangeMobaScoreboard()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_moba_scoreboard.xml");
        AssertMessage(change, null);
        Assert.Null(change.Markets);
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
    }

    [Fact]
    [Golden("odds_change/odds_change_points_scoreboard.xml")]
    public void OddsChangePointsScoreboard()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_points_scoreboard.xml");
        AssertMessage(change, null);
        Assert.Null(change.Markets);
    }

    [Fact]
    [Golden("odds_change/odds_change_rounds_scoreboard.xml")]
    public void OddsChangeRoundsScoreboard()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_rounds_scoreboard.xml");
        AssertMessage(change, null);
        Assert.Null(change.Markets);
    }

    [Fact]
    [Golden("odds_change/odds_change_set_based_classic_sport.xml")]
    public void OddsChangeSetBasedClassicSport()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_set_based_classic_sport.xml");
        AssertMessage(change, null);
        Assert.Null(change.Markets);
    }

    [Fact]
    [Golden("odds_change/odds_change_table_tennis_scoreboard.xml")]
    public void OddsChangeTableTennisScoreboard()
    {
        var change = (IOddsChange<ISportEvent>)Deliver("odds_change/odds_change_table_tennis_scoreboard.xml");
        AssertMessage(change, null);
        Assert.Null(change.Markets);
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
        _world.Handle(dispatcher, xml);
        var received = Assert.Single(_world.Listener.Messages);
        Assert.Empty(_world.Listener.Unparsable);
        Assert.Equal(0, dispatcher.SdkFailures + dispatcher.CallbackFailures);
        return received.Message!;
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
