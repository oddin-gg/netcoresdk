using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>A bet stop message.</summary>
public interface IBetStop<out T> : IEventMessage<T>
    where T : ISportEvent
{
    /// <summary>The status of the markets.</summary>
    MarketStatus MarketStatus { get; }

    /// <summary>The groups of the markets.</summary>
    IEnumerable<string>? Groups { get; }
}
