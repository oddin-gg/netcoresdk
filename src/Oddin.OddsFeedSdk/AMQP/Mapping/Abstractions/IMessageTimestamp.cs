namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>The timestamps of a feed message, in epoch milliseconds.</summary>
public interface IMessageTimestamp
{
    /// <summary>When the message was created.</summary>
    long Created { get; }

    /// <summary>When the message was sent.</summary>
    long Sent { get; }

    /// <summary>When the message was received.</summary>
    long Received { get; }

    /// <summary>When the message was dispatched.</summary>
    long Dispatched { get; }
}
