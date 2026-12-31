namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>Information about a producer's recovery.</summary>
public interface IRecoveryInfo
{
    /// <summary>The timestamp the recovery starts after.</summary>
    long After { get; }

    /// <summary>The timestamp of the recovery.</summary>
    long Timestamp { get; }

    /// <summary>The id of the recovery request.</summary>
    long RequestId { get; }

    /// <summary>Whether the recovery succeeded.</summary>
    bool Successful { get; }

    /// <summary>The id of the node that handled the recovery, when there is one.</summary>
    int? NodeId { get; }
}
