using System.Text;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.Sessions;

namespace Oddin.OddsFeedSdk.AMQP.EventArguments;

/// <summary>A raw feed message as it arrived.</summary>
public class RawMessageEventArgs : EventArgs
{
    private readonly byte[]? _rawMessage;

    public RawMessageEventArgs(
        MessageType messageType,
        MessageInterest messageInterest,
        string messageRoutingKey,
        string producer,
        string eventId,
        byte[]? rawMessage)
    {
        MessageType = messageType;
        Producer = producer;
        EventId = eventId;
        MessageInterest = messageInterest;
        MessageRoutingKey = messageRoutingKey;
        _rawMessage = rawMessage;
    }

    /// <summary>The type of the message.</summary>
    public MessageType MessageType { get; }

    /// <summary>The producer of the message.</summary>
    public string Producer { get; }

    /// <summary>The event the message belongs to.</summary>
    public string EventId { get; }

    /// <summary>The interest that took the message.</summary>
    public MessageInterest MessageInterest { get; }

    /// <summary>The routing key of the message.</summary>
    public string MessageRoutingKey { get; }

    /// <summary>The message text, decoded as UTF-8, or null when the raw message is null.</summary>
    public string? GetRawMessage() =>
        _rawMessage == null
            ? null
            : Encoding.UTF8.GetString(_rawMessage);
}
