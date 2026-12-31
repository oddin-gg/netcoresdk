using System.Globalization;
using Oddin.OddsFeedSdk.Configuration;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Configuration;

public class AppConfigurationTests
{
    private const string InvalidTokenMessage =
        "the access token must be one or more visible ASCII characters, without a space, a line break or any other control or non-ASCII character";

    [Fact]
    public void SectionTypeAndNameAreTheOnesClientsWrite()
    {
        Assert.Equal("Oddin.OddsFeedSdk.Configuration.AppConfigurationSection",
            typeof(AppConfigurationSection).FullName);
        Assert.Equal("Oddin.OddsFeedSdk", typeof(AppConfigurationSection).Assembly.GetName().Name);
        using var config = new TempAppConfig();
        Assert.Contains(
            "<section name=\"Oddin\" type=\"Oddin.OddsFeedSdk.Configuration.AppConfigurationSection, Oddin.OddsFeedSdk\"/>",
            config.Content);
    }

    [Fact]
    public void LoadFromConfigFileReadsAllSettingsAndOverwritesEarlierSetters()
    {
        using var config = new TempAppConfig(
            "AccessToken=\"token\" DefaultLocale=\"de\" ExceptionHandlingStrategy=\"CATCH\" SdkNodeId=\"7\" " +
            "HttpClientTimeout=\"45\" MaxInactivitySeconds=\"30\" MaxRecoveryExecutionMinutes=\"480\" " +
            "InitialSnapshotTimeInMinutes=\"30\"");
        var builder = new TokenSetter(config.Provider)
            .SetAccessToken("token")
            .SelectProduction()
            .SetDefaultLocale(CultureInfo.GetCultureInfo("fr"))
            .SetExceptionHandlingStrategy(ExceptionHandlingStrategy.THROW)
            .SetNodeId(1)
            .SetHttpClientTimeout(20)
            .SetInitialSnapshotTimeInMinutes(5)
            .SetMaxInactivitySeconds(25)
            .SetMaxRecoveryExecutionMinutes(400)
            .LoadFromConfigFile();
        var loaded = builder.Build();
        Assert.Equal(CultureInfo.GetCultureInfo("de"), loaded.DefaultLocale);
        Assert.Equal(ExceptionHandlingStrategy.CATCH, loaded.ExceptionHandlingStrategy);
        Assert.Equal(7, loaded.NodeId);
        Assert.Equal(45, loaded.HttpClientTimeout);
        Assert.Equal(30, loaded.MaxInactivitySeconds);
        Assert.Equal(480, loaded.MaxRecoveryExecutionMinutes);
        Assert.Equal(30, loaded.InitialSnapshotTimeInMinutes);

        var later = builder
            .SetDefaultLocale(CultureInfo.GetCultureInfo("es"))
            .SetExceptionHandlingStrategy(ExceptionHandlingStrategy.THROW)
            .SetNodeId(9)
            .SetHttpClientTimeout(50)
            .SetInitialSnapshotTimeInMinutes(10)
            .SetMaxInactivitySeconds(40)
            .SetMaxRecoveryExecutionMinutes(500)
            .Build();
        Assert.Equal(CultureInfo.GetCultureInfo("es"), later.DefaultLocale);
        Assert.Equal(ExceptionHandlingStrategy.THROW, later.ExceptionHandlingStrategy);
        Assert.Equal(9, later.NodeId);
        Assert.Equal(50, later.HttpClientTimeout);
        Assert.Equal(10, later.InitialSnapshotTimeInMinutes);
        Assert.Equal(40, later.MaxInactivitySeconds);
        Assert.Equal(500, later.MaxRecoveryExecutionMinutes);
    }

    [Fact]
    public void LoadFromConfigFileOverwritesEarlierSettersWithTheDefaultsOfMissingAttributes()
    {
        using var config = new TempAppConfig("AccessToken=\"token\"");
        var builder = new TokenSetter(config.Provider)
            .SetAccessToken("token")
            .SelectProduction()
            .SetDefaultLocale(CultureInfo.GetCultureInfo("fr"))
            .SetExceptionHandlingStrategy(ExceptionHandlingStrategy.CATCH)
            .SetNodeId(7)
            .SetHttpClientTimeout(20)
            .SetInitialSnapshotTimeInMinutes(5)
            .SetMaxInactivitySeconds(30)
            .SetMaxRecoveryExecutionMinutes(400)
            .LoadFromConfigFile();
        var loaded = builder.Build();
        Assert.Equal(CultureInfo.GetCultureInfo("en"), loaded.DefaultLocale);
        Assert.Equal(ExceptionHandlingStrategy.THROW, loaded.ExceptionHandlingStrategy);
        Assert.Null(loaded.NodeId);
        Assert.Equal(30, loaded.HttpClientTimeout);
        Assert.Equal(0, loaded.InitialSnapshotTimeInMinutes);
        Assert.Equal(20, loaded.MaxInactivitySeconds);
        Assert.Equal(360, loaded.MaxRecoveryExecutionMinutes);
    }

    [Fact]
    public void BlankDefaultLocaleAttributeLeavesTheEarlierSetter()
    {
        foreach (var value in new[] { "", "   " })
        {
            using var config = new TempAppConfig($"AccessToken=\"token\" DefaultLocale=\"{value}\"");
            var loaded = new TokenSetter(config.Provider)
                .SetAccessToken("token")
                .SelectProduction()
                .SetDefaultLocale(CultureInfo.GetCultureInfo("fr"))
                .LoadFromConfigFile()
                .Build();
            Assert.Equal(CultureInfo.GetCultureInfo("fr"), loaded.DefaultLocale);
        }
    }

