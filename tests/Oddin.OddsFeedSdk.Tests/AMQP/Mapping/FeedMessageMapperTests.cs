using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Tests.Internal.Messages;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.AMQP.Mapping;

public class FeedMessageMapperTests
{
    private const string MatchId = "od:match:123";
    private const string TournamentId = "od:tournament:456";

    [Fact]
    public void MapBetStopPassesRoutingKeySportToMatchBuilder()
    {
        var world = new MapperTestWorld();
        world.Mapper.MapBetStop<ISportEvent>(
            CreateMessage(MatchId, "42"),
            MapperTestWorld.Route("hi.pre.-.bet_stop.42.-.123.-"),
            [],
            MapperTestWorld.Times(1),
            []);

        var call = Assert.Single(world.Dependencies.EventCalls);
        Assert.Equal(MatchId, call.Id.ToString());
        Assert.Equal("od:sport:42", call.Sport?.ToString());
    }

    [Fact]
    public void MapOddsChangePassesRoutingKeySportToMatchBuilder()
    {
        var world = new MapperTestWorld();
        var message = new odds_change
        {
            event_id = MatchId,
            product = 1,
            timestamp = 1,
        };

        world.Mapper.MapOddsChange<ISportEvent>(
            message,
            MapperTestWorld.Route("hi.pre.-.odds_change.42.-.123.-"),
            [],
            MapperTestWorld.Times(1),
            []);

        var call = Assert.Single(world.Dependencies.EventCalls);
        Assert.Equal(MatchId, call.Id.ToString());
        Assert.Equal("od:sport:42", call.Sport?.ToString());
    }

    [Fact]
    public void MapOddsChangePreservesMatchFallbackWhenRoutingKeyHasNoSport()
    {
        var world = new MapperTestWorld();
        var message = new odds_change
        {
            event_id = MatchId,
            product = 1,
            timestamp = 1,
        };

        world.Mapper.MapOddsChange<ISportEvent>(
            message,
            MapperTestWorld.Route("hi.pre.-.odds_change.-.-.123.-"),
            [],
            MapperTestWorld.Times(1),
            []);

        var call = Assert.Single(world.Dependencies.EventCalls);
        Assert.Equal(MatchId, call.Id.ToString());
        Assert.Null(call.Sport);
    }

    [Fact]
    public void MapBetStopPreservesMatchFallbackWhenRoutingKeyHasNoSport()
    {
        var world = new MapperTestWorld();
        world.Mapper.MapBetStop<ISportEvent>(
            CreateMessage(MatchId, "-"),
            MapperTestWorld.Route("hi.pre.-.bet_stop.-.-.123.-"),
            [],
            MapperTestWorld.Times(1),
            []);

        var call = Assert.Single(world.Dependencies.EventCalls);
        Assert.Equal(MatchId, call.Id.ToString());
        Assert.Null(call.Sport);
    }

    [Fact]
    public void MapBetStopStillPassesRoutingKeySportToTournamentBuilder()
    {
        var world = new MapperTestWorld();
        world.Mapper.MapBetStop<ISportEvent>(
            CreateMessage(TournamentId, "42"),
            MapperTestWorld.Route("hi.pre.-.bet_stop.42.-.123.-"),
            [],
            MapperTestWorld.Times(1),
            []);

        var call = Assert.Single(world.Dependencies.EventCalls);
        Assert.Equal(TournamentId, call.Id.ToString());
        Assert.Equal("od:sport:42", call.Sport?.ToString());
    }

    private static bet_stop CreateMessage(string eventId, string sportSection) =>
        new()
        {
            event_id = eventId,
            product = 1,
            timestamp = 1,
        };
}
