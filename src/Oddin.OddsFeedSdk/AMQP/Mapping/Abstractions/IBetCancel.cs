using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>A bet cancel message.</summary>
public interface IBetCancel<out T> : IMarketMessage<IMarketCancel, T>
    where T : ISportEvent
{
    /// <summary>When the cancelled period starts; 0 when the message does not say.</summary>
    long? StartTime { get; }

    /// <summary>When the cancelled period ends; 0 when the message does not say.</summary>
    long? EndTime { get; }

    /// <summary>The feed does not send it; always null.</summary>
    URN? SupersededBy { get; }
}
