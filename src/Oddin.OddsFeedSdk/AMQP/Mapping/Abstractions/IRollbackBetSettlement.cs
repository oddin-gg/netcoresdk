using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>A rollback of a bet settlement message.</summary>
public interface IRollbackBetSettlement<out T> : IMarketMessage<IMarket, T>
    where T : ISportEvent
{
}
