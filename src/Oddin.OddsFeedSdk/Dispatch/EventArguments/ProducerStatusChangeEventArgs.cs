using Oddin.OddsFeedSdk.Dispatch.Abstractions;

namespace Oddin.OddsFeedSdk.Dispatch.EventArguments;

/// <summary>The arguments of a producer's status change.</summary>
public class ProducerStatusChangeEventArgs : EventArgs
{
    private readonly IProducerStatusChange _statusChange;

    internal ProducerStatusChangeEventArgs(IProducerStatusChange producerStatusChange)
    {
        ArgumentNullException.ThrowIfNull(producerStatusChange);

        _statusChange = producerStatusChange;
    }

    /// <summary>The change of the producer's status.</summary>
    public IProducerStatusChange GetProducerStatusChange() => _statusChange;
}
