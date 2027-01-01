using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Managers.Recovery;

/// <summary>The last recovery of a producer, as the client sees it.</summary>
public class RecoveryInfo : IRecoveryInfo
{
    /// <summary>Makes the recovery information of a producer.</summary>
    /// <param name="after">The timestamp the recovery starts after.</param>
    /// <param name="timestamp">The timestamp of the recovery.</param>
    /// <param name="requestId">The id of the recovery request.</param>
    /// <param name="nodeId">The id of the node that handled the recovery, when there is one.</param>
    /// <param name="successful">Whether the recovery succeeded.</param>
    public RecoveryInfo(long after, long timestamp, long requestId, int? nodeId, bool successful)
    {
        After = after;
        Timestamp = timestamp;
        RequestId = requestId;
        Successful = successful;
        NodeId = nodeId;
    }

    /// <summary>The timestamp the recovery starts after.</summary>
    public long After { get; }

    /// <summary>The timestamp of the recovery.</summary>
    public long Timestamp { get; }

    /// <summary>The id of the recovery request.</summary>
    public long RequestId { get; }

    /// <summary>Whether the recovery succeeded.</summary>
    public bool Successful { get; }

    /// <summary>The id of the node that handled the recovery, when there is one.</summary>
    public int? NodeId { get; }
}
