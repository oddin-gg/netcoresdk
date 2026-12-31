using Microsoft.Extensions.Configuration;

namespace Oddin.OddsFeedSdk.Configuration.Abstractions;

/// <summary>The extension methods that reach the options new in 2.0 and the <see cref="IConfiguration"/> loading.</summary>
public static class FeedConfigurationBuilderExtensions
{
    /// <summary>Changes the options of a builder that implements <see cref="IFeedOptionsBuilder{T}"/>.</summary>
    public static T SetOptions<T>(this IConfigurationBuilderBase<T> builder, Func<FeedOptions, FeedOptions> change)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (builder is IFeedOptionsBuilder<T> optionsBuilder)
            return optionsBuilder.SetOptions(change);
        throw new NotSupportedException($"The builder does not implement {typeof(IFeedOptionsBuilder<T>).FullName}.");
    }

    /// <summary>
    /// Loads the settings from the named section of an <see cref="IConfiguration"/>, overwriting the settings set
    /// before. The default exception handling strategy is <see cref="ExceptionHandlingStrategy.THROW"/> when loaded
    /// from configuration, and <see cref="ExceptionHandlingStrategy.CATCH"/> for a builder without one.
    /// A section without keys counts as missing and is refused.
    /// </summary>
    public static T LoadFromConfiguration<T>(
        this IConfigurationBuilderBase<T> builder,
        IConfiguration configuration,
        string sectionName = "Oddin")
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (builder is IFeedOptionsBuilder<T> optionsBuilder)
            return optionsBuilder.LoadFromConfiguration(configuration, sectionName);
        throw new NotSupportedException($"The builder does not implement {typeof(IFeedOptionsBuilder<T>).FullName}.");
    }

    /// <summary>
    /// Reads the access token from the named section of an <see cref="IConfiguration"/> and sets it. A section
    /// without keys counts as missing and is refused.
    /// </summary>
    public static IEnvironmentSelector SetAccessTokenFromConfiguration(
        this ITokenSetter tokenSetter,
        IConfiguration configuration,
        string sectionName = "Oddin")
    {
        ArgumentNullException.ThrowIfNull(tokenSetter);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(sectionName);

        var section = configuration.GetSection(sectionName);
        if (!section.GetChildren().Any())
            throw new InvalidOperationException($"Unable to load section {sectionName} from configuration");

        var token = ConfigurationSectionReader.ReadAccessToken(section, sectionName);
        return tokenSetter.SetAccessToken(token ?? string.Empty);
    }
}
