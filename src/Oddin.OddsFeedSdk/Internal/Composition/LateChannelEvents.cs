using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Recovery;

namespace Oddin.OddsFeedSdk.Internal.Composition;

/// <summary>
/// A session's channel listener, bound once the session's recovery side exists: the transport takes
/// the listener when the session is added, and the recovery actor makes the session's side only from
/// the transport that adding returns. Bound before the transport opens, so no loss goes untold; until
/// then, and for a session the actor does not follow, it tells nothing.
/// </summary>
internal sealed class LateChannelEvents : ISessionChannelEvents
{
    private volatile ISessionFacts? _bound;

    /// <summary>From now on, tells the session's facts of its channel's losses and replacements.</summary>
    internal void Bind(ISessionFacts to)
    {
        ArgumentNullException.ThrowIfNull(to);
        _bound = to;
    }

    public void Lost(long epoch)
    {
        ISessionFacts? facts = _bound;
        facts?.ChannelLost(epoch);
    }

    public void Reopened(long epoch)
    {
        ISessionFacts? facts = _bound;
        facts?.ChannelReopened(epoch);
    }
}
