using System.Diagnostics.CodeAnalysis;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>A feed message about a sport event.</summary>
public interface IEventMessage<out T> : IMessage
    where T : ISportEvent
{
    /// <summary>The event the message belongs to.</summary>
    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords",
        Justification = "The public name from 1.1.39.")]
    T Event { get; }

    /// <summary>The id of the recovery request that asked for the message, when there is one.</summary>
    long? RequestId { get; }

    /// <summary>The raw bytes of the message.</summary>
    byte[] RawMessage { get; }
}
