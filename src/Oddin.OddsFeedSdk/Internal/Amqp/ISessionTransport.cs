namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>What a session's dispatcher and the recovery side hold of a session's channel.</summary>
internal interface ISessionTransport
{
    /// <summary>Replaces the session's channel; what its queue held is dropped.</summary>
    void Reset();

    /// <summary>Whether the session has an open channel to read from.</summary>
    bool IsOpen();

    /// <summary>The channel the session reads now; each replacement adds one.</summary>
    long Epoch();
}
