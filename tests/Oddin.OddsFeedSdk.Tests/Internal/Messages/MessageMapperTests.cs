using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.AMQP.EventArguments;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Messages;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Messages;

public class MessageMapperTests
{
    private const string MatchId = "od:match:198314";
    private const string MatchKey = "hi.-.live.odds_change.5.od:match.198314.-";

    private static readonly string[] GroupsWithEmptyMiddle = ["a", "", "b"];
    private static readonly string[] GroupsWithEmptyFirst = ["", "a"];
    private static readonly string[] GroupsWithOnlyEmpty = [""];
    private static readonly string[] SpecifierKeysAB = ["a", "b"];
    private static readonly string[] SpecifierKeysOrdinal = ["A", "a", "b"];
    private static readonly string[] SpecifierKeysSymbols = ["A", "a1", "a_b"];
    private static readonly string[] GroupsAB = ["a", "b"];

    private sealed class FakeOutOfMemoryException : OutOfMemoryException
    {
    }

    private static IOddsChange<ISportEvent> MapOdds(MapperTestWorld world, string xml) =>
        world.Mapper.MapOddsChange<ISportEvent>(
            MapperTestWorld.Decode<odds_change>(xml),
            MapperTestWorld.Route(MatchKey),
            [],
            MapperTestWorld.Times(),
            []);

    private static IBetStop<ISportEvent> MapBetStop(MapperTestWorld world, string xml) =>
        world.Mapper.MapBetStop<ISportEvent>(
            MapperTestWorld.Decode<bet_stop>(xml),
            MapperTestWorld.Route("hi.-.live.bet_stop.5.od:match.198314.-"),
            [],
            MapperTestWorld.Times(),
            []);

    private static IBetSettlement<ISportEvent> MapBetSettlement(MapperTestWorld world, string xml) =>
        world.Mapper.MapBetSettlement<ISportEvent>(
            MapperTestWorld.Decode<bet_settlement>(xml),
            MapperTestWorld.Route("hi.-.live.bet_settlement.5.od:match.198314.-"),
            [],
            MapperTestWorld.Times(),
            []);

    private static IBetCancel<ISportEvent> MapBetCancel(MapperTestWorld world, string xml) =>
        world.Mapper.MapBetCancel<ISportEvent>(
            MapperTestWorld.Decode<bet_cancel>(xml),
            MapperTestWorld.Route("hi.-.live.bet_cancel.5.od:match.198314.-"),
            [],
            MapperTestWorld.Times(),
            []);

    private static IRollbackBetSettlement<ISportEvent> MapRollbackSettlement(MapperTestWorld world, string xml) =>
        world.Mapper.MapRollbackBetSettlement<ISportEvent>(
            MapperTestWorld.Decode<rollback_bet_settlement>(xml),
            MapperTestWorld.Route("hi.-.live.rollback_bet_settlement.5.od:match.198314.-"),
            [],
            MapperTestWorld.Times(),
            []);

    private static IRollbackBetCancel<ISportEvent> MapRollbackCancel(MapperTestWorld world, string xml) =>
        world.Mapper.MapRollbackBetCancel<ISportEvent>(
            MapperTestWorld.Decode<rollback_bet_cancel>(xml),
            MapperTestWorld.Route("hi.-.live.rollback_bet_cancel.5.od:match.198314.-"),
            [],
            MapperTestWorld.Times(),
            []);

    private static IFixtureChange<ISportEvent> MapFixtureChange(MapperTestWorld world, string xml) =>
        world.Mapper.MapFixtureChange<ISportEvent>(
            MapperTestWorld.Decode<fixture_change>(xml),
            MapperTestWorld.Route("hi.-.live.fixture_change.5.od:match.198314.-"),
            [],
            MapperTestWorld.Times(),
            []);

    private static string OddsChange(string inner = "", string attributes = "") =>
        $"<odds_change product=\"2\" event_id=\"{MatchId}\" timestamp=\"{MapperTestWorld.Created}\"{attributes}>{inner}</odds_change>";

    private static IMarketWithOdds MapOddsMarket(string? specifiers = null)
    {
        var world = new MapperTestWorld();
        var message = new odds_change
        {
            product = 2,
            event_id = MatchId,
            timestamp = 1,
            odds = new odds_changeodds
            {
                market =
                [
                    new oddsChangeMarket
                    {
                        id = 1,
                        statusSpecified = true,
                        status = 1,
                        specifiers = specifiers,
                    },
                ],
            },
        };
        return world.Mapper.MapOddsChange<ISportEvent>(
                message,
                MapperTestWorld.Route(MatchKey),
                [],
                MapperTestWorld.Times(1),
                [])
            .Markets!.Single();
    }

    [Fact]
    public void OddsChangeWithoutOddsOrWithoutAMarketHasNoMarkets()
    {
        var world = new MapperTestWorld();
        Assert.Null(MapOdds(world, OddsChange()).Markets);
        Assert.Null(MapOdds(world, OddsChange("<odds/>")).Markets);
    }

    [Fact]
    public void OddsMarketWithoutAnOutcomeHasNoOutcomeOdds()
    {
        var world = new MapperTestWorld();
        var market = MapOdds(world, OddsChange("<odds><market id=\"1\" status=\"1\"/></odds>")).Markets!.Single();

        Assert.Null(market.OutcomeOdds);
    }

    [Theory]
    [InlineData(-4, MarketStatus.CANCELLED)]
    [InlineData(-3, MarketStatus.SETTLED)]
    [InlineData(-2, MarketStatus.HANDED_OVER)]
    [InlineData(-1, MarketStatus.SUSPENDED)]
    [InlineData(0, MarketStatus.DEACTIVATED)]
    [InlineData(1, MarketStatus.ACTIVE)]
    public void EveryMarketStatusIsMapped(int value, MarketStatus expected)
    {
        var world = new MapperTestWorld();
        var text = value.ToString(CultureInfo.InvariantCulture);
        Assert.Equal(
            expected,
            MapOdds(world, OddsChange($"<odds><market id=\"1\" status=\"{text}\"/></odds>")).Markets!.Single().Status);
        Assert.Equal(
            expected,
            MapBetStop(world, $"<bet_stop product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\" market_status=\"{text}\"/>").MarketStatus);
    }

    [Fact]
    public void OddsMarketStatusMissingIsSuspendedAndAnUnknownOneThrows()
    {
        var world = new MapperTestWorld();
        Assert.Equal(
            MarketStatus.SUSPENDED,
            MapOdds(world, OddsChange("<odds><market id=\"1\"/></odds>")).Markets!.Single().Status);
        Assert.Equal(
            MarketStatus.SUSPENDED,
            MapOdds(world, OddsChange("<odds><market id=\"1\" status=\"-1\"/></odds>")).Markets!.Single().Status);
        Assert.Equal(
            MarketStatus.ACTIVE,
            MapOdds(world, OddsChange("<odds><market id=\"1\" status=\"1\"/></odds>")).Markets!.Single().Status);
        Assert.Equal(
            MarketStatus.DEACTIVATED,
            MapOdds(world, OddsChange("<odds><market id=\"1\" status=\"0\"/></odds>")).Markets!.Single().Status);

        var exception = Assert.Throws<MappingException>(() =>
            MapOdds(world, OddsChange("<odds><market id=\"1\" status=\"7\"/></odds>")));
        Assert.Contains("7", exception.Message);
        Assert.DoesNotContain("<odds_change", exception.Message);
        Assert.NotNull(exception.InnerException);
    }