    [Fact]
    public void DefaultLocaleAttributeIsTrimmed()
    {
        using var config = new TempAppConfig("AccessToken=\"token\" DefaultLocale=\" de \"");
        var loaded = new TokenSetter(config.Provider)
            .SetAccessToken("token")
            .SelectProduction()
            .LoadFromConfigFile()
            .Build();
        Assert.Equal(CultureInfo.GetCultureInfo("de"), loaded.DefaultLocale);
    }

    [Fact]
    public void SetAccessTokenFromConfigFileReadsTheToken()
    {
        using var config = new TempAppConfig("AccessToken=\"token\"");
        var built = new TokenSetter(config.Provider)
            .SetAccessTokenFromConfigFile()
            .SelectProduction()
            .Build();
        Assert.Equal("token", built.AccessToken);
    }

    [Fact]
    public void SetAccessTokenFromConfigFileRefusesAnInvalidTokenWithoutQuotingIt()
    {
        using var config = new TempAppConfig("AccessToken=\"secret token\"");
        var exception = Assert.Throws<ArgumentException>(() =>
            new TokenSetter(config.Provider).SetAccessTokenFromConfigFile());
        Assert.Equal(InvalidTokenMessage, exception.Message);
        Assert.DoesNotContain("secret token", exception.Message);
    }

    [Fact]
    public void SetAccessTokenFromConfigFileRefusesAnEmptyToken()
    {
        using var config = new TempAppConfig("AccessToken=\"\"");
        var exception = Assert.Throws<ArgumentException>(() =>
            new TokenSetter(config.Provider).SetAccessTokenFromConfigFile());
        Assert.StartsWith("Access Token cannot be a null or empty", exception.Message);
    }

    [Fact]
    public void MissingSectionThrowsInvalidOperationExceptionNamingIt()
    {
        using var config = new TempAppConfig(includeSection: false);
        var exception = Assert.Throws<InvalidOperationException>(() => config.Provider.Get());
        Assert.Contains("Oddin", exception.Message);
        Assert.Throws<InvalidOperationException>(() =>
            new TokenSetter(config.Provider).SetAccessTokenFromConfigFile());
        Assert.Throws<InvalidOperationException>(() =>
            new TokenSetter(config.Provider).SetAccessToken("token").SelectProduction().LoadFromConfigFile());
    }

    [Fact]
    public void RealProviderThrowsInvalidOperationExceptionWhenThereIsNoSection()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => new AppConfigurationSectionProvider().Get());
        Assert.Contains("Oddin", exception.Message);
    }

    [Fact]
    public void ReplayBuilderIgnoresTheRecoverySettingsInAppConfig()
    {
        using var config = new TempAppConfig(
            "AccessToken=\"token\" DefaultLocale=\"de\" ExceptionHandlingStrategy=\"CATCH\" SdkNodeId=\"7\" " +
            "HttpClientTimeout=\"45\" MaxInactivitySeconds=\"45\" MaxRecoveryExecutionMinutes=\"480\" " +
            "InitialSnapshotTimeInMinutes=\"30\"");
        var built = new TokenSetter(config.Provider)
            .SetAccessTokenFromConfigFile()
            .SelectReplay()
            .LoadFromConfigFile()
            .Build();
        Assert.Equal("mq.integration.oddin.gg", built.Host);
        Assert.Equal("api-mq.integration.oddin.gg", built.ApiHost);
        Assert.Equal(5672, built.Port);
        Assert.True(built.UseSsl);
        Assert.True(built.UseApiSsl);
        Assert.Equal(20, built.MaxInactivitySeconds);
        Assert.Equal(360, built.MaxRecoveryExecutionMinutes);
        Assert.Equal(CultureInfo.GetCultureInfo("de"), built.DefaultLocale);
        Assert.Equal(ExceptionHandlingStrategy.CATCH, built.ExceptionHandlingStrategy);
        Assert.Equal(7, built.NodeId);
        Assert.Equal(45, built.HttpClientTimeout);
        Assert.Equal(30, built.InitialSnapshotTimeInMinutes);
    }

    [Fact]
    public void AppConfigLoadingPathStatesEveryDefault()
    {
        using var config = new TempAppConfig("AccessToken=\"token\"");
        var built = new TokenSetter(config.Provider)
            .SetAccessTokenFromConfigFile()
            .SelectProduction()
            .LoadFromConfigFile()
            .Build();
        LoadingPathDefaults.AssertDefaults(built, ExceptionHandlingStrategy.THROW, "mq.oddin.gg", "api-mq.oddin.gg",
            5672);
    }

    [Fact]
    public void AppConfigReplayLoadingPathStatesEveryDefault()
    {
        using var config = new TempAppConfig("AccessToken=\"token\"");
        var built = new TokenSetter(config.Provider)
            .SetAccessTokenFromConfigFile()
            .SelectReplay()
            .LoadFromConfigFile()
            .Build();
        LoadingPathDefaults.AssertDefaults(built, ExceptionHandlingStrategy.THROW, "mq.integration.oddin.gg",
            "api-mq.integration.oddin.gg", 5672);
    }
}
