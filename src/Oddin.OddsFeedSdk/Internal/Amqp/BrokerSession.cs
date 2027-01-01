using Oddin.OddsFeedSdk.Internal.Dispatch;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>What a session's dispatcher and the recovery side hold of its channel in the transport.</summary>
internal sealed class BrokerSession : ISessionTransport, ISessionDeliveries
{
    private readonly BrokerTransport _transport;
    private readonly ChannelEntry _entry;

    internal BrokerSession(BrokerTransport transport, ChannelEntry entry)
    {
        _transport = transport;
        _entry = entry;
    }

    /// <summary>The session's queue of deliveries.</summary>
    internal SessionQueue Queue => _entry.Queue;

    /// <summary>Acknowledgements skipped because their delivery's channel was gone, replaced or lost.</summary>
    internal long SkippedAcks => Interlocked.Read(ref _entry.SkippedAcks);

    /// <summary>Times the session's queued hook threw.</summary>
    internal long HandlerFailures => Interlocked.Read(ref _entry.HandlerFailures);

    public void Reset() => _transport.Reset(_entry);

    public bool IsOpen() => BrokerTransport.IsOpen(_entry);

    public long Epoch() => BrokerTransport.Epoch(_entry);

    /// <summary>The next delivery, waiting until one comes; null once the queue is closed.</summary>
    public RawDelivery? Take() => _entry.Queue.Take();

    /// <summary>Stops taking deliveries and drops what is still queued.</summary>
    public void StopTaking() => _entry.Queue.Close();

    /// <summary>Acknowledges a delivery; one from a replaced channel is skipped.</summary>
    public Task AckAsync(RawDelivery delivery) => BrokerTransport.AckAsync(_entry, delivery);

    /// <summary>
    /// Deliveries that replacements took out of the queue, only growing, counted under the same lock as
    /// the removal. Deliveries that come late for an old epoch are stale, not dropped.
    /// </summary>
    public long Dropped() => _entry.Queue.Removed;

    /// <summary>Closes the session's channel for good: a reset after this opens nothing.</summary>
    internal void Close() => _transport.CloseSession(_entry);
}