    [Fact]
    public void BetStopMarketStatusMissingIsSuspendedAndAnUnknownOneThrows()
    {
        var world = new MapperTestWorld();
        Assert.Equal(
            MarketStatus.SUSPENDED,
            MapBetStop(world, "<bet_stop product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"/>").MarketStatus);
        Assert.Equal(
            MarketStatus.ACTIVE,
            MapBetStop(world, "<bet_stop product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" market_status=\"1\"/>").MarketStatus);

        Assert.Throws<MappingException>(() =>
            MapBetStop(world, "<bet_stop product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" market_status=\"7\"/>"));
    }

    [Fact]
    public void OutcomeActiveMissingIsFalseAndOnlyOneIsTrue()
    {
        var world = new MapperTestWorld();
        var outcomes = MapOdds(
                world,
                OddsChange(
                    "<odds><market id=\"1\" status=\"1\">" +
                    "<outcome id=\"1\"/><outcome id=\"2\" active=\"1\"/>" +
                    "<outcome id=\"3\" active=\"0\"/><outcome id=\"4\" active=\"7\"/>" +
                    "</market></odds>"))
            .Markets!.Single().OutcomeOdds!.ToList();

        Assert.Equal(false, outcomes[0].Active);
        Assert.Equal(true, outcomes[1].Active);
        Assert.Equal(false, outcomes[2].Active);
        Assert.Equal(false, outcomes[3].Active);
    }

    [Fact]
    public void OutcomeOddsAndProbabilitiesMissingAreZero()
    {
        var world = new MapperTestWorld();
        var outcome = MapOdds(world, OddsChange("<odds><market id=\"1\" status=\"1\"><outcome id=\"1\"/></market></odds>"))
            .Markets!.Single().OutcomeOdds!.Single();

        Assert.Equal(0.0, outcome.GetOdds());
        Assert.Equal(0.0, outcome.GetOdds(OddsDisplayType.Decimal));
        Assert.Null(outcome.GetOdds(OddsDisplayType.American));
        Assert.Equal(0.0, outcome.Probabilities);
    }

    [Fact]
    public void CancelledMarketVoidReasonMissingIsZeroAndParamsNull()
    {
        var world = new MapperTestWorld();
        var markets = MapBetCancel(
                world,
                "<bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\">" +
                "<market id=\"1\"/>" +
                "<market id=\"17\" void_reason=\"1\" void_reason_id=\"4\" void_reason_params=\"minutes=5\"/>" +
                "</bet_cancel>")
            .Markets!.ToList();

        Assert.Equal(0, markets[0].VoidReason);
        Assert.Equal(0, markets[0].VoidReasonId);
        Assert.Null(markets[0].VoidReasonParams);
        Assert.Equal(1, markets[1].VoidReason);
        Assert.Equal(4, markets[1].VoidReasonId);
        Assert.Equal("minutes=5", markets[1].VoidReasonParams);
    }

    [Fact]
    public void SettlementMarketVoidReasonIsZeroAndParamsNull()
    {
        var world = new MapperTestWorld();
        var market = MapBetSettlement(
                world,
                "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\">" +
                "<outcomes><market id=\"1\"><outcome id=\"1\" result=\"1\"/></market></outcomes>" +
                "</bet_settlement>")
            .Markets!.Single();

        Assert.Equal(0, market.VoidReason);
        Assert.Equal(0, market.VoidReasonId);
        Assert.Null(market.VoidReasonParams);
        Assert.Equal(MarketStatus.DEACTIVATED, market.MarketStatus);
    }

    [Fact]
    public void BetCancelStartAndEndTimeMissingAreZero()
    {
        var world = new MapperTestWorld();
        var missing = MapBetCancel(
            world,
            "<bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"><market id=\"1\"/></bet_cancel>");
        Assert.Equal(0L, missing.StartTime);
        Assert.Equal(0L, missing.EndTime);

        var startOnly = MapBetCancel(
            world,
            "<bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" start_time=\"10\"><market id=\"1\"/></bet_cancel>");
        Assert.Equal(10L, startOnly.StartTime);
        Assert.Equal(0L, startOnly.EndTime);

        var endOnly = MapBetCancel(
            world,
            "<bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" end_time=\"20\"><market id=\"1\"/></bet_cancel>");
        Assert.Equal(0L, endOnly.StartTime);
        Assert.Equal(20L, endOnly.EndTime);

        var present = MapBetCancel(
            world,
            "<bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" start_time=\"10\" end_time=\"20\"><market id=\"1\"/></bet_cancel>");
        Assert.Equal(10L, present.StartTime);
        Assert.Equal(20L, present.EndTime);
    }

    [Fact]
    public void RollbackBetCancelStartAndEndTimeMissingAreNull()
    {
        var world = new MapperTestWorld();
        var missing = MapRollbackCancel(
            world,
            "<rollback_bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"/>");
        Assert.Null(missing.StartTime);
        Assert.Null(missing.EndTime);

        var startOnly = MapRollbackCancel(
            world,
            "<rollback_bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" start_time=\"10\"/>");
        Assert.Equal(10L, startOnly.StartTime);
        Assert.Null(startOnly.EndTime);

        var endOnly = MapRollbackCancel(
            world,
            "<rollback_bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" end_time=\"20\"/>");
        Assert.Null(endOnly.StartTime);
        Assert.Equal(20L, endOnly.EndTime);

        var present = MapRollbackCancel(
            world,
            "<rollback_bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" start_time=\"10\" end_time=\"20\"/>");
        Assert.Equal(10L, present.StartTime);
        Assert.Equal(20L, present.EndTime);
    }

    [Fact]
    public void RequestIdIsNullWhenMissingAndTheValueWhenPresent()
    {
        var world = new MapperTestWorld();

        Assert.Null(MapOdds(world, OddsChange()).RequestId);
        Assert.Equal(9L, MapOdds(world, OddsChange(attributes: " request_id=\"9\"")).RequestId);
        Assert.Null(MapBetStop(world, "<bet_stop product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"/>").RequestId);
        Assert.Equal(
            9L,
            MapBetStop(world, "<bet_stop product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" request_id=\"9\"/>").RequestId);
        Assert.Null(MapBetSettlement(world, "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"><outcomes/></bet_settlement>").RequestId);
        Assert.Equal(
            9L,
            MapBetSettlement(world, "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" request_id=\"9\"><outcomes/></bet_settlement>").RequestId);
        Assert.Null(MapBetCancel(world, "<bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"><market id=\"1\"/></bet_cancel>").RequestId);
        Assert.Equal(
            9L,
            MapBetCancel(world, "<bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" request_id=\"9\"><market id=\"1\"/></bet_cancel>").RequestId);
        Assert.Null(MapFixtureChange(world, "<fixture_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"/>").RequestId);
        Assert.Equal(
            9L,
            MapFixtureChange(world, "<fixture_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" request_id=\"9\"/>").RequestId);
        Assert.Null(MapRollbackSettlement(world, "<rollback_bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"/>").RequestId);
        Assert.Equal(
            9L,
            MapRollbackSettlement(world, "<rollback_bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" request_id=\"9\"/>").RequestId);
        Assert.Null(MapRollbackCancel(world, "<rollback_bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"/>").RequestId);
        Assert.Equal(
            9L,
            MapRollbackCancel(world, "<rollback_bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" request_id=\"9\"/>").RequestId);
    }

    [Fact]
    public void RollbacksWithoutAMarketHaveEmptyMarkets()
    {
        var world = new MapperTestWorld();
        var settlement = MapRollbackSettlement(
            world,
            "<rollback_bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"/>");
        Assert.NotNull(settlement.Markets);
        Assert.Empty(settlement.Markets!);

        var cancel = MapRollbackCancel(
            world,
            "<rollback_bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"/>");
        Assert.NotNull(cancel.Markets);
        Assert.Empty(cancel.Markets!);
    }

    [Fact]
    public void BetSettlementWithoutOutcomesThrows()
    {
        var world = new MapperTestWorld();
        Assert.Throws<MappingException>(() =>
            MapBetSettlement(world, "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"/>"));
    }

    [Fact]
    public void BetSettlementWithEmptyOutcomesHasEmptyMarkets()
    {
        var world = new MapperTestWorld();
        var mapped = MapBetSettlement(
            world,
            "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"><outcomes/></bet_settlement>");

        Assert.NotNull(mapped.Markets);
        Assert.Empty(mapped.Markets!);
    }

    [Fact]
    public void BetSettlementMarketWithoutOutcomeThrows()
    {
        var world = new MapperTestWorld();
        Assert.Throws<MappingException>(() =>
            MapBetSettlement(
                world,
                "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\">" +
                "<outcomes><market id=\"1\"/></outcomes></bet_settlement>"));
    }

    [Fact]
    public void BetCancelWithoutMarketThrows()
    {
        var world = new MapperTestWorld();
        Assert.Throws<MappingException>(() =>
            MapBetCancel(world, "<bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"/>"));
    }

    [Theory]
    [InlineData("0", OutcomeResult.Lost)]
    [InlineData("1", OutcomeResult.Won)]
    [InlineData("-1", OutcomeResult.UndecidedYet)]
    public void SettlementOutcomeResultMapsEveryKnownValue(string result, OutcomeResult expected)
    {
        var world = new MapperTestWorld();
        var outcome = MapBetSettlement(
                world,
                "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\">" +
                $"<outcomes><market id=\"1\"><outcome id=\"1\" result=\"{result}\"/></market></outcomes>" +
                "</bet_settlement>")
            .Markets!.Single().OutcomeSettlements.Single();

        Assert.Equal(expected, outcome.OutcomeResult);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" result=\"5\"")]
    [InlineData(" result=\"-2\"")]
    public void SettlementOutcomeResultUnknownOrMissingThrows(string resultAttribute)
    {
        var world = new MapperTestWorld();
        var exception = Assert.Throws<MappingException>(() =>
            MapBetSettlement(
                world,
                "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\">" +
                $"<outcomes><market id=\"1\"><outcome id=\"1\"{resultAttribute}/></market></outcomes>" +
                "</bet_settlement>"));
        Assert.DoesNotContain("<bet_settlement", exception.Message);
        Assert.NotNull(exception.InnerException);
    }

    [Theory]
    [InlineData("<market id=\"1\"><outcome id=\"1\" result=\"1\"/><outcome id=\"2\" result=\"5\"/></market>")]
    [InlineData("<market id=\"1\"><outcome id=\"1\" result=\"1\"/><outcome id=\"2\"/></market>")]
    [InlineData("<market id=\"1\"><outcome id=\"1\" result=\"1\"/></market><market id=\"2\"><outcome id=\"2\" result=\"5\"/></market>")]
    [InlineData("<market id=\"1\"><outcome id=\"1\" result=\"1\"/></market><market id=\"2\"><outcome id=\"2\"/></market>")]
    public void SettlementWithAValidOutcomeBeforeAnInvalidOneThrows(string markets)
    {
        var world = new MapperTestWorld();
        var message = MapperTestWorld.Decode<bet_settlement>(
            "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\">" +
            $"<outcomes>{markets}</outcomes>" +
            "</bet_settlement>");
        var route = MapperTestWorld.Route("hi.-.live.bet_settlement.5.od:match.198314.-");

        // A client must not get a settlement with only the outcomes before the failure.
        var mapped = Assert.Throws<MappingException>(() =>
            world.Mapper.MapBetSettlement<ISportEvent>(message, route, [], MapperTestWorld.Times(), []));
        Assert.Contains("outcome '2'", mapped.Message);
        var args = Assert.Throws<MappingException>(() =>
            new BetSettlementEventArgs<ISportEvent>(world.Mapper, message, route, [], MapperTestWorld.Times(), []));
        Assert.Contains("outcome '2'", args.Message);
    }

    [Theory]
    [InlineData("1", VoidFactor.One)]
    [InlineData("0.5", VoidFactor.Half)]
    public void SettlementOutcomeVoidFactorMapsKnownValues(string factor, VoidFactor expected)
    {
        var world = new MapperTestWorld();
        var outcome = MapBetSettlement(
                world,
                "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\">" +
                $"<outcomes><market id=\"1\"><outcome id=\"1\" result=\"1\" void_factor=\"{factor}\"/></market></outcomes>" +
                "</bet_settlement>")
            .Markets!.Single().OutcomeSettlements.Single();

        Assert.Equal(expected, outcome.VoidFactor);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" void_factor=\"0.25\"")]
    public void SettlementOutcomeVoidFactorMissingOrOtherIsNull(string factorAttribute)
    {
        var world = new MapperTestWorld();
        var outcome = MapBetSettlement(
                world,
                "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\">" +
                $"<outcomes><market id=\"1\"><outcome id=\"1\" result=\"1\"{factorAttribute}/></market></outcomes>" +
                "</bet_settlement>")
            .Markets!.Single().OutcomeSettlements.Single();

        Assert.Null(outcome.VoidFactor);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("2", false)]
    [InlineData("", false)]
    public void OddsMarketFavouriteOnlyOneIsTrue(string attribute, bool expected)
    {
        var world = new MapperTestWorld();
        var favourite = attribute.Length == 0 ? "" : $" favourite=\"{attribute}\"";
        var market = MapOdds(world, OddsChange($"<odds><market id=\"1\" status=\"1\"{favourite}/></odds>"))
            .Markets!.Single();

        Assert.Equal(expected, market.IsFavorite);
    }

    [Theory]
    [InlineData("1", FixtureChangeType.NEW)]
    [InlineData("2", FixtureChangeType.DATE_TIME)]
    [InlineData("3", FixtureChangeType.CANCELLED)]
    [InlineData("4", FixtureChangeType.FORMAT)]
    [InlineData("5", FixtureChangeType.COVERAGE)]
    [InlineData("106", FixtureChangeType.STREAM_URL)]
    public void FixtureChangeTypeMapsEveryKnownValue(string value, FixtureChangeType expected)
    {
        var world = new MapperTestWorld();
        var change = MapFixtureChange(
            world,
            $"<fixture_change product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\" change_type=\"{value}\"/>");

        Assert.Equal(expected, change.ChangeType);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" change_type=\"99\"")]
    [InlineData(" change_type=\"0\"")]
    public void FixtureChangeTypeMissingOrOtherIsNull(string attribute)
    {
        var world = new MapperTestWorld();
        var change = MapFixtureChange(
            world,
            $"<fixture_change product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\"{attribute}/>");

        Assert.Null(change.ChangeType);
    }

    [Fact]
    public void BetStopGroupsAreSplitKeepingEveryPartAndMissingIsNull()
    {
        var world = new MapperTestWorld();
        Assert.Null(MapBetStop(world, "<bet_stop product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"/>").Groups);
        Assert.Equal(
            GroupsWithEmptyMiddle,
            MapBetStop(world, "<bet_stop product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" groups=\"a||b\"/>").Groups);
        Assert.Equal(
            GroupsWithEmptyFirst,
            MapBetStop(world, "<bet_stop product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" groups=\"|a\"/>").Groups);
        Assert.Equal(
            GroupsWithOnlyEmpty,
            MapBetStop(world, "<bet_stop product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" groups=\"\"/>").Groups);
    }

    [Fact]
    public void SpecifiersAreTrimmedSortedOrdinalAndEmptyWhenMissing()
    {
        var missing = MapOddsMarket(null);
        Assert.Empty(missing.Specifiers);

        var empty = MapOddsMarket("");
        Assert.Empty(empty.Specifiers);

        var trimmed = MapOddsMarket(" b = 2 | a = 1 ");
        Assert.Equal(SpecifierKeysAB, trimmed.Specifiers.Keys);
        Assert.Equal("1", trimmed.Specifiers["a"]);
        Assert.Equal("2", trimmed.Specifiers["b"]);

        var ordinal = MapOddsMarket("b=1|A=2|a=3");
        Assert.Equal(SpecifierKeysOrdinal, ordinal.Specifiers.Keys);

        var symbols = MapOddsMarket("a_b=1|a1=2|A=3");
        Assert.Equal(SpecifierKeysSymbols, symbols.Specifiers.Keys);
    }

    [Theory]
    [InlineData("a==b")]
    [InlineData("a=b=")]
    [InlineData("=a=b")]
    public void AnEqualsSignWithNothingOnItsOtherSideIsSkipped(string specifiers)
    {
        var pair = Assert.Single(MapOddsMarket(specifiers).Specifiers);
        Assert.Equal(new KeyValuePair<string, string>("a", "b"), pair);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("=")]
    [InlineData("=1")]
    [InlineData("a=")]
    [InlineData("a=b=c")]
    [InlineData("a=1|a=2")]
    [InlineData("a=1|")]
    [InlineData("|a=1")]
    [InlineData("a=1||b=2")]
    [InlineData(" =1")]
    [InlineData("a= ")]
    [InlineData("a=1| a =2")]
    public void SpecifiersThatAreNotPairsThrowMappingException(string specifiers)
    {
        var exception = Assert.Throws<MappingException>(() => MapOddsMarket(specifiers));
        Assert.NotNull(exception.InnerException);
    }

    [Fact]
    public void MappingExceptionNamesOnlyTheOffendingSpecifier()
    {
        var exception = Assert.Throws<MappingException>(() => MapOddsMarket("good=1|bad=pair=extra|other=2"));

        Assert.Contains("bad=pair=extra", exception.Message);
        Assert.DoesNotContain("good=1", exception.Message);
        Assert.DoesNotContain("other=2", exception.Message);
        Assert.NotNull(exception.InnerException);
    }

    // Only odds whose result is a short number: the last bit of the others, as of 1.85, is up to the runtime's
    // conversion from decimal back to double.
    [Theory]
    [InlineData("1.01", -10000.0)]
    [InlineData("1.1", -1000.0)]
    [InlineData("1.8", -125.0)]
    [InlineData("2.05", 105.0)]
    [InlineData("2.3", 130.0)]
    [InlineData("3.45", 245.0)]
    [InlineData("17.1", 1610.0)]
    [InlineData("1001.3", 100030.0)]
    [InlineData("8.4534449203703", 745.34449203703)]
    [InlineData("1.00000000000001", -1E+16)]
    [InlineData("1.000000000000004", null)]
    public void AmericanOddsShowNothingOfTheConversionToDecimal(string odds, double? expected)
    {
        var world = new MapperTestWorld();
        var outcome = MapOdds(world, OddsChange($"<odds><market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"{odds}\"/></market></odds>"))
            .Markets!.Single().OutcomeOdds!.Single();

        Assert.Equal(expected, outcome.GetOdds(OddsDisplayType.American));

        // A comma between the digits.
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal(expected, outcome.GetOdds(OddsDisplayType.American));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void AmericanOddsBoundaries()
    {
        var world = new MapperTestWorld();
        double[] values = [double.MaxValue, double.NegativeInfinity, double.Epsilon, -1, 1.0000001, Math.BitIncrement(1.0), Math.BitDecrement(2.0), 1E+27, 1E+30];
        var outcomes = values.Select(value => new oddsChangeMarketoutcome
        {
            id = "1",
            oddsSpecified = true,
            odds = value,
        }).ToList();
        var message = new odds_change
        {
            product = 2,
            event_id = MatchId,
            timestamp = 1,
            odds = new odds_changeodds
            {
                market =
                [
                    new oddsChangeMarket
                    {
                        id = 1,
                        statusSpecified = true,
                        status = 1,
                        outcome = outcomes,
                    },
                ],
            },
        };
        var mapped = world.Mapper.MapOddsChange<ISportEvent>(
            message,
            MapperTestWorld.Route(MatchKey),
            [],
            MapperTestWorld.Times(1),
            []);
        var odds = mapped.Markets!.Single().OutcomeOdds!.Select(outcome => outcome.GetOdds(OddsDisplayType.American)).ToList();

        Assert.True(double.IsPositiveInfinity(odds[0]!.Value));
        Assert.Null(odds[1]);
        Assert.Null(odds[2]);
        Assert.Null(odds[3]);
        Assert.InRange(odds[4]!.Value, -1_100_000_000.0, -900_000_000.0);
        Assert.Null(odds[5]);
        Assert.Equal(100, odds[6]);
        // The first is a decimal whose American odds are not one, the second is no decimal.
        Assert.InRange(odds[7]!.Value, 0.999999E+29, 1.000001E+29);
        Assert.InRange(odds[8]!.Value, 0.999999E+32, 1.000001E+32);
    }

    [Fact]
    public void TimesAreMappedFromMessageAndClock()
    {
        var world = new MapperTestWorld();
        var message = MapperTestWorld.Decode<odds_change>(
            $"<odds_change product=\"2\" event_id=\"{MatchId}\" timestamp=\"100\"/>");

        var sent = world.Mapper.MapOddsChange<ISportEvent>(
            message,
            MapperTestWorld.Route(MatchKey),
            [],
            new MessageTimes(100, 150, 200),
            []);
        Assert.Equal(100, sent.Timestamps.Created);
        Assert.Equal(150, sent.Timestamps.Sent);
        Assert.Equal(200, sent.Timestamps.Received);
        Assert.Equal(MapperTestWorld.Dispatched, sent.Timestamps.Dispatched);

        var unsent = world.Mapper.MapOddsChange<ISportEvent>(
            message,
            MapperTestWorld.Route(MatchKey),
            [],
            new MessageTimes(100, null, 200),
            []);
        Assert.Equal(100, unsent.Timestamps.Created);
        Assert.Equal(100, unsent.Timestamps.Sent);
        Assert.Equal(200, unsent.Timestamps.Received);

        world.Clock.Set(999);
        var later = world.Mapper.MapOddsChange<ISportEvent>(
            message,
            MapperTestWorld.Route(MatchKey),
            [],
            new MessageTimes(100, null, 200),
            []);
        Assert.Equal(999, later.Timestamps.Dispatched);
        Assert.Equal(MapperTestWorld.Dispatched, unsent.Timestamps.Dispatched);
    }

    [Fact]
    public void EventUrnComesFromEventIdAndSportFromRoutingKey()
    {
        var world = new MapperTestWorld();
        var message = MapperTestWorld.Decode<odds_change>(
            $"<odds_change product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\"/>");

        world.Mapper.MapOddsChange<ISportEvent>(
            message,
            MapperTestWorld.Route("hi.-.live.odds_change.5.od:match.999.-"),
            [],
            MapperTestWorld.Times(1),
            []);

        var call = Assert.Single(world.Dependencies.EventCalls);
        Assert.Equal(MatchId, call.Id.ToString());
        Assert.Equal("od:sport:5", call.Sport?.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" event_id=\"\"")]
    [InlineData(" event_id=\"od:match:abc\"")]
    [InlineData(" event_id=\"not-a-urn\"")]
    [InlineData(" event_id=\"od:season:7\"")]
    public void BadEventIdThrowsMappingException(string attributes)
    {
        var world = new MapperTestWorld();
        var eventId = attributes.Length == 0 ? "" : attributes;
        var xml = eventId.Length == 0
            ? "<odds_change product=\"2\" timestamp=\"1\"/>"
            : $"<odds_change product=\"2\" timestamp=\"1\"{eventId}/>";
        Assert.Throws<MappingException>(() => MapOdds(world, xml));
    }

    [Fact]
    public void TournamentWithoutSportThrowsMappingException()
    {
        var world = new MapperTestWorld();
        var message = MapperTestWorld.Decode<odds_change>(
            "<odds_change product=\"2\" event_id=\"od:tournament:7\" timestamp=\"1\"/>");

        Assert.Throws<MappingException>(() => world.Mapper.MapOddsChange<ISportEvent>(
            message,
            MapperTestWorld.Route("hi.-.live.odds_change.-.od:tournament.7.-"),
            [],
            MapperTestWorld.Times(1),
            []));
    }

    [Fact]
    public void MarketMetadataIsAlwaysPresentWithNullValues()
    {
        var world = new MapperTestWorld();
        var market = MapOdds(world, OddsChange("<odds><market id=\"1\" status=\"1\"/></odds>")).Markets!.Single();

        Assert.NotNull(market.MarketMetadata);
        Assert.Null(market.MarketMetadata.NextBetstop);
        Assert.Null(market.MarketMetadata.NextBetstopDate);
    }

    [Fact]
    public void MembersWithoutASourceHaveTheirDocumentedValues()
    {
        var world = new MapperTestWorld();
        var oddsChange = MapOdds(
            world,
            OddsChange("<odds><market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"2\" active=\"1\"/></market></odds>"));
        var oddsMarket = oddsChange.Markets!.Single();
        var oddsOutcome = oddsMarket.OutcomeOdds!.Single();
        Assert.Null(oddsChange.BetStopReason);
        Assert.Null(oddsChange.BettingStatus);
#pragma warning disable CS0618
        Assert.Equal(0, oddsMarket.RefId);
#pragma warning restore CS0618
        Assert.Null(oddsMarket.ExtendedSpecifiers);
        Assert.Null(oddsMarket.Groups);
        Assert.Equal(0, oddsOutcome.RefId);
        Assert.Null(oddsOutcome.AdditionalProbabilities);

        var settlement = MapBetSettlement(
            world,
            "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\">" +
            "<outcomes><market id=\"1\"><outcome id=\"1\" result=\"1\"/></market></outcomes></bet_settlement>");
        var settlementMarket = settlement.Markets!.Single();
        var settlementOutcome = settlementMarket.OutcomeSettlements.Single();
        Assert.Null(settlementOutcome.DeadHeatFactor);
#pragma warning disable CS0618
        Assert.Equal(0, settlementMarket.RefId);
#pragma warning restore CS0618
        Assert.Null(settlementMarket.ExtendedSpecifiers);
        Assert.Null(settlementMarket.Groups);
        Assert.Equal(0, settlementOutcome.RefId);
#pragma warning disable CS0618
        Assert.Equal(BetSettlementCertainty.Unknown, settlement.Certainty);
#pragma warning restore CS0618

        var cancel = MapBetCancel(
            world,
            "<bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"><market id=\"1\"/></bet_cancel>");
        Assert.Null(cancel.SupersededBy);
#pragma warning disable CS0618
        Assert.Equal(0, cancel.Markets!.Single().RefId);
#pragma warning restore CS0618
        Assert.Null(cancel.Markets!.Single().ExtendedSpecifiers);
        Assert.Null(cancel.Markets!.Single().Groups);

        var change = MapFixtureChange(
            world,
            "<fixture_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"/>");
#pragma warning disable CS0618
        Assert.Equal(0, change.StartTime);
#pragma warning restore CS0618
        Assert.Null(change.NextLiveTime);
    }

    [Fact]
    public void GetNameAsksTheDependencyOnEachCallWithTheCulture()
    {
        var world = new MapperTestWorld();
        var english = CultureInfo.GetCultureInfo("en-US");
        var german = CultureInfo.GetCultureInfo("de-DE");
        world.Dependencies.MarketNameHandler = (marketId, specifiers, sportEvent, culture) =>
            culture.Name == "de-DE" ? "Sieger" : "Winner";
        world.Dependencies.OutcomeNameHandler = (marketId, specifiers, sportEvent, outcomeId, culture) =>
            culture.Name == "de-DE" ? "Heim" : "Home";

        var market = MapOdds(
                world,
                OddsChange("<odds><market id=\"1\" specifiers=\"variant=way:two\" status=\"1\"><outcome id=\"7\"/></market></odds>"))
            .Markets!.Single();
        var outcome = market.OutcomeOdds!.Single();

        Assert.Empty(world.Dependencies.MarketNameCalls);
        Assert.Empty(world.Dependencies.OutcomeNameCalls);

        Assert.Equal("Winner", market.GetName(english));
        Assert.Equal("Sieger", market.GetName(german));
        Assert.Equal(2, world.Dependencies.MarketNameCalls.Count);
        var marketCalls = world.Dependencies.MarketNameCalls.ToArray();
        Assert.Equal(1, marketCalls[0].MarketId);
        Assert.Equal("way:two", marketCalls[0].Specifiers["variant"]);
        Assert.Equal(english, marketCalls[0].Culture);
        Assert.Equal(german, marketCalls[1].Culture);
        Assert.IsType<FakeEvent>(marketCalls[0].Event);

        Assert.Equal("Home", outcome.GetName(english));
        Assert.Equal("Heim", outcome.GetName(german));
        var outcomeCalls = world.Dependencies.OutcomeNameCalls.ToArray();
        Assert.Equal(2, outcomeCalls.Length);
        Assert.Equal("7", outcomeCalls[0].OutcomeId);
        Assert.Equal(1, outcomeCalls[0].MarketId);
        Assert.Equal("way:two", outcomeCalls[0].Specifiers["variant"]);
        Assert.Same(marketCalls[0].Event, outcomeCalls[0].Event);
        Assert.Equal(english, outcomeCalls[0].Culture);
        Assert.Equal(german, outcomeCalls[1].Culture);

        world.Dependencies.MarketNameHandler = (_, _, _, _) => null;
        world.Dependencies.OutcomeNameHandler = (_, _, _, _, _) => null;
        Assert.Null(market.GetName(english));
        Assert.Null(outcome.GetName(english));
    }

    [Fact]
    public void ASettledOutcomeAsksForItsNameWithItsMarketAndEvent()
    {
        var world = new MapperTestWorld();
        var english = CultureInfo.GetCultureInfo("en-US");
        world.Dependencies.OutcomeNameHandler = (_, _, _, _, _) => "Home";
        var settlement = MapBetSettlement(
            world,
            $"<bet_settlement product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\"><outcomes>" +
            "<market id=\"1\" specifiers=\"variant=way:two\"><outcome id=\"7\" result=\"1\"/></market></outcomes></bet_settlement>");

        Assert.Equal("Home", settlement.Markets!.Single().OutcomeSettlements.Single().GetName(english));

        var call = Assert.Single(world.Dependencies.OutcomeNameCalls);
        Assert.Equal(1, call.MarketId);
        Assert.Equal("way:two", call.Specifiers["variant"]);
        Assert.Same(settlement.Event, call.Event);
        Assert.Equal("7", call.OutcomeId);
        Assert.Equal(english, call.Culture);
    }

    public static TheoryData<string, string> MessagesAndTheirNames => new()
    {
        { "odds_change", "odds change" },
        { "bet_stop", "bet stop" },
        { "bet_settlement", "bet settlement" },
        { "bet_cancel", "bet cancel" },
        { "rollback_bet_settlement", "rollback bet settlement" },
        { "rollback_bet_cancel", "rollback bet cancel" },
        { "fixture_change", "fixture change" },
    };

    [Theory]
    [MemberData(nameof(MessagesAndTheirNames))]
    public void AFailureWhileMappingAnyMessageLeavesAsMappingException(string type, string name)
    {
        var world = new MapperTestWorld();
        Assert.NotNull(MapValid(world, type));

        var producerFailure = new InvalidOperationException("producer failed");
        world.Dependencies.ProducerFactory = _ => throw producerFailure;
        var producer = Assert.Throws<MappingException>(() => MapValid(world, type));
        Assert.Same(producerFailure, producer.InnerException);
        Assert.Equal($"cannot map the {name} message", producer.Message);

        var noMemory = new FakeOutOfMemoryException();
        world.Dependencies.ProducerFactory = _ => new FakeProducer(2);
        world.Dependencies.EventFactory = (_, _, _) => throw noMemory;
        var memory = Assert.Throws<MappingException>(() => MapValid(world, type));
        Assert.Same(noMemory, memory.InnerException);
        Assert.Equal($"cannot map the {name} message", memory.Message);
    }

    private static object MapValid(MapperTestWorld world, string type)
    {
        var start = $"<{type} product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\">";
        var end = $"</{type}>";
        return type switch
        {
            "odds_change" => MapOdds(world, start + end),
            "bet_stop" => MapBetStop(world, start + end),
            "bet_settlement" => MapBetSettlement(world, start + "<outcomes/>" + end),
            "bet_cancel" => MapBetCancel(world, start + "<market id=\"1\"/>" + end),
            "rollback_bet_settlement" => MapRollbackSettlement(world, start + end),
            "rollback_bet_cancel" => MapRollbackCancel(world, start + end),
            "fixture_change" => MapFixtureChange(world, start + end),
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "unknown message"),
        };
    }

    [Fact]
    public void DependencyExceptionsLeaveAsMappingException()
    {
        var world = new MapperTestWorld();
        var message = MapperTestWorld.Decode<odds_change>(
            $"<odds_change product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\"/>");

        var producerFailure = new InvalidOperationException("producer failed");
        world.Dependencies.ProducerFactory = _ => throw producerFailure;
        var producerException = Assert.Throws<MappingException>(() =>
            world.Mapper.MapOddsChange<ISportEvent>(message, MapperTestWorld.Route(MatchKey), [], MapperTestWorld.Times(1), []));
        Assert.Same(producerFailure, producerException.InnerException);
        Assert.Contains("odds change", producerException.Message);

        world.Dependencies.ProducerFactory = _ => new FakeProducer(2);
        var eventFailure = new InvalidOperationException("event failed");
        world.Dependencies.EventFactory = (_, _, _) => throw eventFailure;
        var eventException = Assert.Throws<MappingException>(() =>
            world.Mapper.MapOddsChange<ISportEvent>(message, MapperTestWorld.Route(MatchKey), [], MapperTestWorld.Times(1), []));
        Assert.Same(eventFailure, eventException.InnerException);

        world.Dependencies.EventFactory = (id, _, _) => new FakeEvent(id);
        world.Dependencies.ProducerFactory = _ => null!;
        var nullProducer = Assert.Throws<MappingException>(() =>
            world.Mapper.MapOddsChange<ISportEvent>(message, MapperTestWorld.Route(MatchKey), [], MapperTestWorld.Times(1), []));
        Assert.Contains("no producer", nullProducer.Message);

        world.Dependencies.ProducerFactory = _ => new FakeProducer(2);
        world.Dependencies.EventFactory = (_, _, _) => null!;
        var nullEvent = Assert.Throws<MappingException>(() =>
            world.Mapper.MapOddsChange<ISportEvent>(message, MapperTestWorld.Route(MatchKey), [], MapperTestWorld.Times(1), []));
        Assert.Contains("no event", nullEvent.Message);
    }

    [Fact]
    public void OutOfMemoryFailsTheOneMessageAndAMappingExceptionIsNotWrapped()
    {
        var world = new MapperTestWorld();
        var message = MapperTestWorld.Decode<odds_change>(
            $"<odds_change product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\"/>");

        var noMemory = new FakeOutOfMemoryException();
        world.Dependencies.ProducerFactory = _ => throw noMemory;
        var refused = Assert.Throws<MappingException>(() =>
            world.Mapper.MapOddsChange<ISportEvent>(message, MapperTestWorld.Route(MatchKey), [], MapperTestWorld.Times(1), []));
        Assert.Same(noMemory, refused.InnerException);

        var own = new MappingException("own", new InvalidOperationException("cause"));
        world.Dependencies.ProducerFactory = _ => throw own;
        var thrown = Assert.Throws<MappingException>(() =>
            world.Mapper.MapOddsChange<ISportEvent>(message, MapperTestWorld.Route(MatchKey), [], MapperTestWorld.Times(1), []));
        Assert.Same(own, thrown);
    }

    [Fact]
    public void TThatDoesNotFitTheEventThrowsMappingException()
    {
        var world = new MapperTestWorld();
        var message = MapperTestWorld.Decode<odds_change>(
            $"<odds_change product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\"/>");

        Assert.Throws<MappingException>(() => world.Mapper.MapOddsChange<ITournament>(
            message,
            MapperTestWorld.Route(MatchKey),
            [],
            MapperTestWorld.Times(1),
            []));

        world.Dependencies.EventFactory = (id, _, _) => new FakeTournament(id);
        var tournament = world.Mapper.MapOddsChange<ITournament>(
            message,
            MapperTestWorld.Route(MatchKey),
            [],
            MapperTestWorld.Times(1),
            []);
        Assert.Equal(MatchId, tournament.Event.Id.ToString());
    }

    [Fact]
    public void EventArgumentsMapAtConstructionAndAgainForACulture()
    {
        var world = new MapperTestWorld();
        var english = CultureInfo.GetCultureInfo("en-US");
        var german = CultureInfo.GetCultureInfo("de-DE");
        var raw = new byte[] { 1, 2, 3 };
        var clock = new MapperClock(300);
        var mapper = new MessageMapper(world.Dependencies, clock);
        var times = new MessageTimes(100, null, 200);
        CultureInfo LastCulture() => Assert.Single(world.Dependencies.EventCalls.Last().Cultures);
        void AssertMappedAgain(byte[] rawMessage, IMessageTimestamp timestamps, long dispatched)
        {
            Assert.Same(raw, rawMessage);
            Assert.Equal(100, timestamps.Created);
            Assert.Equal(100, timestamps.Sent);
            Assert.Equal(200, timestamps.Received);
            Assert.Equal(dispatched, timestamps.Dispatched);
            Assert.Equal(german, LastCulture());
            Assert.Equal("od:sport:5", world.Dependencies.EventCalls.Last().Sport?.ToString());
        }


        var oddsArgs = new OddsChangeEventArgs<ISportEvent>(
            mapper,
            MapperTestWorld.Decode<odds_change>($"<odds_change product=\"2\" event_id=\"{MatchId}\" timestamp=\"100\"/>"),
            MapperTestWorld.Route(MatchKey),
            raw,
            times,
            [english]);
        var odds = oddsArgs.GetOddsChange();
        Assert.Same(odds, oddsArgs.GetOddsChange(null));
        Assert.Equal(300, odds.Timestamps.Dispatched);
        Assert.Same(raw, odds.RawMessage);
        Assert.Equal(english, Assert.Single(world.Dependencies.EventCalls).Cultures.Single());
        clock.Set(400);
        var germanOdds = oddsArgs.GetOddsChange(german);
        Assert.NotSame(odds, germanOdds);
        AssertMappedAgain(germanOdds.RawMessage, germanOdds.Timestamps, 400);
        Assert.Equal(300, oddsArgs.GetOddsChange().Timestamps.Dispatched);

        var stopArgs = new BetStopEventArgs<ISportEvent>(
            mapper,
            MapperTestWorld.Decode<bet_stop>($"<bet_stop product=\"2\" event_id=\"{MatchId}\" timestamp=\"100\"/>"),
            MapperTestWorld.Route("hi.-.live.bet_stop.5.od:match.198314.-"),
            raw,
            times,
            [english]);
        Assert.Same(stopArgs.GetBetStop(), stopArgs.GetBetStop(null));
        Assert.Equal(english, LastCulture());
        clock.Set(500);
        var germanBetStop = stopArgs.GetBetStop(german);
        AssertMappedAgain(germanBetStop.RawMessage, germanBetStop.Timestamps, 500);

        var settlementArgs = new BetSettlementEventArgs<ISportEvent>(
            mapper,
            MapperTestWorld.Decode<bet_settlement>($"<bet_settlement product=\"2\" event_id=\"{MatchId}\" timestamp=\"100\"><outcomes/></bet_settlement>"),
            MapperTestWorld.Route("hi.-.live.bet_settlement.5.od:match.198314.-"),
            raw,
            times,
            [english]);
        Assert.Same(settlementArgs.GetBetSettlement(), settlementArgs.GetBetSettlement(null));
        Assert.Equal(english, LastCulture());
        clock.Set(600);
        var germanBetSettlement = settlementArgs.GetBetSettlement(german);
        AssertMappedAgain(germanBetSettlement.RawMessage, germanBetSettlement.Timestamps, 600);

        var cancelArgs = new BetCancelEventArgs<ISportEvent>(
            mapper,
            MapperTestWorld.Decode<bet_cancel>($"<bet_cancel product=\"2\" event_id=\"{MatchId}\" timestamp=\"100\"><market id=\"1\"/></bet_cancel>"),
            MapperTestWorld.Route("hi.-.live.bet_cancel.5.od:match.198314.-"),
            raw,
            times,
            [english]);
        Assert.Same(cancelArgs.GetBetCancel(), cancelArgs.GetBetCancel(null));
        Assert.Equal(english, LastCulture());
        clock.Set(700);
        var germanBetCancel = cancelArgs.GetBetCancel(german);
        AssertMappedAgain(germanBetCancel.RawMessage, germanBetCancel.Timestamps, 700);

        var fixtureArgs = new FixtureChangeEventArgs<ISportEvent>(
            mapper,
            MapperTestWorld.Decode<fixture_change>($"<fixture_change product=\"2\" event_id=\"{MatchId}\" timestamp=\"100\"/>"),
            MapperTestWorld.Route("hi.-.live.fixture_change.5.od:match.198314.-"),
            raw,
            times,
            [english]);
        Assert.Same(fixtureArgs.GetFixtureChange(), fixtureArgs.GetFixtureChange(null));
        Assert.Equal(english, LastCulture());
        clock.Set(800);
        var germanFixtureChange = fixtureArgs.GetFixtureChange(german);
        AssertMappedAgain(germanFixtureChange.RawMessage, germanFixtureChange.Timestamps, 800);

        var rollbackSettlementArgs = new RollbackBetSettlementEventArgs<ISportEvent>(
            mapper,
            MapperTestWorld.Decode<rollback_bet_settlement>($"<rollback_bet_settlement product=\"2\" event_id=\"{MatchId}\" timestamp=\"100\"/>"),
            MapperTestWorld.Route("hi.-.live.rollback_bet_settlement.5.od:match.198314.-"),
            raw,
            times,
            [english]);
        Assert.Same(rollbackSettlementArgs.GetRollbackBetSettlement(), rollbackSettlementArgs.GetRollbackBetSettlement(null));
        Assert.Equal(english, LastCulture());
        clock.Set(900);
        var germanRollbackBetSettlement = rollbackSettlementArgs.GetRollbackBetSettlement(german);
        AssertMappedAgain(germanRollbackBetSettlement.RawMessage, germanRollbackBetSettlement.Timestamps, 900);

        var rollbackCancelArgs = new RollbackBetCancelEventArgs<ISportEvent>(
            mapper,
            MapperTestWorld.Decode<rollback_bet_cancel>($"<rollback_bet_cancel product=\"2\" event_id=\"{MatchId}\" timestamp=\"100\"/>"),
            MapperTestWorld.Route("hi.-.live.rollback_bet_cancel.5.od:match.198314.-"),
            raw,
            times,
            [english]);
        Assert.Same(rollbackCancelArgs.GetRollbackBetCancel(), rollbackCancelArgs.GetRollbackBetCancel(null));
        Assert.Equal(english, LastCulture());
        clock.Set(1000);
        var germanRollbackBetCancel = rollbackCancelArgs.GetRollbackBetCancel(german);
        AssertMappedAgain(germanRollbackBetCancel.RawMessage, germanRollbackBetCancel.Timestamps, 1000);
    }

    [Fact]
    public void EventArgumentsWithTThatDoesNotFitTheEventThrowMappingException()
    {
        var world = new MapperTestWorld();
        var mapper = new MessageMapper(world.Dependencies, new MapperClock(1));

        Assert.Throws<MappingException>(() =>
        {
            _ = new OddsChangeEventArgs<ITournament>(
                mapper,
                MapperTestWorld.Decode<odds_change>($"<odds_change product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\"/>"),
                MapperTestWorld.Route(MatchKey),
                [],
                MapperTestWorld.Times(1),
                [CultureInfo.GetCultureInfo("en-US")]);
        });
    }

    [Fact]
    public async Task TwoMessagesAreMappedAtTheSameTime()
    {
        using var barrier = new Barrier(2);
        using var released = new CancellationTokenSource();
        var dependencies = new FakeDependencies
        {
            EventFactory = (id, sport, cultures) =>
            {
                barrier.SignalAndWait(released.Token);
                return new FakeEvent(id);
            },
        };
        var mapper = new MessageMapper(dependencies, new MapperClock(1));
        var odds = MapperTestWorld.Decode<odds_change>(
            OddsChange("<odds><market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"2\"/></market></odds>"));
        var stop = MapperTestWorld.Decode<bet_stop>(
            $"<bet_stop product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\" groups=\"a|b\"/>");

        var first = Task.Run(() => mapper.MapOddsChange<ISportEvent>(
            odds,
            MapperTestWorld.Route(MatchKey),
            [],
            MapperTestWorld.Times(1),
            []));
        var second = Task.Run(() => mapper.MapBetStop<ISportEvent>(
            stop,
            MapperTestWorld.Route("hi.-.live.bet_stop.5.od:match.198314.-"),
            [],
            MapperTestWorld.Times(1),
            []));

        try
        {
            await Task.WhenAll(first, second).OrHang("both messages, each waiting for the other");
        }
        finally
        {
            await released.CancelAsync();
        }

        Assert.Equal(1, (await first).Markets!.Single().Id);
        Assert.Equal(GroupsAB, (await second).Groups);
    }

    [Fact]
    public void MachineCultureTurkishAndArabicChangeNothing()
    {
        var previous = CultureInfo.CurrentCulture;
        var previousUi = CultureInfo.CurrentUICulture;
        try
        {
            var xml = OddsChange(
                "<odds><market id=\"1\" specifiers=\"variant=way:two|way=two\" status=\"1\">" +
                "<outcome id=\"1\" odds=\"1.85\" active=\"1\"/></market></odds>");
            var expected = MapOdds(new MapperTestWorld(), xml);
            var expectedKeys = expected.Markets!.Single().Specifiers.Keys.ToList();
            var expectedValues = expected.Markets!.Single().Specifiers.Values.ToList();

            foreach (var name in new[] { "tr-TR", "ar-SA" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(name);
                var mapped = MapOdds(new MapperTestWorld(), xml);
                Assert.Equal(expected.Event.Id.ToString(), mapped.Event.Id.ToString());
                Assert.Equal(MatchId, mapped.Event.Id.ToString());
                Assert.Equal(expectedKeys, mapped.Markets!.Single().Specifiers.Keys);
                Assert.Equal(expectedValues, mapped.Markets!.Single().Specifiers.Values);
                Assert.Equal(1.85, mapped.Markets!.Single().OutcomeOdds!.Single().GetOdds());
                Assert.Equal(
                    expected.Markets!.Single().OutcomeOdds!.Single().GetOdds(OddsDisplayType.American),
                    mapped.Markets!.Single().OutcomeOdds!.Single().GetOdds(OddsDisplayType.American));
                Assert.Equal(expected.Timestamps.Created, mapped.Timestamps.Created);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            CultureInfo.CurrentUICulture = previousUi;
        }
    }

    [Fact]
    public void NumbersInAnErrorTextDoNotFollowTheCultureOfTheMachine()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            // Swedish writes a negative number with U+2212
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("sv-SE");
            var world = new MapperTestWorld();

            var status = Assert.Throws<MappingException>(() =>
                MapOdds(world, OddsChange("<odds><market id=\"1\" status=\"-7\"/></odds>")));
            var result = Assert.Throws<MappingException>(() =>
                MapBetSettlement(
                    world,
                    "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\">" +
                    "<outcomes><market id=\"1\"><outcome id=\"1\" result=\"-7\"/></market></outcomes></bet_settlement>"));
            var market = Assert.Throws<MappingException>(() =>
                MapBetSettlement(
                    world,
                    "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\">" +
                    "<outcomes><market id=\"-7\"/></outcomes></bet_settlement>"));

            Assert.Equal("market status -7 is not a known market status", status.Message);
            Assert.EndsWith("unknown result -7", result.Message, StringComparison.Ordinal);
            Assert.Equal("settlement market -7 has no outcome", market.Message);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void AnOutcomeWithoutAnIdHasANullOne()
    {
        var world = new MapperTestWorld();
        var odds = MapOdds(world, OddsChange("<odds><market id=\"1\" status=\"1\"><outcome odds=\"2\"/></market></odds>"));
        var settlement = MapBetSettlement(
            world,
            "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\">" +
            "<outcomes><market id=\"1\"><outcome result=\"1\"/></market></outcomes></bet_settlement>");

        var outcome = odds.Markets!.Single().OutcomeOdds!.Single();
        Assert.Null(outcome.Id);
        Assert.Equal(2, outcome.GetOdds());
        var settled = settlement.Markets!.Single().OutcomeSettlements.Single();
        Assert.Null(settled.Id);
        Assert.Equal(OutcomeResult.Won, settled.OutcomeResult);
    }

    [Fact]
    public void RollbackMarketsAreMappedAndAskTheDependencyForTheirName()
    {
        var world = new MapperTestWorld();
        world.Dependencies.MarketNameHandler = (id, specifiers, sportEvent, culture) => "Rolled " + id;
        var settlement = MapRollbackSettlement(
            world,
            "<rollback_bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\">" +
            "<market id=\"2\" specifiers=\"mapnr=2\"/></rollback_bet_settlement>");
        var settlementMarket = settlement.Markets!.Single();
        Assert.Equal(2, settlementMarket.Id);
        Assert.Equal("2", settlementMarket.Specifiers["mapnr"]);
#pragma warning disable CS0618
        Assert.Equal(0, settlementMarket.RefId);
#pragma warning restore CS0618
        Assert.Equal("Rolled 2", settlementMarket.GetName(CultureInfo.GetCultureInfo("en-US")));

        var cancel = MapRollbackCancel(
            world,
            "<rollback_bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\">" +
            "<market id=\"3\" specifiers=\"setnr=1\"/></rollback_bet_cancel>");
        var cancelMarket = cancel.Markets!.Single();
        Assert.Equal(3, cancelMarket.Id);
        Assert.Equal("1", cancelMarket.Specifiers["setnr"]);
        Assert.Equal("Rolled 3", cancelMarket.GetName(CultureInfo.GetCultureInfo("en-US")));
    }

    [Fact]
    public void GetNameThrowsWhatTheDependencyThrows()
    {
        var world = new MapperTestWorld();
        var notFound = new ItemNotFoundException("1", "Cannot find market name!");
        var other = new InvalidOperationException("outcome name failed");
        world.Dependencies.MarketNameHandler = (_, _, _, _) => throw notFound;
        world.Dependencies.OutcomeNameHandler = (_, _, _, _, _) => throw other;
        var market = MapOdds(
                world,
                OddsChange("<odds><market id=\"1\" status=\"1\"><outcome id=\"1\"/></market></odds>"))
            .Markets!.Single();

        var english = CultureInfo.GetCultureInfo("en-US");
        Assert.Same(notFound, Assert.Throws<ItemNotFoundException>(() => market.GetName(english)));
        Assert.Same(other, Assert.Throws<InvalidOperationException>(() => market.OutcomeOdds!.Single().GetName(english)));
    }

    [Fact]
    public void AnErrorTextQuotesOnlyTheStartOfALongValue()
    {
        var world = new MapperTestWorld();
        var huge = new string('x', 100_000);
        string[] messages =
        [
            $"<odds_change product=\"2\" event_id=\"{huge}\" timestamp=\"1\"/>",
            $"<odds_change product=\"2\" event_id=\"od:{huge}:1\" timestamp=\"1\"/>",
            OddsChange($"<odds><market id=\"1\" status=\"1\" specifiers=\"{huge}\"/></odds>"),
            OddsChange($"<odds><market id=\"1\" status=\"1\" specifiers=\"{huge}= \"/></odds>"),
            OddsChange($"<odds><market id=\"1\" status=\"1\" specifiers=\"{huge}=1|{huge}=2\"/></odds>"),
        ];
        Assert.All(messages, message => AssertShort(Assert.Throws<MappingException>(() => MapOdds(world, message))));

        AssertShort(Assert.Throws<MappingException>(() => MapBetSettlement(
            world,
            $"<bet_settlement product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\"><outcomes><market id=\"1\">"
            + $"<outcome id=\"{huge}\" result=\"9\"/></market></outcomes></bet_settlement>")));
        AssertShort(Assert.Throws<MappingException>(() => MapBetSettlement(
            world,
            $"<bet_settlement product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\"><outcomes><market id=\"1\">"
            + $"<outcome id=\"{huge}\"/></market></outcomes></bet_settlement>")));

        static void AssertShort(MappingException refused)
        {
            Assert.Contains("xxx…", refused.Message, StringComparison.Ordinal);
            Assert.True(refused.ToString().Length < 10_000);
        }
    }

    [Fact]
    public void EventArgumentsRejectNullMapperAndMessageAndAcceptNullCultures()
    {
        var world = new MapperTestWorld();
        var mapper = new MessageMapper(world.Dependencies, new MapperClock(1));
        var message = MapperTestWorld.Decode<odds_change>($"<odds_change product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\"/>");

        Assert.Throws<ArgumentNullException>(() =>
        {
            _ = new OddsChangeEventArgs<ISportEvent>(
                null!,
                message,
                MapperTestWorld.Route(MatchKey),
                [],
                MapperTestWorld.Times(1),
                []);
        });
        Assert.Throws<ArgumentNullException>(() =>
        {
            _ = new OddsChangeEventArgs<ISportEvent>(
                mapper,
                null!,
                MapperTestWorld.Route(MatchKey),
                [],
                MapperTestWorld.Times(1),
                []);
        });

        var args = new OddsChangeEventArgs<ISportEvent>(
            mapper,
            message,
            MapperTestWorld.Route(MatchKey),
            [],
            MapperTestWorld.Times(1),
            null!);
        Assert.NotNull(args.GetOddsChange());
        Assert.Empty(Assert.Single(world.Dependencies.EventCalls).Cultures);
    }

    [Fact]
    public void GetOddsTreatsAnUnknownDisplayTypeAsAmerican()
    {
        var world = new MapperTestWorld();
        var outcome = MapOdds(world, OddsChange("<odds><market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"2.5\"/></market></odds>"))
            .Markets!.Single().OutcomeOdds!.Single();

        Assert.Equal(150.0, outcome.GetOdds((OddsDisplayType)99));
    }

    [Fact]
    public void CollectionsAreReadOnlyAndNotCastableToWritable()
    {
        var world = new MapperTestWorld();
        var change = MapOdds(
            world,
            OddsChange("<odds><market id=\"1\" specifiers=\"a=1\" status=\"1\"><outcome id=\"1\"/></market></odds>"));
        AssertReadOnly(change.Markets!);
        Assert.Same(change.Markets, change.Markets);

        var market = change.Markets!.Single();
        AssertReadOnly(market.OutcomeOdds!);
        Assert.IsNotAssignableFrom<IDictionary<string, string>>(market.Specifiers);
        AssertReadOnly(market.Specifiers.Keys);
        AssertReadOnly(market.Specifiers.Values);

        AssertReadOnly(MapBetStop(
            world,
            $"<bet_stop product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\" groups=\"a|b\"/>").Groups!);

        var settlement = MapBetSettlement(
            world,
            "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\">" +
            "<outcomes><market id=\"1\"><outcome id=\"1\" result=\"1\"/></market></outcomes></bet_settlement>");
        AssertReadOnly(settlement.Markets!);
        AssertReadOnly(settlement.Markets!.Single().OutcomeSettlements);

        AssertReadOnly(MapBetCancel(
            world,
            "<bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"><market id=\"1\"/></bet_cancel>").Markets!);
        AssertReadOnly(MapRollbackSettlement(
            world,
            "<rollback_bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"><market id=\"1\"/></rollback_bet_settlement>").Markets!);
        AssertReadOnly(MapRollbackCancel(
            world,
            "<rollback_bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"><market id=\"1\"/></rollback_bet_cancel>").Markets!);
    }

    // An array refuses Add as well, so an element is replaced through every interface that can.
    private static void AssertReadOnly<T>(IEnumerable<T> items)
    {
        var before = items.ToList();
        Assert.NotEmpty(before);
        if (items is ICollection<T> collection)
        {
            Assert.True(collection.IsReadOnly);
            Assert.Throws<NotSupportedException>(() => collection.Add(before[0]));
            Assert.Throws<NotSupportedException>(collection.Clear);
        }

        if (items is IList<T> list)
            Assert.Throws<NotSupportedException>(() => list[0] = before[0]);
        if (items is System.Collections.IList untyped)
            Assert.Throws<NotSupportedException>(() => untyped[0] = before[0]);
        Assert.Equal(before, items);
    }

    public static TheoryData<string> MessageKindsWithMarkets => new()
    {
        "odds_change",
        "bet_settlement",
        "bet_cancel",
        "rollback_bet_settlement",
        "rollback_bet_cancel",
    };

    [Theory]
    [MemberData(nameof(MessageKindsWithMarkets))]
    public void EveryMarketAndItsOutcomesOfEveryMessageKindGetTheSameNames(string type)
    {
        var world = new MapperTestWorld();
        var english = CultureInfo.GetCultureInfo("en-US");
        var (markets, outcomes) = MapTwoMarkets(world, type);

        var calls = world.Dependencies.NamesCalls.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal(1, calls[0].MarketId);
        Assert.Equal(2, calls[1].MarketId);
        Assert.Equal("1", calls[1].Specifiers["a"]);
        Assert.Empty(world.Dependencies.NameSources);

        markets[0].GetName(english);
        foreach (var outcome in outcomes[0])
            outcome.GetName(english);
        var firstCount = 1 + outcomes[0].Count;
        var sources = world.Dependencies.NameSources.ToArray();
        Assert.Equal(firstCount, sources.Length);
        Assert.All(sources, source => Assert.Same(calls[0].Names, source));

        markets[1].GetName(english);
        foreach (var outcome in outcomes[1])
            outcome.GetName(english);
        sources = world.Dependencies.NameSources.ToArray();
        Assert.Equal(firstCount + 1 + outcomes[1].Count, sources.Length);
        Assert.All(sources.Skip(firstCount), source => Assert.Same(calls[1].Names, source));
    }

    [Fact]
    public void ANullCultureThrowsFromTheCall()
    {
        var world = new MapperTestWorld();
        var market = MapOdds(world, OddsChange("<odds><market id=\"1\" status=\"1\"><outcome id=\"1\"/></market></odds>"))
            .Markets!.Single();
        var outcome = market.OutcomeOdds!.Single();

        Assert.Throws<ArgumentNullException>(() => market.GetName(null!));
        Assert.Throws<ArgumentNullException>(() => outcome.GetName(null!));
        Assert.Throws<ArgumentNullException>(() =>
        {
            _ = Assert.IsAssignableFrom<IAsyncMarket>(market).GetNameAsync(null!, TestContext.Current.CancellationToken);
        });
        Assert.Throws<ArgumentNullException>(() =>
        {
            _ = Assert.IsAssignableFrom<IAsyncOutcome>(outcome).GetNameAsync(null!, TestContext.Current.CancellationToken);
        });
        Assert.Empty(world.Dependencies.MarketNameCalls);
        Assert.Empty(world.Dependencies.OutcomeNameCalls);
    }

    private static (IMarket[] Markets, IReadOnlyList<IOutcome>[] Outcomes) MapTwoMarkets(
        MapperTestWorld world,
        string type)
    {
        switch (type)
        {
            case "odds_change":
                {
                    var odds = MapOdds(
                        world,
                        OddsChange(
                            "<odds><market id=\"1\" status=\"1\"><outcome id=\"1\"/><outcome id=\"2\"/></market>" +
                            "<market id=\"2\" specifiers=\"a=1\" status=\"1\"><outcome id=\"3\"/></market></odds>"));
                    var markets = odds.Markets!.ToArray();
                    return (
                        markets.Cast<IMarket>().ToArray(),
                        markets.Select(market => (IReadOnlyList<IOutcome>)market.OutcomeOdds!.Cast<IOutcome>().ToList())
                            .ToArray());
                }
            case "bet_settlement":
                {
                    var settlement = MapBetSettlement(
                        world,
                        $"<bet_settlement product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\"><outcomes>" +
                        "<market id=\"1\"><outcome id=\"1\" result=\"1\"/><outcome id=\"2\" result=\"0\"/></market>" +
                        "<market id=\"2\" specifiers=\"a=1\"><outcome id=\"3\" result=\"1\"/></market></outcomes>" +
                        "</bet_settlement>");
                    var markets = settlement.Markets!.ToArray();
                    return (
                        markets.Cast<IMarket>().ToArray(),
                        markets.Select(market =>
                                (IReadOnlyList<IOutcome>)market.OutcomeSettlements.Cast<IOutcome>().ToList())
                            .ToArray());
                }
            case "bet_cancel":
                {
                    var cancel = MapBetCancel(
                        world,
                        $"<bet_cancel product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\">" +
                        "<market id=\"1\"/><market id=\"2\" specifiers=\"a=1\"/></bet_cancel>");
                    return (
                        cancel.Markets!.Cast<IMarket>().ToArray(),
                        new IReadOnlyList<IOutcome>[] { new List<IOutcome>(), new List<IOutcome>() });
                }
            case "rollback_bet_settlement":
                {
                    var rollback = MapRollbackSettlement(
                        world,
                        $"<rollback_bet_settlement product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\">" +
                        "<market id=\"1\"/><market id=\"2\" specifiers=\"a=1\"/></rollback_bet_settlement>");
                    return (
                        rollback.Markets!.ToArray(),
                        new IReadOnlyList<IOutcome>[] { new List<IOutcome>(), new List<IOutcome>() });
                }
            case "rollback_bet_cancel":
                {
                    var rollback = MapRollbackCancel(
                        world,
                        $"<rollback_bet_cancel product=\"2\" event_id=\"{MatchId}\" timestamp=\"1\">" +
                        "<market id=\"1\"/><market id=\"2\" specifiers=\"a=1\"/></rollback_bet_cancel>");
                    return (
                        rollback.Markets!.ToArray(),
                        new IReadOnlyList<IOutcome>[] { new List<IOutcome>(), new List<IOutcome>() });
                }
            default:
                throw new ArgumentOutOfRangeException(nameof(type), type, "unknown message");
        }
    }
}
