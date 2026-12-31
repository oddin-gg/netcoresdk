namespace Oddin.OddsFeedSdk.AMQP.Enums;

/// <summary>The status of a sport event.</summary>
public enum EventStatus
{
    /// <summary>The event has not started.</summary>
    NotStarted = 0,

    /// <summary>The event is live.</summary>
    Live = 1,

    /// <summary>The event is suspended.</summary>
    Suspended = 2,

    /// <summary>The event has ended.</summary>
    Ended = 3,

    /// <summary>The event is finished.</summary>
    Finished = 4,

    /// <summary>The event is cancelled.</summary>
    Cancelled = 5,

    /// <summary>The event is abandoned.</summary>
    Abandoned = 6,

    /// <summary>The event is delayed.</summary>
    Delayed = 7,

    /// <summary>The status is unknown.</summary>
    Unknown = 8,

    /// <summary>The event is postponed.</summary>
    Postponed = 9,

    /// <summary>The event is interrupted.</summary>
    Interrupted = 10
}
