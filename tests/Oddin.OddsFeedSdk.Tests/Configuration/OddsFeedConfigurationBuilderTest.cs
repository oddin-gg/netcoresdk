using System.Globalization;
using Oddin.OddsFeedSdk.Configuration;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Configuration;

/// <summary>The builder keeps 0.0.x's hosts and defaults.</summary>
public class OddsFeedConfigurationBuilderTest
{
    private const string InvalidTokenMessage =
        "the access token must be one or more visible ASCII characters, without a space, a line break or any other control or non-ASCII character";

    [Fact]
    public void EachEnvironmentHasItsHostsInEachRegion()
    {
        AssertEnvironment(
            new Environment("mq.oddin.gg", "api-mq.oddin.gg", 5672),
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().Build());
        AssertEnvironment(
            new Environment("mq.ap-southeast-1.oddin.gg", "api-mq.ap-southeast-1.oddin.gg", 5672),
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction(Region.AP_SOUTHEAST_1).Build());
        AssertEnvironment(
            new Environment("mq.integration.oddin.gg", "api-mq.integration.oddin.gg", 5672),
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectIntegration().Build());
        AssertEnvironment(
            new Environment("mq.integration.ap-southeast-1.oddin.gg",
                "api-mq.integration.ap-southeast-1.oddin.gg", 5672),
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectIntegration(Region.AP_SOUTHEAST_1).Build());
        AssertEnvironment(
            new Environment("mq-test.integration.oddin.dev", "api-mq-test.integration.oddin.dev", 5672),
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectTest().Build());
        AssertEnvironment(
            new Environment("mq-test.integration.ap-southeast-1.oddin.dev",
                "api-mq-test.integration.ap-southeast-1.oddin.dev", 5672),
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectTest(Region.AP_SOUTHEAST_1).Build());
        AssertEnvironment(
            new Environment("mq.local", "api.local", 5671),
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectEnvironment("mq.local", "api.local", 5671)
                .Build());
    }

    [Fact]
    public void WhatIsNotSetHasTheZeroZeroXDefault()
    {
        var configuration = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().Build();
        Assert.Equal("token", configuration.AccessToken);
        Assert.Equal(CultureInfo.GetCultureInfo("en"), configuration.DefaultLocale);
        Assert.Equal(20, configuration.MaxInactivitySeconds);
        Assert.Equal(360, configuration.MaxRecoveryExecutionMinutes);
        Assert.Null(configuration.NodeId);
        Assert.Equal(ExceptionHandlingStrategy.CATCH, configuration.ExceptionHandlingStrategy);
        Assert.Equal(0, configuration.InitialSnapshotTimeInMinutes);
        var options = ((IFeedOptionsConfiguration)configuration).Options;
        Assert.Equal(10_000L, options.MaxMatchCacheSize);
        Assert.Equal(10_000L, options.MaxFixtureCacheSize);
        Assert.Equal(20_000L, options.MaxCompetitorCacheSize);
        Assert.Equal(50_000L, options.MaxPlayerCacheSize);
    }

    [Fact]
    public void WhatIsSetIsWhatTheConfigurationHolds()
    {
        var configuration = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectIntegration()
            .SetNodeId(7)
            .SetExceptionHandlingStrategy(ExceptionHandlingStrategy.THROW)
            .SetInitialSnapshotTimeInMinutes(120)
            .SetOptions(o => o with
            {
                MaxMatchCacheSize = 1,
                MaxFixtureCacheSize = 2,
                MaxCompetitorCacheSize = 3,
                MaxPlayerCacheSize = 4
            })
            .Build();
        Assert.Equal(7, configuration.NodeId);
        Assert.Equal(ExceptionHandlingStrategy.THROW, configuration.ExceptionHandlingStrategy);
        Assert.Equal(120, configuration.InitialSnapshotTimeInMinutes);
        var options = ((IFeedOptionsConfiguration)configuration).Options;
        Assert.Equal(1, options.MaxMatchCacheSize);
        Assert.Equal(2, options.MaxFixtureCacheSize);
        Assert.Equal(3, options.MaxCompetitorCacheSize);
        Assert.Equal(4, options.MaxPlayerCacheSize);
    }

    [Fact]
    public void TheApiLimitsNewInOneZeroHaveTheirDefaults()
    {
        var configuration = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().Build();
        Assert.Equal(30, configuration.HttpClientTimeout);
        var settings = FeedSettings.From(configuration);
        Assert.Equal(TimeSpan.FromSeconds(30), settings.HttpClientTimeout);
        Assert.Equal(16, settings.Options.RestConcurrencyLimit);
        Assert.Equal(TimeSpan.FromSeconds(90), settings.Options.StartupTimeout);

        var defaults = new FeedOptions();
        Assert.Equal(200, defaults.AmqpPrefetch);
        Assert.Equal(1 << 20, defaults.MaxMessageSize);
        var fromDefaults = FeedSettings.From(new TestFeedOptionsConfiguration { Options = defaults });
        Assert.Equal(TimeSpan.FromSeconds(30), fromDefaults.HttpClientTimeout);
        Assert.Equal(TimeSpan.FromSeconds(90), fromDefaults.Options.StartupTimeout);
        Assert.Equal(200, fromDefaults.Options.AmqpPrefetch);
        Assert.Equal(1 << 20, fromDefaults.Options.MaxMessageSize);
    }

