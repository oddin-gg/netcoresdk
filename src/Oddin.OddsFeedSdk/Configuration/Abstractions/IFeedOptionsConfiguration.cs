namespace Oddin.OddsFeedSdk.Configuration.Abstractions;

/// <summary>A feed's configuration that carries the options new in 2.0.</summary>
public interface IFeedOptionsConfiguration
{
    /// <summary>The options the configuration holds.</summary>
    FeedOptions Options { get; }
}
