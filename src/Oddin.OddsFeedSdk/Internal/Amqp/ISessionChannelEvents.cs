namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>
/// Where the transport reports what happens to one session's channel on a live connection: the session's
/// recovery side. A lost connection is the connection's event, and a reset the caller's own doing, so
/// neither is told here.
/// </summary>
internal interface ISessionChannelEvents
{
    /// <summary>
    /// The broker closed or cancelled the session's channel on a live connection: its queue is gone, and
    /// what the feed sends until a new queue is bound is lost. Told once per channel, before the transport
    /// opens a new one, so before any delivery of the new channel; not told once the channel is closed.
    /// Nor is it told between the connection's down and its up, when the session has nothing anyway: the
    /// channel a reconnect opened and lost again is part of a failed try.
    /// </summary>
    /// <param name="epoch">the lost channel's epoch, which its deliveries carry</param>
    void Lost(long epoch)
    {
    }

    /// <summary>
    /// A channel's queue is bound and consumed, so what the feed sends from now on reaches the session:
    /// told for each channel an open opens, and for one that replaced a channel told lost. Once per loss
    /// told: a reset that replaced a channel no loss was told of tells nothing here.
    /// </summary>
    /// <param name="epoch">the new channel's epoch, which its deliveries carry</param>
    void Reopened(long epoch)
    {
    }
}
