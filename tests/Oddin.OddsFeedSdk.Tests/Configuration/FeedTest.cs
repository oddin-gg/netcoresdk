using System.Reflection;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Configuration;

public class FeedTest
{
    private static readonly string[] ExpectedLanguages =
        ["en", "br", "de", "es", "fi", "fr", "pl", "pt", "ru", "th", "vi", "zh"];

    [Fact]
    public void AvailableLanguagesAreTheTwelveCodes()
    {
        Assert.Equal(ExpectedLanguages, Feed.AvailableLanguages().Select(culture => culture.Name));
    }

    [Fact]
    public void SdkDefaultsKeepTheHostsAndNumbers()
    {
        Assert.Equal(5672, SdkDefaults.DefaultPort);
        Assert.Equal(99, SdkDefaults.UnknownProducerId);
        Assert.Equal(4320, SdkDefaults.StatefulRecoveryWindowInMinutes);
        Assert.Equal(10, SdkDefaults.MinHttpClientTimeout);
        Assert.Equal(60, SdkDefaults.MaxHttpClientTimeout);
        Assert.Equal(30, SdkDefaults.DefaultHttpClientTimeout);
        Assert.Equal(20, SdkDefaults.MaxInactivitySeconds);
        Assert.Equal(360, SdkDefaults.MaxRecoveryExecutionMinutes);
        Assert.Equal("mq.oddin.gg", SdkDefaults.GetProductionHost());
        Assert.Equal("mq.ap-southeast-1.oddin.gg", SdkDefaults.GetProductionHost(Region.AP_SOUTHEAST_1));
        Assert.Equal("api-mq.oddin.gg", SdkDefaults.GetProductionApiHost());
        Assert.Equal("mq.integration.oddin.gg", SdkDefaults.GetIntegrationHost());
        Assert.Equal("api-mq.integration.oddin.gg", SdkDefaults.GetIntegrationApiHost());
        Assert.Equal("mq-test.integration.oddin.dev", SdkDefaults.GetTestHost());
        Assert.Equal("api-mq-test.integration.oddin.dev", SdkDefaults.GetTestApiHost());
    }

    [Fact]
    public void FeedHasOnlyANonPublicConstructor()
    {
        Assert.False(typeof(Feed).IsSealed);
        Assert.Empty(typeof(Feed).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        var constructor = Assert.Single(typeof(Feed).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.True(constructor.IsFamilyAndAssembly);
    }
}
