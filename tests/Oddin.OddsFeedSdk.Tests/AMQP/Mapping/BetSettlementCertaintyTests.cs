using System.Reflection;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Tests.Internal.Messages;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.AMQP.Mapping;

public class BetSettlementCertaintyTests
{
    private const string ObsoleteMessage = "The feed never sends this value.";

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    public void CertaintyIsUnknownWhateverTheFeedMessageCarries(string certainty)
    {
        var xml =
            $"<bet_settlement certainty=\"{certainty}\" product=\"1\" event_id=\"od:match:123\" timestamp=\"1\"><outcomes/></bet_settlement>";
        var message = MapperTestWorld.Decode<bet_settlement>(xml);
        var world = new MapperTestWorld();

        var mapped = world.Mapper.MapBetSettlement<ISportEvent>(
            message,
            MapperTestWorld.Route("hi.pre.-.bet_settlement.42.-.123.-"),
            [],
            MapperTestWorld.Times(1),
            []);

#pragma warning disable CS0618
        Assert.Equal(BetSettlementCertainty.Unknown, mapped.Certainty);
#pragma warning restore CS0618
    }

    [Fact]
    public void CertaintyIsObsoleteAsWarningOnTheInterface()
    {
#pragma warning disable CS0618
        AssertObsolete(typeof(IBetSettlement<>).GetProperty(nameof(IBetSettlement<ISportEvent>.Certainty)));
#pragma warning restore CS0618
    }

    [Fact]
    public void TheEnumIsNotObsolete() =>
        Assert.Null(typeof(BetSettlementCertainty).GetCustomAttribute<ObsoleteAttribute>());

    private static void AssertObsolete(PropertyInfo? property)
    {
        Assert.NotNull(property);
        var attribute = property.GetCustomAttribute<ObsoleteAttribute>();
        Assert.NotNull(attribute);
        Assert.False(attribute.IsError);
        Assert.Equal(ObsoleteMessage, attribute.Message);
    }
}
