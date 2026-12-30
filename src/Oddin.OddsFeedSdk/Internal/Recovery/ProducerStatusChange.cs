using Oddin.OddsFeedSdk.Managers.Recovery;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>A producer went down or came back, or is down for another cause than before.</summary>
internal sealed record ProducerStatusChange(long ProducerId, bool Down, bool Delayed, StatusCause Cause, long Timestamp)
{
    /// <summary>The public reason; several causes share one.</summary>
    internal ProducerStatusReason Reason() => Cause.Reason();
}
