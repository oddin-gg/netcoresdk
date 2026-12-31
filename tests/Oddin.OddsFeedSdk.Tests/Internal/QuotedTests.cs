using Oddin.OddsFeedSdk.Internal;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal;

public class QuotedTests
{
    [Fact]
    public void AValueUpToTheLimitIsWholeAndALongerOneEndsWithAnEllipsis()
    {
        var atLimit = new string('a', Quoted.MaxValueLength);
        Assert.Same(atLimit, Quoted.Short(atLimit));
        Assert.Equal(new string('a', Quoted.MaxValueLength - 1) + "…", Quoted.Short(atLimit + "a"));
    }

    [Fact]
    public void ACharacterOfTwoUnitsIsNotCutInHalf()
        => Assert.Equal("ab…", Quoted.Short("ab\U0001F600cd", 4));
}
