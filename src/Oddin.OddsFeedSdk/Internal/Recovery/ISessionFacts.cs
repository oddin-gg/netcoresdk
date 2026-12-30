using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>
/// What a session's dispatcher tells the recovery actor, bound to its session. Each method hands the
/// fact over and returns at once, never waiting: when the actor's queue is full the fact is dropped
/// and counted.
/// </summary>
internal interface ISessionFacts
{
    /// <summary>
    /// The session has finished a message of the producer, its callback included.
    /// </summary>
    /// <param name="producerId">The producer the message is of.</param>
    /// <param name="generatedAt">The message's timestamp, epoch millis by the producer's clock.</param>
    /// <param name="markAt">
    /// What the session's checkpoint is taken from: <paramref name="generatedAt"/>, or the producer's
    /// now at receipt when the message is stamped ahead of it.
    /// </param>
    /// <param name="taken">
    /// When the dispatcher took it from the session's queue, both readings of the SDK's clock, so its
    /// age includes the broker's backlog and the session's own.
    /// </param>
    /// <param name="queueEpoch">
    /// The epoch of the queue it came from, its delivery's: one of a queue lost or replaced since still
    /// moves the checkpoint, but says nothing of how late the session is now.
    /// </param>
    /// <param name="requestId">
    /// The request id it carries, which makes it a recovery's snapshot message; 0 for a live message,
    /// which carries none.
    /// </param>
    /// <param name="done">
    /// When its handling ended, the client's callback with it, on the monotonic clock of
    /// <paramref name="taken"/>: the time the session spent on a replayed message is what excuses the
    /// wait of what queued behind it.
    /// </param>
    void Processed(
        long producerId, long generatedAt, long markAt, Stamp taken, long queueEpoch, long requestId, long done);

    /// <summary>With no end of its handling known: it counts as handled at its take, so it took the session no time.</summary>
    void Processed(long producerId, long generatedAt, long markAt, Stamp taken, long queueEpoch, long requestId)
        => Processed(producerId, generatedAt, markAt, taken, queueEpoch, requestId, taken.Mono);

    /// <summary>
    /// Of no queue the dispatcher names, as the facts were before they carried their queue's epoch:
    /// taken for the session's current queue, whichever it is.
    /// </summary>
    void Processed(long producerId, long generatedAt, long markAt, Stamp taken, long requestId)
        => Processed(producerId, generatedAt, markAt, taken, RecoveryMachine.NewestQueue, requestId);

    /// <summary>A message whose stamp is not ahead of the producer's now: its own stamp is its mark.</summary>
    void Processed(long producerId, long generatedAt, Stamp taken, long requestId)
        => Processed(producerId, generatedAt, generatedAt, taken, requestId);

    /// <summary>
    /// The session has finished an alive from its own queue; <paramref name="markAt"/> and
    /// <paramref name="queueEpoch"/> are as for <see cref="Processed(long, long, long, Stamp, long, long, long)"/>.
    /// </summary>
    void Alive(long producerId, long generatedAt, long markAt, Stamp taken, long queueEpoch, bool subscribed);

    /// <summary>Of no queue the dispatcher names: as for <see cref="Processed(long, long, long, Stamp, long, long, long)"/>.</summary>
    void Alive(long producerId, long generatedAt, long markAt, Stamp taken, bool subscribed)
        => Alive(producerId, generatedAt, markAt, taken, RecoveryMachine.NewestQueue, subscribed);

    /// <summary>An alive whose stamp is not ahead of the producer's now: its own stamp is its mark.</summary>
    void Alive(long producerId, long generatedAt, Stamp taken, bool subscribed)
        => Alive(producerId, generatedAt, generatedAt, taken, subscribed);

    /// <summary>The session has taken a snapshot complete from the queue of <paramref name="queueEpoch"/>.</summary>
    void SnapshotComplete(long producerId, long requestId, long queueEpoch);

    /// <summary>Of no queue the dispatcher names: as for <see cref="Processed(long, long, long, Stamp, long, long, long)"/>.</summary>
    void SnapshotComplete(long producerId, long requestId)
        => SnapshotComplete(producerId, requestId, RecoveryMachine.NewestQueue);

    /// <summary>
    /// The session discarded a message of a recovery, or its snapshot complete, because the client has
    /// the producer disabled: what the recovery sent did not reach the client. Posted once per request
    /// for its messages, and with every snapshot complete, which follows it; a live message, which
    /// carries no request id, is not told. A producer outside the session's interest is not told.
    /// </summary>
    void RecoveryDiscarded(long producerId, long requestId);

    /// <summary>
    /// The session's channel was lost on a live connection, so its queue lost what it held. Post it
    /// when the loss is seen - where the transport learns the broker took the channel - and before the
    /// new channel consumes: a message of the new channel handled first would move the session's
    /// checkpoint past what the old queue dropped. A reconnect is reported by the connection, and the
    /// safety net's own resets need no telling.
    /// </summary>
    /// <param name="queueEpoch">
    /// The epoch of the queue lost: a delivery of it, or of an earlier one, handled after this is of a
    /// queue that is gone.
    /// </param>
    void ChannelLost(long queueEpoch);

    /// <summary>Of no queue the transport names: the loss changes no epoch the actor knows.</summary>
    void ChannelLost() => ChannelLost(0);

    /// <summary>
    /// A channel's queue is bound: the session's first, a reconnect's, or one that replaced the one
    /// <see cref="ChannelLost(long)"/> told of. After a loss, nothing is asked for the session's
    /// producers until this is posted, since what the feed sent would reach no queue. Post it when the
    /// transport says so.
    /// </summary>
    /// <param name="queueEpoch">The epoch of the queue bound: a delivery of a later one is of its replacement.</param>
    void ChannelReopened(long queueEpoch);

    /// <summary>Of no queue the transport names: the bind changes no epoch the actor knows.</summary>
    void ChannelReopened() => ChannelReopened(0);

    /// <summary>The session has closed.</summary>
    void Closed();
}
