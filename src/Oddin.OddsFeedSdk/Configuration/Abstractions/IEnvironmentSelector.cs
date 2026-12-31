namespace Oddin.OddsFeedSdk.Configuration.Abstractions;

/// <summary>Selects the environment whose hosts the feed connects to.</summary>
public interface IEnvironmentSelector
{
    /// <summary>Selects the integration environment.</summary>
    IConfigurationBuilder SelectIntegration(string region = Region.DEFAULT);

    /// <summary>Selects the production environment.</summary>
    IConfigurationBuilder SelectProduction(string region = Region.DEFAULT);

    /// <summary>Selects the test environment.</summary>
    IConfigurationBuilder SelectTest(string region = Region.DEFAULT);

    /// <summary>Selects the replay environment.</summary>
    IReplayConfigurationBuilder SelectReplay();

    /// <summary>Selects the given hosts and port.</summary>
    IConfigurationBuilder SelectEnvironment(string host, string apiHost, int port = SdkDefaults.DefaultPort);
}