    [Fact]
    public void TheStartupTimeoutFollowsTheHttpTimeoutUnlessItIsSet()
    {
        var configuration = new TestFeedOptionsConfiguration
        {
            HttpClientTimeout = 5,
            Options = new FeedOptions { RestConcurrencyLimit = 4 }
        };
        var settings = FeedSettings.From(configuration);
        Assert.Equal(TimeSpan.FromSeconds(15), settings.Options.StartupTimeout);
        Assert.Equal(4, settings.Options.RestConcurrencyLimit);
        var explicitStartup = FeedSettings.From(new TestFeedOptionsConfiguration
        {
            HttpClientTimeout = 5,
            Options = new FeedOptions { RestConcurrencyLimit = 4, StartupTimeout = TimeSpan.FromMinutes(2) }
        });
        Assert.Equal(TimeSpan.FromMinutes(2), explicitStartup.Options.StartupTimeout);
    }

    [Fact]
    public void ThePrefetchAndTheMessageSizeHaveTheirDefaultsAndBounds()
    {
        var defaults = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().Build();
        var defaultOptions = ((IFeedOptionsConfiguration)defaults).Options;
        Assert.Equal(200, defaultOptions.AmqpPrefetch);
        Assert.Equal(1 << 20, defaultOptions.MaxMessageSize);
        var set = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetOptions(o => o with { AmqpPrefetch = 10_000, MaxMessageSize = 4096 })
            .Build();
        var setOptions = ((IFeedOptionsConfiguration)set).Options;
        Assert.Equal(10_000, setOptions.AmqpPrefetch);
        Assert.Equal(4096, setOptions.MaxMessageSize);
        Assert.NotNull(Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
            .SetOptions(o => o with { AmqpPrefetch = 1 }));
        var prefetch = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { AmqpPrefetch = 0 });
        Assert.Contains("1 to 10000", prefetch.Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => new FeedOptions { AmqpPrefetch = 10_001 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new FeedOptions { MaxMessageSize = 0 });
    }

