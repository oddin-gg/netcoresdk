using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>A bet settlement message.</summary>
public interface IBetSettlement<out T> : IMarketMessage<IMarketWithSettlement, T>
    where T : ISportEvent
{
    /// <summary>The feed does not send it; always <c>Unknown</c>.</summary>
    [Obsolete("The feed never sends this value.")]
    BetSettlementCertainty Certainty { get; }
}
