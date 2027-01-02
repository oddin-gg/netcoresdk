using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Tests.Configuration;
using RabbitMQ.Client;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

public class AmqpSettingsTest
{
    private static readonly DateTimeOffset Start = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1, 64L << 20)]
    [InlineData(1 << 20, 64L << 20)]
    [InlineData(64 << 20, 65L << 20)]
    [InlineData(100 << 20, 101L << 20)]
    [InlineData(127 << 20, 128L << 20)]
    [InlineData((127 << 20) + 1, 128L << 20)]
    [InlineData(int.MaxValue, 128L << 20)]
    public void TheInboundLimitIsClampedAtBothEnds(int maxMessageSize, long expected)
    {
        Assert.Equal((uint)expected, RabbitBrokerConnector.InboundMessageBodySize(maxMessageSize));
    }

    [Fact]
    public void TheLibraryFactoryTurnsOffRecoveryAndCarriesTheSettings()
    {
        var settings = new AmqpSettings(
            "mq.example.invalid",
            5671,
            "secret-token",
            "of-sdk-53-1",
            null,
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(45),
            100 << 20,
            57,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(8));
        var connector = new RabbitBrokerConnector(settings, NullLogger.Instance, new ManualTimeProvider(Start));
        ConnectionFactory factory = connector.CreateFactory(
            "/vhost",
            new SocketTracker(),
            new BrokerTls(settings.Host, null));

        Assert.False(factory.AutomaticRecoveryEnabled);
        Assert.False(factory.TopologyRecoveryEnabled);
        Assert.Equal((ushort)1, factory.ConsumerDispatchConcurrency);
        Assert.Equal((uint)(101L << 20), factory.MaxInboundMessageBodySize);
        Assert.Equal("of-sdk-53-1", factory.ClientProvidedName);
        Assert.Equal(TimeSpan.FromSeconds(10), factory.RequestedHeartbeat);
        Assert.Equal(TimeSpan.FromSeconds(45), factory.RequestedConnectionTimeout);
        Assert.Equal(TimeSpan.FromSeconds(45), factory.HandshakeContinuationTimeout);
        Assert.Equal(TimeSpan.FromSeconds(45), factory.ContinuationTimeout);
        Assert.True(factory.Ssl.Enabled);
        Assert.Equal("mq.example.invalid", factory.Ssl.ServerName);
        Assert.Equal("net", factory.ClientProperties["SDK"]);
        Assert.Equal(SdkVersion.Version, factory.ClientProperties["SDK_version"]);
    }

    [Fact]
    public void TheSettingsCarryTheFixedTimesAndTheFeedSettings()
    {
        var configuration = new TestFeedOptionsConfiguration
        {
            Host = "mq.example.invalid",
            Port = 5671,
            AccessToken = "secret-token",
            HttpClientTimeout = 45,
            Options = new FeedOptions { MaxMessageSize = 4096, AmqpPrefetch = 57 }
        };
        FeedSettings feed = FeedSettings.From(configuration);
        AmqpSettings settings = AmqpSettings.Of(feed, "of-sdk-53-1");
        Assert.Equal("mq.example.invalid", settings.Host);
        Assert.Equal(5671, settings.Port);
        Assert.Equal("secret-token", settings.AccessToken);
        Assert.Equal("of-sdk-53-1", settings.ConnectionName);
        Assert.Null(settings.TrustedCertificates);
        Assert.Equal(TimeSpan.FromSeconds(10), settings.Heartbeat);
        Assert.Equal(TimeSpan.FromSeconds(45), settings.StepLimit);
        Assert.Equal(4096, settings.MaxMessageSize);
        Assert.Equal(57, settings.Prefetch);
        Assert.Equal(TimeSpan.FromSeconds(1), settings.CloseGrace);
        Assert.Equal(TimeSpan.FromSeconds(8), settings.CloseLimit);
    }

    [Fact]
    public void AStepLimitAboveTheRestCutIsCutToItAndATimerTakesIt()
    {
        var configuration = new TestFeedOptionsConfiguration
        {
            Host = "mq.example.invalid",
            Port = 5671,
            AccessToken = "secret-token",
            HttpClientTimeout = 30,
            Options = new FeedOptions { MaxMessageSize = 4096 }
        };
        FeedSettings feed = FeedSettings.From(configuration) with
        {
            HttpClientTimeout = TimeSpan.FromSeconds(int.MaxValue)
        };
        AmqpSettings settings = AmqpSettings.Of(feed, "of-sdk-53-1");
        Assert.Equal(RestTransport.CutTimeout(TimeSpan.FromSeconds(int.MaxValue)), settings.StepLimit);
        Assert.Equal(TimeSpan.FromMilliseconds(int.MaxValue), settings.StepLimit);
        var time = new ManualTimeProvider(Start);
        using ITimer timer = time.CreateTimer(_ => { }, null, settings.StepLimit, Timeout.InfiniteTimeSpan);
        Assert.Equal(settings.StepLimit, time.DueTime(0));
    }

    [Fact]
    public void TheTrustedCertificatesComeFromTheRawDataEvenWhenThePropertyIsDisposed()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = new CertificateRequest("CN=own authority", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(Start, Start.AddYears(100));
        byte[] raw = certificate.RawData;
        var options = new FeedOptions { MessagingTrustedCertificates = new[] { certificate } };
        options.MessagingTrustedCertificates![0].Dispose();

        var configuration = new TestFeedOptionsConfiguration
        {
            Host = "mq.example.invalid",
            Port = 5671,
            AccessToken = "secret-token",
            Options = options
        };
        AmqpSettings settings = AmqpSettings.Of(FeedSettings.From(configuration), "of-sdk-53-1");
        Assert.NotNull(settings.TrustedCertificates);
        Assert.Single(settings.TrustedCertificates!);
        Assert.Equal(raw, settings.TrustedCertificates![0].RawData);
    }

    [Fact]
    public void ACloseReportNamesWhatDidNotEnd()
    {
        var all = new CloseReport(CloseEnded: true, DisposeEnded: true);
        Assert.True(all.AllEnded);
        Assert.Null(all.NotEnded);
        var close = new CloseReport(CloseEnded: false, DisposeEnded: true);
        Assert.False(close.AllEnded);
        Assert.Equal("the library's close", close.NotEnded);
        var dispose = new CloseReport(CloseEnded: true, DisposeEnded: false);
        Assert.Equal("the library's dispose", dispose.NotEnded);
        var both = new CloseReport(CloseEnded: false, DisposeEnded: false);
        Assert.Equal("the library's close and dispose", both.NotEnded);
    }

    [Fact]
    public void ABrokerExceptionShowsNoToken()
    {
        const string token = "secret-token";
        var original = new IOException("refused for user '" + token + "'");
        var mask = new TokenMask(token);
        BrokerFailure failure = Failures.FromException(original, mask);
        var exception = new BrokerException(failure, timedOut: true, connectionLost: false);
        Assert.True(exception.TimedOut);
        Assert.False(exception.ConnectionLost);
        Assert.Equal(failure.Reason, exception.Message);
        Assert.DoesNotContain(token, exception.Message);
        Assert.DoesNotContain(token, exception.InnerException?.ToString() ?? string.Empty);
        Assert.DoesNotContain(token, exception.ToString());
        Assert.Contains(TokenMask.Token, exception.Message);
    }
}
