namespace Oddin.OddsFeedSdk.AMQP.EventArguments;

/// <summary>A parsed feed message together with its raw bytes.</summary>
public class SimpleMessageEventArgs<T> : EventArgs
{
    public SimpleMessageEventArgs(T feedMessage, byte[]? rawMessage)
    {
        FeedMessage = feedMessage;
        RawMessage = rawMessage;
    }

    /// <summary>The parsed message.</summary>
    public T FeedMessage { get; }

    /// <summary>The raw bytes of the message.</summary>
    public byte[]? RawMessage { get; }
}
