namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>An outcome with probabilities.</summary>
public interface IOutcomeProbabilities : IOutcome
{
    /// <summary>Whether the outcome is active; false when the message does not say.</summary>
    bool? Active { get; }

    /// <summary>The probability of the outcome; 0 when the message has none.</summary>
    double? Probabilities { get; }

    /// <summary>The feed does not send it; always null.</summary>
    IAdditionalProbabilities? AdditionalProbabilities => null;
}
