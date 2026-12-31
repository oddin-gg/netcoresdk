using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Messages;

internal sealed class MappedTimestamp : IMessageTimestamp
{
    internal MappedTimestamp(long created, long sent, long received, long dispatched)
    {
        Created = created;
        Sent = sent;
        Received = received;
        Dispatched = dispatched;
    }

    public long Created { get; }

    public long Sent { get; }

    public long Received { get; }

    public long Dispatched { get; }
}

internal abstract class MappedMessage : IMessage
{
    protected MappedMessage(IProducer producer, IMessageTimestamp timestamps)
    {
        Producer = producer;
        Timestamps = timestamps;
    }

    public IProducer Producer { get; }

    public IMessageTimestamp Timestamps { get; }
}

internal abstract class MappedEventMessage<T> : MappedMessage, IEventMessage<T>
    where T : ISportEvent
{
    protected MappedEventMessage(
        IProducer producer,
        IMessageTimestamp timestamps,
        T sportEvent,
        long? requestId,
        byte[] rawMessage)
        : base(producer, timestamps)
    {
        Event = sportEvent;
        RequestId = requestId;
        RawMessage = rawMessage;
    }

    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords",
        Justification = "The public name from 1.1.39.")]
    public T Event { get; }

    public long? RequestId { get; }

    public byte[] RawMessage { get; }
}

internal abstract class MappedMarketMessage<TMarket, TEvent> : MappedEventMessage<TEvent>, IMarketMessage<TMarket, TEvent>
    where TMarket : IMarket
    where TEvent : ISportEvent
{
    private readonly ReadOnlyCollection<TMarket>? _markets;

    protected MappedMarketMessage(
        IProducer producer,
        IMessageTimestamp timestamps,
        TEvent sportEvent,
        long? requestId,
        byte[] rawMessage,
        List<TMarket>? markets)
        : base(producer, timestamps, sportEvent, requestId, rawMessage) =>
        _markets = markets?.AsReadOnly();

    public IEnumerable<TMarket>? Markets => _markets;
}

internal sealed class MappedMarketMetadata : IMarketMetadata
{
    public long? NextBetstop => null;

    public DateTime? NextBetstopDate => null;
}
