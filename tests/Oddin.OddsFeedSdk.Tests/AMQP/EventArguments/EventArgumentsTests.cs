using System.Text;
using Oddin.OddsFeedSdk.AMQP.EventArguments;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.AMQP.EventArguments;

public class EventArgumentsTests
{
    [Fact]
    public void RawMessageEventArgsReturnsWhatTheConstructorGot()
    {
        var bytes = Encoding.UTF8.GetBytes("text");
        var args = new RawMessageEventArgs(
            MessageType.ODDS_CHANGE,
            MessageInterest.LiveMessagesOnly,
            "hi.-.live.odds_change.-.od:match:1.-",
            "live",
            "od:match:1",
            bytes);

        Assert.Equal(MessageType.ODDS_CHANGE, args.MessageType);
        Assert.Same(MessageInterest.LiveMessagesOnly, args.MessageInterest);
        Assert.Equal("hi.-.live.odds_change.-.od:match:1.-", args.MessageRoutingKey);
        Assert.Equal("live", args.Producer);
        Assert.Equal("od:match:1", args.EventId);
        Assert.Equal("text", args.GetRawMessage());
    }

    [Fact]
    public void RawMessageEventArgsReturnsNullForNullBytes()
    {
        var args = new RawMessageEventArgs(
            MessageType.ALIVE,
            MessageInterest.AllMessages,
            "-.-.-.alive.-.-.-.-",
            "pre",
            "-",
            null);

        Assert.Null(args.GetRawMessage());
    }

    [Fact]
    public void RawMessageEventArgsDecodesUtf8()
    {
        var bytes = Encoding.UTF8.GetBytes("Grüße");
        var args = new RawMessageEventArgs(
            MessageType.ALIVE,
            MessageInterest.AllMessages,
            "-.-.-.alive.-.-.-.-",
            "pre",
            "-",
            bytes);

        Assert.Equal("Grüße", args.GetRawMessage());
    }

    [Fact]
    public void UnparsableMessageEventArgsReturnsWhatTheConstructorGot()
    {
        var bytes = Encoding.UTF8.GetBytes("text");
        var args = new UnparsableMessageEventArgs(MessageType.BET_STOP, "pre", "od:match:1", bytes);

        Assert.Equal(MessageType.BET_STOP, args.MessageType);
        Assert.Equal("pre", args.Producer);
        Assert.Equal("od:match:1", args.EventId);
        Assert.Equal("text", args.GetRawMessage());
    }

    [Fact]
    public void UnparsableMessageEventArgsReturnsNullForNullBytes()
    {
        var args = new UnparsableMessageEventArgs(MessageType.BET_STOP, "pre", "od:match:1", null);

        Assert.Null(args.GetRawMessage());
    }

    [Fact]
    public void UnparsableMessageEventArgsDecodesUtf8()
    {
        var bytes = Encoding.UTF8.GetBytes("Grüße");
        var args = new UnparsableMessageEventArgs(MessageType.BET_STOP, "pre", "od:match:1", bytes);

        Assert.Equal("Grüße", args.GetRawMessage());
    }

    [Fact]
    public void SimpleMessageEventArgsReturnsWhatTheConstructorGot()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var message = new object();
        var args = new SimpleMessageEventArgs<object>(message, bytes);

        Assert.Same(message, args.FeedMessage);
        Assert.Same(bytes, args.RawMessage);

        var withoutBytes = new SimpleMessageEventArgs<object>(message, null);
        Assert.Same(message, withoutBytes.FeedMessage);
        Assert.Null(withoutBytes.RawMessage);
    }
}
