using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Dispatch.Abstractions;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Managers.Recovery;

namespace Oddin.OddsFeedSdk.Internal.Events;

/// <summary>
/// A producer's status as the client hears it. Its timestamp has the time of the change in all four
/// places, as 0.0.x gave it.
/// </summary>
internal sealed class ProducerStatusMessage : IProducerStatusChange
{
    private readonly IProducer _producer;
    private readonly MessageTimestamp _timestamp;

    internal ProducerStatusMessage(
        IProducer producer,
        MessageTimestamp timestamp,
        bool down,
        bool delayed,
        ProducerStatusReason reason)
    {
        ArgumentNullException.ThrowIfNull(producer);
        ArgumentNullException.ThrowIfNull(timestamp);
        _producer = producer;
        _timestamp = timestamp;
        IsDown = down;
        IsDelayed = delayed;
        ProducerStatusReason = reason;
    }

    public IProducer Producer => _producer;

    public IMessageTimestamp Timestamps => _timestamp;

    public bool IsDown { get; }

    public bool IsDelayed { get; }

    public ProducerStatusReason ProducerStatusReason { get; }
}
