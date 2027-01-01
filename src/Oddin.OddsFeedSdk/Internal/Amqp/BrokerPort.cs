namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>Opens connections to the broker; the only place that knows the broker client library.</summary>
internal interface IBrokerConnector
{
    /// <summary>
    /// Opens one connection to <paramref name="virtualHost"/>. A failure or a cancellation leaves no socket.
    /// A loss before this returns is still told to <paramref name="listener"/>.
    /// </summary>
    Task<IBrokerConnection> ConnectAsync(string virtualHost, IConnectionListener listener, CancellationToken cancellationToken);
}

/// <summary>Hears of the loss of a connection, at most once and never for a close the SDK asked for.</summary>
internal interface IConnectionListener
{
    void Lost(BrokerFailure failure);
}

/// <summary>One connection to the broker: channels, a cut and a close that leaves nothing.</summary>
internal interface IBrokerConnection
{
    /// <summary>
    /// Opens a channel. A loss of the connection or the channel before this returns is still told to
    /// <paramref name="listener"/>. Whoever opened a channel closes it, also after its loss.
    /// </summary>
    Task<IBrokerChannel> OpenChannelAsync(IChannelListener listener, CancellationToken cancellationToken);

    /// <summary>
    /// Resets every socket the connection made, at once and without waiting for the network; safe from any
    /// thread, twice. When it returns, the sockets made before the call are reset, also when another call
    /// was resetting them.
    /// </summary>
    void Cut();

    /// <summary>
    /// When open, asks for a normal close and waits at most the grace; cuts the sockets; then always asks the
    /// library for an abort close, disposes the connection and disposes every channel still held, all of that
    /// together at most the close limit. Never throws; a second call returns the same report.
    /// </summary>
    Task<CloseReport> CloseAsync();
}

/// <summary>One channel to the broker: a queue, its bindings, the consumer and the acknowledgements.</summary>
internal interface IBrokerChannel
{
    /// <summary>Declares a server-named, exclusive, auto-delete, non-durable queue and returns its name.</summary>
    Task<string> DeclareQueueAsync(CancellationToken cancellationToken);

    Task BindQueueAsync(string queue, string exchange, string routingKey, CancellationToken cancellationToken);

    /// <summary>Sets the prefetch per consumer (<c>global: false</c>).</summary>
    Task QosAsync(ushort prefetch, CancellationToken cancellationToken);

    Task ConsumeAsync(string queue, bool autoAck, CancellationToken cancellationToken);

    Task AckAsync(ulong deliveryTag, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes a queue this channel does not consume. The broker would cancel the consumer of its own queue, and
    /// that is a loss of the channel.
    /// </summary>
    Task DeleteQueueAsync(string queue, CancellationToken cancellationToken);

    /// <summary>
    /// Asks for a close and disposes the channel, bounded by the step limit; never throws. Whoever opened the
    /// channel closes it, also after its loss.
    /// </summary>
    Task CloseAsync();
}

/// <summary>Hears of a channel's deliveries and of its loss.</summary>
internal interface IChannelListener
{
    /// <summary>
    /// Called at most once per channel: when the broker closes it, when the broker cancels its consumer, or
    /// when <see cref="Delivered"/> threw. Never for a close the SDK asked for. When the connection is lost,
    /// the library shuts the channels first and reports the connection after them, so
    /// <paramref name="connectionLost"/> says here already that the connection is gone and not the channel alone.
    /// </summary>
    void Lost(BrokerFailure failure, bool connectionLost);

    /// <summary>Called synchronously on the library's consumer path; it must not block or await.</summary>
    void Delivered(in BrokerDelivery delivery);
}

/// <summary>One delivery as the broker handed it to the library.</summary>
internal readonly struct BrokerDelivery
{
    internal BrokerDelivery(
        ulong deliveryTag,
        string routingKey,
        string? contentEncoding,
        long? sentAt,
        ReadOnlyMemory<byte> body)
    {
        DeliveryTag = deliveryTag;
        RoutingKey = routingKey;
        ContentEncoding = contentEncoding;
        SentAt = sentAt;
        Body = body;
    }

    internal ulong DeliveryTag { get; }

    internal string RoutingKey { get; }

    /// <summary>The body's content encoding, or null when the broker sent none.</summary>
    internal string? ContentEncoding { get; }

    /// <summary>
    /// When the message was sent, in epoch milliseconds, from the broker's <c>timestamp_in_ms</c> header
    /// or its AMQP timestamp property; null when the broker sent neither.
    /// </summary>
    internal long? SentAt { get; }

    /// <summary>
    /// The body belongs to the library and is valid only during the call to
    /// <see cref="IChannelListener.Delivered"/>; copy it to keep it.
    /// </summary>
    internal ReadOnlyMemory<byte> Body { get; }
}

/// <summary>Whether the library's close and dispose ended, and what did not.</summary>
internal sealed record CloseReport(bool CloseEnded, bool DisposeEnded)
{
    internal bool AllEnded => CloseEnded && DisposeEnded;

    internal string? NotEnded =>
        AllEnded ? null
        : !CloseEnded && !DisposeEnded ? "the library's close and dispose"
        : !CloseEnded ? "the library's close"
        : "the library's dispose";
}
