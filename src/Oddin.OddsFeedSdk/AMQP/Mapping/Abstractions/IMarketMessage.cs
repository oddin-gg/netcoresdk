using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>A feed message about the markets of a sport event.</summary>
public interface IMarketMessage<out T, out T1> : IEventMessage<T1>
    where T : IMarket where T1 : ISportEvent
{
    /// <summary>The markets in the message.</summary>
    IEnumerable<T>? Markets { get; }
}
