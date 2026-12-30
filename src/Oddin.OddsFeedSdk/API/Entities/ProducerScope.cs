namespace Oddin.OddsFeedSdk.API.Entities;

/// <summary>The scope of a producer's messages.</summary>
public enum ProducerScope
{
    /// <summary>Prematch messages.</summary>
    Prematch = 0,

    /// <summary>Live messages.</summary>
    Live = 1
}
