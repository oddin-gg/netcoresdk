using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Configuration;

public class FeedOptionsTest
{
    [Fact]
    public void CacheSizesUnderOneAreStoredAsOne()
    {
        var options = new FeedOptions
        {
            MaxMatchCacheSize = 0,
            MaxFixtureCacheSize = -5,
            MaxCompetitorCacheSize = 0,
            MaxPlayerCacheSize = -1
        };
        Assert.Equal(1, options.MaxMatchCacheSize);
        Assert.Equal(1, options.MaxFixtureCacheSize);
        Assert.Equal(1, options.MaxCompetitorCacheSize);
        Assert.Equal(1, options.MaxPlayerCacheSize);
    }

    [Fact]
    public void EachBoundNamesTheBoundAndTheValue()
    {
        var prefetch = Assert.Throws<ArgumentOutOfRangeException>(() => new FeedOptions { AmqpPrefetch = 0 });
        Assert.Contains("1 to 10000", prefetch.Message);
        Assert.Contains("was 0", prefetch.Message);
        var messageSize = Assert.Throws<ArgumentOutOfRangeException>(() => new FeedOptions { MaxMessageSize = 0 });
        Assert.Contains("at least 1 byte", messageSize.Message);
        Assert.Contains("was 0", messageSize.Message);
        var concurrency = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { RestConcurrencyLimit = 0 });
        Assert.Contains("at least 1", concurrency.Message);
        Assert.Contains("was 0", concurrency.Message);
        var shutdown = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { ShutdownTimeout = TimeSpan.Zero });
        Assert.Contains("shutdown timeout must be positive", shutdown.Message);
        Assert.Contains($"was {TimeSpan.Zero}", shutdown.Message);
        var shutdownLong = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { ShutdownTimeout = TimeSpan.FromHours(1).Add(TimeSpan.FromTicks(1)) });
        Assert.Contains("shutdown timeout must be at most", shutdownLong.Message);
        Assert.Contains($"was {TimeSpan.FromHours(1).Add(TimeSpan.FromTicks(1))}", shutdownLong.Message);
        var staleLimit = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { StaleMessageLimit = TimeSpan.FromSeconds(10) });
        Assert.Contains("more than the 10 seconds between a producer's alives", staleLimit.Message);
        Assert.Contains($"was {TimeSpan.FromSeconds(10)}", staleLimit.Message);
        var staleLimitLong = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { StaleMessageLimit = TimeSpan.FromDays(1).Add(TimeSpan.FromMilliseconds(1)) });
        Assert.Contains("stale-message limit must be at most", staleLimitLong.Message);
        Assert.Contains($"was {TimeSpan.FromDays(1).Add(TimeSpan.FromMilliseconds(1))}", staleLimitLong.Message);
        var staleWindow = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { StaleMessageWindow = TimeSpan.FromMilliseconds(999) });
        Assert.Contains("recovery's tick of 00:00:01", staleWindow.Message);
        Assert.Contains($"was {TimeSpan.FromMilliseconds(999)}", staleWindow.Message);
        var staleWindowLong = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { StaleMessageWindow = TimeSpan.FromDays(2) });
        Assert.Contains("stale-message window must be at most", staleWindowLong.Message);
        Assert.Contains($"was {TimeSpan.FromDays(2)}", staleWindowLong.Message);
        var catalog = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { CatalogStaleLimit = TimeSpan.Zero });
        Assert.Contains("catalog stale limit must be positive", catalog.Message);
        Assert.Contains($"was {TimeSpan.Zero}", catalog.Message);
        var callback = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { CallbackStallLimit = TimeSpan.FromDays(2) });
        Assert.Contains("callback stall limit must be at most", callback.Message);
        Assert.Contains($"was {TimeSpan.FromDays(2)}", callback.Message);
        var queue = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { QueueStallLimit = TimeSpan.Zero });
        Assert.Contains("queue stall limit must be positive", queue.Message);
        Assert.Contains($"was {TimeSpan.Zero}", queue.Message);
        var watchdog = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { WatchdogInterval = TimeSpan.FromSeconds(61) });
        Assert.Contains("watchdog interval must be 00:00:01 to 00:01:00", watchdog.Message);
        Assert.Contains($"was {TimeSpan.FromSeconds(61)}", watchdog.Message);
        var connection = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { ConnectionDownLimit = TimeSpan.FromDays(3) });
        Assert.Contains("connection down limit must be at most", connection.Message);
        Assert.Contains($"was {TimeSpan.FromDays(3)}", connection.Message);
        var margin = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { FutureStampMargin = TimeSpan.Zero });
        Assert.Contains("future stamp margin must be positive", margin.Message);
        Assert.Contains($"was {TimeSpan.Zero}", margin.Message);
        var age = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { TimelyMessageAge = TimeSpan.FromMilliseconds(-1) });
        Assert.Contains("timely message age must be positive", age.Message);
        Assert.Contains($"was {TimeSpan.FromMilliseconds(-1)}", age.Message);
        var startup = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FeedOptions { StartupTimeout = TimeSpan.FromSeconds(-1) });
        Assert.Contains("startup timeout must be positive", startup.Message);
        Assert.Contains($"was {TimeSpan.FromSeconds(-1)}", startup.Message);
    }

    [Fact]
    public void ExchangeNamesRefuseBlankAndLongNames()
    {
        var blank = Assert.Throws<ArgumentException>(() => new FeedOptions { ExchangeName = "" });
        Assert.Contains("exchange name must not be blank", blank.Message);
        Assert.Contains("was \"\"", blank.Message);
        var whitespace = Assert.Throws<ArgumentException>(() => new FeedOptions { ExchangeName = " \t" });
        Assert.Contains("exchange name must not be blank", whitespace.Message);
        var tooLong = Assert.Throws<ArgumentException>(() => new FeedOptions { ExchangeName = new string('x', 256) });
        Assert.Contains("255 bytes in UTF-8", tooLong.Message);
        Assert.Contains(new string('x', 256), tooLong.Message);
        var multibyte = Assert.Throws<ArgumentException>(() =>
            new FeedOptions { ReplayExchangeName = new string('é', 128) });
        Assert.Contains("replay exchange name must not be blank", multibyte.Message);
        Assert.Contains("255 bytes in UTF-8", multibyte.Message);
        Assert.Equal(new string('x', 255), new FeedOptions { ExchangeName = new string('x', 255) }.ExchangeName);
        Assert.Equal(new string('é', 127), new FeedOptions { ReplayExchangeName = new string('é', 127) }.ReplayExchangeName);
    }

    [Fact]
    public void NullArgumentsThrowArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new FeedOptions { ExchangeName = null! });
        Assert.Throws<ArgumentNullException>(() => new FeedOptions { ReplayExchangeName = null! });
        Assert.Throws<ArgumentNullException>(() => new FeedOptions { PreloadLocales = null! });
        Assert.Throws<ArgumentNullException>(() =>
            new FeedOptions { PreloadLocales = new CultureInfo[] { null! } });
    }

    [Fact]
    public void PreloadLocalesAreCopiedDeduplicatedAndImmutable()
    {
        var russian = CultureInfo.GetCultureInfo("ru");
        var english = CultureInfo.GetCultureInfo("en");
        var asked = new List<CultureInfo> { russian, english, russian };
        var options = new FeedOptions { PreloadLocales = asked };
        asked.Clear();
        Assert.Equal(new[] { russian, english }, options.PreloadLocales);
        Assert.IsNotType<List<CultureInfo>>(options.PreloadLocales);
        Assert.IsNotType<CultureInfo[]>(options.PreloadLocales);
        Assert.Throws<NotSupportedException>(() =>
            ((IList<CultureInfo>)options.PreloadLocales).Add(CultureInfo.GetCultureInfo("fr")));
        Assert.Throws<NotSupportedException>(() =>
            ((IList<CultureInfo>)options.PreloadLocales)[0] = CultureInfo.GetCultureInfo("fr"));
        Assert.Throws<NotSupportedException>(() =>
            ((System.Collections.IList)options.PreloadLocales).Add(CultureInfo.GetCultureInfo("fr")));
    }

    [Fact]
    public void PreloadLocalesMustNameALanguage()
    {
        var invariant = Assert.Throws<ArgumentException>(() =>
            new FeedOptions { PreloadLocales = new[] { CultureInfo.InvariantCulture } });
        Assert.Contains("locales must name a language", invariant.Message);
        Assert.Contains("was \"\"", invariant.Message);
    }

    [Fact]
    public void RecordEqualityComparesThePreloadLocaleContent()
    {
        var first = new FeedOptions
        {
            PreloadLocales = new[] { CultureInfo.GetCultureInfo("ru"), CultureInfo.GetCultureInfo("en") }
        };
        var same = new FeedOptions
        {
            PreloadLocales = new[] { CultureInfo.GetCultureInfo("ru"), CultureInfo.GetCultureInfo("en") }
        };
        var otherOrder = new FeedOptions
        {
            PreloadLocales = new[] { CultureInfo.GetCultureInfo("en"), CultureInfo.GetCultureInfo("ru") }
        };
        var otherProperty = same with { AmqpPrefetch = 201 };
        Assert.Equal(first, same);
        Assert.Equal(first.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(first, otherOrder);
        Assert.NotEqual(first, otherProperty);
        Assert.True(first == same);
        Assert.True(first != otherOrder);
    }

    [Fact]
    public void WithExpressionChangesOnlyTheGivenProperty()
    {
        var options = new FeedOptions { AmqpPrefetch = 300, ExchangeName = "mine" };
        var changed = options with { MaxMessageSize = 4096 };
        Assert.Equal(300, changed.AmqpPrefetch);
        Assert.Equal("mine", changed.ExchangeName);
        Assert.Equal(4096, changed.MaxMessageSize);
    }

    [Fact]
    public void BoundsAcceptTheEdges()
    {
        var lower = new FeedOptions
        {
            MaxMatchCacheSize = 1,
            RestConcurrencyLimit = 1,
            StartupTimeout = TimeSpan.FromTicks(1),
            AmqpPrefetch = 1,
            MaxMessageSize = 1,
            ShutdownTimeout = TimeSpan.FromHours(1),
            StaleMessageLimit = TimeSpan.FromSeconds(10).Add(TimeSpan.FromTicks(1)),
            StaleMessageWindow = TimeSpan.FromSeconds(1),
            CatalogStaleLimit = TimeSpan.FromDays(1),
            CallbackStallLimit = TimeSpan.FromDays(1),
            QueueStallLimit = TimeSpan.FromDays(1),
            WatchdogInterval = TimeSpan.FromSeconds(1),
            ConnectionDownLimit = TimeSpan.FromDays(1),
            FutureStampMargin = TimeSpan.FromDays(1),
            TimelyMessageAge = TimeSpan.FromTicks(1)
        };
        Assert.Equal(1, lower.MaxMatchCacheSize);
        Assert.Equal(1, lower.RestConcurrencyLimit);
        Assert.Equal(TimeSpan.FromTicks(1), lower.StartupTimeout);
        Assert.Equal(1, lower.AmqpPrefetch);
        Assert.Equal(1, lower.MaxMessageSize);
        Assert.Equal(TimeSpan.FromHours(1), lower.ShutdownTimeout);
        Assert.Equal(TimeSpan.FromSeconds(10).Add(TimeSpan.FromTicks(1)), lower.StaleMessageLimit);
        Assert.Equal(TimeSpan.FromSeconds(1), lower.StaleMessageWindow);
        Assert.Equal(TimeSpan.FromDays(1), lower.CatalogStaleLimit);
        Assert.Equal(TimeSpan.FromDays(1), lower.CallbackStallLimit);
        Assert.Equal(TimeSpan.FromDays(1), lower.QueueStallLimit);
        Assert.Equal(TimeSpan.FromSeconds(1), lower.WatchdogInterval);
        Assert.Equal(TimeSpan.FromDays(1), lower.ConnectionDownLimit);
        Assert.Equal(TimeSpan.FromDays(1), lower.FutureStampMargin);
        Assert.Equal(TimeSpan.FromTicks(1), lower.TimelyMessageAge);

        var upper = new FeedOptions
        {
            AmqpPrefetch = 10_000,
            StaleMessageLimit = TimeSpan.FromDays(1),
            StaleMessageWindow = TimeSpan.FromDays(1),
            WatchdogInterval = TimeSpan.FromMinutes(1)
        };
        Assert.Equal(10_000, upper.AmqpPrefetch);
        Assert.Equal(TimeSpan.FromDays(1), upper.StaleMessageLimit);
        Assert.Equal(TimeSpan.FromDays(1), upper.StaleMessageWindow);
        Assert.Equal(TimeSpan.FromMinutes(1), upper.WatchdogInterval);
        Assert.Throws<ArgumentOutOfRangeException>(() => new FeedOptions { CallbackStallLimit = TimeSpan.Zero });
    }

    [Fact]
    public void NullableDurationsMayBeNull()
    {
        var options = new FeedOptions
        {
            StartupTimeout = null,
            CallbackStallLimit = null,
            QueueStallLimit = null,
            TimelyMessageAge = null
        };
        Assert.Null(options.StartupTimeout);
        Assert.Null(options.CallbackStallLimit);
        Assert.Null(options.QueueStallLimit);
        Assert.Null(options.TimelyMessageAge);
    }

    [Fact]
    public void MessagingTrustedCertificatesDefaultToNullAndRefuseEmptyOrNullEntries()
    {
        Assert.Null(new FeedOptions().MessagingTrustedCertificates);
        Assert.Throws<ArgumentException>(() =>
            new FeedOptions { MessagingTrustedCertificates = Array.Empty<X509Certificate2>() });
        Assert.Throws<ArgumentNullException>(() =>
            new FeedOptions { MessagingTrustedCertificates = new X509Certificate2[] { null! } });
    }

    [Fact]
    public void MessagingTrustedCertificatesAreCopiedWithoutPrivateKeyAndImmutable()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var asked = new CertificateRequest("CN=own authority", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(
                new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.True(asked.HasPrivateKey);
        byte[] raw = asked.RawData;
        var input = new List<X509Certificate2> { asked };
        var options = new FeedOptions { MessagingTrustedCertificates = input };
        input.Clear();
        asked.Dispose();

        Assert.NotNull(options.MessagingTrustedCertificates);
        var copy = Assert.Single(options.MessagingTrustedCertificates!);
        Assert.False(copy.HasPrivateKey);
        Assert.Equal(raw, copy.RawData);
        Assert.IsNotType<List<X509Certificate2>>(options.MessagingTrustedCertificates);
        Assert.IsNotType<X509Certificate2[]>(options.MessagingTrustedCertificates);
        Assert.Throws<NotSupportedException>(() =>
            ((IList<X509Certificate2>)options.MessagingTrustedCertificates!).Add(asked));
        Assert.Throws<NotSupportedException>(() =>
            ((IList<X509Certificate2>)options.MessagingTrustedCertificates!)[0] = asked);

        var same = new FeedOptions
        {
            MessagingTrustedCertificates = options.MessagingTrustedCertificates
        };
        Assert.Equal(options, same);
        Assert.Equal(options.GetHashCode(), same.GetHashCode());
        copy.Dispose();
        Assert.Equal(options, same);
        Assert.Equal(options.GetHashCode(), same.GetHashCode());
        Assert.Equal(raw, Assert.Single(options.MessagingTrustedCertificateData!));
    }

    [Fact]
    public void RecordEqualityComparesTheTrustedCertificatesInOrder()
    {
        using var firstKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var secondKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var first = new CertificateRequest("CN=first", firstKey, HashAlgorithmName.SHA256)
            .CreateSelfSigned(
                new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using var second = new CertificateRequest("CN=second", secondKey, HashAlgorithmName.SHA256)
            .CreateSelfSigned(
                new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var firstOrder = new FeedOptions { MessagingTrustedCertificates = new[] { first, second } };
        var sameOrder = new FeedOptions { MessagingTrustedCertificates = new[] { first, second } };
        var otherOrder = new FeedOptions { MessagingTrustedCertificates = new[] { second, first } };
        var otherCert = new FeedOptions { MessagingTrustedCertificates = new[] { first } };
        Assert.Equal(firstOrder, sameOrder);
        Assert.Equal(firstOrder.GetHashCode(), sameOrder.GetHashCode());
        Assert.NotEqual(firstOrder, otherOrder);
        Assert.NotEqual(firstOrder, otherCert);
        Assert.Null(new FeedOptions().MessagingTrustedCertificates);
    }
}
