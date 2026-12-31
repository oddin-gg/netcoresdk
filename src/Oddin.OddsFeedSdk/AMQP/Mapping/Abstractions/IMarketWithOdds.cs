using Oddin.OddsFeedSdk.AMQP.Enums;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>A market with odds.</summary>
public interface IMarketWithOdds : IMarket
{
    /// <summary>The status of the market.</summary>
    MarketStatus Status { get; }

    /// <summary>Whether the market is a favourite.</summary>
    bool IsFavorite { get; }

    /// <summary>The outcomes with odds.</summary>
    IEnumerable<IOutcomeOdds>? OutcomeOdds { get; }

    /// <summary>The metadata of the market.</summary>
    IMarketMetadata MarketMetadata { get; }
}
