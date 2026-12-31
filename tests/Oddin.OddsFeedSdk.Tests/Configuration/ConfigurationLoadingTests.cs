using System.Globalization;
using Microsoft.Extensions.Configuration;
using Oddin.OddsFeedSdk.Configuration;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Xunit;
using ConfigurationBuilder = Microsoft.Extensions.Configuration.ConfigurationBuilder;

namespace Oddin.OddsFeedSdk.Tests.Configuration;

public class ConfigurationLoadingTests
{
    private const string ActualInvalidTokenMessage =
        "the access token must be one or more visible ASCII characters, without a space, a line break or any other control or non-ASCII character";

    [Fact]
    public void BuilderAloneLoadingPathStatesEveryDefault()
    {
        var built = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().Build();
        LoadingPathDefaults.AssertDefaults(built, ExceptionHandlingStrategy.CATCH, "mq.oddin.gg", "api-mq.oddin.gg",
            5672);
    }

    [Fact]
    public void ReplayBuilderAloneLoadingPathStatesEveryDefault()
    {
        var built = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectReplay().Build();
        LoadingPathDefaults.AssertDefaults(built, ExceptionHandlingStrategy.CATCH, "mq.integration.oddin.gg",
            "api-mq.integration.oddin.gg", 5672);
    }

    [Fact]
    public void ConfigurationLoadingPathStatesEveryDefault()
    {
        var configuration = Config(("Oddin:AccessToken", "token"));
        var built = Feed.GetConfigurationBuilder()
            .SetAccessTokenFromConfiguration(configuration)
            .SelectProduction()
            .LoadFromConfiguration(configuration)
            .Build();
        LoadingPathDefaults.AssertDefaults(built, ExceptionHandlingStrategy.THROW, "mq.oddin.gg", "api-mq.oddin.gg",
            5672);
    }

    [Fact]
    public void ConfigurationReplayLoadingPathStatesEveryDefault()
    {
        var configuration = Config(("Oddin:AccessToken", "token"));
        var built = Feed.GetConfigurationBuilder()
            .SetAccessTokenFromConfiguration(configuration)
            .SelectReplay()
            .LoadFromConfiguration(configuration)
            .Build();
        LoadingPathDefaults.AssertDefaults(built, ExceptionHandlingStrategy.THROW, "mq.integration.oddin.gg",
            "api-mq.integration.oddin.gg", 5672);
    }

