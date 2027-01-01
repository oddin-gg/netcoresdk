using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class JavaRandomTests
{
    [Fact]
    public void Seed42GivesTheJavaSequenceOfNextInt()
    {
        var random = new JavaRandom(42);
        Assert.Equal(-1170105035, random.NextInt());
        Assert.Equal(234785527, random.NextInt());
    }

    [Fact]
    public void Seed42GivesTheJavaSequenceOfNextIntWithABound()
    {
        var random = new JavaRandom(42);
        Assert.Equal(30, random.NextInt(100));
        Assert.Equal(63, random.NextInt(100));
        Assert.Equal(48, random.NextInt(100));
        Assert.Equal(84, random.NextInt(100));
        Assert.Equal(70, random.NextInt(100));
    }
}
