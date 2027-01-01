using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Recovery;

namespace Oddin.OddsFeedSdk.Internal.Composition;

/// <summary>
/// Passes the connection's up and down to the recovery actor, which listens to nothing else of the
/// connection: the other events are the client's.
/// </summary>
internal sealed class ActorConnectionEvents : IConnectionEvents
{
    private readonly RecoveryActor _actor;

    internal ActorConnectionEvents(RecoveryActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        _actor = actor;
    }

    /// <summary>The actor told of the connection.</summary>
    internal RecoveryActor Actor => _actor;

    public void Up() => _actor.Up();

    public void Down(string reason) => _actor.Down(reason);
}
