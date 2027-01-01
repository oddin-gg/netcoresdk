using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>What the actor's queues carry.</summary>
internal abstract record Fact
{
    private Fact()
    {
    }

    internal sealed record Opened(SessionInfo Info, ISessionTransport Transport) : Fact;

    internal sealed record Closed(int Session) : Fact;

    /// <summary>The feed started, at <see cref="At"/> by the SDK's clock, read before its transport opened.</summary>
    internal sealed record Start(Stamp At) : Fact;

    /// <summary>A producer's alive slot of id <see cref="Slot"/> has something in it.</summary>
    internal sealed record Alives(long ProducerId, long Slot) : Fact;

    /// <summary>
    /// <see cref="QueueEpoch"/> is the epoch of the queue each session fact came from, its delivery's;
    /// <see cref="Done"/> when the message's handling ended, on the monotonic clock.
    /// </summary>
    internal sealed record Processed(
        int Session,
        long ProducerId,
        long GeneratedAt,
        long MarkAt,
        Stamp Taken,
        long QueueEpoch,
        long RequestId,
        long Done) : Fact;

    internal sealed record SessionAlive(
        int Session,
        long ProducerId,
        long GeneratedAt,
        long MarkAt,
        Stamp Taken,
        long QueueEpoch,
        bool Subscribed) : Fact;

    internal sealed record SnapshotComplete(int Session, long ProducerId, long RequestId, long QueueEpoch) : Fact;

    /// <summary>A session discarded what the request sent.</summary>
    internal sealed record RecoveryDiscarded(int Session, long ProducerId, long RequestId, bool EventRecovery) : Fact;

    /// <summary><see cref="QueueEpoch"/> is the epoch of the queue lost.</summary>
    internal sealed record ChannelLost(int Session, long QueueEpoch) : Fact;

    /// <summary><see cref="QueueEpoch"/> is the epoch of the queue bound.</summary>
    internal sealed record ChannelReopened(int Session, long QueueEpoch) : Fact;

    internal sealed record Connection(bool Up) : Fact;

    /// <summary>
    /// The answer to a request of the producer. <see cref="At"/> is the monotonic time in milliseconds at which
    /// it reached the worker, however late the actor handles it.
    /// </summary>
    internal sealed record Answered(long ProducerId, long RequestId, RequestOutcome Outcome, long At) : Fact;

    /// <summary>
    /// The answer to an event recovery's request. Its silence deadline counts from when the actor handles it, so
    /// it carries no time.
    /// </summary>
    internal sealed record EventAnswered(long RequestId, RequestOutcome Outcome) : Fact;

    /// <summary>
    /// A reset done; <see cref="Replaced"/> false when the workers would not take it. <see cref="Ended"/>
    /// is the epoch of the queue the reset closed and <see cref="QueueEpoch"/> that of the queue read now:
    /// the same when nothing was replaced.
    /// </summary>
    internal sealed record ResetDone(int Session, long Number, bool Replaced, long Ended, long QueueEpoch) : Fact;

    internal sealed record RecoverEvent(
        long ProducerId, URN EventId, bool Stateful, TaskCompletionSource<EventRecoveryReply> Reply) : Fact;

    /// <summary>
    /// The client enabled the producer, or disabled it, raising its enable epoch to <see cref="EnableEpoch"/>,
    /// at <see cref="At"/> by the SDK's clock, read on the client's thread as it made the change.
    /// </summary>
    internal sealed record StateChanged(long ProducerId, bool Enabled, long EnableEpoch, Stamp At) : Fact;

    /// <summary>
    /// The time to look at the deadlines, as it was at <see cref="At"/>, in milliseconds of the monotonic
    /// clock: read before the actor took the facts that waited, so none that came by then is missed.
    /// </summary>
    internal sealed record Tick(long At) : Fact;

    /// <summary>The feed has begun to close.</summary>
    internal sealed record Closing() : Fact;
}