    [Fact]
    public void TheApiLimitsMustBePositive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().SetHttpClientTimeout(0).Build());
        var startup = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { StartupTimeout = TimeSpan.Zero });
        Assert.Contains("startup timeout", startup.Message);
        var concurrency = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { RestConcurrencyLimit = 0 });
        Assert.Contains("at least 1", concurrency.Message);
    }

    [Fact]
    public void TheRecoveryAndFeedOptionsHaveTodaysNumbersUnlessSet()
    {
        var defaults = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().Build();
        Assert.Equal(20, defaults.MaxInactivitySeconds);
        Assert.Equal(360, defaults.MaxRecoveryExecutionMinutes);
        var options = ((IFeedOptionsConfiguration)defaults).Options;
        Assert.Equal(TimeSpan.FromSeconds(5), options.ShutdownTimeout);
        Assert.Equal(TimeSpan.FromMinutes(2), options.StaleMessageLimit);
        Assert.Equal(TimeSpan.FromMinutes(1), options.StaleMessageWindow);
        Assert.Equal("oddinfeed", options.ExchangeName);
        Assert.Equal("oddinreplay", options.ReplayExchangeName);
        Assert.False(options.ApiCallLogging);

        var defaultsAgain = new FeedOptions();
        Assert.Equal(TimeSpan.FromSeconds(5), defaultsAgain.ShutdownTimeout);
        Assert.Equal(TimeSpan.FromMinutes(2), defaultsAgain.StaleMessageLimit);
        Assert.Equal(TimeSpan.FromMinutes(1), defaultsAgain.StaleMessageWindow);
        Assert.Equal("oddinfeed", defaultsAgain.ExchangeName);
        Assert.Equal("oddinreplay", defaultsAgain.ReplayExchangeName);
        Assert.False(defaultsAgain.ApiCallLogging);
    }

    [Fact]
    public void TheRecoveryAndFeedOptionsAreCarriedToTheConfiguration()
    {
        var configuration = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetMaxInactivitySeconds(11)
            .SetMaxRecoveryExecutionMinutes(360)
            .SetMaxRecoveryExecutionMinutes(720)
            .SetOptions(o => o with
            {
                ShutdownTimeout = TimeSpan.FromMilliseconds(1),
                StaleMessageLimit = TimeSpan.FromSeconds(10).Add(TimeSpan.FromMilliseconds(1)),
                StaleMessageWindow = TimeSpan.FromDays(1),
                ExchangeName = "feed.of.mine",
                ReplayExchangeName = new string('x', 255),
                ApiCallLogging = true
            })
            .Build();
        Assert.Equal(11, configuration.MaxInactivitySeconds);
        Assert.Equal(720, configuration.MaxRecoveryExecutionMinutes);
        var options = ((IFeedOptionsConfiguration)configuration).Options;
        Assert.Equal(TimeSpan.FromMilliseconds(1), options.ShutdownTimeout);
        Assert.Equal(TimeSpan.FromSeconds(10).Add(TimeSpan.FromMilliseconds(1)), options.StaleMessageLimit);
        Assert.Equal(TimeSpan.FromDays(1), options.StaleMessageWindow);
        Assert.Equal("feed.of.mine", options.ExchangeName);
        Assert.Equal(new string('x', 255), options.ReplayExchangeName);
        Assert.True(options.ApiCallLogging);
        var atTheOtherEdges = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetOptions(o => o with
            {
                ShutdownTimeout = TimeSpan.FromHours(1),
                StaleMessageLimit = TimeSpan.FromDays(1),
                StaleMessageWindow = TimeSpan.FromSeconds(1)
            })
            .Build();
        var edgeOptions = ((IFeedOptionsConfiguration)atTheOtherEdges).Options;
        Assert.Equal(TimeSpan.FromHours(1), edgeOptions.ShutdownTimeout);
        Assert.Equal(TimeSpan.FromDays(1), edgeOptions.StaleMessageLimit);
        Assert.Equal(TimeSpan.FromSeconds(1), edgeOptions.StaleMessageWindow);
    }

    /// <summary>0.0.x had none of these setters; each refuses what the feed could not work with.</summary>
    [Fact]
    public void EachRecoveryAndFeedOptionRefusesWhatTheFeedCannotWorkWithAndKeepsItsValue()
    {
        static void Refused<TException>(Action call, string message)
            where TException : Exception
        {
            var exception = Assert.Throws<TException>(call);
            Assert.Contains(message, exception.Message);
        }

        var builder = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction();
        Refused<ArgumentException>(() => builder.SetMaxInactivitySeconds(10).Build(), "more than the 10 seconds");
        Refused<ArgumentException>(() => builder.SetMaxInactivitySeconds(-1).Build(), "more than the 10 seconds");
        builder.SetMaxInactivitySeconds(20);
        var raised = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
            .SetMaxRecoveryExecutionMinutes(359).Build();
        Assert.Equal(360, FeedSettings.From(raised).MaxRecoveryExecutionMinutes);
        Assert.Equal(359, FeedSettings.From(raised).RaisedMaxRecoveryExecutionMinutes);
        Assert.Equal(359, raised.MaxRecoveryExecutionMinutes);
        var raisedZero = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction()
            .SetMaxRecoveryExecutionMinutes(0).Build();
        Assert.Equal(360, FeedSettings.From(raisedZero).MaxRecoveryExecutionMinutes);
        Assert.Equal(0, FeedSettings.From(raisedZero).RaisedMaxRecoveryExecutionMinutes);

        Refused<ArgumentOutOfRangeException>(() =>
            builder.SetOptions(o => o with { ShutdownTimeout = TimeSpan.Zero }), "shutdown timeout must be positive");
        Refused<ArgumentOutOfRangeException>(() =>
            builder.SetOptions(o => o with { ShutdownTimeout = TimeSpan.FromSeconds(-5) }), "must be positive");
        Refused<ArgumentOutOfRangeException>(() =>
            builder.SetOptions(o => o with
            {
                ShutdownTimeout = TimeSpan.FromHours(1).Add(TimeSpan.FromTicks(1))
            }), "shutdown timeout must be at most");
        Refused<ArgumentOutOfRangeException>(() =>
                builder.SetOptions(o => o with { StaleMessageLimit = TimeSpan.Zero }),
            "stale-message limit must be more than the 10 seconds between a producer's alives");
        Refused<ArgumentOutOfRangeException>(() =>
                builder.SetOptions(o => o with { StaleMessageLimit = TimeSpan.FromSeconds(10) }),
            "stale-message limit must be more than the 10 seconds");
        Refused<ArgumentOutOfRangeException>(() =>
                builder.SetOptions(o => o with
                {
                    StaleMessageLimit = TimeSpan.FromDays(1).Add(TimeSpan.FromMilliseconds(1))
                }),
            "stale-message limit must be at most");
        Refused<ArgumentOutOfRangeException>(() =>
                builder.SetOptions(o => o with { StaleMessageWindow = TimeSpan.FromMilliseconds(-1) }),
            "stale-message window must be at least the recovery's tick of");
        Refused<ArgumentOutOfRangeException>(() =>
                builder.SetOptions(o => o with { StaleMessageWindow = TimeSpan.FromMilliseconds(999) }),
            "stale-message window must be at least the recovery's tick of");
        Refused<ArgumentOutOfRangeException>(() =>
                builder.SetOptions(o => o with { StaleMessageWindow = TimeSpan.FromDays(2) }),
            "stale-message window must be at most");
        Refused<ArgumentException>(() =>
            builder.SetOptions(o => o with { ExchangeName = "" }), "exchange name must not be blank");
        Refused<ArgumentException>(() =>
            builder.SetOptions(o => o with { ExchangeName = " \t" }), "exchange name must not be blank");
        Refused<ArgumentException>(() =>
            builder.SetOptions(o => o with { ExchangeName = new string('x', 256) }), "255 bytes in UTF-8");
        Refused<ArgumentException>(() =>
            builder.SetOptions(o => o with { ReplayExchangeName = new string('é', 128) }), "255 bytes in UTF-8");
        Refused<ArgumentException>(() =>
            builder.SetOptions(o => o with { ReplayExchangeName = "" }), "replay exchange name must not be blank");

        var configuration = builder.Build();
        Assert.Equal(20, configuration.MaxInactivitySeconds);
        Assert.Equal(360, configuration.MaxRecoveryExecutionMinutes);
        var options = ((IFeedOptionsConfiguration)configuration).Options;
        Assert.Equal(TimeSpan.FromSeconds(5), options.ShutdownTimeout);
        Assert.Equal(TimeSpan.FromMinutes(2), options.StaleMessageLimit);
        Assert.Equal(TimeSpan.FromMinutes(1), options.StaleMessageWindow);
        Assert.Equal("oddinfeed", options.ExchangeName);
        Assert.Equal("oddinreplay", options.ReplayExchangeName);
    }

    [Fact]
    public void TheHealthOptionsHaveTodaysNumbersUnlessSet()
    {
        var defaults = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().Build();
        var settings = FeedSettings.From(defaults);
        Assert.Equal(TimeSpan.FromHours(1), settings.Options.CatalogStaleLimit);
        Assert.Equal(TimeSpan.FromSeconds(65), settings.Options.CallbackStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(65), settings.Options.QueueStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(5), settings.Options.WatchdogInterval);
        Assert.Equal(TimeSpan.FromSeconds(60), settings.Options.ConnectionDownLimit);

        var fromDefaults = FeedSettings.From(new TestFeedOptionsConfiguration());
        Assert.Equal(TimeSpan.FromHours(1), fromDefaults.Options.CatalogStaleLimit);
        Assert.Equal(TimeSpan.FromSeconds(65), fromDefaults.Options.CallbackStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(65), fromDefaults.Options.QueueStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(5), fromDefaults.Options.WatchdogInterval);
        Assert.Equal(TimeSpan.FromSeconds(60), fromDefaults.Options.ConnectionDownLimit);
    }

    /// <summary>
    /// A getter in a callback waits for the API twice at most, each time the HTTP timeout and a second,
    /// and a second more: the stall limits stay 2 s above that, 30 s at least unless set.
    /// </summary>
    [Fact]
    public void TheStallLimitsFollowTheHttpTimeoutUnlessSet()
    {
        var cases = new (int HttpTimeoutSeconds, TimeSpan Limit)[]
        {
            (1, TimeSpan.FromSeconds(30)),
            (5, TimeSpan.FromSeconds(30)),
            (12, TimeSpan.FromSeconds(30)),
            (13, TimeSpan.FromSeconds(31)),
            (30, TimeSpan.FromSeconds(65)),
            (120, TimeSpan.FromSeconds(245))
        };
        foreach (var each in cases)
        {
            var settings = FeedSettings.From(new TestFeedOptionsConfiguration
            {
                HttpClientTimeout = each.HttpTimeoutSeconds
            });
            Assert.Equal(each.Limit, settings.Options.CallbackStallLimit);
            Assert.Equal(each.Limit, settings.Options.QueueStallLimit);
        }
    }

    [Fact]
    public void TheHealthOptionsAreCarriedToTheConfiguration()
    {
        var configuration = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetOptions(o => o with
            {
                CatalogStaleLimit = TimeSpan.FromMinutes(10),
                CallbackStallLimit = TimeSpan.FromSeconds(65),
                QueueStallLimit = TimeSpan.FromDays(1),
                WatchdogInterval = TimeSpan.FromSeconds(1),
                ConnectionDownLimit = TimeSpan.FromMilliseconds(1)
            })
            .Build();
        var options = ((IFeedOptionsConfiguration)configuration).Options;
        Assert.Equal(TimeSpan.FromMinutes(10), options.CatalogStaleLimit);
        Assert.Equal(TimeSpan.FromSeconds(65), options.CallbackStallLimit);
        Assert.Equal(TimeSpan.FromDays(1), options.QueueStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(1), options.WatchdogInterval);
        Assert.Equal(TimeSpan.FromMilliseconds(1), options.ConnectionDownLimit);

        var withAShortTimeout = FeedSettings.From(new TestFeedOptionsConfiguration
        {
            HttpClientTimeout = 5,
            Options = new FeedOptions
            {
                CallbackStallLimit = TimeSpan.FromSeconds(15),
                QueueStallLimit = TimeSpan.FromSeconds(20),
                WatchdogInterval = TimeSpan.FromMinutes(1)
            }
        });
        Assert.Equal(TimeSpan.FromSeconds(15), withAShortTimeout.Options.CallbackStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(20), withAShortTimeout.Options.QueueStallLimit);
        Assert.Equal(TimeSpan.FromMinutes(1), withAShortTimeout.Options.WatchdogInterval);
    }

    /// <summary>Each refuses what would call a slow API a stall, or what the feed's watch could not work with.</summary>
    [Fact]
    public void EachHealthOptionRefusesWhatTheWatchCannotWorkWith()
    {
        var catalogZero = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { CatalogStaleLimit = TimeSpan.Zero });
        Assert.Contains("catalog stale limit must be positive", catalogZero.Message);
        var catalogTooLong = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { CatalogStaleLimit = TimeSpan.FromDays(1).Add(TimeSpan.FromTicks(1)) });
        Assert.Contains("catalog stale limit must be at most", catalogTooLong.Message);
        var callbackNegative = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { CallbackStallLimit = TimeSpan.FromSeconds(-1) });
        Assert.Contains("callback stall limit must be positive", callbackNegative.Message);
        var callbackTooLong = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { CallbackStallLimit = TimeSpan.FromDays(2) });
        Assert.Contains("callback stall limit must be at most", callbackTooLong.Message);
        var queueZero = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { QueueStallLimit = TimeSpan.Zero });
        Assert.Contains("queue stall limit must be positive", queueZero.Message);
        var queueTooLong = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { QueueStallLimit = TimeSpan.FromDays(1).Add(TimeSpan.FromMilliseconds(1)) });
        Assert.Contains("queue stall limit must be at most", queueTooLong.Message);
        var watchdogShort = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { WatchdogInterval = TimeSpan.FromMilliseconds(999) });
        Assert.Contains("watchdog interval must be", watchdogShort.Message);
        var watchdogLong = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { WatchdogInterval = TimeSpan.FromSeconds(61) });
        Assert.Contains("watchdog interval must be", watchdogLong.Message);
        var connectionZero = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { ConnectionDownLimit = TimeSpan.Zero });
        Assert.Contains("connection down limit must be positive", connectionZero.Message);
        var connectionLong = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { ConnectionDownLimit = TimeSpan.FromDays(3) });
        Assert.Contains("connection down limit must be at most", connectionLong.Message);

        var configuration = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().Build();
        var settings = FeedSettings.From(configuration);
        Assert.Equal(TimeSpan.FromHours(1), settings.Options.CatalogStaleLimit);
        Assert.Equal(TimeSpan.FromSeconds(65), settings.Options.CallbackStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(65), settings.Options.QueueStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(5), settings.Options.WatchdogInterval);
        Assert.Equal(TimeSpan.FromSeconds(60), settings.Options.ConnectionDownLimit);
    }

    /// <summary>Checked once every value is in, so the order the setters are called in does not matter.</summary>
    [Fact]
    public void AStallLimitUnderTheSdksOwnWaitsForTheApiIsRefusedByBuild()
    {
        Assert.Equal(TimeSpan.FromSeconds(65), FeedSettings.From(Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetOptions(o => o with
            {
                CallbackStallLimit = TimeSpan.FromSeconds(65),
                QueueStallLimit = TimeSpan.FromSeconds(65)
            })
            .Build()).Options.CallbackStallLimit);
        var callback = Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder()
                .SetAccessToken("token")
                .SelectProduction()
                .SetOptions(o => o with
                {
                    CallbackStallLimit = TimeSpan.FromSeconds(65).Subtract(TimeSpan.FromTicks(1))
                })
                .Build());
        Assert.Contains("callback stall limit must be at least 00:01:05", callback.Message);
        Assert.Contains("an HTTP timeout of 00:00:30", callback.Message);
        var queue = Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder()
                .SetAccessToken("token")
                .SelectProduction()
                .SetOptions(o => o with { QueueStallLimit = TimeSpan.FromSeconds(30) })
                .Build());
        Assert.Contains("queue stall limit must be at least 00:01:05", queue.Message);
        var raisedHttpTimeout = Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder()
                .SetAccessToken("token")
                .SelectProduction()
                .SetOptions(o => o with { CallbackStallLimit = TimeSpan.FromSeconds(65) })
                .SetHttpClientTimeout(31)
                .Build());
        Assert.Contains("callback stall limit must be at least 00:01:07", raisedHttpTimeout.Message);
    }

    [Fact]
    public void TheLocalesAreEnglishAndNoneToPreloadAndTheEagerPreloadIsOffUnlessSet()
    {
        var defaults = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().Build();
        Assert.Equal(CultureInfo.GetCultureInfo("en"), defaults.DefaultLocale);
        var defaultOptions = ((IFeedOptionsConfiguration)defaults).Options;
        Assert.Empty(defaultOptions.PreloadLocales);
        Assert.False(defaultOptions.EagerEntityPreload);

        var french = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetDefaultLocale(CultureInfo.GetCultureInfo("fr"))
            .Build();
        Assert.Equal(CultureInfo.GetCultureInfo("fr"), french.DefaultLocale);
        var frenchOptions = ((IFeedOptionsConfiguration)french).Options;
        Assert.Empty(frenchOptions.PreloadLocales);
        Assert.False(frenchOptions.EagerEntityPreload);
    }

    [Fact]
    public void TheLocalesAndTheEagerPreloadAreCarriedToTheConfiguration()
    {
        var russian = CultureInfo.GetCultureInfo("ru");
        var asked = new List<CultureInfo> { russian, CultureInfo.GetCultureInfo("en"), russian };
        var configuration = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetDefaultLocale(CultureInfo.GetCultureInfo("de"))
            .SetOptions(o => o with { PreloadLocales = asked, EagerEntityPreload = true })
            .Build();
        asked.Clear();
        Assert.Equal(CultureInfo.GetCultureInfo("de"), configuration.DefaultLocale);
        var options = ((IFeedOptionsConfiguration)configuration).Options;
        Assert.Equal(new[] { russian, CultureInfo.GetCultureInfo("en") }, options.PreloadLocales);
        Assert.Throws<NotSupportedException>(() =>
            ((IList<CultureInfo>)options.PreloadLocales).Add(CultureInfo.GetCultureInfo("fr")));
        Assert.True(options.EagerEntityPreload);
        var cleared = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetOptions(o => o with { PreloadLocales = new[] { CultureInfo.GetCultureInfo("fr") } })
            .SetOptions(o => o with { PreloadLocales = Array.Empty<CultureInfo>() })
            .Build();
        Assert.Empty(((IFeedOptionsConfiguration)cleared).Options.PreloadLocales);
    }

    /// <summary>The caches keep each locale apart, as 0.0.x did: en_US and en are both kept, to load each.</summary>
    [Fact]
    public void EachPreloadLocaleIsKeptThoughTwoShareALanguage()
    {
        var us = CultureInfo.GetCultureInfo("en-US");
        var english = CultureInfo.GetCultureInfo("en");
        var german = CultureInfo.GetCultureInfo("de");
        var germany = CultureInfo.GetCultureInfo("de-DE");
        var configuration = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetOptions(o => o with { PreloadLocales = new[] { us, english, us, german, germany } })
            .Build();
        Assert.Equal(new[] { us, english, german, germany },
            ((IFeedOptionsConfiguration)configuration).Options.PreloadLocales);
    }

    [Fact]
    public void ANegativeInitialSnapshotTimeIsRefusedByBuild()
    {
        var builder = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetInitialSnapshotTimeInMinutes(-1);
        var negative = Assert.Throws<ArgumentException>(() => builder.Build());
        Assert.Contains("negative", negative.Message);
        Assert.Contains("-1", negative.Message);
        Assert.Equal(120, builder.SetInitialSnapshotTimeInMinutes(120).Build().InitialSnapshotTimeInMinutes);
    }

    [Fact]
    public void AnInitialSnapshotRecoveryIntervalOfZeroOrMoreBuilds()
    {
        var zero = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetInitialSnapshotTimeInMinutes(0)
            .Build();
        Assert.Equal(0, zero.InitialSnapshotTimeInMinutes);
        Assert.Null(FeedSettings.From(zero).InitialSnapshotInterval);
        var thirty = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetInitialSnapshotTimeInMinutes(30)
            .Build();
        Assert.Equal(30, thirty.InitialSnapshotTimeInMinutes);
        Assert.Equal(TimeSpan.FromMinutes(30), FeedSettings.From(thirty).InitialSnapshotInterval);
    }

    [Fact]
    public void ALocaleWithoutALanguageIsRefusedAndChangesNothing()
    {
        var builder = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetOptions(o => o with { PreloadLocales = new[] { CultureInfo.GetCultureInfo("fr") } });
        var rootDefault = Assert.Throws<ArgumentException>(() => builder.SetDefaultLocale(CultureInfo.InvariantCulture));
        Assert.StartsWith("locale must name a language, was \"\"", rootDefault.Message);
        var rootLocale = Assert.Throws<ArgumentException>(() =>
            builder.SetOptions(o => o with
            {
                PreloadLocales = new[] { CultureInfo.GetCultureInfo("de"), CultureInfo.InvariantCulture }
            }));
        Assert.Contains("locales must name a language", rootLocale.Message);
        Assert.Throws<ArgumentNullException>(() =>
            builder.SetOptions(o => o with
            {
                PreloadLocales = new CultureInfo[] { CultureInfo.GetCultureInfo("de"), null! }
            }));
        var configuration = builder.Build();
        Assert.Equal(CultureInfo.GetCultureInfo("en"), configuration.DefaultLocale);
        Assert.Equal(new[] { CultureInfo.GetCultureInfo("fr") },
            ((IFeedOptionsConfiguration)configuration).Options.PreloadLocales);
    }

    [Fact]
    public void AnAccessTokenAndAnEnvironmentAreRequired()
    {
        var missingToken = Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken(null!));
        Assert.Contains("access token", missingToken.Message, StringComparison.OrdinalIgnoreCase);
        var emptyToken = Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken(""));
        Assert.Contains("access token", emptyToken.Message, StringComparison.OrdinalIgnoreCase);
        var missingHost = Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectEnvironment(null!, "api.local", 5672).Build());
        Assert.Contains("Host", missingHost.Message);
    }

    /// <summary>
    /// A token the HTTP client would refuse as a header value, or that is no token at all: refused when
    /// it is set, without quoting it, and nothing is kept of it.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("tok en")]
    [InlineData(" token")]
    [InlineData("token ")]
    [InlineData("token\n")]
    [InlineData("token\r\n")]
    [InlineData("token\r")]
    [InlineData("token\t")]
    [InlineData("to\nken")]
    [InlineData("token\0")]
    [InlineData("token\u001f")]
    [InlineData("token\u007f")]
    [InlineData("token\u0080")]
    [InlineData("tokenĀ")]
    [InlineData("tokené")]
    [InlineData("token\uD83D\uDE00")]
    [InlineData("token\u00a0")]
    public void ATokenThatIsNotVisibleAsciiIsRefusedWithoutBeingQuoted(string token)
    {
        var tokenSetter = Feed.GetConfigurationBuilder();
        var environment = tokenSetter.SetAccessToken("kept");
        var exception = Assert.Throws<ArgumentException>(() => tokenSetter.SetAccessToken(token));
        if (token.Length == 0)
            Assert.StartsWith("Access Token cannot be a null or empty", exception.Message);
        else
            Assert.Equal(InvalidTokenMessage, exception.Message);
        Assert.Null(exception.InnerException);
        Assert.Equal("kept", environment.SelectProduction().Build().AccessToken);
    }

    /// <summary>The whole of visible ASCII, the ends of the range included, is a token, and is kept as it is.</summary>
    [Theory]
    [InlineData("token")]
    [InlineData("!")]
    [InlineData("~")]
    [InlineData("a-b_c.d~e=+/f:g;h")]
    [InlineData("0123456789ABCDEFabcdef")]
    [InlineData("dummy-secret-7Qx9")]
    public void ATokenOfVisibleAsciiIsKeptAsItIs(string token)
    {
        Assert.Equal(token,
            Feed.GetConfigurationBuilder().SetAccessToken(token).SelectProduction().Build().AccessToken);
    }

    /// <summary>A null argument is refused at the call, not later, and changes nothing.</summary>
    [Fact]
    public void ANullArgumentIsRefusedAtOnceAndChangesNothing()
    {
        var builder = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction();
        Assert.Throws<ArgumentException>(() => Feed.GetConfigurationBuilder().SetAccessToken(null!));
        Assert.Throws<ArgumentNullException>(() => builder.SetDefaultLocale(null!));
        Assert.Throws<ArgumentNullException>(() => builder.SetOptions(null!));
        Assert.Throws<ArgumentNullException>(() => new FeedOptions { ExchangeName = null! });
        Assert.Throws<ArgumentNullException>(() => new FeedOptions { ReplayExchangeName = null! });
        Assert.Throws<ArgumentNullException>(() => new FeedOptions { PreloadLocales = null! });
        Assert.Throws<ArgumentNullException>(() =>
            new FeedOptions { PreloadLocales = new CultureInfo[] { null! } });
        Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectEnvironment(null!, "api.local", 5671).Build());
        Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder().SetAccessToken("token").SelectEnvironment("mq.local", null!, 5671).Build());

        var configuration = builder.Build();
        Assert.Equal("token", configuration.AccessToken);
        Assert.Equal("mq.oddin.gg", configuration.Host);
        Assert.Equal("api-mq.oddin.gg", configuration.ApiHost);
        Assert.Equal(ExceptionHandlingStrategy.CATCH, configuration.ExceptionHandlingStrategy);
        Assert.Equal(0, configuration.InitialSnapshotTimeInMinutes);
        Assert.Equal(30, configuration.HttpClientTimeout);
    }

    [Fact]
    public void TheFutureStampMarginAndTheTimelyMessageAgeHaveTheirDefaultsAndBounds()
    {
        var defaults = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().Build();
        var defaultOptions = ((IFeedOptionsConfiguration)defaults).Options;
        Assert.Equal(TimeSpan.FromSeconds(30), defaultOptions.FutureStampMargin);
        Assert.Equal(TimeSpan.FromSeconds(10), defaultOptions.TimelyMessageAge);
        var defaultSettings = FeedSettings.From(defaults);
        Assert.Equal(TimeSpan.FromSeconds(30), defaultSettings.Options.FutureStampMargin);
        Assert.Equal(TimeSpan.FromSeconds(10), defaultSettings.Options.TimelyMessageAge);

        var fromDefaults = FeedSettings.From(new TestFeedOptionsConfiguration());
        Assert.Equal(TimeSpan.FromSeconds(30), fromDefaults.Options.FutureStampMargin);
        Assert.Equal(TimeSpan.FromSeconds(10), fromDefaults.Options.TimelyMessageAge);

        var set = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetOptions(o => o with
            {
                FutureStampMargin = TimeSpan.FromDays(1),
                TimelyMessageAge = TimeSpan.FromHours(12)
            })
            .Build();
        var setOptions = ((IFeedOptionsConfiguration)set).Options;
        Assert.Equal(TimeSpan.FromDays(1), setOptions.FutureStampMargin);
        Assert.Equal(TimeSpan.FromHours(12), setOptions.TimelyMessageAge);
        var smallest = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetOptions(o => o with
            {
                FutureStampMargin = TimeSpan.FromMilliseconds(2),
                TimelyMessageAge = TimeSpan.FromMilliseconds(1)
            })
            .Build();
        var smallestOptions = ((IFeedOptionsConfiguration)smallest).Options;
        Assert.Equal(TimeSpan.FromMilliseconds(2), smallestOptions.FutureStampMargin);
        Assert.Equal(TimeSpan.FromMilliseconds(1), smallestOptions.TimelyMessageAge);
    }

    [Fact]
    public void TheFutureStampMarginAndTheTimelyMessageAgeRefuseNonsenseAtBuildTime()
    {
        var marginZero = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { FutureStampMargin = TimeSpan.Zero });
        Assert.Contains("future stamp margin", marginZero.Message);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { FutureStampMargin = TimeSpan.FromSeconds(-1) });
        var marginTooLong = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { FutureStampMargin = TimeSpan.FromDays(1).Add(TimeSpan.FromMilliseconds(1)) });
        Assert.Contains("at most", marginTooLong.Message);
        var ageZero = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { TimelyMessageAge = TimeSpan.Zero });
        Assert.Contains("timely message age", ageZero.Message);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { TimelyMessageAge = TimeSpan.FromMilliseconds(-1) });
        Assert.Null(new FeedOptions { TimelyMessageAge = null }.TimelyMessageAge);

        var builder = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction();
        var overHalf = Assert.Throws<ArgumentException>(() =>
            builder.SetOptions(o => o with { TimelyMessageAge = TimeSpan.FromSeconds(16) }).Build());
        Assert.Contains("timely message age must be at most half the future stamp margin", overHalf.Message);
        Assert.Equal(TimeSpan.FromSeconds(16), FeedSettings.From(builder
            .SetOptions(o => o with { FutureStampMargin = TimeSpan.FromSeconds(32) })
            .Build()).Options.TimelyMessageAge);
        Assert.Equal(TimeSpan.FromSeconds(5), FeedSettings.From(Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetOptions(o => o with
            {
                FutureStampMargin = TimeSpan.FromSeconds(10),
                TimelyMessageAge = TimeSpan.FromSeconds(5)
            })
            .Build()).Options.TimelyMessageAge);
        var overHalfByOne = Assert.Throws<ArgumentException>(() =>
            Feed.GetConfigurationBuilder()
                .SetAccessToken("token")
                .SelectProduction()
                .SetOptions(o => o with
                {
                    FutureStampMargin = TimeSpan.FromSeconds(10),
                    TimelyMessageAge = TimeSpan.FromSeconds(5).Add(TimeSpan.FromMilliseconds(1))
                })
                .Build());
        Assert.Contains("at most half the future stamp margin", overHalfByOne.Message);
        Assert.Equal(TimeSpan.FromMilliseconds(2_500), FeedSettings.From(Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetOptions(o => o with { FutureStampMargin = TimeSpan.FromSeconds(5) })
            .Build()).Options.TimelyMessageAge);
    }

    [Fact]
    public void FeedSettingsFromABuiltConfigurationGivesTheSameOptions()
    {
        var defaults = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction().Build();
        var defaultOptions = ((IFeedOptionsConfiguration)defaults).Options;
        Assert.Equal(defaultOptions, FeedSettings.From(defaults).Options);

        var changed = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetHttpClientTimeout(45)
            .SetOptions(o => o with { FutureStampMargin = TimeSpan.FromSeconds(12) })
            .Build();
        var changedOptions = ((IFeedOptionsConfiguration)changed).Options;
        Assert.Equal(TimeSpan.FromSeconds(135), changedOptions.StartupTimeout);
        Assert.Equal(TimeSpan.FromSeconds(95), changedOptions.CallbackStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(95), changedOptions.QueueStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(6), changedOptions.TimelyMessageAge);
        Assert.Equal(changedOptions, FeedSettings.From(changed).Options);
    }

    [Fact]
    public void TheCompanionHandsOutTheSameBuilder()
    {
        Assert.IsType<TokenSetter>(Feed.GetConfigurationBuilder());
    }

    private static void AssertEnvironment(Environment expected, IFeedConfiguration configuration)
    {
        Assert.Equal(expected.Host, configuration.Host);
        Assert.Equal(expected.ApiHost, configuration.ApiHost);
        Assert.Equal(expected.Port, configuration.Port);
    }

    private sealed record Environment(string Host, string ApiHost, int Port);
}
