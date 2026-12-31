namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>A market that was cancelled.</summary>
public interface IMarketCancel : IMarket
{
    /// <summary>The reason the market was cancelled; 0 when the message has none.</summary>
    int? VoidReason { get; }

    /// <summary>The id of the reason the market was cancelled; 0 when the message has none.</summary>
    int? VoidReasonId { get; }

    /// <summary>The parameters of the reason the market was cancelled, or null when the message has none.</summary>
    string? VoidReasonParams { get; }
}
