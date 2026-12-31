namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>Metadata of a market.</summary>
public interface IMarketMetadata
{
    /// <summary>The feed does not send it; always null.</summary>
    long? NextBetstop { get; }

    /// <summary>The feed does not send it; always null.</summary>
    DateTime? NextBetstopDate => null;
}
