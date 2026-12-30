namespace Oddin.OddsFeedSdk.Managers.Recovery;

/// <summary>The reason a producer went down or came back.</summary>
public enum ProducerStatusReason
{
    /// <summary>No alive for longer than the maximum inactivity.</summary>
    DownAliveIntervalViolation = 0,

    /// <summary>Messages processed later than the maximum inactivity.</summary>
    DownProcessingQueueDelayViolation = 1,

    /// <summary>Another reason for going down.</summary>
    DownOther = 2,

    /// <summary>The first recovery completed.</summary>
    UpFirstRecoveryCompleted = 3,

    /// <summary>Processing caught up.</summary>
    UpProcessingQueueDelayStabilized = 4,

    /// <summary>Returned from inactivity.</summary>
    UpReturnedFromInactivity = 5
}
