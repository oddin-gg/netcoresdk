using System.Reflection;
using Xunit;

namespace Oddin.OddsFeedSdk.TimingTests;

public class SkeletonTests
{
    // The first real timing test replaces this.
    [Fact]
    public void SdkAssemblyLoads()
    {
        var assembly = Assembly.Load("Oddin.OddsFeedSdk");

        Assert.Equal("Oddin.OddsFeedSdk", assembly.GetName().Name);
    }
}
