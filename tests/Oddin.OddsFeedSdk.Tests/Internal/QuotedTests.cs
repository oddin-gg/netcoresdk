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
    public void TheLimitsArePinned()
    {
        Assert.Equal(100, Quoted.MaxValueLength);
        Assert.Equal(512, Quoted.MaxTextLength);
        string cut = Quoted.Short(new string('a', 101));
        Assert.Equal(100, cut.Length);
        Assert.Equal('…', cut[^1]);
    }

    [Fact]
    public void ACharacterOfTwoUnitsIsNotCutInHalf()
        => Assert.Equal("ab…", Quoted.Short("ab\U0001F600cd", 4));

    [Fact]
    public void ControlCharactersAndLineSeparatorsBecomeQuestionMarks()
    {
        Assert.Equal("a?b?c?d?e", Quoted.Short("a\rb\nc\u0000d\u2028e"));
        Assert.Equal("a?b", Quoted.Short("a\u2029b"));
        Assert.Equal("a?b", Quoted.Short("a\u007fb"));
    }

    [Fact]
    public void AValueWithNothingToReplaceIsReturnedWithoutACopy()
    {
        const string text = "a routing key";
        Assert.Same(text, Quoted.Short(text));
    }

    [Fact]
    public void AControlCharacterBeforeASurrogatePairAtTheCutIsReplacedAndThePairIsDropped()
        => Assert.Equal("a?…", Quoted.Short("a\r\U0001F600cd", 4));
}
