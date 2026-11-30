using System;
using System.IO;
using Oddin.OddsFeedSdk.AMQP;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Common;

[Collection(SerialOutputCollection.Name)]
public class XmlHelperConsoleTests
{
    [Fact]
    public void ParsingAMessageWithUnknownContentWritesNothingToTheConsole()
    {
        const string xml =
            "<alive product=\"7\" timestamp=\"1700000000000\" subscribed=\"1\" extra=\"x\"><child>text</child></alive>";

        var (parsed, output) = Capture(() => FeedMessageDeserializer.TryDeserializeMessage(xml, out _));

        Assert.True(parsed);
        Assert.Equal(string.Empty, output);
    }

    [Theory]
    [InlineData("this is not xml at all")]
    [InlineData("<alive product=\"not a number\" timestamp=\"1\" subscribed=\"1\"/>")]
    public void ParsingABodyThatCannotBeParsedWritesNothingToTheConsole(string body)
    {
        var (parsed, output) = Capture(() => FeedMessageDeserializer.TryDeserializeMessage(body, out _));

        Assert.False(parsed);
        Assert.Equal(string.Empty, output);
    }

    private static (T Result, string Output) Capture<T>(Func<T> action)
    {
        var original = Console.Out;
        var writer = new StringWriter();
        Console.SetOut(writer);
        try
        {
            return (action(), writer.ToString());
        }
        finally
        {
            Console.SetOut(original);
        }
    }
}
