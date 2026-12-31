using System.Globalization;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Configuration;

public class FeedSettingsTest
{
    private const string InvalidTokenMessage =
        "the access token must be one or more visible ASCII characters, without a space, a line break or any other control or non-ASCII character";

    [Fact]
    public void TheTokenMustBeVisibleAsciiAndIsNotTrimmed()
    {
        Assert.Throws<ArgumentException>(() =>
            FeedSettings.From(new TestFeedConfiguration { AccessToken = null! }));
        Assert.Throws<ArgumentException>(() =>
            FeedSettings.From(new TestFeedConfiguration { AccessToken = "" }));
        var invalid = Assert.Throws<ArgumentException>(() =>
            FeedSettings.From(new TestFeedConfiguration { AccessToken = "secret token" }));
        Assert.Equal(InvalidTokenMessage, invalid.Message);
        Assert.DoesNotContain("secret token", invalid.Message);
        Assert.Equal("!~token", FeedSettings.From(new TestFeedConfiguration { AccessToken = "!~token" }).AccessToken);
    }

    [Fact]
    public void MaxRecoveryExecutionMinutesUnder360CountsAs360()
    {
        foreach (var configured in new[] { 359, 0, -5 })
        {
            var settings = FeedSettings.From(new TestFeedConfiguration { MaxRecoveryExecutionMinutes = configured });
            Assert.Equal(360, settings.MaxRecoveryExecutionMinutes);
            Assert.Equal(360, settings.MaxRecoveryTime.TotalMinutes);
            Assert.Equal(configured, settings.RaisedMaxRecoveryExecutionMinutes);
        }

        var atTheEdge = FeedSettings.From(new TestFeedConfiguration { MaxRecoveryExecutionMinutes = 360 });
        Assert.Equal(360, atTheEdge.MaxRecoveryExecutionMinutes);
        Assert.Null(atTheEdge.RaisedMaxRecoveryExecutionMinutes);
        var longer = FeedSettings.From(new TestFeedConfiguration { MaxRecoveryExecutionMinutes = 720 });
        Assert.Equal(720, longer.MaxRecoveryExecutionMinutes);
        Assert.Null(longer.RaisedMaxRecoveryExecutionMinutes);

        var built = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetMaxRecoveryExecutionMinutes(100)
            .Build();
        Assert.Equal(100, built.MaxRecoveryExecutionMinutes);
        var builtSettings = FeedSettings.From(built);
        Assert.Equal(360, builtSettings.MaxRecoveryExecutionMinutes);
        Assert.Equal(100, builtSettings.RaisedMaxRecoveryExecutionMinutes);
    }

    [Fact]
    public void MaxInactivitySecondsOfTenOrLessIsRefusedWithTheJavaText()
    {
        foreach (var seconds in new[] { 10, 0, -1 })
        {
            var exception = Assert.Throws<ArgumentException>(() =>
                FeedSettings.From(new TestFeedConfiguration { MaxInactivitySeconds = seconds }));
            Assert.Contains("maximum inactivity must be more than the 10 seconds between a producer's alives",
                exception.Message);
            Assert.Contains($"was {seconds.ToString(CultureInfo.InvariantCulture)}", exception.Message);
        }

        var builder = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
            .SetMaxInactivitySeconds(10);
        Assert.Throws<ArgumentException>(() => builder.Build());
        Assert.Equal(20, builder.SetMaxInactivitySeconds(20).Build().MaxInactivitySeconds);
    }

