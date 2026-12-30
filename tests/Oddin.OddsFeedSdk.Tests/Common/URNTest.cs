using Oddin.OddsFeedSdk.Common;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Common;

public class URNTest
{
    [Fact]
    public void ParsesWrittenForm()
    {
        var urn = new URN("od:match:7");
        Assert.Equal("od", urn.Prefix);
        Assert.Equal("match", urn.Type);
        Assert.Equal(7, urn.Id);
        Assert.Equal("od:match:7", urn.ToString());
    }

    [Fact]
    public void ParsesParts()
    {
        var urn = new URN("od", "match", 7);
        Assert.Equal("od", urn.Prefix);
        Assert.Equal("match", urn.Type);
        Assert.Equal(7, urn.Id);
    }

    [Fact]
    public void ParsesLeadingZeros()
    {
        Assert.Equal(7, new URN("od:match:007").Id);
    }

    [Fact]
    public void ParsesTrailingSeparator()
    {
        Assert.Equal(1, new URN("od:match:1:").Id);
    }

    [Fact]
    public void RejectsNull()
    {
        Assert.Throws<ArgumentNullException>(() => new URN((string)null!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("::")]
    [InlineData("od:match")]
    [InlineData("od:match:abc")]
    [InlineData("od:match:0")]
    [InlineData("od:match:-1")]
    [InlineData("od::1")]
    [InlineData(":match:1")]
    [InlineData("od:match:1:2")]
    public void RejectsInvalid(string value)
    {
        Assert.Throws<ArgumentException>(() => new URN(value));
    }

    [Fact]
    public void TryParseUrnReadsAndRejects()
    {
        Assert.True(URN.TryParseUrn("od:tournament:42", out var prefix, out var type, out var id));
        Assert.Equal("od", prefix);
        Assert.Equal("tournament", type);
        Assert.Equal(42, id);

        Assert.False(URN.TryParseUrn("od:tournament:0", out _, out _, out _));
        Assert.False(URN.TryParseUrn("od:tournament", out _, out _, out _));
    }

    [Fact]
    public void EqualityComparesAllParts()
    {
        var urn = new URN("od", "match", 7);
        var same = new URN("od:match:7");
        var otherPrefix = new URN("x", "match", 7);
        var otherType = new URN("od", "tournament", 7);
        var otherId = new URN("od", "match", 8);

        Assert.True(urn.Equals(same));
        Assert.Equal(urn.GetHashCode(), same.GetHashCode());
        Assert.False(urn.Equals(otherPrefix));
        Assert.False(urn.Equals(otherType));
        Assert.False(urn.Equals(otherId));
        Assert.False(urn.Equals(null));
        Assert.False(urn.Equals("od:match:7"));
    }

    [Fact]
    public void OperatorsCompareAndConvert()
    {
        var urn = new URN("od", "match", 7);
        var same = new URN("od:match:7");
        var other = new URN("od:match:8");
        URN? none = null;

        Assert.True(urn == same);
        Assert.False(urn == other);
        Assert.True(urn != other);
        Assert.False(urn != same);
        Assert.True(none == null);
        Assert.False(urn == null);
        Assert.False(null == urn);
        Assert.True(urn != null);
        Assert.True(null != urn);
        Assert.False(none != null);

        string written = urn;
        Assert.Equal("od:match:7", written);
    }

    [Fact]
    public void ConstantsHaveTheirValues()
    {
        Assert.Equal("match", URN.TypeMatch);
        Assert.Equal("tournament", URN.TypeTournament);
        Assert.Equal("player", URN.TypePlayer);
    }
}
