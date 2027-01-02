using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Entity;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

public class CacheSizesTest
{
    [Fact]
    public void TheDefaultsAreTheOptionsDefaults()
    {
        Assert.Equal(new CacheSizes(10_000, 10_000, 20_000, 50_000), CacheSizes.Defaults);
        Assert.Equal(CacheSizes.Defaults, CacheSizes.From(new FeedOptions()));
    }

    [Fact]
    public void FromTakesTheFourSizesOfTheOptions()
    {
        var options = new FeedOptions
        {
            MaxMatchCacheSize = 11,
            MaxFixtureCacheSize = 22,
            MaxCompetitorCacheSize = 33,
            MaxPlayerCacheSize = 44,
        };
        Assert.Equal(new CacheSizes(11, 22, 33, 44), CacheSizes.From(options));
    }

    [Fact]
    public void ASizeUnderOneIsOne()
    {
        Assert.Equal(new CacheSizes(1, 1, 1, 1), new CacheSizes(0, 0, 0, -1));
        Assert.Equal(
            new CacheSizes(1, 1, 1, 1),
            CacheSizes.From(new FeedOptions
            {
                MaxMatchCacheSize = 0,
                MaxFixtureCacheSize = -5,
                MaxCompetitorCacheSize = 0,
                MaxPlayerCacheSize = -1,
            }));
    }
}
