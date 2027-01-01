using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Dispatch;

/// <summary>What the alive dispatcher tells the recovery actor of each alive it reads.</summary>
internal interface IAliveFacts
{
    /// <summary>An alive arrived, read where the broker's delivery arrived and handed over later.</summary>
    /// <param name="producerId">The alive's producer.</param>
    /// <param name="generatedAt">The alive's timestamp, epoch millis by the producer's clock.</param>
    /// <param name="markAt">
    /// What the safe point is taken from: <paramref name="generatedAt"/>, or the producer's now at
    /// receipt, by the offset known before this alive, when it is stamped ahead of it.
    /// </param>
    /// <param name="received">When the SDK received it: both readings of its clock, taken where the broker's delivery arrived.</param>
    /// <param name="subscribed">Whether the producer says it is subscribed.</param>
    /// <param name="stateChanges">
    /// The producers' state changes as the delivery arrived: the alive counts in the enable epoch its
    /// producer had then, not in one the client began while it waited to be handed over.
    /// </param>
    void Alive(long producerId, long generatedAt, long markAt, Stamp received, bool subscribed, long stateChanges);
}
