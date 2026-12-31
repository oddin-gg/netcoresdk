namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>A producer of feed messages.</summary>
public interface IProducer
{
    /// <summary>The id of the producer.</summary>
    int Id { get; }

    /// <summary>The name of the producer.</summary>
    string Name { get; }

    /// <summary>The description of the producer.</summary>
    string Description { get; }

    /// <summary>The timestamp of the last message of the producer.</summary>
    long LastMessageTimestamp { get; }

    /// <summary>Whether the producer is available.</summary>
    bool IsAvailable { get; }

    /// <summary>Whether the producer is disabled.</summary>
    bool IsDisabled { get; }

    /// <summary>Whether the producer is down.</summary>
    bool IsProducerDown { get; }

    /// <summary>The API URL of the producer.</summary>
    string ApiUrl { get; }

    /// <summary>The message scopes of the producer.</summary>
    IEnumerable<ProducerScope> ProducerScopes { get; }

    /// <summary>The timestamp of the last processed message generation.</summary>
    long LastProcessedMessageGenTimestamp { get; }

    /// <summary>The processing queue delay of the producer.</summary>
    long ProcessingQueDelay { get; }

    /// <summary>The timestamp used for recovery.</summary>
    long TimestampForRecovery { get; }

    /// <summary>The stateful recovery window of the producer in minutes.</summary>
    int StatefulRecoveryWindowInMinutes { get; }

    /// <summary>The recovery information of the producer.</summary>
    IRecoveryInfo? RecoveryInfo { get; }
}
