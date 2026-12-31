using System.Configuration;
using Oddin.OddsFeedSdk.Configuration.Abstractions;

namespace Oddin.OddsFeedSdk.Configuration;

internal class AppConfigurationSection : ConfigurationSection
{
    private const string SECTION_NAME = "Oddin";

    [ConfigurationProperty(nameof(AccessToken), IsRequired = true)]
    internal string AccessToken
    {
        get => (string)this[nameof(AccessToken)];
        set => this[nameof(AccessToken)] = value;
    }

    [ConfigurationProperty(nameof(DefaultLocale), DefaultValue = "en", IsRequired = false)]
    internal string DefaultLocale
    {
        get => (string)this[nameof(DefaultLocale)];
        set => this[nameof(DefaultLocale)] = value;
    }

    [ConfigurationProperty(nameof(ExceptionHandlingStrategy), DefaultValue = ExceptionHandlingStrategy.THROW,
        IsRequired = false)]
    internal ExceptionHandlingStrategy ExceptionHandlingStrategy
    {
        get => (ExceptionHandlingStrategy)this[nameof(ExceptionHandlingStrategy)];
        set => this[nameof(ExceptionHandlingStrategy)] = value;
    }

    [ConfigurationProperty(nameof(SdkNodeId), DefaultValue = null, IsRequired = false)]
    internal int? SdkNodeId
    {
        get => (int?)this[nameof(SdkNodeId)];
        set => this[nameof(SdkNodeId)] = value;
    }

    [ConfigurationProperty(nameof(HttpClientTimeout), DefaultValue = null, IsRequired = false)]
    internal int? HttpClientTimeout
    {
        get => (int?)this[nameof(HttpClientTimeout)];
        set => this[nameof(HttpClientTimeout)] = value;
    }

    [ConfigurationProperty(nameof(MaxInactivitySeconds), DefaultValue = null, IsRequired = false)]
    internal int? MaxInactivitySeconds
    {
        get => (int?)this[nameof(MaxInactivitySeconds)];
        set => this[nameof(MaxInactivitySeconds)] = value;
    }

    [ConfigurationProperty(nameof(MaxRecoveryExecutionMinutes), DefaultValue = null, IsRequired = false)]
    internal int? MaxRecoveryExecutionMinutes
    {
        get => (int?)this[nameof(MaxRecoveryExecutionMinutes)];
        set => this[nameof(MaxRecoveryExecutionMinutes)] = value;
    }

    [ConfigurationProperty(nameof(InitialSnapshotTimeInMinutes), DefaultValue = null, IsRequired = false)]
    internal int? InitialSnapshotTimeInMinutes
    {
        get => (int?)this[nameof(InitialSnapshotTimeInMinutes)];
        set => this[nameof(InitialSnapshotTimeInMinutes)] = value;
    }

    internal static AppConfigurationSection LoadFromFile()
    {
        var config = ConfigurationManager.OpenExeConfiguration(ConfigurationUserLevel.None);
        if (config == null)
            throw new InvalidOperationException("Unable to load application configuration");

        var section = (AppConfigurationSection)config.GetSection(SECTION_NAME);
        if (section == null)
            throw new InvalidOperationException($"Unable to load section {SECTION_NAME} from configuration");

        return section;
    }
}
