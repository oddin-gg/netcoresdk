using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>A rollback of a bet cancel message.</summary>
public interface IRollbackBetCancel<out T> : IMarketMessage<IMarket, T>
    where T : ISportEvent
{
    /// <summary>When the cancelled period starts, or null when the message does not say.</summary>
    long? StartTime { get; }

    /// <summary>When the cancelled period ends, or null when the message does not say.</summary>
    long? EndTime { get; }
}
