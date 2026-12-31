using System.Globalization;
using Microsoft.Extensions.Configuration;
using Oddin.OddsFeedSdk.Configuration.Abstractions;

namespace Oddin.OddsFeedSdk.Configuration;

internal abstract class ConfigurationBuilderBase<T> : IConfigurationBuilderBase<T>, IFeedOptionsBuilder<T>
    where T : class
{
    internal CultureInfo DefaultLocale;

    internal ExceptionHandlingStrategy ExceptionHandlingStrategy;

    internal int? HttpClientTimeout;

    internal int? InitialSnapshotTimeInMinutes;

    internal int? SdkNodeId;

    internal ConfigurationBuilderBase(string accessToken, IAppConfigurationSectionProvider sectionProvider)
    {
        AccessToken = accessToken;
        SectionProvider = sectionProvider ?? throw new ArgumentNullException(nameof(sectionProvider));
        ExceptionHandlingStrategy = ExceptionHandlingStrategy.CATCH;
        SdkNodeId = null;
        DefaultLocale = Feed.AvailableLanguages().First();
        Options = new FeedOptions();
    }

    internal string AccessToken { get; }

    internal IAppConfigurationSectionProvider SectionProvider { get; }

    protected FeedOptions Options { get; private set; }

    public T LoadFromConfigFile()
    {
        LoadFromConfigFile(SectionProvider.Get());
        return (T)(object)this;
    }

    public T SetDefaultLocale(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        if (string.IsNullOrEmpty(culture.Name))
            throw new ArgumentException($"locale must name a language, was \"{culture.Name}\"", nameof(culture));
        DefaultLocale = culture;
        return (T)(object)this;
    }

    public T SetExceptionHandlingStrategy(ExceptionHandlingStrategy strategy)
    {
        ExceptionHandlingStrategy = strategy;
        return (T)(object)this;
    }

    public T SetNodeId(int nodeId)
    {
        SdkNodeId = nodeId;
        return (T)(object)this;
    }

    public T SetHttpClientTimeout(int httpClientTimeout)
    {
        HttpClientTimeout = httpClientTimeout;
        return (T)(object)this;
    }

    public T SetInitialSnapshotTimeInMinutes(int initialSnapshotTimeInMinutes)
    {
        InitialSnapshotTimeInMinutes = initialSnapshotTimeInMinutes;
        return (T)(object)this;
    }

    public T SetOptions(Func<FeedOptions, FeedOptions> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var next = change(Options);
        if (next is null)
            throw new ArgumentException("The options change returned null.", nameof(change));
        Options = next;
        return (T)(object)this;
    }

    public T LoadFromConfiguration(IConfiguration configuration, string sectionName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(sectionName);
        var section = configuration.GetSection(sectionName);
        if (!section.GetChildren().Any())
            throw new InvalidOperationException($"Unable to load section {sectionName} from configuration");
        var loaded = ConfigurationSectionReader.Read(section, sectionName);
        ApplyLoadedConfiguration(loaded);
        return (T)(object)this;
    }

    public abstract IFeedConfiguration Build();

    internal virtual void LoadFromConfigFile(AppConfigurationSection section)
    {
        ArgumentNullException.ThrowIfNull(section);

        if (string.IsNullOrWhiteSpace(section.DefaultLocale) == false)
            SetDefaultLocale(new CultureInfo(section.DefaultLocale.Trim()));

        ExceptionHandlingStrategy = section.ExceptionHandlingStrategy;
        SdkNodeId = section.SdkNodeId;

        HttpClientTimeout = section.HttpClientTimeout;

        InitialSnapshotTimeInMinutes = section.InitialSnapshotTimeInMinutes;
    }

    protected virtual void ApplyLoadedConfiguration(LoadedConfiguration loaded)
    {
        DefaultLocale = loaded.DefaultLocale;
        ExceptionHandlingStrategy = loaded.ExceptionHandlingStrategy;
        SdkNodeId = loaded.SdkNodeId;
        HttpClientTimeout = loaded.HttpClientTimeout;
        InitialSnapshotTimeInMinutes = loaded.InitialSnapshotTimeInMinutes;
    }
}
