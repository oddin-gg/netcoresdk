using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.Common;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Common;

public class EnumParsingHelperTest
{
    [Fact]
    public void ParsesADefinedValue()
    {
        Assert.Equal(MarketStatus.ACTIVE, EnumParsingHelper.GetEnumFromInt<MarketStatus>(1));
        Assert.Equal(OutcomeResult.Won, EnumParsingHelper.GetEnumFromInt<OutcomeResult>(1));
    }

    [Fact]
    public void ParsesTheInactiveAliasOfDeactivated()
    {
        Assert.Equal(MarketStatus.DEACTIVATED, EnumParsingHelper.GetEnumFromInt<MarketStatus>(0));
        Assert.Equal(MarketStatus.INACTIVE, EnumParsingHelper.GetEnumFromInt<MarketStatus>(0));
        Assert.Equal(MarketStatus.DEACTIVATED, MarketStatus.INACTIVE);
    }

    [Fact]
    public void AnUndefinedValueThrows()
    {
        Assert.Throws<ArgumentException>(() => EnumParsingHelper.GetEnumFromInt<MarketStatus>(99));
        Assert.Throws<ArgumentException>(() => EnumParsingHelper.GetEnumFromInt<OutcomeResult>(3));
    }

    [Fact]
    public void ANonEnumTypeThrows()
    {
        var exception = Assert.Throws<ArgumentException>(() => EnumParsingHelper.GetEnumFromInt<Enum>(1));

        Assert.Contains("is not an enum", exception.Message);
    }

    [Fact]
    public void AnEnumBasedOnByteThrows()
    {
        Assert.Throws<ArgumentException>(() => EnumParsingHelper.GetEnumFromInt<ByteEnum>(1));
    }

    private enum ByteEnum : byte
    {
        A = 1,
    }
}
