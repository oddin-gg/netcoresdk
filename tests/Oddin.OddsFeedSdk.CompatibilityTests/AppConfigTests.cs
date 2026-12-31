using System.Globalization;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Xunit;

namespace Oddin.OddsFeedSdk.CompatibilityTests;

public class AppConfigTests
{
    [Fact]
    public void AppConfigFileIsReadThroughThePublicApi()
    {
        var built = Feed.GetConfigurationBuilder()
            .SetAccessTokenFromConfigFile()
            .SelectIntegration()
            .LoadFromConfigFile()
            .Build();
        Assert.Equal("app-config-token", built.AccessToken);
        Assert.Equal(CultureInfo.GetCultureInfo("de"), built.DefaultLocale);
        Assert.Equal(ExceptionHandlingStrategy.CATCH, built.ExceptionHandlingStrategy);
        Assert.Equal(7, built.NodeId);
        Assert.Equal(45, built.HttpClientTimeout);
        Assert.Equal(30, built.MaxInactivitySeconds);
        Assert.Equal(480, built.MaxRecoveryExecutionMinutes);
        Assert.Equal(30, built.InitialSnapshotTimeInMinutes);
        Assert.Equal("mq.integration.oddin.gg", built.Host);
        Assert.Equal("api-mq.integration.oddin.gg", built.ApiHost);
        Assert.Equal(5672, built.Port);
        Assert.True(built.UseSsl);
        Assert.True(built.UseApiSsl);
    }
}
