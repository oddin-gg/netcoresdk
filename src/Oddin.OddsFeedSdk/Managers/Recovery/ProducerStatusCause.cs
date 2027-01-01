namespace Oddin.OddsFeedSdk.Managers.Recovery;

/// <summary>
///     Why a producer is down or up, more precisely than its <see cref="ProducerStatusReason" />, which keeps
///     1.1's values: several causes share one reason, and the cause tells them apart. New in 2.0.
/// </summary>
public enum ProducerStatusCause
{
    /// <summary>
    ///     Down since the feed opened, not recovered yet: where every producer starts. No change is reported with it.
    /// </summary>
    Starting = 0,

    /// <summary>
    ///     Up: the first recovery since the feed opened is complete. Reason
    ///     <see cref="ProducerStatusReason.UpFirstRecoveryCompleted" />.
    /// </summary>
    FirstRecoveryCompleted = 1,

    /// <summary>
    ///     Up: a recovery after a down is complete. Reason
    ///     <see cref="ProducerStatusReason.UpReturnedFromInactivity" />.
    /// </summary>
    RecoveryCompleted = 2,

    /// <summary>
    ///     Up: the sessions process the producer's messages on time again, after it was down for
    ///     <see cref="ProcessingQueueDelayViolation" />, with no recovery due for what their queues may have dropped,
    ///     as when the delay was only the time spent on a replay; otherwise the producer comes up with
    ///     <see cref="RecoveryCompleted" /> when that recovery completes. Reason
    ///     <see cref="ProducerStatusReason.UpReturnedFromInactivity" />, as in 1.1.
    /// </summary>
    ProcessingQueueDelayStabilized = 3,

    /// <summary>
    ///     Down: an alive said the feed is not subscribed to the producer. Reason
    ///     <see cref="ProducerStatusReason.DownOther" />.
    /// </summary>
    Unsubscribed = 4,

    /// <summary>
    ///     Down: no alive from the producer for longer than the maximum inactivity. Reason
    ///     <see cref="ProducerStatusReason.DownAliveIntervalViolation" />.
    /// </summary>
    AliveIntervalViolation = 5,

    /// <summary>
    ///     Down: a session processes the producer's messages later than the maximum inactivity. Reason
    ///     <see cref="ProducerStatusReason.DownProcessingQueueDelayViolation" />. The producer stays down with this
    ///     cause after the session is on time again, until the recovery of what its queue may have dropped meanwhile
    ///     has completed.
    /// </summary>
    ProcessingQueueDelayViolation = 6,

    /// <summary>
    ///     Down: the broker connection was lost, and what the sessions' queues held with it. Reason
    ///     <see cref="ProducerStatusReason.DownOther" />.
    /// </summary>
    ConnectionLost = 7,

    /// <summary>
    ///     Down: a session's channel was lost, and what its queue held with it. Reason
    ///     <see cref="ProducerStatusReason.DownOther" />.
    /// </summary>
    ChannelLost = 8,

    /// <summary>
    ///     Down: a session opened, whose queue holds nothing from before. Reason
    ///     <see cref="ProducerStatusReason.DownOther" />.
    /// </summary>
    SessionOpened = 9,

    /// <summary>
    ///     Down: the safety net replaced the queue of a session too far behind, dropping what it held. Reason
    ///     <see cref="ProducerStatusReason.DownProcessingQueueDelayViolation" />.
    /// </summary>
    SafetyNetReset = 10,

    /// <summary>
    ///     Down: recovery failed as many times in a row as the SDK tries; it tries again after a cool-down, or at
    ///     once when an alive comes after a gap. Reason <see cref="ProducerStatusReason.DownOther" />.
    /// </summary>
    RecoveryFailed = 11,

    /// <summary>
    ///     Down: a session discarded a recovery's messages while the client had the producer disabled, so it still
    ///     misses what they sent; the recovery is asked for again. Reason
    ///     <see cref="ProducerStatusReason.DownOther" />.
    /// </summary>
    RecoveryDiscarded = 12,

    /// <summary>
    ///     Down: the client disabled the producer and enabled it again. The sessions dropped the producer's messages
    ///     meanwhile, so each misses what came after where it had got to at the disable, however short the disabled
    ///     period was; a recovery from there is asked for, and the producer is up when it completes. A safety-net
    ///     reset's gap, or the producer's own gap after an alive that said unsubscribed or a silence, open at the
    ///     enable keeps its own cause instead. Reason <see cref="ProducerStatusReason.DownOther" />.
    /// </summary>
    EnabledAgain = 13,
}
