using System.Text;
using Oddin.OddsFeedSdk.Internal.Amqp;
using RabbitMQ.Client;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>The sent time a delivery carries, in epoch milliseconds, from the header or the timestamp property.</summary>
public class RabbitBrokerChannelSentAtTest
{
    [Fact]
    public void AHeaderAsALongIsTakenAsMillis()
        => Assert.Equal(
            1_700_000_000_123L,
            RabbitBrokerChannel.SentAt(Properties(header: 1_700_000_000_123L)));

    [Fact]
    public void AHeaderAsAnIntIsTakenAsMillis()
        => Assert.Equal(1_700_000, RabbitBrokerChannel.SentAt(Properties(header: 1_700_000)));

    [Fact]
    public void AHeaderAsTextIsTakenAsMillis()
        => Assert.Equal(
            1_700_000_000_123L,
            RabbitBrokerChannel.SentAt(Properties(header: Encoding.UTF8.GetBytes("1700000000123"))));

    [Fact]
    public void TheHeaderWinsOverTheTimestampProperty()
        => Assert.Equal(
            1_700_000_000_123L,
            RabbitBrokerChannel.SentAt(Properties(header: 1_700_000_000_123L, seconds: 1_700_000_000L)));

    [Fact]
    public void AHeaderThatIsNoNumberFallsBackToTheTimestampProperty()
        => Assert.Equal(
            1_700_000_000_000L,
            RabbitBrokerChannel.SentAt(Properties(header: "soon", seconds: 1_700_000_000L)));

    [Fact]
    public void ANullHeaderFallsBackToTheTimestampProperty()
        => Assert.Equal(
            1_700_000_000_000L,
            RabbitBrokerChannel.SentAt(new BasicProperties
            {
                Timestamp = new AmqpTimestamp(1_700_000_000L),
                Headers = new Dictionary<string, object?> { ["timestamp_in_ms"] = null },
            }));

    [Fact]
    public void NoHeaderAndNoPropertyIsNull()
        => Assert.Null(RabbitBrokerChannel.SentAt(new BasicProperties()));

    [Fact]
    public void OnlyTheTimestampPropertyIsTakenAsSecondsTimesAThousand()
        => Assert.Equal(
            1_700_000_000_000L,
            RabbitBrokerChannel.SentAt(Properties(seconds: 1_700_000_000L)));

    [Fact]
    public void NeitherHeaderNorPropertyIsNull()
        => Assert.Null(RabbitBrokerChannel.SentAt(new BasicProperties { Headers = new Dictionary<string, object?>() }));

    [Fact]
    public void ATimestampPropertyWhoseProductOverflowsIsNull()
    {
        Assert.Null(RabbitBrokerChannel.SentAt(Properties(seconds: (long.MaxValue / 1000) + 1)));
        Assert.Null(RabbitBrokerChannel.SentAt(Properties(seconds: (long.MinValue / 1000) - 1)));
    }

    private static BasicProperties Properties(object? header = null, long? seconds = null)
    {
        var properties = new BasicProperties();
        if (header is not null)
        {
            properties.Headers = new Dictionary<string, object?> { ["timestamp_in_ms"] = header };
        }

        if (seconds is { } value)
        {
            properties.Timestamp = new AmqpTimestamp(value);
        }

        return properties;
    }
}
