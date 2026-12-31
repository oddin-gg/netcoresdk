using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Configuration;

namespace Oddin.OddsFeedSdk.Configuration;

internal class TokenSetter : ITokenSetter
{
    private readonly IAppConfigurationSectionProvider _appConfigurationSectionProvider;

    internal TokenSetter(IAppConfigurationSectionProvider configurationProvider) => _appConfigurationSectionProvider =
        configurationProvider ?? throw new ArgumentNullException(nameof(configurationProvider));

    public IEnvironmentSelector SetAccessToken(string accessToken)
    {
        var token = AccessTokens.Validate(accessToken, nameof(accessToken));
        return new EnvironmentSelector(token, _appConfigurationSectionProvider);
    }

    public IEnvironmentSelector SetAccessTokenFromConfigFile()
    {
        var token = AccessTokens.Validate(_appConfigurationSectionProvider.Get().AccessToken);
        return new EnvironmentSelector(token, _appConfigurationSectionProvider);
    }
}
