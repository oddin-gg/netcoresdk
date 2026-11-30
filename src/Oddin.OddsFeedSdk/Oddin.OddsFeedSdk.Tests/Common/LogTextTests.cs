using Oddin.OddsFeedSdk.Common;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Common;

public class LogTextTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("hi.pre.-.alive.-.-.-.-", "hi.pre.-.alive.-.-.-.-")]
    [InlineData("a\r\nb", "a??b")]
    [InlineData("a\tb\u0000c\u0085d", "a?b?c?d")]
    public void ControlCharactersBecomeQuestionMarks(string value, string expected)
    {
        Assert.Equal(expected, LogText.Sanitize(value));
    }

    [Fact]
    public void ValueIsCutToTheMaximumLengthAndMarked()
    {
        Assert.Equal(new string('a', 256), LogText.Sanitize(new string('a', 256)));
        Assert.Equal(new string('a', 256) + "...", LogText.Sanitize(new string('a', 257)));
    }
}
