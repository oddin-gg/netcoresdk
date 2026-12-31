namespace Oddin.OddsFeedSdk.Configuration.Abstractions;

/// <summary>Sets the access token the feed authenticates with.</summary>
public interface ITokenSetter
{
    /// <summary>Sets the access token: one or more visible ASCII characters, kept as it is.</summary>
    IEnvironmentSelector SetAccessToken(string accessToken);

    /// <summary>Reads the access token from the <c>Oddin</c> section of the application configuration file.</summary>
    IEnvironmentSelector SetAccessTokenFromConfigFile();
}
