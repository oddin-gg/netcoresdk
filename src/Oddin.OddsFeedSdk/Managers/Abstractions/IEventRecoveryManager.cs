using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Managers.Abstractions;

/// <summary>Recovery of one event's messages, on request, with a typed result and the status of a request.</summary>
public interface IEventRecoveryManager
{
    /// <summary>
    /// Asks for one event's odds messages again and returns what became of the ask. It never throws for what
    /// the API or the SDK did, whatever the exception handling strategy. A cancelled
    /// <paramref name="cancellationToken"/> ends the wait with <see cref="OperationCanceledException"/>: an ask
    /// still queued or waiting for a session's channel makes no request, while one already handed to the REST
    /// client goes on, and its status can be read with <see cref="GetEventRecoveryStatus"/> once its request id
    /// is known.
    /// </summary>
    /// <param name="producer">The producer of the event.</param>
    /// <param name="eventId">The event whose messages to recover.</param>
    /// <param name="cancellationToken">Ends the caller's wait.</param>
    /// <returns>What became of the ask.</returns>
    Task<EventRecoveryResult> RecoverEventOddsMessagesAsync(
        IProducer producer, URN eventId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks for one event's stateful messages again and returns what became of the ask. It never throws for what
    /// the API or the SDK did, whatever the exception handling strategy. A cancelled
    /// <paramref name="cancellationToken"/> ends the wait with <see cref="OperationCanceledException"/>: an ask
    /// still queued or waiting for a session's channel makes no request, while one already handed to the REST
    /// client goes on, and its status can be read with <see cref="GetEventRecoveryStatus"/> once its request id
    /// is known.
    /// </summary>
    /// <param name="producer">The producer of the event.</param>
    /// <param name="eventId">The event whose messages to recover.</param>
    /// <param name="cancellationToken">Ends the caller's wait.</param>
    /// <returns>What became of the ask.</returns>
    Task<EventRecoveryResult> RecoverEventStatefulMessagesAsync(
        IProducer producer, URN eventId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Where the event recovery with this request id is: pending, completed, failed or timed out. Null
    /// for an id this feed never started an event recovery with, and for one that ended more than five
    /// minutes ago - or sooner, once 10,000 event recoveries have ended after it: the feed keeps that
    /// many ended ones at most. Still readable once the feed is closed, with the event recoveries it
    /// closed on failed: "the feed closed". New in 1.0.
    /// </summary>
    /// <param name="requestId">The request id the recovery was started with.</param>
    /// <returns>The status, or null for an unknown id.</returns>
    EventRecoveryStatus? GetEventRecoveryStatus(long requestId);
}
