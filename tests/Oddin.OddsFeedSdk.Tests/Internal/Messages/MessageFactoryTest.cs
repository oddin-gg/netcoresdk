using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Messages;

public class MessageFactoryTest
{
    private static readonly string[] WinnerHandicap = ["winner", "handicap"];
    private static readonly string[] WinnerAndEmpty = ["winner", ""];

    [Fact]
    public void TheEventIsTheOneTheMessageNamesAndItsSportTheOneOfTheRoutingKey()
    {
        var world = new MapperTestWorld();
        var match = world.Mapper.MapOddsChange<ISportEvent>(
            MapperTestWorld.Decode<odds_change>(
                "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\"/>"),
            MapperTestWorld.Route("hi.-.live.odds_change.5.od:match.198314.-"),
            [],
            MapperTestWorld.Times(1),
            []);
        Assert.Equal("od:match:198314", match.Event.Id.ToString());

        var tournament = world.Mapper.MapOddsChange<ISportEvent>(
            MapperTestWorld.Decode<odds_change>(
                "<odds_change product=\"2\" event_id=\"od:tournament:7\" timestamp=\"1\"/>"),
            MapperTestWorld.Route("hi.-.live.odds_change.5.od:tournament.8.-"),
            [],
            MapperTestWorld.Times(1),
            []);
        Assert.Equal("od:tournament:7", tournament.Event.Id.ToString());

        var calls = world.Dependencies.EventCalls.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal("od:sport:5", calls[0].Sport?.ToString());
        Assert.Equal("od:sport:5", calls[1].Sport?.ToString());
    }

    [Fact]
    public void AnEventTheSdkCannotBuildFailsTheBuild()
    {
        var world = new MapperTestWorld();
        var message = MapperTestWorld.Decode<odds_change>(
            "<odds_change product=\"2\" event_id=\"od:tournament:7\" timestamp=\"1\"/>");

        var noSport = Assert.Throws<MappingException>(() => world.Mapper.MapOddsChange<ISportEvent>(
            message,
            MapperTestWorld.Route("hi.-.live.odds_change.-.od:tournament.7.-"),
            [],
            MapperTestWorld.Times(1),
            []));
        Assert.Contains("sport", noSport.Message);

        var season = Assert.Throws<MappingException>(() => world.Mapper.MapOddsChange<ISportEvent>(
            MapperTestWorld.Decode<odds_change>(
                "<odds_change product=\"2\" event_id=\"od:season:7\" timestamp=\"1\"/>"),
            MapperTestWorld.Route("hi.-.live.odds_change.5.od:season.7.-"),
            [],
            MapperTestWorld.Times(1),
            []));
        Assert.Contains("season", season.Message);

        Assert.Throws<MappingException>(() => world.Mapper.MapOddsChange<ISportEvent>(
            MapperTestWorld.Decode<odds_change>("<odds_change product=\"2\" timestamp=\"1\"/>"),
            MapperTestWorld.Route("-.-.-.alive.-.-.-.-"),
            [],
            MapperTestWorld.Times(1),
            []));
    }

    [Fact]
    public void BetStopGroupsAreSplitOnThePipe()
    {
        var world = new MapperTestWorld();
        var several = world.Mapper.MapBetStop<ISportEvent>(
            MapperTestWorld.Decode<bet_stop>(
                "<bet_stop product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" groups=\"winner|handicap\" market_status=\"-1\"/>"),
            MapperTestWorld.Route("hi.-.live.bet_stop.5.od:match.198314.-"),
            [],
            MapperTestWorld.Times(1),
            []);
        Assert.Equal(WinnerHandicap, several.Groups);

        var trailing = world.Mapper.MapBetStop<ISportEvent>(
            MapperTestWorld.Decode<bet_stop>(
                "<bet_stop product=\"2\" event_id=\"od:match:198314\" timestamp=\"1\" groups=\"winner|\" market_status=\"-1\"/>"),
            MapperTestWorld.Route("hi.-.live.bet_stop.5.od:match.198314.-"),
            [],
            MapperTestWorld.Times(1),
            []);
        Assert.Equal(WinnerAndEmpty, trailing.Groups);
    }

    [Fact]
    public void AmericanOddsAreMoneylineOdds()
    {
        var world = new MapperTestWorld();
        double?[] values = [2.5, 2.0, 3.0, 1.5, 1.25, 1.0, 0.5, double.NaN, double.PositiveInfinity, null];
        var outcomes = values.Select(value => new oddsChangeMarketoutcome
        {
            id = "1",
            oddsSpecified = value is not null,
            odds = value ?? 0,
        }).ToList();
        var message = new odds_change
        {
            product = 2,
            event_id = "od:match:198314",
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
            MapperTestWorld.Route(MapperTestWorld.MatchKey),
            [],
            MapperTestWorld.Times(1),
            []);
        var odds = mapped.Markets!.Single().OutcomeOdds!.Select(outcome => outcome.GetOdds(OddsDisplayType.American)).ToList();

        Assert.Equal(150.0, odds[0]);
        Assert.Equal(100.0, odds[1]);
        Assert.Equal(200.0, odds[2]);
        Assert.Equal(-200.0, odds[3]);
        Assert.Equal(-400.0, odds[4]);
        Assert.Null(odds[5]);
        Assert.Null(odds[6]);
        Assert.Null(odds[7]);
        Assert.Null(odds[8]);
        Assert.Null(odds[9]);
    }
}
