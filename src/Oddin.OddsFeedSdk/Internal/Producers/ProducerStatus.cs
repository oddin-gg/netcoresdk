using Oddin.OddsFeedSdk.Managers.Recovery;

namespace Oddin.OddsFeedSdk.Internal.Producers;

/// <summary>A producer's status as the client was last told it.</summary>
internal sealed record ProducerStatus(
    ProducerView Producer,
    MessageTimestamp Timestamp,
    bool Down,
    bool Delayed,
    ProducerStatusReason Reason);
