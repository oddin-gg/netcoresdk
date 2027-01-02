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
        AFaultReturnsOnlyOnceItsQueueIsGone((broker, queue) => broker.CloseChannelAsync(queue));

    [Fact]
    public Task AFaultReturnsOnlyOnceItsQueueIsGoneWhenTheConnectionsAreClosed() =>
        AFaultReturnsOnlyOnceItsQueueIsGone((broker, _) => broker.CloseConnectionsAsync());

    [Fact]
    public Task AFaultReturnsOnlyOnceItsQueueIsGoneWhenTheConnectionsAreCut() =>
        AFaultReturnsOnlyOnceItsQueueIsGone((broker, _) => broker.CutConnectionsAsync());

    private async Task AFaultReturnsOnlyOnceItsQueueIsGone(Func<BrokerSpace, string, Task> fault)
    {
        await using var connection = await BrokerClient.ConnectAsync(Broker).OrHang("the connection");
        await using var consumer = await BrokerClient.ConsumeAsync(connection).OrHang("the consumer");
        string queue = consumer.Queue;
        await Broker.HoldQueueRecordAsync(queue).OrHang("holding the queue's record");

        Task running = fault(Broker, queue);
        Task ended = Broker.WhenQueueEndedAsync(queue);
        if (await Task.WhenAny(running, ended).OrHang("the fault or the end of the queue") == running)
            await CheckFaultDidNotReturnAsync();
        else
            await ended.OrHang("the end of the queue");

        // No time is measured: the held record keeps the queue there however slow the machine is, so a fault
        // that returns without waiting returns while the record still exists, and a fault that gives up waiting
        // never sees the queue gone.
        var stillThere = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool sawGone = false;
        void OnLookedUp(string lookedUp, bool present)
        {
            if (lookedUp != queue)
                return;
            if (present)
                stillThere.TrySetResult();
            else
                Volatile.Write(ref sawGone, true);
        }

        Broker.QueueLookedUp += OnLookedUp;
        try
        {
            if (await Task.WhenAny(running, stillThere.Task).OrHang("the fault or the queue still being there") == running)
                await CheckFaultDidNotReturnAsync();
            await Broker.ReleaseQueueRecordAsync(queue).OrHang("releasing the queue's record");
            await running.OrHang("the fault");
            Assert.True(Volatile.Read(ref sawGone), "the fault did not see its queue gone");
        }
        finally
        {
            Broker.QueueLookedUp -= OnLookedUp;
        }

        // Throws when the broker refuses the publish or when the ended queue still takes it.
        await Broker.PublishUnroutedAsync(BrokerClient.EventMessage("od:match:14")).OrHang("the unrouted publish");

        async Task CheckFaultDidNotReturnAsync()
        {
            await running.OrHang("the fault");
            Assert.Fail("the fault returned while the broker still had its queue");
        }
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
