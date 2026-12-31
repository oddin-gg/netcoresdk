namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>The additional probabilities of an outcome.</summary>
public interface IAdditionalProbabilities
{
    /// <summary>The probability of winning.</summary>
    double? Win { get; }

    /// <summary>The probability of losing.</summary>
    double? Lose { get; }

    /// <summary>The probability of half winning.</summary>
    double? HalfWin { get; }

    /// <summary>The probability of half losing.</summary>
    double? HalfLose { get; }

    /// <summary>The probability of a refund.</summary>
    double? Refund { get; }
}
