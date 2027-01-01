using Oddin.OddsFeedSdk.Internal.Amqp;

namespace Oddin.OddsFeedSdk.Internal.Dispatch;

/// <summary>
/// What a session's dispatcher takes from the transport: the session's deliveries in the order the
/// broker sent them, the channel's epoch and the acknowledgement. The only place the dispatcher knows
/// of the transport.
/// </summary>
internal interface ISessionDeliveries
{
    /// <summary>The next delivery, waiting until one comes; null once the queue is closed.</summary>
    RawDelivery? Take();

    /// <summary>Stops taking deliveries and drops what is still queued.</summary>
    void StopTaking();

    /// <summary>The channel the session reads now; each replacement adds one.</summary>
    long Epoch();

    /// <summary>
    /// Acknowledges a delivery; never throws and completes at the latest when the channel ends. One
    /// from a replaced channel is skipped and counted by the transport.
    /// </summary>
    Task AckAsync(RawDelivery delivery);
}
