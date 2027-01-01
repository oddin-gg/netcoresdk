using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.Managers.Recovery;

namespace Oddin.OddsFeedSdk.Dispatch.Abstractions;

/// <summary>
///     A change of a producer's status. When the SDK does not have the producer, <see cref="IMessage.Producer" />
///     is one marked as unknown and disabled, never null.
/// </summary>
public interface IProducerStatusChange : IMessage
{
    /// <summary>Whether the producer is down.</summary>
    bool IsDown { get; }

    /// <summary>Whether a session processes the producer's messages later than the maximum inactivity.</summary>
    bool IsDelayed { get; }

    /// <summary>The public reason the producer went down or came back.</summary>
    ProducerStatusReason ProducerStatusReason { get; }
}
