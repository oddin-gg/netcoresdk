using Oddin.OddsFeedSdk.Configuration.Abstractions;

namespace Oddin.OddsFeedSdk.Configuration;

internal abstract class RecoveryConfigurationBuilder<T> : ConfigurationBuilderBase<T>, IRecoveryConfigurationBuilder<T>
    where T : class
{
    protected int? MaxInactivitySeconds;
    protected int? MaxRecoveryExecutionMinutes;

    internal RecoveryConfigurationBuilder(string accessToken, IAppConfigurationSectionProvider sectionProvider)
        : base(accessToken, sectionProvider)
    {
    }

    public T SetMaxInactivitySeconds(int inactivitySeconds)
    {
        MaxInactivitySeconds = inactivitySeconds;
        return (T)(object)this;
    }

    public T SetMaxRecoveryExecutionMinutes(int maxRecoveryExecutionMinutes)
    {
        MaxRecoveryExecutionMinutes = maxRecoveryExecutionMinutes;
        return (T)(object)this;
    }

    internal override void LoadFromConfigFile(AppConfigurationSection section)
    {
        base.LoadFromConfigFile(section);

        MaxInactivitySeconds = section.MaxInactivitySeconds;
        MaxRecoveryExecutionMinutes = section.MaxRecoveryExecutionMinutes;
    }

    protected override void ApplyLoadedConfiguration(LoadedConfiguration loaded)
    {
        base.ApplyLoadedConfiguration(loaded);

        MaxInactivitySeconds = loaded.MaxInactivitySeconds;
        MaxRecoveryExecutionMinutes = loaded.MaxRecoveryExecutionMinutes;
    }
}
