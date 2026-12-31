using Oddin.OddsFeedSdk.AMQP.Enums;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>
/// A market with settlements. The feed sends no void reason for it: <see cref="IMarketCancel.VoidReason"/> and
/// <see cref="IMarketCancel.VoidReasonId"/> are always 0, <see cref="IMarketCancel.VoidReasonParams"/> is always null.
/// </summary>
public interface IMarketWithSettlement : IMarketCancel
{
    /// <summary>The feed does not send it; always <c>DEACTIVATED</c>.</summary>
    MarketStatus MarketStatus { get; }

    /// <summary>The settlements of the outcomes.</summary>
    IEnumerable<IOutcomeSettlement> OutcomeSettlements { get; }
}
