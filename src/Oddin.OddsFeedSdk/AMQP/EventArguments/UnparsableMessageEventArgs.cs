using System.Text;
using Oddin.OddsFeedSdk.AMQP.Messages;

namespace Oddin.OddsFeedSdk.AMQP.EventArguments;

/// <summary>A feed message that could not be parsed.</summary>
public class UnparsableMessageEventArgs : EventArgs
{
    private readonly byte[]? _rawMessage;

    public UnparsableMessageEventArgs(
        MessageType messageType,
        string producer,
        string eventId,
        byte[]? rawMessage)
    {
        MessageType = messageType;
        Producer = producer;
        EventId = eventId;
        _rawMessage = rawMessage;
    }

    /// <summary>The type of the message.</summary>
    public MessageType MessageType { get; }

    /// <summary>The producer of the message.</summary>
    public string Producer { get; }

    /// <summary>The event the message belongs to.</summary>
    public string EventId { get; }

    /// <summary>The message text, decoded as UTF-8, or null when the raw message is null.</summary>
    public string? GetRawMessage() =>
        _rawMessage == null
            ? null
            : Encoding.UTF8.GetString(_rawMessage);
}
