using Oddin.OddsFeedSdk.Managers.Recovery;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal static class StatusCauseExtensions
{
    /// <summary>Whether the producer is down for this cause.</summary>
    internal static bool Down(this StatusCause cause) => cause switch
    {
        StatusCause.Starting => true,
        StatusCause.FirstRecoveryCompleted => false,
        StatusCause.RecoveryCompleted => false,
        StatusCause.DelayStabilized => false,
        StatusCause.Unsubscribed => true,
        StatusCause.AliveIntervalViolation => true,
        StatusCause.ProcessingDelay => true,
        StatusCause.ConnectionLost => true,
        StatusCause.ChannelLost => true,
        StatusCause.SessionOpened => true,
        StatusCause.SafetyNetReset => true,
        StatusCause.RecoveryFailed => true,
        StatusCause.RecoveryDiscarded => true,
        StatusCause.EnabledAgain => true,
        _ => throw new ArgumentOutOfRangeException(nameof(cause), cause, null)
    };

    /// <summary>The public reason; several causes share one.</summary>
    internal static ProducerStatusReason Reason(this StatusCause cause) => cause switch
    {
        StatusCause.Starting => ProducerStatusReason.DownOther,
        StatusCause.FirstRecoveryCompleted => ProducerStatusReason.UpFirstRecoveryCompleted,
        StatusCause.RecoveryCompleted => ProducerStatusReason.UpReturnedFromInactivity,
        StatusCause.DelayStabilized => ProducerStatusReason.UpReturnedFromInactivity,
        StatusCause.Unsubscribed => ProducerStatusReason.DownOther,
        StatusCause.AliveIntervalViolation => ProducerStatusReason.DownAliveIntervalViolation,
        StatusCause.ProcessingDelay => ProducerStatusReason.DownProcessingQueueDelayViolation,
        StatusCause.ConnectionLost => ProducerStatusReason.DownOther,
        StatusCause.ChannelLost => ProducerStatusReason.DownOther,
        StatusCause.SessionOpened => ProducerStatusReason.DownOther,
        StatusCause.SafetyNetReset => ProducerStatusReason.DownProcessingQueueDelayViolation,
        StatusCause.RecoveryFailed => ProducerStatusReason.DownOther,
        StatusCause.RecoveryDiscarded => ProducerStatusReason.DownOther,
        StatusCause.EnabledAgain => ProducerStatusReason.DownOther,
        _ => throw new ArgumentOutOfRangeException(nameof(cause), cause, null)
    };

    /// <summary>The public cause of this cause, one to one.</summary>
    internal static ProducerStatusCause ToPublic(this StatusCause cause) => cause switch
    {
        StatusCause.Starting => ProducerStatusCause.Starting,
        StatusCause.FirstRecoveryCompleted => ProducerStatusCause.FirstRecoveryCompleted,
        StatusCause.RecoveryCompleted => ProducerStatusCause.RecoveryCompleted,
        StatusCause.DelayStabilized => ProducerStatusCause.ProcessingQueueDelayStabilized,
        StatusCause.Unsubscribed => ProducerStatusCause.Unsubscribed,
        StatusCause.AliveIntervalViolation => ProducerStatusCause.AliveIntervalViolation,
        StatusCause.ProcessingDelay => ProducerStatusCause.ProcessingQueueDelayViolation,
        StatusCause.ConnectionLost => ProducerStatusCause.ConnectionLost,
        StatusCause.ChannelLost => ProducerStatusCause.ChannelLost,
        StatusCause.SessionOpened => ProducerStatusCause.SessionOpened,
        StatusCause.SafetyNetReset => ProducerStatusCause.SafetyNetReset,
        StatusCause.RecoveryFailed => ProducerStatusCause.RecoveryFailed,
        StatusCause.RecoveryDiscarded => ProducerStatusCause.RecoveryDiscarded,
        StatusCause.EnabledAgain => ProducerStatusCause.EnabledAgain,
        _ => throw new ArgumentOutOfRangeException(nameof(cause), cause, null)
    };

    /// <summary>The cause in a few words, for the log and the client.</summary>
    internal static string Description(this StatusCause cause) => cause switch
    {
        StatusCause.Starting => "not recovered since the feed opened",
        StatusCause.FirstRecoveryCompleted => "first recovery completed",
        StatusCause.RecoveryCompleted => "recovery completed",
        StatusCause.DelayStabilized => "processing caught up",
        StatusCause.Unsubscribed => "an alive said the producer is unsubscribed",
        StatusCause.AliveIntervalViolation => "no alive for too long",
        StatusCause.ProcessingDelay => "messages processed too late",
        StatusCause.ConnectionLost => "the broker connection was lost",
        StatusCause.ChannelLost => "a session's channel was lost",
        StatusCause.SessionOpened => "a session opened",
        StatusCause.SafetyNetReset => "a session too far behind was reset",
        StatusCause.RecoveryFailed => "recovery failed too often in a row",
        StatusCause.RecoveryDiscarded => "a recovery was dropped while the producer was disabled",
        StatusCause.EnabledAgain => "the producer was disabled and enabled again",
        _ => throw new ArgumentOutOfRangeException(nameof(cause), cause, null)
    };
}
