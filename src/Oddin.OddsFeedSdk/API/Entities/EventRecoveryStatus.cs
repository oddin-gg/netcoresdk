using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.API.Entities;

/// <summary>
/// Where an event recovery is, by its request id, when it was asked: pending, then completed, failed
/// or timed out. Kept five minutes after it ends, then forgotten - sooner once 10,000 event
/// recoveries have ended after it, the most the feed keeps. Readable after the feed's close too: the
/// recoveries it closed on are failed. New in 2.0.
/// </summary>
public sealed record EventRecoveryStatus
{
    internal EventRecoveryStatus(
        long requestId,
        int producerId,
        URN eventId,
        EventRecoveryState state,
        DateTimeOffset startedAt,
        DateTimeOffset? endedAt,
        string? reason)
    {
        RequestId = requestId;
        ProducerId = producerId;
        EventId = eventId;
        State = state;
        StartedAt = startedAt;
        EndedAt = endedAt;
        Reason = reason;
    }

    /// <summary>The request id the recovery was started with.</summary>
    public long RequestId { get; }

    /// <summary>The id of the producer whose event was recovered.</summary>
    public int ProducerId { get; }

    /// <summary>The event whose messages were recovered.</summary>
    public URN EventId { get; }

    /// <summary>Where the event recovery is.</summary>
    public EventRecoveryState State { get; }

    /// <summary>When it was asked for, by the SDK's clock.</summary>
    public DateTimeOffset StartedAt { get; }

    /// <summary>When it ended, by the SDK's clock; null while it is pending.</summary>
    public DateTimeOffset? EndedAt { get; }

    /// <summary>Why it failed or timed out; null otherwise.</summary>
    public string? Reason { get; }
}
