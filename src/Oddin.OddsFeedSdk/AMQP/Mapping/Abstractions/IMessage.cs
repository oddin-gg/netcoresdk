using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>A feed message.</summary>
public interface IMessage
{
    /// <summary>The producer that sent the message.</summary>
    IProducer Producer { get; }

    /// <summary>The timestamps of the message.</summary>
    IMessageTimestamp Timestamps { get; }
}
