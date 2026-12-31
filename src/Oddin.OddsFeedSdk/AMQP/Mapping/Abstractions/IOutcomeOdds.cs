using Oddin.OddsFeedSdk.AMQP.Enums;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>An outcome with odds.</summary>
public interface IOutcomeOdds : IOutcomeProbabilities
{
    /// <summary>The odds of the outcome in the given display type. Without odds in the message the decimal odds are 0 and the American odds null.</summary>
    double? GetOdds(OddsDisplayType oddsDisplayType = OddsDisplayType.Decimal);
}
