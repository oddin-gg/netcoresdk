namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>
/// What a session's dispatcher and the recovery side hold of a session's channel. All members may be
/// called from the actor's thread and must not block.
/// </summary>
internal interface ISessionTransport
{
    /// <summary>
    /// Replaces the session's channel; what its queue held is dropped. Returns at once without waiting
    /// for the broker. The epoch has moved when it returns or throws, exactly if the old deliveries are
    /// out; from then on <see cref="IsOpen"/> is false until the new queue consumes. One that cannot be
    /// opened at once is opened by the transport on its own later; a channel that failed to open may
    /// move the epoch again.
    /// </summary>
    void Reset();

    /// <summary>Whether the session has an open channel to read from.</summary>
    bool IsOpen();

    /// <summary>The channel the session reads now; each replacement adds one.</summary>
    long Epoch();

    /// <summary>
    /// How many deliveries the replaced channels' queues held when they were dropped, all together; it
    /// only grows. When <see cref="Reset"/> returns or throws, it already counts what that reset dropped: the
    /// recovery side reads it once.
    /// </summary>
    long Dropped();
}
