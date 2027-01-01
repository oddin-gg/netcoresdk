using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>One message as the broker delivered it, before anything reads it.</summary>
internal sealed class RawDelivery
{
    internal RawDelivery(
        byte[]? body,
        int size,
        string routingKey,
        string? contentEncoding,
        ulong deliveryTag,
        long epoch,
        Stamp receivedAt,
        long? sentAt,
        long atReceipt = 0,
        BrokerLink? link = null)
    {
        Body = body;
        Size = size;
        RoutingKey = routingKey;
        ContentEncoding = contentEncoding;
        DeliveryTag = deliveryTag;
        Epoch = epoch;
        ReceivedAt = receivedAt;
        SentAt = sentAt;
        AtReceipt = atReceipt;
        Link = link;
    }

    /// <summary>
    /// The body as it came, or null when it was over the maximum message size. Nothing is decoded here:
    /// the dispatcher reads it with <see cref="MessageBody.Read(byte[], string?, int)"/>.
    /// </summary>
    internal byte[]? Body { get; }

    /// <summary>The body's length in bytes, as it reached the SDK when there is no body.</summary>
    internal int Size { get; }

    internal string RoutingKey { get; }

    internal string? ContentEncoding { get; }

    /// <summary>What acknowledges it, on the channel of <see cref="Epoch"/>.</summary>
    internal ulong DeliveryTag { get; }

    /// <summary>The channel it came from; an acknowledgement for an older one is skipped.</summary>
    internal long Epoch { get; }

    /// <summary>Both readings of the feed clock at receipt.</summary>
    internal Stamp ReceivedAt { get; }

    /// <summary>When the message was sent, in epoch milliseconds, when it has one.</summary>
    internal long? SentAt { get; }

    /// <summary>What the alive consumer read at receipt; 0 when nothing was read.</summary>
    internal long AtReceipt { get; }

    /// <summary>The link it came from; its acknowledgement goes through that link only.</summary>
    internal BrokerLink? Link { get; }

    /// <summary>Whether the body was over the maximum message size as it arrived, and so not copied.</summary>
    internal bool Oversized => Body is null;
}
