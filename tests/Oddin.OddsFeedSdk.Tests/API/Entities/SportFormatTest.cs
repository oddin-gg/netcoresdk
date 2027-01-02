using Oddin.OddsFeedSdk.API.Entities;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.API.Entities;

public class SportFormatTest
{
    [Fact]
    public void EachFormatHasItsTextAndIsTheOneItSaysItIs()
    {
        var formats = new (SportFormat Format, string Text)[]
        {
            (SportFormat.Classic, "classic"),
            (SportFormat.Race, "race"),
            (SportFormat.Unknown, "unknown"),
        };

        foreach (var (format, text) in formats)
        {
            Assert.Equal(text, format.Value);
            Assert.Equal(text, format.ToString());
            Assert.Equal(format == SportFormat.Classic, format.IsClassic());
            Assert.Equal(format == SportFormat.Race, format.IsRace());
            Assert.Equal(format == SportFormat.Unknown, format.IsUnknown());
        }
    }

    [Fact]
    public void EachFormatIsTheSameInstanceEveryTime()
    {
        Assert.Same(SportFormat.Classic, SportFormat.Classic);
        Assert.Same(SportFormat.Race, SportFormat.Race);
        Assert.Same(SportFormat.Unknown, SportFormat.Unknown);
        Assert.NotSame(SportFormat.Classic, SportFormat.Race);
        Assert.NotSame(SportFormat.Classic, SportFormat.Unknown);
        Assert.NotSame(SportFormat.Race, SportFormat.Unknown);
    }
}
