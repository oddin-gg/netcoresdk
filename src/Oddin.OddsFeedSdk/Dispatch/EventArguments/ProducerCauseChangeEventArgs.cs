using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Managers.Recovery;

namespace Oddin.OddsFeedSdk.Dispatch.EventArguments;

/// <summary>
///     A producer's status changed, its cause included: it went down or came back, or it is down for another cause
///     than before. Every change of the cause is one of these, also a change of the cause alone. New in 2.0.
/// </summary>
public sealed class ProducerCauseChangeEventArgs : EventArgs
{
    internal ProducerCauseChangeEventArgs(
        int producerId,
        IProducer producer,
        bool isDown,
        bool isDelayed,
        ProducerStatusReason reason,
        ProducerStatusCause cause,
        DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(producer);
        ProducerId = producerId;
        Producer = producer;
        IsDown = isDown;
        IsDelayed = isDelayed;
        Reason = reason;
        Cause = cause;
        At = at;
    }

    /// <summary>The id of the producer.</summary>
    public int ProducerId { get; }

    /// <summary>The producer; one marked as unknown and disabled when the SDK does not have it, never null.</summary>
    public IProducer Producer { get; }

    /// <summary>Whether the producer is down now.</summary>
    public bool IsDown { get; }

    /// <summary>Whether a session processes the producer's messages later than the maximum inactivity.</summary>
    public bool IsDelayed { get; }

    /// <summary>The public reason, as the status change gives it.</summary>
    public ProducerStatusReason Reason { get; }

    /// <summary>Why, in more detail than the reason.</summary>
    public ProducerStatusCause Cause { get; }

    /// <summary>When it changed, by the SDK's clock.</summary>
    public DateTimeOffset At { get; }
}
