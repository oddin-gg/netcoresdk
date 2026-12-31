using Oddin.OddsFeedSdk.AMQP.Enums;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>An outcome with a settlement.</summary>
public interface IOutcomeSettlement : IOutcome
{
    /// <summary>The feed does not send it; always null.</summary>
    double? DeadHeatFactor { get; }

    /// <summary>The factor of the outcome that is voided.</summary>
    VoidFactor? VoidFactor { get; }

    /// <summary>The result of the outcome.</summary>
    OutcomeResult OutcomeResult { get; }
}
