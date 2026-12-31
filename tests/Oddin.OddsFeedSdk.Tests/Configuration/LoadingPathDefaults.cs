using System.Globalization;
using System.Reflection;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Configuration;

/// <summary>The default of every setting, stated once for every loading path.</summary>
internal static class LoadingPathDefaults
{
    private static readonly Dictionary<string, object?> ExpectedOptions = new(StringComparer.Ordinal)
    {
        ["MaxMatchCacheSize"] = 10_000L,
        ["MaxFixtureCacheSize"] = 10_000L,
        ["MaxCompetitorCacheSize"] = 20_000L,
        ["MaxPlayerCacheSize"] = 50_000L,
        ["MessagingTrustedCertificates"] = null,
        ["RestConcurrencyLimit"] = 16,
        ["StartupTimeout"] = TimeSpan.FromSeconds(90),
        ["AmqpPrefetch"] = 200,
        ["MaxMessageSize"] = 1 << 20,
        ["ShutdownTimeout"] = TimeSpan.FromSeconds(5),
        ["StaleMessageLimit"] = TimeSpan.FromMinutes(2),
        ["StaleMessageWindow"] = TimeSpan.FromMinutes(1),
        ["ExchangeName"] = "oddinfeed",
        ["ReplayExchangeName"] = "oddinreplay",
        ["ApiCallLogging"] = false,
        ["CatalogStaleLimit"] = TimeSpan.FromHours(1),
        ["CallbackStallLimit"] = TimeSpan.FromSeconds(65),
        ["QueueStallLimit"] = TimeSpan.FromSeconds(65),
        ["WatchdogInterval"] = TimeSpan.FromSeconds(5),
        ["ConnectionDownLimit"] = TimeSpan.FromSeconds(60),
        ["PreloadLocales"] = null,
        ["EagerEntityPreload"] = false,
        ["FutureStampMargin"] = TimeSpan.FromSeconds(30),
        ["TimelyMessageAge"] = TimeSpan.FromSeconds(10)
    };

    internal static void AssertDefaults(
        IFeedConfiguration configuration,
        ExceptionHandlingStrategy strategy,
        string host,
        string apiHost,
        int port)
    {
        Assert.Equal("token", configuration.AccessToken);
        Assert.Equal(CultureInfo.GetCultureInfo("en"), configuration.DefaultLocale);
        Assert.Equal(20, configuration.MaxInactivitySeconds);
        Assert.Equal(360, configuration.MaxRecoveryExecutionMinutes);
        Assert.Null(configuration.NodeId);
        Assert.Equal(strategy, configuration.ExceptionHandlingStrategy);
        Assert.Equal(host, configuration.Host);
        Assert.Equal(apiHost, configuration.ApiHost);
        Assert.Equal(port, configuration.Port);
        Assert.True(configuration.UseSsl);
        Assert.True(configuration.UseApiSsl);
        Assert.Equal(30, configuration.HttpClientTimeout);
        Assert.Equal(0, configuration.InitialSnapshotTimeInMinutes);

        var optionsConfiguration = Assert.IsAssignableFrom<IFeedOptionsConfiguration>(configuration);
        var options = optionsConfiguration.Options;
        var properties = typeof(FeedOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
        Assert.True(ExpectedOptions.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(properties),
            "FeedOptions has a property without a stated default, or one is missing");
        foreach (var (name, expected) in ExpectedOptions)
        {
            var property = typeof(FeedOptions).GetProperty(name)!;
            var actual = property.GetValue(options);
            if (name == nameof(FeedOptions.PreloadLocales))
                Assert.Empty(Assert.IsAssignableFrom<IEnumerable<CultureInfo>>(actual));
            else
                Assert.Equal(expected, actual);
        }

        var settings = FeedSettings.From(configuration);
        Assert.Equal(TimeSpan.FromSeconds(90), settings.Options.StartupTimeout);
        Assert.Equal(TimeSpan.FromSeconds(65), settings.Options.CallbackStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(65), settings.Options.QueueStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(10), settings.Options.TimelyMessageAge);

        var plain = new FeedOptions();
        Assert.Null(plain.StartupTimeout);
        Assert.Null(plain.CallbackStallLimit);
        Assert.Null(plain.QueueStallLimit);
        Assert.Null(plain.TimelyMessageAge);
    }
}
