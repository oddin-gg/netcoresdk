using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>An odds change message.</summary>
public interface IOddsChange<out T> : IMarketMessage<IMarketWithOdds, T>
    where T : ISportEvent
{
    /// <summary>The feed does not send it; always null.</summary>
    int? BetStopReason { get; }

    /// <summary>The feed does not send it; always null.</summary>
    int? BettingStatus { get; }
}
