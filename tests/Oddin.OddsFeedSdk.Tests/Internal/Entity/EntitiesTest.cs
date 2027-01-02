using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Entity;
using Xunit;
using static Oddin.OddsFeedSdk.Tests.Internal.Entity.EntityTestData;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>The event a message names: a match or a tournament, with the sport its routing key gave.</summary>
public class EntitiesTest
{
    private static readonly URN Match = new("od:match:198314");
    private static readonly URN Sport = new("od:sport:23");

    [Fact]
    public async Task AMatchEventIsAMatchWithItsIdAndSport()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportEvent match = world.Entities(ExceptionHandlingStrategy.THROW).Event(Match, Sport, [En]);
        Assert.IsType<MatchView>(match);
        Assert.Equal(Match, match.Id);
        Assert.Equal(Sport, await match.GetSportIdAsync()); // the routing key's, not loaded
        Assert.Empty(world.Requests());
    }

    [Fact]
    public async Task ATournamentEventIsATournamentWithItsIdAndSport()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportEvent tournament = world.Entities(ExceptionHandlingStrategy.THROW).Event(Tournament, Sport, [En]);
        Assert.IsType<TournamentView>(tournament);
        Assert.Equal(Tournament, tournament.Id);
        Assert.Equal(Sport, await tournament.GetSportIdAsync()); // the routing key's, not loaded
        Assert.Empty(world.Requests());
    }

    [Fact]
    public async Task ATournamentEventWithoutASportIsRefused()
    {
        await using var world = await EntityWorld.StartAsync();
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        var thrown = Assert.Throws<ArgumentException>(() => entities.Event(Tournament, null, [En]));
        Assert.Equal("sportId", thrown.ParamName);
        Assert.StartsWith("tournament message od:tournament:1042 without sport in routing key", thrown.Message);
        thrown = Assert.Throws<ArgumentException>(() => entities.Event(new URN("o\nd:tournament:1"), null, [En]));
        Assert.StartsWith("tournament message o?d:tournament:1 without sport in routing key", thrown.Message);
        Assert.Empty(world.Requests());
    }

    [Fact]
    public async Task AnEventOfAnotherTypeIsRefused()
    {
        await using var world = await EntityWorld.StartAsync();
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        var thrown = Assert.Throws<ArgumentException>(() => entities.Event(Player, Sport, [En]));
        Assert.Equal("id", thrown.ParamName);
        Assert.StartsWith("Unsupported SportEvent type: player", thrown.Message);
        thrown = Assert.Throws<ArgumentException>(() => entities.Event(new URN("od:se\nason:1"), Sport, [En]));
        Assert.StartsWith("Unsupported SportEvent type: se?ason", thrown.Message);
        Assert.Empty(world.Requests());
    }

    [Fact]
    public async Task AnEventWithoutAnIdIsRefused()
    {
        await using var world = await EntityWorld.StartAsync();
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        Assert.Equal("id", Assert.Throws<ArgumentNullException>(() => entities.Event(null!, Sport, [En])).ParamName);
        Assert.Empty(world.Requests());
    }
}
