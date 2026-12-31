using System.Net.Sockets;
using Oddin.OddsFeedSdk.TestFakes;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

public class BrokerFaultTest : ScenarioTest
{
    public BrokerFaultTest(FakeBroker broker)
        : base(broker)
    {
    }

    [Fact]
    public async Task ACutConnectionIsReportedAsLostAndANewConnectionWorks()
    {
        await using var connection = await BrokerClient.ConnectAsync(Broker).OrHang("the connection");
        var down = Down();
        connection.ConnectionShutdownAsync += (_, e) =>
        {
            down.TrySetResult(e);
            return Task.CompletedTask;
        };
        await using var consumer = await BrokerClient.ConsumeAsync(connection).OrHang("the consumer");

        await Broker.CutConnectionsAsync().OrHang("cutting the connections");
        var shutdown = await down.Task.OrHang("the cut connection");

        Assert.NotEqual(ShutdownInitiator.Peer, shutdown.Initiator);
        Assert.NotNull(shutdown.Exception);
        Assert.True(HasSocketException(shutdown.Exception), shutdown.Exception!.ToString());
        Assert.False(connection.IsOpen);

        await using var again = await BrokerClient.ConnectAsync(Broker).OrHang("the new connection");
        await using var second = await BrokerClient.ConsumeAsync(again).OrHang("the new consumer");
        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:10")).OrHang("publishing");
        var received = await second.NextAsync("the message on the new connection");
        Assert.Equal("od:match:10", BrokerClient.EventIdOf(received.Body));
    }

    [Fact]
    public async Task TheBrokerClosesTheConnectionWith320()
    {
        await using var connection = await BrokerClient.ConnectAsync(Broker).OrHang("the connection");
        var down = Down();
        connection.ConnectionShutdownAsync += (_, e) =>
        {
            down.TrySetResult(e);
            return Task.CompletedTask;
        };
        await using var consumer = await BrokerClient.ConsumeAsync(connection).OrHang("the consumer");

        await Broker.CloseConnectionsAsync().OrHang("closing the connections");
        var shutdown = await down.Task.OrHang("the closed connection");

        Assert.Equal(ShutdownInitiator.Peer, shutdown.Initiator);
        Assert.Equal(320, shutdown.ReplyCode);
        Assert.Contains("closed by the fake broker", shutdown.ReplyText ?? string.Empty, StringComparison.Ordinal);
        Assert.False(connection.IsOpen);
    }

    [Fact]
    public async Task TheBrokerClosesTheConsumingChannelWith406AndTheConnectionStays()
    {
        await using var connection = await BrokerClient.ConnectAsync(Broker).OrHang("the connection");
        var connectionDown = Down();
        connection.ConnectionShutdownAsync += (_, e) =>
        {
            connectionDown.TrySetResult(e);
            return Task.CompletedTask;
        };
        await using var consumer = await BrokerClient.ConsumeAsync(connection).OrHang("the consumer");
        await using var second = await BrokerClient.ConsumeAsync(connection).OrHang("the second consumer");
        var channelDown = Down();
        consumer.Channel.ChannelShutdownAsync += (_, e) =>
        {
            channelDown.TrySetResult(e);
            return Task.CompletedTask;
        };

        await Broker.CloseChannelAsync(consumer.Queue).OrHang("closing the channel");
        var shutdown = await channelDown.Task.OrHang("the closed channel");

        Assert.Equal(ShutdownInitiator.Peer, shutdown.Initiator);
        Assert.Equal(406, shutdown.ReplyCode);
        Assert.True(connection.IsOpen);
        Assert.False(connectionDown.Task.IsCompleted);

        // The other channel of the connection goes on.
        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:11")).OrHang("publishing");
        var received = await second.NextAsync("the message on the second channel");
        Assert.Equal("od:match:11", BrokerClient.EventIdOf(received.Body));
    }

    [Fact]
    public Task AFaultReturnsOnlyOnceItsQueueIsGoneWhenTheChannelIsClosed() =>
        AFaultReturnsOnlyOnceItsQueueIsGone(
            (broker, queue) => broker.CloseChannelAsync(queue),
            (broker, queue) => broker.HoldChannelAsync(queue));

    // rabbitmqctl itself waits for a held queue here, so this one does not notice a missing wait.
    [Fact]
    public Task AFaultReturnsOnlyOnceItsQueueIsGoneWhenTheConnectionsAreClosed() =>
        AFaultReturnsOnlyOnceItsQueueIsGone(
            (broker, _) => broker.CloseConnectionsAsync(),
            (broker, queue) => broker.HoldQueueAsync(queue));

    [Fact]
    public Task AFaultReturnsOnlyOnceItsQueueIsGoneWhenTheConnectionsAreCut() =>
        AFaultReturnsOnlyOnceItsQueueIsGone(
            (broker, _) => broker.CutConnectionsAsync(),
            (broker, queue) => broker.HoldQueueAsync(queue));

    private async Task AFaultReturnsOnlyOnceItsQueueIsGone(
        Func<BrokerSpace, string, Task> fault,
        Func<BrokerSpace, string, Task> hold)
    {
        await using var connection = await BrokerClient.ConnectAsync(Broker).OrHang("the connection");
        await using var consumer = await BrokerClient.ConsumeAsync(connection).OrHang("the consumer");

        await hold(Broker, consumer.Queue).OrHang("holding the queue");
        await fault(Broker, consumer.Queue).OrHang("the fault");

        // Throws when the broker refuses the publish or when the ended queue still takes it.
        await Broker.PublishUnroutedAsync(BrokerClient.EventMessage("od:match:14")).OrHang("the unrouted publish");
    }

    private static TaskCompletionSource<ShutdownEventArgs> Down() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static bool HasSocketException(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException)
                return true;
        }
        return false;
    }
}
