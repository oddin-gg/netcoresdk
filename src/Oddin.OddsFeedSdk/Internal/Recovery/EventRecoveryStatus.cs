using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>Where an event recovery is, by its request id, at one moment. Immutable.</summary>
internal sealed record EventRecoveryStatus(
    long RequestId,
    long ProducerId,
    URN EventId,
    EventRecoveryStatus.State StateValue,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string? Reason)
{
    /// <summary>The four states of an event recovery.</summary>
    internal enum State
    {
        /// <summary>Asked for, and its snapshot complete not seen by every session that awaits it yet.</summary>
        Pending,

        /// <summary>Every session that awaits it has seen its snapshot complete, and there was one to see it.</summary>
        Completed,

        /// <summary>The API did not accept it, its snapshot complete went with a lost queue, or no session awaited it.</summary>
        Failed,

        /// <summary>Nothing of its snapshot came for the snapshot complete timeout, or within the maximum recovery time.</summary>
        TimedOut
    }

    internal static EventRecoveryStatus Pending(long requestId, long producerId, URN eventId, DateTimeOffset startedAt)
        => new(requestId, producerId, eventId, State.Pending, startedAt, null, null);

    /// <summary>The same recovery, ended in <paramref name="state"/>.</summary>
    internal EventRecoveryStatus Ended(State state, DateTimeOffset at, string? why)
        => this with { StateValue = state, EndedAt = at, Reason = why };
}
