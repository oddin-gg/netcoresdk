using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>An <see cref="IAliveFacts"/> that hands each alive to a test's callback.</summary>
internal sealed class DelegateAliveFacts : IAliveFacts
{
    private readonly Action<long, long, long, Stamp, bool, long> _alive;

    internal DelegateAliveFacts(Action<long, long, long, Stamp, bool, long> alive) => _alive = alive;

    public void Alive(long producerId, long generatedAt, long markAt, Stamp received, bool subscribed, long stateChanges)
        => _alive(producerId, generatedAt, markAt, received, subscribed, stateChanges);
}
