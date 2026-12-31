namespace Oddin.OddsFeedSdk.Configuration;

internal interface IAppConfigurationSectionProvider
{
    AppConfigurationSection Get();
}

internal class AppConfigurationSectionProvider : IAppConfigurationSectionProvider
{
    private readonly object _lock = new();

    private AppConfigurationSection? _config;

    public AppConfigurationSection Get()
    {
        lock (_lock)
        {
            if (_config == null)
                _config = AppConfigurationSection.LoadFromFile();
            return _config;
        }
    }
}