    [Fact]
    public void LoadFromConfigurationReadsAllSettingsAndOverwritesEarlierSetters()
    {
        var configuration = Config(
            ("Oddin:AccessToken", "token"),
            ("Oddin:DefaultLocale", "de"),
            ("Oddin:ExceptionHandlingStrategy", "CATCH"),
            ("Oddin:SdkNodeId", "7"),
            ("Oddin:HttpClientTimeout", "45"),
            ("Oddin:MaxInactivitySeconds", "30"),
            ("Oddin:MaxRecoveryExecutionMinutes", "480"),
            ("Oddin:InitialSnapshotTimeInMinutes", "30"));
        var builder = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetDefaultLocale(CultureInfo.GetCultureInfo("fr"))
            .SetExceptionHandlingStrategy(ExceptionHandlingStrategy.THROW)
            .SetNodeId(1)
            .SetHttpClientTimeout(20)
            .SetInitialSnapshotTimeInMinutes(5)
            .SetMaxInactivitySeconds(25)
            .SetMaxRecoveryExecutionMinutes(400)
            .LoadFromConfiguration(configuration);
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
    public void LoadFromConfigurationMissingKeysUseDefaultsAndOverwriteEarlierSetters()
    {
        var configuration = Config(("Oddin:AccessToken", "other"));
        var builder = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetDefaultLocale(CultureInfo.GetCultureInfo("fr"))
            .SetExceptionHandlingStrategy(ExceptionHandlingStrategy.CATCH)
            .SetNodeId(7)
            .SetHttpClientTimeout(20)
            .SetInitialSnapshotTimeInMinutes(5)
            .SetMaxInactivitySeconds(30)
            .SetMaxRecoveryExecutionMinutes(400)
            .LoadFromConfiguration(configuration);
        var loaded = builder.Build();
        Assert.Equal("token", loaded.AccessToken);
        Assert.Equal(CultureInfo.GetCultureInfo("en"), loaded.DefaultLocale);
        Assert.Equal(ExceptionHandlingStrategy.THROW, loaded.ExceptionHandlingStrategy);
        Assert.Null(loaded.NodeId);
        Assert.Equal(30, loaded.HttpClientTimeout);
        Assert.Equal(0, loaded.InitialSnapshotTimeInMinutes);
        Assert.Equal(20, loaded.MaxInactivitySeconds);
        Assert.Equal(360, loaded.MaxRecoveryExecutionMinutes);
    }

    [Fact]
    public void LoadFromConfigurationLeavesAccessTokenAloneAndDoesNotRequireIt()
    {
        var withToken = Config(("Oddin:AccessToken", "other"));
        var builtWith = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .LoadFromConfiguration(withToken)
            .Build();
        Assert.Equal("token", builtWith.AccessToken);
        var withoutToken = Config(("Oddin:DefaultLocale", "de"));
        var builtWithout = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .LoadFromConfiguration(withoutToken)
            .Build();
        Assert.Equal("token", builtWithout.AccessToken);
        Assert.Equal(CultureInfo.GetCultureInfo("de"), builtWithout.DefaultLocale);
    }

    [Fact]
    public void LoadFromConfigurationKeysCompareWithoutCase()
    {
        var configuration = Config(
            ("Oddin:defaultlocale", "de"),
            ("Oddin:EXCEPTIONHANDLINGSTRATEGY", "catch"),
            ("Oddin:sdknodeid", "7"),
            ("Oddin:httpclienttimeout", "45"),
            ("Oddin:maxinactivityseconds", "30"),
            ("Oddin:maxrecoveryexecutionminutes", "480"),
            ("Oddin:initialsnapshottimeinminutes", "30"));
        var loaded = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .LoadFromConfiguration(configuration)
            .Build();
        Assert.Equal(CultureInfo.GetCultureInfo("de"), loaded.DefaultLocale);
        Assert.Equal(ExceptionHandlingStrategy.CATCH, loaded.ExceptionHandlingStrategy);
        Assert.Equal(7, loaded.NodeId);
        Assert.Equal(45, loaded.HttpClientTimeout);
        Assert.Equal(30, loaded.MaxInactivitySeconds);
        Assert.Equal(480, loaded.MaxRecoveryExecutionMinutes);
        Assert.Equal(30, loaded.InitialSnapshotTimeInMinutes);
    }

    [Fact]
    public void MissingSectionThrowsInvalidOperationExceptionNamingIt()
    {
        var configuration = Config(("Other:DefaultLocale", "de"));
        var missing = Assert.Throws<InvalidOperationException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
                .LoadFromConfiguration(configuration));
        Assert.Contains("Oddin", missing.Message);
        var missingToken = Assert.Throws<InvalidOperationException>(() =>
            Feed.GetConfigurationBuilder().SetAccessTokenFromConfiguration(configuration));
        Assert.Contains("Oddin", missingToken.Message);
        var named = Assert.Throws<InvalidOperationException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
                .LoadFromConfiguration(configuration, "Feed"));
        Assert.Contains("Feed", named.Message);
    }

    [Fact]
    public void SectionWithAValueAndNoKeysCountsAsMissing()
    {
        foreach (var value in new[] { "invalid", "" })
        {
            var configuration = Config(("Oddin", value));
            var missing = Assert.Throws<InvalidOperationException>(() =>
                Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
                    .LoadFromConfiguration(configuration));
            Assert.Equal("Unable to load section Oddin from configuration", missing.Message);
            var missingToken = Assert.Throws<InvalidOperationException>(() =>
                Feed.GetConfigurationBuilder().SetAccessTokenFromConfiguration(configuration));
            Assert.Equal("Unable to load section Oddin from configuration", missingToken.Message);
        }
    }

    [Fact]
    public void SectionWithAValueOfItsOwnAndKeysIsValid()
    {
        var configuration = Config(
            ("Oddin", "invalid"),
            ("Oddin:AccessToken", "token"),
            ("Oddin:DefaultLocale", "de"));
        var built = Feed.GetConfigurationBuilder()
            .SetAccessTokenFromConfiguration(configuration)
            .SelectProduction()
            .LoadFromConfiguration(configuration)
            .Build();
        Assert.Equal("token", built.AccessToken);
        Assert.Equal(CultureInfo.GetCultureInfo("de"), built.DefaultLocale);
    }

    [Fact]
    public void LoadFromConfigurationReadsTheNamedSection()
    {
        var configuration = Config(
            ("Oddin:AccessToken", "oddin-token"),
            ("Oddin:DefaultLocale", "de"),
            ("Oddin:SdkNodeId", "1"),
            ("Feed:AccessToken", "feed-token"),
            ("Feed:DefaultLocale", "fr"),
            ("Feed:SdkNodeId", "7"),
            ("Feed:HttpClientTimeout", "45"));
        var built = Feed.GetConfigurationBuilder()
            .SetAccessTokenFromConfiguration(configuration, "Feed")
            .SelectProduction()
            .LoadFromConfiguration(configuration, "Feed")
            .Build();
        Assert.Equal("feed-token", built.AccessToken);
        Assert.Equal(CultureInfo.GetCultureInfo("fr"), built.DefaultLocale);
        Assert.Equal(7, built.NodeId);
        Assert.Equal(45, built.HttpClientTimeout);
    }

    [Fact]
    public void UnknownKeyThrowsNamingKeyAndSetOptions()
    {
        var configuration = Config(("Oddin:AmqpPrefetch", "300"));
        var exception = Assert.Throws<InvalidOperationException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
                .LoadFromConfiguration(configuration));
        Assert.Contains("AmqpPrefetch", exception.Message);
        Assert.Contains("SetOptions", exception.Message);
        var other = Config(("Oddin:Foo", "bar"));
        var otherException = Assert.Throws<InvalidOperationException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
                .LoadFromConfiguration(other));
        Assert.Contains("Foo", otherException.Message);
        Assert.Contains("SetOptions", otherException.Message);
    }

    [Fact]
    public void KnownKeyWithChildrenThrowsNamingKeyAndSetOptions()
    {
        var configuration = Config(("Oddin:AccessToken:child", "token"));
        var exception = Assert.Throws<InvalidOperationException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
                .LoadFromConfiguration(configuration));
        Assert.Contains("AccessToken", exception.Message);
        Assert.Contains("SetOptions", exception.Message);
        var tokenException = Assert.Throws<InvalidOperationException>(() =>
            Feed.GetConfigurationBuilder().SetAccessTokenFromConfiguration(configuration));
        Assert.Contains("AccessToken", tokenException.Message);
        Assert.Contains("SetOptions", tokenException.Message);
    }

    [Fact]
    public void EmptyValuesCountAsMissing()
    {
        var configuration = Config(
            ("Oddin:AccessToken", ""),
            ("Oddin:DefaultLocale", ""),
            ("Oddin:ExceptionHandlingStrategy", ""),
            ("Oddin:SdkNodeId", ""),
            ("Oddin:HttpClientTimeout", ""),
            ("Oddin:MaxInactivitySeconds", ""),
            ("Oddin:MaxRecoveryExecutionMinutes", ""),
            ("Oddin:InitialSnapshotTimeInMinutes", ""));
        var loaded = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetDefaultLocale(CultureInfo.GetCultureInfo("fr"))
            .SetExceptionHandlingStrategy(ExceptionHandlingStrategy.CATCH)
            .SetNodeId(7)
            .LoadFromConfiguration(configuration)
            .Build();
        Assert.Equal(CultureInfo.GetCultureInfo("en"), loaded.DefaultLocale);
        Assert.Equal(ExceptionHandlingStrategy.THROW, loaded.ExceptionHandlingStrategy);
        Assert.Null(loaded.NodeId);
        Assert.Equal(30, loaded.HttpClientTimeout);
        Assert.Equal(0, loaded.InitialSnapshotTimeInMinutes);
        Assert.Equal(20, loaded.MaxInactivitySeconds);
        Assert.Equal(360, loaded.MaxRecoveryExecutionMinutes);
        var missingToken = Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessTokenFromConfiguration(configuration));
        Assert.StartsWith("Access Token cannot be a null or empty", missingToken.Message);
    }

    [Fact]
    public void NumbersAndEnumAreReadWithTheInvariantCultureAndBadValuesAreRefused()
    {
        var good = Config(
            ("Oddin:HttpClientTimeout", "45"),
            ("Oddin:ExceptionHandlingStrategy", "catch"));
        var loaded = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .LoadFromConfiguration(good)
            .Build();
        Assert.Equal(45, loaded.HttpClientTimeout);
        Assert.Equal(ExceptionHandlingStrategy.CATCH, loaded.ExceptionHandlingStrategy);

        var badNumber = Config(("Oddin:HttpClientTimeout", "abc"));
        var numberException = Assert.Throws<InvalidOperationException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
                .LoadFromConfiguration(badNumber));
        Assert.Contains("HttpClientTimeout", numberException.Message);
        Assert.Contains("abc", numberException.Message);

        var numericEnum = Config(("Oddin:ExceptionHandlingStrategy", "1"));
        var numericException = Assert.Throws<InvalidOperationException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
                .LoadFromConfiguration(numericEnum));
        Assert.Contains("ExceptionHandlingStrategy", numericException.Message);
        Assert.Contains("1", numericException.Message);

        var unknownEnum = Config(("Oddin:ExceptionHandlingStrategy", "MAYBE"));
        var enumException = Assert.Throws<InvalidOperationException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
                .LoadFromConfiguration(unknownEnum));
        Assert.Contains("ExceptionHandlingStrategy", enumException.Message);
        Assert.Contains("MAYBE", enumException.Message);

        var badLocale = Config(("Oddin:DefaultLocale", "not-a-culture"));
        var localeException = Assert.Throws<InvalidOperationException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
                .LoadFromConfiguration(badLocale));
        Assert.Contains("DefaultLocale", localeException.Message);
        Assert.Contains("not-a-culture", localeException.Message);
    }

    [Fact]
    public void NumbersUseTheInvariantCultureNotTheCurrentCulture()
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NegativeSign = "~";
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            var configuration = Config(("Oddin:SdkNodeId", "~1"));
            var exception = Assert.Throws<InvalidOperationException>(() =>
                Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
                    .LoadFromConfiguration(configuration));
            Assert.Contains("SdkNodeId", exception.Message);
            Assert.Contains("~1", exception.Message);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void LoadFailureChangesNothingInTheBuilder()
    {
        var builder = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetDefaultLocale(CultureInfo.GetCultureInfo("fr"))
            .SetExceptionHandlingStrategy(ExceptionHandlingStrategy.THROW)
            .SetNodeId(7)
            .SetHttpClientTimeout(20)
            .SetInitialSnapshotTimeInMinutes(5)
            .SetMaxInactivitySeconds(30)
            .SetMaxRecoveryExecutionMinutes(400)
            .SetOptions(o => o with { AmqpPrefetch = 300 });
        var badNumber = Config(
            ("Oddin:DefaultLocale", "de"),
            ("Oddin:ExceptionHandlingStrategy", "CATCH"),
            ("Oddin:HttpClientTimeout", "not-a-number"));
        Assert.Throws<InvalidOperationException>(() => builder.LoadFromConfiguration(badNumber));
        var unknown = Config(
            ("Oddin:DefaultLocale", "de"),
            ("Oddin:ExceptionHandlingStrategy", "CATCH"),
            ("Oddin:Unknown", "x"));
        Assert.Throws<InvalidOperationException>(() => builder.LoadFromConfiguration(unknown));
        var valueOnly = Config(("Oddin", "invalid"));
        Assert.Throws<InvalidOperationException>(() => builder.LoadFromConfiguration(valueOnly));
        var built = builder.Build();
        Assert.Equal(CultureInfo.GetCultureInfo("fr"), built.DefaultLocale);
        Assert.Equal(ExceptionHandlingStrategy.THROW, built.ExceptionHandlingStrategy);
        Assert.Equal(7, built.NodeId);
        Assert.Equal(20, built.HttpClientTimeout);
        Assert.Equal(5, built.InitialSnapshotTimeInMinutes);
        Assert.Equal(30, built.MaxInactivitySeconds);
        Assert.Equal(400, built.MaxRecoveryExecutionMinutes);
        Assert.Equal(300, ((IFeedOptionsConfiguration)built).Options.AmqpPrefetch);
    }

    [Fact]
    public void ReplayBuilderAcceptsAndIgnoresTheTwoRecoveryKeys()
    {
        var configuration = Config(
            ("Oddin:AccessToken", "token"),
            ("Oddin:MaxInactivitySeconds", "45"),
            ("Oddin:MaxRecoveryExecutionMinutes", "480"));
        var built = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectReplay()
            .LoadFromConfiguration(configuration)
            .Build();
        Assert.Equal(20, built.MaxInactivitySeconds);
        Assert.Equal(360, built.MaxRecoveryExecutionMinutes);
        Assert.Equal("mq.integration.oddin.gg", built.Host);
        Assert.Equal("api-mq.integration.oddin.gg", built.ApiHost);
        Assert.Equal(5672, built.Port);
    }

    [Fact]
    public void SetAccessTokenFromConfigurationReadsTheTokenAndCallsSetAccessToken()
    {
        var configuration = Config(("Oddin:AccessToken", "token"));
        var built = Feed.GetConfigurationBuilder()
            .SetAccessTokenFromConfiguration(configuration)
            .SelectProduction()
            .Build();
        Assert.Equal("token", built.AccessToken);
        var lowerCase = Config(("Oddin:accesstoken", "token"));
        var builtLowerCase = Feed.GetConfigurationBuilder()
            .SetAccessTokenFromConfiguration(lowerCase)
            .SelectProduction()
            .Build();
        Assert.Equal("token", builtLowerCase.AccessToken);
    }

    [Fact]
    public void SetAccessTokenFromConfigurationRefusesInvalidAndEmptyTokensWithoutQuotingThem()
    {
        var invalid = Config(("Oddin:AccessToken", "secret token"));
        var exception = Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessTokenFromConfiguration(invalid));
        Assert.Equal(ActualInvalidTokenMessage, exception.Message);
        Assert.DoesNotContain("secret token", exception.Message);
        var empty = Config(("Oddin:AccessToken", ""));
        var emptyException = Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessTokenFromConfiguration(empty));
        Assert.StartsWith("Access Token cannot be a null or empty", emptyException.Message);
        var missing = Config(("Oddin:DefaultLocale", "de"));
        var missingException = Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessTokenFromConfiguration(missing));
        Assert.StartsWith("Access Token cannot be a null or empty", missingException.Message);
    }

    [Fact]
    public void SetAccessTokenFromConfigurationRefusesAnUnknownKeyAfterTheTokenWithoutQuotingTheToken()
    {
        const string token = "secret-token-123";
        var configuration = Config(
            ("Oddin:AccessToken", token),
            ("Oddin:Zzz", "x"));
        var exception = Assert.Throws<InvalidOperationException>(() =>
            Feed.GetConfigurationBuilder().SetAccessTokenFromConfiguration(configuration));
        Assert.Contains("Zzz", exception.Message);
        Assert.DoesNotContain(token, exception.Message);
    }

    [Fact]
    public void NoTokenMessageHoldsTheTokenOnAllThreePaths()
    {
        const string token = "secret-token-123";
        var direct = Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken(token + " "));
        Assert.DoesNotContain(token, direct.Message);
        Assert.Equal(ActualInvalidTokenMessage, direct.Message);

        using (var appConfig = new TempAppConfig($"AccessToken=\"{token} \""))
        {
            var fromFile = Assert.Throws<ArgumentException>(() =>
                new TokenSetter(appConfig.Provider).SetAccessTokenFromConfigFile());
            Assert.DoesNotContain(token, fromFile.Message);
            Assert.Equal(ActualInvalidTokenMessage, fromFile.Message);
        }

        var configuration = Config(("Oddin:AccessToken", token + " "));
        var fromConfiguration = Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessTokenFromConfiguration(configuration));
        Assert.DoesNotContain(token, fromConfiguration.Message);
        Assert.Equal(ActualInvalidTokenMessage, fromConfiguration.Message);
    }

    private static IConfiguration Config(params (string Key, string? Value)[] entries)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in entries)
            values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
