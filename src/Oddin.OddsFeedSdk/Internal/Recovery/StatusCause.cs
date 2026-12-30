namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>Why a producer went down or came back, more precisely than the public reason.</summary>
internal enum StatusCause
{
    /// <summary>Every producer starts down, before its first recovery; never reported.</summary>
    Starting,

    /// <summary>The first recovery since the feed opened is complete.</summary>
    FirstRecoveryCompleted,

    /// <summary>A recovery after a down is complete.</summary>
    RecoveryCompleted,

    /// <summary>The sessions caught up with a producer that was down for being processed late.</summary>
    DelayStabilized,

    /// <summary>An alive said the feed is no longer subscribed to the producer.</summary>
    Unsubscribed,

    /// <summary>No alive from the producer for longer than the maximum inactivity.</summary>
    AliveIntervalViolation,

    /// <summary>A session processes the producer's messages later than the maximum inactivity.</summary>
    ProcessingDelay,

    /// <summary>The broker connection was lost, and what its queues held with it.</summary>
    ConnectionLost,

    /// <summary>A session's channel was lost, and what its queue held with it.</summary>
    ChannelLost,

    /// <summary>A session opened, whose queue has nothing from before.</summary>
    SessionOpened,

    /// <summary>The safety net replaced a session's channel that had fallen too far behind.</summary>
    SafetyNetReset,

    /// <summary>Recovery failed as many times in a row as the cap allows.</summary>
    RecoveryFailed,

    /// <summary>A session discarded a recovery's messages while the client had the producer disabled.</summary>
    RecoveryDiscarded,

    /// <summary>The client disabled the producer and enabled it again.</summary>
    EnabledAgain
}
