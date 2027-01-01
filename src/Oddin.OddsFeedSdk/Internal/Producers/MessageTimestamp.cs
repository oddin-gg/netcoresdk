using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Producers;

/// <summary>When a message was created, sent, received and published, in epoch milliseconds.</summary>
internal sealed record MessageTimestamp(long Created, long Sent, long Received, long Published) : IMessageTimestamp
{
    long IMessageTimestamp.Dispatched => Published;
}
