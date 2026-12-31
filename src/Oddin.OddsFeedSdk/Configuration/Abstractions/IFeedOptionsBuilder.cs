using Microsoft.Extensions.Configuration;

namespace Oddin.OddsFeedSdk.Configuration.Abstractions;

/// <summary>Builds a feed's configuration with the options new in 2.0.</summary>
/// <typeparam name="T">The builder type returned by the fluent setters.</typeparam>
public interface IFeedOptionsBuilder<out T>
{
    /// <summary>Changes the options: the change gets the options set before and returns the new ones.</summary>
    T SetOptions(Func<FeedOptions, FeedOptions> change);

    /// <summary>
    /// Loads the settings from the named section of an <see cref="IConfiguration"/>, overwriting the settings set
    /// before. The default exception handling strategy is <see cref="ExceptionHandlingStrategy.THROW"/> when loaded
    /// from configuration, and <see cref="ExceptionHandlingStrategy.CATCH"/> for a builder without one.
    /// A section without keys counts as missing and is refused.
    /// </summary>
    T LoadFromConfiguration(IConfiguration configuration, string sectionName);
}