    [Fact]
    public void InitialSnapshotTimeInMinutesNegativeIsRefusedAndZeroIsNull()
    {
        var negative = Assert.Throws<ArgumentException>(() =>
            FeedSettings.From(new TestFeedConfiguration { InitialSnapshotTimeInMinutes = -1 }));
        Assert.Contains("negative", negative.Message);
        Assert.Contains("-1", negative.Message);
        Assert.Null(FeedSettings.From(new TestFeedConfiguration { InitialSnapshotTimeInMinutes = 0 })
            .InitialSnapshotInterval);
        Assert.Equal(TimeSpan.FromMinutes(30),
            FeedSettings.From(new TestFeedConfiguration { InitialSnapshotTimeInMinutes = 30 })
                .InitialSnapshotInterval);
        var builder = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
            .SetInitialSnapshotTimeInMinutes(-1);
        Assert.Throws<ArgumentException>(() => builder.Build());
        Assert.Equal(0, builder.SetInitialSnapshotTimeInMinutes(0).Build().InitialSnapshotTimeInMinutes);
    }

    [Fact]
    public void HttpClientTimeoutIsTenToSixtyOnBuildAndPositiveInSettings()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().SetHttpClientTimeout(9).Build());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().SetHttpClientTimeout(61).Build());
        Assert.Equal(TimeSpan.FromSeconds(10), FeedSettings.From(new TestFeedConfiguration { HttpClientTimeout = 10 })
            .HttpClientTimeout);
        Assert.Equal(TimeSpan.FromSeconds(60), FeedSettings.From(new TestFeedConfiguration { HttpClientTimeout = 60 })
            .HttpClientTimeout);
        Assert.Equal(10, Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
            .SetHttpClientTimeout(10).Build().HttpClientTimeout);
        Assert.Equal(60, Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
            .SetHttpClientTimeout(60).Build().HttpClientTimeout);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FeedSettings.From(new TestFeedConfiguration { HttpClientTimeout = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FeedSettings.From(new TestFeedConfiguration { HttpClientTimeout = -1 }));
        Assert.Equal(TimeSpan.FromSeconds(1), FeedSettings.From(new TestFeedConfiguration { HttpClientTimeout = 1 })
            .HttpClientTimeout);
        Assert.Equal(TimeSpan.FromSeconds(100),
            FeedSettings.From(new TestFeedConfiguration { HttpClientTimeout = 100 }).HttpClientTimeout);
    }

    [Fact]
    public void NegativeNodeIdIsRefused()
    {
        Assert.Throws<ArgumentException>(() =>
            FeedSettings.From(new TestFeedConfiguration { NodeId = -1 }));
        var builder = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().SetNodeId(-1);
        Assert.Throws<ArgumentException>(() => builder.Build());
        Assert.Equal(0, FeedSettings.From(new TestFeedConfiguration { NodeId = 0 }).NodeId);
        Assert.Equal(0, builder.SetNodeId(0).Build().NodeId);
    }

    [Fact]
    public void ForeignConfigurationNeedsLocaleHostAndApiHost()
    {
        Assert.Throws<ArgumentException>(() =>
            FeedSettings.From(new TestFeedConfiguration { DefaultLocale = null! }));
        Assert.Throws<ArgumentException>(() =>
            FeedSettings.From(new TestFeedConfiguration { Host = null! }));
        Assert.Throws<ArgumentException>(() =>
            FeedSettings.From(new TestFeedConfiguration { ApiHost = null! }));
    }

    [Fact]
    public void DefaultLocaleMustNameALanguage()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            FeedSettings.From(new TestFeedConfiguration { DefaultLocale = CultureInfo.InvariantCulture }));
        Assert.Contains("Default locale must name a language", exception.Message);
        Assert.Equal("configuration", exception.ParamName);
    }

    [Fact]
    public void ForeignConfigurationKeepsHostApiHostPortAndBothTlsFlags()
    {
        var first = new TestFeedConfiguration
        {
            AccessToken = "token",
            DefaultLocale = CultureInfo.GetCultureInfo("de"),
            ExceptionHandlingStrategy = ExceptionHandlingStrategy.CATCH,
            Host = "broker.example",
            ApiHost = "api.example",
            Port = 5671,
            UseSsl = false,
            UseApiSsl = true,
            NodeId = 7,
            HttpClientTimeout = 45,
            MaxInactivitySeconds = 30,
            MaxRecoveryExecutionMinutes = 480,
            InitialSnapshotTimeInMinutes = 15
        };
        var firstSettings = FeedSettings.From(first);
        Assert.Equal("token", firstSettings.AccessToken);
        Assert.Equal(CultureInfo.GetCultureInfo("de"), firstSettings.DefaultLocale);
        Assert.Equal(ExceptionHandlingStrategy.CATCH, firstSettings.ExceptionHandlingStrategy);
        Assert.Equal("broker.example", firstSettings.Host);
        Assert.Equal("api.example", firstSettings.ApiHost);
        Assert.Equal(5671, firstSettings.Port);
        Assert.False(firstSettings.UseSsl);
        Assert.True(firstSettings.UseApiSsl);
        Assert.Equal(7, firstSettings.NodeId);
        Assert.Equal(TimeSpan.FromSeconds(45), firstSettings.HttpClientTimeout);
        Assert.Equal(30, firstSettings.MaxInactivitySeconds);
        Assert.Equal(480, firstSettings.MaxRecoveryExecutionMinutes);
        Assert.Null(firstSettings.RaisedMaxRecoveryExecutionMinutes);
        Assert.Equal(TimeSpan.FromMinutes(15), firstSettings.InitialSnapshotInterval);
        Assert.NotNull(firstSettings.Options);

        var second = new TestFeedConfiguration
        {
            Host = "broker.example",
            ApiHost = "api.example",
            Port = 5671,
            UseSsl = true,
            UseApiSsl = false
        };
        var secondSettings = FeedSettings.From(second);
        Assert.Equal("token", secondSettings.AccessToken);
        Assert.Equal(CultureInfo.GetCultureInfo("en"), secondSettings.DefaultLocale);
        Assert.Equal(ExceptionHandlingStrategy.THROW, secondSettings.ExceptionHandlingStrategy);
        Assert.Equal("broker.example", secondSettings.Host);
        Assert.Equal("api.example", secondSettings.ApiHost);
        Assert.Equal(5671, secondSettings.Port);
        Assert.True(secondSettings.UseSsl);
        Assert.False(secondSettings.UseApiSsl);
        Assert.Null(secondSettings.NodeId);
        Assert.Equal(TimeSpan.FromSeconds(30), secondSettings.HttpClientTimeout);
        Assert.Equal(20, secondSettings.MaxInactivitySeconds);
        Assert.Equal(360, secondSettings.MaxRecoveryExecutionMinutes);
        Assert.Null(secondSettings.RaisedMaxRecoveryExecutionMinutes);
        Assert.Null(secondSettings.InitialSnapshotInterval);
        Assert.NotNull(secondSettings.Options);
    }

    [Fact]
    public void StallLimitsAndTimelyAgeAreComputedAndCrossChecked()
    {
        var defaults = FeedSettings.From(new TestFeedOptionsConfiguration());
        Assert.Equal(TimeSpan.FromSeconds(90), defaults.Options.StartupTimeout);
        Assert.Equal(TimeSpan.FromSeconds(65), defaults.Options.CallbackStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(65), defaults.Options.QueueStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(10), defaults.Options.TimelyMessageAge);

        var callback = Assert.Throws<ArgumentException>(() =>
            FeedSettings.From(new TestFeedOptionsConfiguration
            {
                Options = new FeedOptions { CallbackStallLimit = TimeSpan.FromSeconds(65).Subtract(TimeSpan.FromTicks(1)) }
            }));
        Assert.Contains("callback stall limit must be at least 00:01:05", callback.Message);
        var queue = Assert.Throws<ArgumentException>(() =>
            FeedSettings.From(new TestFeedOptionsConfiguration
            {
                Options = new FeedOptions { QueueStallLimit = TimeSpan.FromSeconds(30) }
            }));
        Assert.Contains("queue stall limit must be at least 00:01:05", queue.Message);

        var margin32 = FeedSettings.From(new TestFeedOptionsConfiguration
        {
            Options = new FeedOptions
            {
                FutureStampMargin = TimeSpan.FromSeconds(32),
                TimelyMessageAge = TimeSpan.FromSeconds(16)
            }
        });
        Assert.Equal(TimeSpan.FromSeconds(16), margin32.Options.TimelyMessageAge);
        var margin10 = FeedSettings.From(new TestFeedOptionsConfiguration
        {
            Options = new FeedOptions
            {
                FutureStampMargin = TimeSpan.FromSeconds(10),
                TimelyMessageAge = TimeSpan.FromSeconds(5)
            }
        });
        Assert.Equal(TimeSpan.FromSeconds(5), margin10.Options.TimelyMessageAge);
        var overHalf = Assert.Throws<ArgumentException>(() =>
            FeedSettings.From(new TestFeedOptionsConfiguration
            {
                Options = new FeedOptions
                {
                    FutureStampMargin = TimeSpan.FromSeconds(10),
                    TimelyMessageAge = TimeSpan.FromSeconds(5).Add(TimeSpan.FromMilliseconds(1))
                }
            }));
        Assert.Contains("timely message age must be at most half the future stamp margin", overHalf.Message);
        var margin5 = FeedSettings.From(new TestFeedOptionsConfiguration
        {
            Options = new FeedOptions { FutureStampMargin = TimeSpan.FromSeconds(5) }
        });
        Assert.Equal(TimeSpan.FromMilliseconds(2_500), margin5.Options.TimelyMessageAge);
        var marginOneTick = Assert.Throws<ArgumentException>(() =>
            FeedSettings.From(new TestFeedOptionsConfiguration
            {
                Options = new FeedOptions { FutureStampMargin = TimeSpan.FromTicks(1) }
            }));
        Assert.Contains("at least 2 ticks", marginOneTick.Message);
    }

    [Fact]
    public void ForeignConfigurationWithoutOptionsGetsTheDefaultsAndNullOptionsIsRefused()
    {
        var settings = FeedSettings.From(new TestFeedConfiguration());
        Assert.Equal(200, settings.Options.AmqpPrefetch);
        Assert.Equal(1 << 20, settings.Options.MaxMessageSize);
        Assert.Equal(16, settings.Options.RestConcurrencyLimit);
        Assert.Equal(TimeSpan.FromSeconds(90), settings.Options.StartupTimeout);
        Assert.Equal(TimeSpan.FromSeconds(65), settings.Options.CallbackStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(10), settings.Options.TimelyMessageAge);
        Assert.Throws<ArgumentException>(() =>
            FeedSettings.From(new TestFeedOptionsConfiguration { Options = null! }));
    }

    [Fact]
    public void ToStringNeverHoldsTheToken()
    {
        const string token = "secret-token-123";
        var configuration = Feed.GetConfigurationBuilder().SetAccessToken(token).SelectProduction().Build();
        Assert.DoesNotContain(token, configuration.ToString());
        Assert.DoesNotContain(token, FeedSettings.From(configuration).ToString());
        Assert.DoesNotContain(token, FeedSettings.From(new TestFeedConfiguration { AccessToken = token }).ToString());
    }

    [Fact]
    public void BuildCallsFeedSettingsSoWrongValuesShowThere()
    {
        Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().SetMaxInactivitySeconds(10)
                .Build());
        Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().SetNodeId(-1).Build());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().SetHttpClientTimeout(9).Build());
        Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
                .SetOptions(o => o with { CallbackStallLimit = TimeSpan.FromSeconds(30) }).Build());
        Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
                .SetOptions(o => o with { TimelyMessageAge = TimeSpan.FromSeconds(16) }).Build());
        Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
                .SetInitialSnapshotTimeInMinutes(-1).Build());
    }
}
