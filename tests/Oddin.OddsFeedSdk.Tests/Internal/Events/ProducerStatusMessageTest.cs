using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.Dispatch.Abstractions;
using Oddin.OddsFeedSdk.Internal.Events;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Managers.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Events;

public class ProducerStatusMessageTest
{
    [Fact]
    public void KeepsTheProducerTheChangeAndTheTimestampsOfTheChange()
    {
        var producer = new TestProducer(1, "pre");
        var timestamp = new MessageTimestamp(10, 20, 30, 40);
        var message = new ProducerStatusMessage(
            producer,
            timestamp,
            down: true,
            delayed: true,
            ProducerStatusReason.DownAliveIntervalViolation);

        Assert.Same(producer, message.Producer);
        Assert.True(message.IsDown);
        Assert.True(message.IsDelayed);
        Assert.Equal(ProducerStatusReason.DownAliveIntervalViolation, message.ProducerStatusReason);
        Assert.Equal(timestamp, message.Timestamps);
        Assert.Equal(10, message.Timestamps.Created);
        Assert.Equal(20, message.Timestamps.Sent);
        Assert.Equal(30, message.Timestamps.Received);
        Assert.Equal(40, message.Timestamps.Dispatched);
    }

    [Fact]
    public void AllowsNoProducer()
    {
        var message = new ProducerStatusMessage(
            null,
            new MessageTimestamp(1, 1, 1, 1),
            down: false,
            delayed: false,
            ProducerStatusReason.UpFirstRecoveryCompleted);

        Assert.Null(message.Producer);
        Assert.False(message.IsDown);
        Assert.False(message.IsDelayed);
        Assert.Equal(ProducerStatusReason.UpFirstRecoveryCompleted, message.ProducerStatusReason);
    }

    [Fact]
    public void AChangeWithOneTimeHasItInAllFourPlaces()
    {
        var message = new ProducerStatusMessage(
            null,
            new MessageTimestamp(1_000, 1_000, 1_000, 1_000),
            down: false,
            delayed: false,
            ProducerStatusReason.UpReturnedFromInactivity);

        IMessageTimestamp timestamps = message.Timestamps;
        Assert.Equal(1_000, timestamps.Created);
        Assert.Equal(1_000, timestamps.Sent);
        Assert.Equal(1_000, timestamps.Received);
        Assert.Equal(1_000, timestamps.Dispatched);
    }

    [Fact]
    public void IsAProducerStatusChange()
    {
        var message = new ProducerStatusMessage(
            null,
            new MessageTimestamp(1, 2, 3, 4),
            down: true,
            delayed: false,
            ProducerStatusReason.DownOther);

        Assert.IsAssignableFrom<IProducerStatusChange>(message);
        Assert.True(message.IsDown);
        Assert.False(message.IsDelayed);
        Assert.Equal(ProducerStatusReason.DownOther, message.ProducerStatusReason);
        Assert.Equal(1, message.Timestamps.Created);
        Assert.Equal(4, message.Timestamps.Dispatched);
    }
}
