using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Messages;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Messages;

/// <summary>The ids a routing key names, read as 0.0.x read them.</summary>
public class RoutesTest
{
    [Fact]
    public void AMessagesKeyNamesItsSportAndEvent()
    {
        var key = Routes.Parse("hi.pre.-.odds_change.5.od:match.198314.-");
        Assert.Equal(new URN("od:sport:5"), key.SportId);
        Assert.Equal(new URN("od:match:198314"), key.EventId);
        Assert.False(key.IsSystemRoutingKey);
        Assert.Equal("hi.pre.-.odds_change.5.od:match.198314.-", key.FullRoutingKey);
        Assert.True(key.HasValidURN);
    }

    [Fact]
    public void AKeyWithAnEventAndNoSportOrNoNodeNamesWhatItHas()
    {
        var key = Routes.Parse("hi.-.live.bet_stop.-.od:tournament.7");
        Assert.Null(key.SportId);
        Assert.Equal(new URN("od:tournament:7"), key.EventId);
        Assert.False(key.IsSystemRoutingKey);
        Assert.False(key.HasValidURN);
        Assert.Equal(
            new URN("od:match:7"),
            Routes.Parse("hi.-.live.bet_stop.-.od:match.7.42").EventId);
        Assert.Equal(
            new URN("od:match:7"),
            Routes.Parse("hi.-.live.bet_stop.-.od:match.7.-42").EventId);
        Assert.Equal(
            new URN("od:Match_2:7"),
            Routes.Parse("hi.-.live.bet_stop.-.od:Match_2.7.-").EventId);
    }

    [Fact]
    public void ASystemKeyOrOneOfAnotherShapeNamesNothing()
    {
        Assert.Equal(
            new RoutingKeyInfo("-.-.-.alive.-.-.-.-", null, null, true),
            Routes.Parse("-.-.-.alive.-.-.-.-"));
        Assert.True(Routes.Parse("-.-.-.snapshot_complete.-.-.-.3").IsSystemRoutingKey);
        Assert.Equal(
            new RoutingKeyInfo("not a routing key", null, null, true),
            Routes.Parse("not a routing key"));
    }

    [Theory]
    [InlineData("hi.pre.-.odds_change.\u0665.od:match.198314.-")]
    [InlineData("hi.pre.-.odds_change.\uFF15.od:match.198314.-")]
    [InlineData("hi.pre.-.odds_change.5.od:match.\u0661\u0669\u0668")]
    [InlineData("hi.pre.-.odds_change.5.od:match.198314.\u0664\u0662")]
    public void OtherDigitsAreNotDigits(string route)
    {
        var key = Routes.Parse(route);

        Assert.True(key.IsSystemRoutingKey);
        Assert.Null(key.SportId);
        Assert.Null(key.EventId);
    }

    [Theory]
    [InlineData("hi.pre.-.odds_change.5.od:match.198314.-\n")]
    [InlineData("hi.pre.-.odds_change.5.od:match.198314.-\r\n")]
    [InlineData("hi.pre.-.odds_change.5.od:match.198314.- ")]
    public void ALineBreakAtTheEndIsNotTheEndOfTheKey(string route)
    {
        Assert.True(Routes.Parse(route).IsSystemRoutingKey);
    }

    [Theory]
    [InlineData("hi.pre.-.odds_change.5.-.198314.-")]
    [InlineData("hi.pre.-.odds_change.5.od:match.-.-")]
    public void AKeyWithoutItsEventTypeOrEventIdNamesOnlyTheSport(string route)
    {
        var key = Routes.Parse(route);

        Assert.Equal(new URN("od:sport:5"), key.SportId);
        Assert.Null(key.EventId);
        Assert.False(key.IsSystemRoutingKey);
    }

    [Theory]
    [InlineData("junk.extra.hi.pre.-.odds_change.5.od:match.198314.-")]
    [InlineData("x.hi.pre.-.odds_change.5.od:match.198314.-")]
    public void TextBeforeTheKeyIsNotAKey(string route)
    {
        Assert.True(Routes.Parse(route).IsSystemRoutingKey);
    }

    [Fact]
    public void SixAndNineSectionsAreNotAKey()
    {
        Assert.True(Routes.Parse("hi.pre.-.odds_change.5.od:match").IsSystemRoutingKey);
        Assert.True(Routes.Parse("hi.pre.-.odds_change.5.od:match.198314.42.extra").IsSystemRoutingKey);
    }

    [Fact]
    public void AnIdOfZeroOrOverLongGivesNoIdAndNoException()
    {
        var zeroSport = Routes.Parse("hi.pre.-.odds_change.0.od:match.198314.-");
        Assert.Null(zeroSport.SportId);
        Assert.Equal(new URN("od:match:198314"), zeroSport.EventId);
        Assert.False(zeroSport.IsSystemRoutingKey);

        var zeroEvent = Routes.Parse("hi.pre.-.odds_change.5.od:match.0.-");
        Assert.Equal(new URN("od:sport:5"), zeroEvent.SportId);
        Assert.Null(zeroEvent.EventId);
        Assert.False(zeroEvent.IsSystemRoutingKey);

        var hugeSport = Routes.Parse("hi.pre.-.odds_change.9223372036854775808.od:match.198314.-");
        Assert.Null(hugeSport.SportId);
        Assert.Equal(new URN("od:match:198314"), hugeSport.EventId);
        Assert.False(hugeSport.IsSystemRoutingKey);

        var hugeEvent = Routes.Parse("hi.pre.-.odds_change.5.od:match.9223372036854775808.-");
        Assert.Equal(new URN("od:sport:5"), hugeEvent.SportId);
        Assert.Null(hugeEvent.EventId);
        Assert.False(hugeEvent.IsSystemRoutingKey);

        var largest = Routes.Parse(
            "hi.pre.-.odds_change.9223372036854775807.od:match.9223372036854775807.-");
        Assert.Equal(new URN("od:sport:9223372036854775807"), largest.SportId);
        Assert.Equal(new URN("od:match:9223372036854775807"), largest.EventId);
        Assert.True(largest.HasValidURN);
    }

    [Fact]
    public void AVeryLongKeyIsASystemKey()
    {
        var trailing = "hi.pre.-.odds_change.5.od:match.198314.-" + new string('x', 1_000_000);
        var key = Routes.Parse(trailing);
        Assert.True(key.IsSystemRoutingKey);
        Assert.Equal(trailing, key.FullRoutingKey);

        Assert.True(Routes.Parse(new string('a', 1_000_000)).IsSystemRoutingKey);
    }
}
