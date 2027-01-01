using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.TestFakes;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>The failure a lost channel tells and the one its later steps throw, around an abandoned step.</summary>
public class BrokerPortLossTest
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>A step runs out of time, and the broker's refusal of the channel arrives after it.</summary>
    [Fact]
    public async Task ARefusalAfterATimedOutStepIsWhatLaterStepsTell()
    {
        var time = new ManualTimeProvider(Start);
        var fakeChannel = new FakeChannel();
        var never = new TaskCompletionSource<QueueDeclareOk>(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeChannel.QueueDeclareAsync = _ => never.Task;
        var listener = new Listener();
        IBrokerChannel channel = await OpenAsync(fakeChannel, time, listener);

        Task declaring = channel.DeclareQueueAsync(TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<BrokerException>(() => declaring.OrHang("the timed out declare"));
        fakeChannel.IsOpen = false;
        await fakeChannel.ShutdownAsync(new ShutdownEventArgs(
            ShutdownInitiator.Peer, 403, "ACCESS_REFUSED - access refused"));
        Assert.Equal(Failure.Refused, listener.Last!.Kind);

        BrokerException later = await Assert.ThrowsAsync<BrokerException>(
            () => channel.QosAsync(1, TestContext.Current.CancellationToken));

        Assert.Equal(listener.Last, later.Failure);
    }

    /// <summary>The channel is lost while a step waits, and the step is then ended by its token or the limit.</summary>
    [Theory]
    [InlineData("cancel")]
    [InlineData("timeout")]
    public async Task AStepEndedAfterTheLossLeavesTheLossAsWhatLaterStepsTell(string end)
    {
        var time = new ManualTimeProvider(Start);
        var fakeChannel = new FakeChannel();
        var never = new TaskCompletionSource<QueueDeclareOk>(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeChannel.QueueDeclareAsync = _ => never.Task;
        var listener = new Listener();
        IBrokerChannel channel = await OpenAsync(fakeChannel, time, listener);
        await channel.ConsumeAsync("queue", autoAck: false, TestContext.Current.CancellationToken)
            .OrHang("the consume");

        using var cancel = new CancellationTokenSource();
        Task declaring = channel.DeclareQueueAsync(cancel.Token);
        await fakeChannel.Consumer!.HandleBasicCancelAsync("tag", TestContext.Current.CancellationToken);
        Assert.NotNull(listener.Last);
        if (end == "cancel")
        {
            await cancel.CancelAsync();
            OperationCanceledException canceled = await Assert.ThrowsAsync<OperationCanceledException>(
                () => declaring.OrHang("the ended declare"));
            Assert.Equal(cancel.Token, canceled.CancellationToken);
        }
        else
        {
            time.Advance(TimeSpan.FromSeconds(2));
            BrokerException timedOut = await Assert.ThrowsAsync<BrokerException>(
                () => declaring.OrHang("the ended declare"));
            Assert.True(timedOut.TimedOut);
            Assert.Equal("the channel step ran out of time", timedOut.Message);
        }

        BrokerException later = await Assert.ThrowsAsync<BrokerException>(
            () => channel.QosAsync(1, TestContext.Current.CancellationToken));

        Assert.Equal(listener.Last, later.Failure);
    }

    private static async Task<IBrokerChannel> OpenAsync(
        FakeChannel fakeChannel,
        TimeProvider time,
        IChannelListener listener)
    {
        var fakeConnection = new FakeConnection
        {
            CreateChannel = _ => Task.FromResult(fakeChannel.Instance),
        };
        var mask = new TokenMask("secret-token");
        var settings = new AmqpSettings(
            "mq.example.invalid",
            5671,
            "secret-token",
            "broker-port-loss-test",
            null,
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(1),
            1 << 20,
            10,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(8));
        var connection = new RabbitBrokerConnection(
            fakeConnection.Instance,
            new SocketTracker(),
            settings,
            mask,
            time,
            new NoLoss(),
            new BrokerCallbackHandler(NullLogger.Instance, mask));
        return await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken);
    }

    private sealed class NoLoss : IConnectionListener
    {
        public void Lost(BrokerFailure failure)
        {
        }
    }

    private sealed class Listener : IChannelListener
    {
        internal BrokerFailure? Last { get; private set; }

        public void Lost(BrokerFailure failure, bool connectionLost) => Last = failure;

        public void Delivered(in BrokerDelivery delivery)
        {
        }
    }
}
