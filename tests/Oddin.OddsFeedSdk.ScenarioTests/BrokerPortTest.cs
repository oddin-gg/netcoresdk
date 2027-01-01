using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.TestFakes;
using RabbitMQ.Client;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>The broker port against the real broker: deliveries, refusals, TLS, losses, limits and close.</summary>
public class BrokerPortTest : ScenarioTest
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public BrokerPortTest(FakeBroker broker)
        : base(broker)
    {
    }

    [Fact]
    public async Task ADeliveryCarriesItsKeyBodyAndEncodingAndAnAckFreesTheNext()
    {
        var time = new FakeTimeProvider(Start);
        var connectionListener = new ConnectionListener();
        var connection = await ConnectAsync(Settings(), connectionListener, time, ct: TestContext.Current.CancellationToken);
        var listener = new ChannelListener();
        var channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken)
            .OrHang("the channel");
        string queue = await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");
        await channel.BindQueueAsync(queue, "oddinfeed", "#", TestContext.Current.CancellationToken)
            .OrHang("the bind");
        await channel.QosAsync(1, TestContext.Current.CancellationToken).OrHang("the qos");
        await channel.ConsumeAsync(queue, autoAck: false, TestContext.Current.CancellationToken)
            .OrHang("the consume");

        string firstMessage = BrokerClient.EventMessage("od:match:101");
        string secondMessage = BrokerClient.EventMessage("od:match:102");
        await Broker.PublishAsync(firstMessage, contentEncoding: "gzip").OrHang("the first publish");
        await Broker.PublishAsync(secondMessage).OrHang("the second publish");

        ReceivedDelivery first = await listener.NextAsync("the first delivery");
        Assert.Equal("gzip", first.ContentEncoding);
        Assert.Equal(FeedMessages.RoutingKey(firstMessage), first.RoutingKey);
        Assert.Contains("od:match:101", Encoding.UTF8.GetString(first.Body), StringComparison.Ordinal);
        Assert.Equal(1, listener.DeliveredCount);

        await channel.AckAsync(first.DeliveryTag, TestContext.Current.CancellationToken).OrHang("the first ack");
        ReceivedDelivery second = await listener.NextAsync("the second delivery after the ack");
        Assert.Null(second.ContentEncoding);
        Assert.Equal(FeedMessages.RoutingKey(secondMessage), second.RoutingKey);
        Assert.Contains("od:match:102", Encoding.UTF8.GetString(second.Body), StringComparison.Ordinal);
        await channel.AckAsync(second.DeliveryTag, TestContext.Current.CancellationToken).OrHang("the second ack");

        await channel.CloseAsync().OrHang("the channel close");
        CloseReport report = await connection.CloseAsync().OrHang("the connection close");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task AckAsyncAcknowledgesExactlyOneDelivery()
    {
        var time = new FakeTimeProvider(Start);
        var connection = await ConnectAsync(Settings(), new ConnectionListener(), time, ct: TestContext.Current.CancellationToken);
        var firstListener = new ChannelListener();
        var first = await connection.OpenChannelAsync(firstListener, TestContext.Current.CancellationToken)
            .OrHang("the first channel");
        string queue = await first.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");
        await first.BindQueueAsync(queue, "oddinfeed", "#", TestContext.Current.CancellationToken)
            .OrHang("the bind");
        await first.QosAsync(2, TestContext.Current.CancellationToken).OrHang("the qos");
        await first.ConsumeAsync(queue, autoAck: false, TestContext.Current.CancellationToken)
            .OrHang("the consume");

        string one = BrokerClient.EventMessage("od:match:601");
        string two = BrokerClient.EventMessage("od:match:602");
        string three = BrokerClient.EventMessage("od:match:603");
        await Broker.PublishAsync(one).OrHang("the first publish");
        await Broker.PublishAsync(two).OrHang("the second publish");
        ReceivedDelivery firstDelivery = await firstListener.NextAsync("the first delivery");
        ReceivedDelivery secondDelivery = await firstListener.NextAsync("the second delivery");
        Assert.Equal(FeedMessages.RoutingKey(one), firstDelivery.RoutingKey);
        Assert.Equal(FeedMessages.RoutingKey(two), secondDelivery.RoutingKey);

        await first.AckAsync(secondDelivery.DeliveryTag, TestContext.Current.CancellationToken)
            .OrHang("the second ack");

        var secondListener = new ChannelListener();
        var second = await connection.OpenChannelAsync(secondListener, TestContext.Current.CancellationToken)
            .OrHang("the second channel");
        await second.QosAsync(2, TestContext.Current.CancellationToken).OrHang("the second qos");
        await second.ConsumeAsync(queue, autoAck: false, TestContext.Current.CancellationToken)
            .OrHang("the second consume");
        await first.CloseAsync().OrHang("the first channel close");
        await Broker.PublishAsync(three).OrHang("the third publish");

        ReceivedDelivery redelivered = await secondListener.NextAsync("the redelivered first message");
        ReceivedDelivery third = await secondListener.NextAsync("the third message");
        string[] keys = [redelivered.RoutingKey, third.RoutingKey];
        Assert.Contains(FeedMessages.RoutingKey(one), keys);
        Assert.Contains(FeedMessages.RoutingKey(three), keys);
        Assert.DoesNotContain(FeedMessages.RoutingKey(two), keys);
        await second.AckAsync(redelivered.DeliveryTag, TestContext.Current.CancellationToken)
            .OrHang("the redelivered ack");
        await second.AckAsync(third.DeliveryTag, TestContext.Current.CancellationToken)
            .OrHang("the third ack");
        await second.CloseAsync().OrHang("the second channel close");
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task ARefusedLoginAndAForeignVirtualHostAreRefusalsWithoutTheToken()
    {
        string wrongToken = "wrong-" + Guid.NewGuid().ToString("N");
        BrokerException login = await Assert.ThrowsAsync<BrokerException>(() =>
            ConnectAsync(Settings(token: wrongToken), new ConnectionListener(), new FakeTimeProvider(Start), ct: TestContext.Current.CancellationToken));
        Assert.Equal(Failure.Refused, login.Failure.Kind);
        Assert.Contains("ACCESS_REFUSED", login.Failure.Reason, StringComparison.Ordinal);
        AssertNoToken(login, wrongToken);

        BrokerException vhost = await Assert.ThrowsAsync<BrokerException>(() =>
            ConnectAsync(
                Settings(),
                new ConnectionListener(),
                new FakeTimeProvider(Start),
                virtualHost: "/",
                ct: TestContext.Current.CancellationToken));
        Assert.Equal(Failure.Refused, vhost.Failure.Kind);
        Assert.Contains("530 NOT_ALLOWED", vhost.Failure.Reason, StringComparison.Ordinal);
        Assert.Contains("refused for user '<access token>'", vhost.Failure.Reason, StringComparison.Ordinal);
        AssertNoToken(vhost, Broker.Token);
    }

    [Fact]
    public async Task ABrokerWhoseCertificateIsNotTrustedIsRefused()
    {
        var settings = Settings(trusted: [TestCertificates.ForeignAuthorityCertificate()]);
        BrokerException error = await Assert.ThrowsAsync<BrokerException>(() =>
            ConnectAsync(settings, new ConnectionListener(), new FakeTimeProvider(Start), ct: TestContext.Current.CancellationToken));
        Assert.False(error.TimedOut);
        Assert.Equal(Failure.Network, error.Failure.Kind);
        Assert.Contains("certificate", error.Failure.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WithNoTrustGivenTheJvmsDefaultIsWhatChecksTheCertificate()
    {
        await using (var listener = new TlsListener(TestCertificates.ServerCertificate))
        {
            var settings = Settings(host: "127.0.0.1", port: listener.Port, systemTrust: true);
            BrokerException error = await Assert.ThrowsAsync<BrokerException>(() =>
                ConnectAsync(settings, new ConnectionListener(), new FakeTimeProvider(Start), ct: TestContext.Current.CancellationToken));
            Assert.False(error.TimedOut);
            Assert.Contains("certificate", error.Failure.Reason, StringComparison.OrdinalIgnoreCase);
            await listener.Accepted.OrHang("the listener to accept the connection");
            await listener.WhenNoConnectionsAsync().OrHang("the listener to have no connection");
            Assert.Equal(0, listener.ApplicationBytes);
        }

        // the same settings with the authority trusted connect to the real broker
        var connection = await ConnectAsync(Settings(), new ConnectionListener(), new FakeTimeProvider(Start), ct: TestContext.Current.CancellationToken);
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task AHostTheCertificateDoesNotNameIsRefused()
    {
        using var certificate = TestCertificates.CreateServerCertificate("feed.example.invalid", "feed.example.invalid");
        await using var listener = new TlsListener(certificate);
        var settings = Settings(
            host: "127.0.0.1",
            port: listener.Port,
            trusted: [TestCertificates.AuthorityCertificate()]);
        BrokerException error = await Assert.ThrowsAsync<BrokerException>(() =>
            ConnectAsync(settings, new ConnectionListener(), new FakeTimeProvider(Start), ct: TestContext.Current.CancellationToken));
        Assert.False(error.TimedOut);
        Assert.Contains("does not name 127.0.0.1", error.Failure.Reason, StringComparison.Ordinal);
        await listener.Accepted.OrHang("the listener to accept the connection");
        await listener.WhenNoConnectionsAsync().OrHang("the listener to have no connection");
        Assert.Equal(0, listener.ApplicationBytes);
    }

    [Fact]
    public async Task ATrustedListenerSeesTheProtocolHeader()
    {
        await using var listener = new TlsListener(TestCertificates.ServerCertificate);
        var settings = Settings(
            host: "127.0.0.1",
            port: listener.Port,
            trusted: [TestCertificates.AuthorityCertificate()],
            stepLimit: TimeSpan.FromSeconds(30));
        using var cancellation = new CancellationTokenSource();
        Task<IBrokerConnection> connecting = ConnectAsync(
            settings,
            new ConnectionListener(),
            new FakeTimeProvider(Start),
            ct: cancellation.Token);
        await listener.ApplicationBytesSeen.OrHang("the protocol header");
        await cancellation.CancelAsync();
        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.True(listener.ApplicationBytes >= 8, $"application bytes: {listener.ApplicationBytes}");
        await listener.WhenNoConnectionsAsync().OrHang("the listener to have no connection");
    }

    [Fact]
    public async Task AConnectionDroppedAfterTheProtocolHeaderIsNotATimeout()
    {
        await using var listener = new TlsListener(TestCertificates.ServerCertificate, closeAtFirstBytes: true);
        var settings = Settings(
            host: "127.0.0.1",
            port: listener.Port,
            trusted: [TestCertificates.AuthorityCertificate()],
            stepLimit: TimeSpan.FromSeconds(30));
        BrokerException error = await Assert.ThrowsAsync<BrokerException>(() =>
            ConnectAsync(settings, new ConnectionListener(), new FakeTimeProvider(Start), ct: TestContext.Current.CancellationToken)
                .OrHang("the connect"));
        Assert.True(listener.ApplicationBytesSeen.IsCompleted);
        Assert.False(error.TimedOut);
    }

    [Fact]
    public async Task TheBrokerClosingTheChannelIsARefusedStepAndTheConnectionGoesOn()
    {
        var time = new FakeTimeProvider(Start);
        var connection = await ConnectAsync(Settings(), new ConnectionListener(), time, ct: TestContext.Current.CancellationToken);

        var bindListener = new ChannelListener();
        var bindChannel = await connection.OpenChannelAsync(bindListener, TestContext.Current.CancellationToken)
            .OrHang("the bind channel");
        string queue = await bindChannel.DeclareQueueAsync(TestContext.Current.CancellationToken)
            .OrHang("the declare");
        BrokerException bindError = await Assert.ThrowsAsync<BrokerException>(() =>
            bindChannel.BindQueueAsync(
                queue,
                "missing-exchange-" + Guid.NewGuid().ToString("N"),
                "key",
                TestContext.Current.CancellationToken));
        Assert.False(bindError.ConnectionLost);
        Assert.Equal(404, bindError.Failure.ReplyCode);
        Assert.Contains("NOT_FOUND", bindError.Failure.Reason, StringComparison.Ordinal);
        BrokerFailure bindLost = await bindListener.LostTask.OrHang("the lost bind channel");
        Assert.Equal(1, bindListener.LostCount);
        Assert.Equal(404, bindLost.ReplyCode);
        Assert.False(bindListener.ConnectionLost);

        var ackListener = new ChannelListener();
        var ackChannel = await connection.OpenChannelAsync(ackListener, TestContext.Current.CancellationToken)
            .OrHang("the ack channel");
        string ackQueue = await ackChannel.DeclareQueueAsync(TestContext.Current.CancellationToken)
            .OrHang("the ack declare");
        await ackChannel.BindQueueAsync(ackQueue, "oddinfeed", "#", TestContext.Current.CancellationToken)
            .OrHang("the ack bind");
        await ackChannel.QosAsync(1, TestContext.Current.CancellationToken).OrHang("the ack qos");
        await ackChannel.ConsumeAsync(ackQueue, autoAck: false, TestContext.Current.CancellationToken)
            .OrHang("the ack consume");
        await ackChannel.AckAsync(987654321, TestContext.Current.CancellationToken).OrHang("the unknown ack");
        BrokerFailure ackLost = await ackListener.LostTask.OrHang("the lost ack channel");
        Assert.Equal(1, ackListener.LostCount);
        Assert.Equal(406, ackLost.ReplyCode);
        Assert.False(ackListener.ConnectionLost);
        Assert.Contains("PRECONDITION_FAILED", ackLost.Reason, StringComparison.Ordinal);

        var againListener = new ChannelListener();
        var again = await connection.OpenChannelAsync(againListener, TestContext.Current.CancellationToken)
            .OrHang("the channel after the losses");
        Assert.NotEmpty(await again.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the new declare"));
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task TheBrokerCancellingTheConsumerIsALostChannelOnce()
    {
        var time = new FakeTimeProvider(Start);
        var connection = await ConnectAsync(Settings(), new ConnectionListener(), time, ct: TestContext.Current.CancellationToken);
        var listener = new ChannelListener();
        var channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken)
            .OrHang("the channel");
        string queue = await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");
        await channel.BindQueueAsync(queue, "oddinfeed", "#", TestContext.Current.CancellationToken)
            .OrHang("the bind");
        await channel.ConsumeAsync(queue, autoAck: false, TestContext.Current.CancellationToken)
            .OrHang("the consume");

        await Broker.DeleteQueueAsync(queue).OrHang("deleting the queue");
        BrokerFailure lost = await listener.LostTask.OrHang("the cancelled consumer");
        Assert.Equal(1, listener.LostCount);
        Assert.Contains("cancelled", lost.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.False(listener.ConnectionLost);
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task ADeliveryThatThrowsIsALostChannelAndNoFurtherDeliveryArrives()
    {
        var time = new FakeTimeProvider(Start);
        var connection = await ConnectAsync(Settings(), new ConnectionListener(), time, ct: TestContext.Current.CancellationToken);
        var listener = new ThrowingChannelListener();
        var channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken)
            .OrHang("the channel");
        string queue = await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");
        await channel.BindQueueAsync(queue, "oddinfeed", "#", TestContext.Current.CancellationToken)
            .OrHang("the bind");
        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:201")).OrHang("the first publish");
        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:202")).OrHang("the second publish");
        await channel.QosAsync(10, TestContext.Current.CancellationToken).OrHang("the qos");
        await channel.ConsumeAsync(queue, autoAck: true, TestContext.Current.CancellationToken)
            .OrHang("the consume");

        await listener.LostTask.OrHang("the lost channel");
        Assert.Equal(1, listener.LostCount);
        Assert.Equal(1, listener.DeliveredCount);
        await channel.CloseAsync().OrHang("the channel close");
        Assert.Equal(1, listener.DeliveredCount);
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task ACutConnectionIsLostOnceWithoutTheToken()
    {
        var time = new FakeTimeProvider(Start);
        var connectionListener = new ConnectionListener();
        var connection = await ConnectAsync(Settings(), connectionListener, time, ct: TestContext.Current.CancellationToken);
        var listener = new ChannelListener();
        var channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken)
            .OrHang("the channel");
        await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");

        await Broker.CutConnectionsAsync().OrHang("cutting the connections");
        BrokerFailure failure = await connectionListener.LostTask.OrHang("the lost connection");
        await listener.LostTask.OrHang("the lost channel");
        Assert.True(listener.ConnectionLost);
        Assert.Equal(1, connectionListener.LostCount);
        Assert.DoesNotContain(Broker.Token, failure.Reason);
        Assert.DoesNotContain(Broker.Token, failure.Exception?.ToString() ?? string.Empty);

        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        Assert.Equal(1, connectionListener.LostCount);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task DeletingAQueueThatDoesNotExistIsNoError()
    {
        var time = new FakeTimeProvider(Start);
        var connection = await ConnectAsync(Settings(), new ConnectionListener(), time, ct: TestContext.Current.CancellationToken);
        var channel = await connection.OpenChannelAsync(new ChannelListener(), TestContext.Current.CancellationToken)
            .OrHang("the channel");
        await channel.DeleteQueueAsync(
                "missing-" + Guid.NewGuid().ToString("N"),
                TestContext.Current.CancellationToken)
            .OrHang("the delete of a missing queue");
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task DeletingAQueueThatHoldsAMessageDeletesIt()
    {
        var time = new FakeTimeProvider(Start);
        var connection = await ConnectAsync(Settings(), new ConnectionListener(), time, ct: TestContext.Current.CancellationToken);
        var channel = await connection.OpenChannelAsync(new ChannelListener(), TestContext.Current.CancellationToken)
            .OrHang("the channel");
        string queue = await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");
        await channel.BindQueueAsync(queue, "oddinfeed", "#", TestContext.Current.CancellationToken)
            .OrHang("the bind");
        string message = BrokerClient.EventMessage("od:match:701");
        await Broker.PublishAsync(message).OrHang("the publish into the queue");
        await channel.DeleteQueueAsync(queue, TestContext.Current.CancellationToken)
            .OrHang("the delete of the queue with a message");
        await Broker.PublishUnroutedAsync(message).OrHang("the publish after the delete");
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task AConnectionLimitOfTheBrokerIsOutOfResources()
    {
        await Broker.SetLimitAsync("max-connections", 1).OrHang("the connection limit");
        await using (var holder = await BrokerClient.ConnectAsync(Broker).OrHang("the holder connection"))
        {
            BrokerException error = await Assert.ThrowsAsync<BrokerException>(() =>
                ConnectAsync(Settings(), new ConnectionListener(), new FakeTimeProvider(Start), ct: TestContext.Current.CancellationToken));
            Assert.Equal(Failure.Resources, error.Failure.Kind);
            Assert.Contains("connection limit", error.Failure.Reason, StringComparison.Ordinal);
            Assert.Contains("is reached", error.Failure.Reason, StringComparison.Ordinal);
            AssertNoToken(error, Broker.Token);
        }
    }

    [Fact]
    public async Task AQueueLimitOfTheBrokerIsOutOfResources()
    {
        await Broker.SetLimitAsync("max-queues", 1).OrHang("the queue limit");
        await using (var holder = await BrokerClient.ConnectAsync(Broker).OrHang("the holder connection"))
        {
            var holderChannel = await holder.CreateChannelAsync(cancellationToken: TestContext.Current.CancellationToken)
                .OrHang("the holder channel");
            await holderChannel.QueueDeclareAsync(
                    "holder-" + Guid.NewGuid().ToString("N"),
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    arguments: null,
                    passive: false,
                    noWait: false,
                    cancellationToken: TestContext.Current.CancellationToken)
                .OrHang("the holder queue");

            var time = new FakeTimeProvider(Start);
            var connection = await ConnectAsync(Settings(), new ConnectionListener(), time, ct: TestContext.Current.CancellationToken);
            var channel = await connection.OpenChannelAsync(new ChannelListener(), TestContext.Current.CancellationToken)
                .OrHang("the channel");
            BrokerException error = await Assert.ThrowsAsync<BrokerException>(() =>
                channel.DeclareQueueAsync(TestContext.Current.CancellationToken));
            Assert.Equal(Failure.Resources, error.Failure.Kind);
            Assert.Equal(406, error.Failure.ReplyCode);
            Assert.Contains("queue limit", error.Failure.Reason, StringComparison.Ordinal);
            Assert.Contains("is reached", error.Failure.Reason, StringComparison.Ordinal);
            Assert.False(error.ConnectionLost);
            CloseReport report = await connection.CloseAsync().OrHang("the close");
            Assert.True(report.AllEnded);
        }

        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task ASilentBrokerTimesOutADeclareAndTheConnectionGoesOn()
    {
        var time = new FakeTimeProvider(Start);
        TimeSpan stepLimit = TimeSpan.FromSeconds(30);
        var settings = Settings(stepLimit: stepLimit, heartbeat: TimeSpan.FromSeconds(10));
        var connection = await ConnectAsync(settings, new ConnectionListener(), time, ct: TestContext.Current.CancellationToken);
        var silentListener = new ChannelListener();
        var silent = await connection.OpenChannelAsync(silentListener, TestContext.Current.CancellationToken)
            .OrHang("the silent channel");

        Broker.PauseForwarding();
        Task<string> declaring = silent.DeclareQueueAsync(TestContext.Current.CancellationToken);
        time.Advance(stepLimit);
        BrokerException error = await Assert.ThrowsAsync<BrokerException>(() => declaring);
        Assert.True(error.TimedOut);
        Assert.False(error.ConnectionLost);

        BrokerException later = await Assert.ThrowsAsync<BrokerException>(() =>
            silent.DeclareQueueAsync(TestContext.Current.CancellationToken));
        Assert.True(later.TimedOut);

        Broker.ResumeForwarding();
        var listener = new ChannelListener();
        var channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken)
            .OrHang("the channel after the relay resumed");
        string queue = await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");
        await channel.BindQueueAsync(queue, "oddinfeed", "#", TestContext.Current.CancellationToken)
            .OrHang("the bind");
        await channel.QosAsync(1, TestContext.Current.CancellationToken).OrHang("the qos");
        await channel.ConsumeAsync(queue, autoAck: false, TestContext.Current.CancellationToken)
            .OrHang("the consume");
        string message = BrokerClient.EventMessage("od:match:301");
        await Broker.PublishAsync(message).OrHang("the publish");
        ReceivedDelivery delivery = await listener.NextAsync("the delivery after the relay resumed");
        Assert.Contains("od:match:301", Encoding.UTF8.GetString(delivery.Body), StringComparison.Ordinal);
        await channel.AckAsync(delivery.DeliveryTag, TestContext.Current.CancellationToken).OrHang("the ack");
        await channel.CloseAsync().OrHang("the channel close");
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task ASilentBrokerTimesOutAnOpenChannel()
    {
        var time = new FakeTimeProvider(Start);
        TimeSpan stepLimit = TimeSpan.FromSeconds(30);
        var settings = Settings(stepLimit: stepLimit);
        var connection = await ConnectAsync(settings, new ConnectionListener(), time, ct: TestContext.Current.CancellationToken);
        Broker.PauseForwarding();
        Task<IBrokerChannel> opening = connection.OpenChannelAsync(
            new ChannelListener(),
            TestContext.Current.CancellationToken);
        time.Advance(stepLimit);
        BrokerException error = await Assert.ThrowsAsync<BrokerException>(() => opening);
        Assert.True(error.TimedOut);
        Assert.False(error.ConnectionLost);

        Broker.ResumeForwarding();
        var channel = await connection.OpenChannelAsync(new ChannelListener(), TestContext.Current.CancellationToken)
            .OrHang("the channel after the relay resumed");
        Assert.NotEmpty(await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare"));
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task ASilentBrokerTimesOutAChannelClose()
    {
        var time = new FakeTimeProvider(Start);
        TimeSpan stepLimit = TimeSpan.FromSeconds(30);
        var settings = Settings(stepLimit: stepLimit);
        var connection = await ConnectAsync(settings, new ConnectionListener(), time, ct: TestContext.Current.CancellationToken);
        var channel = await connection.OpenChannelAsync(new ChannelListener(), TestContext.Current.CancellationToken)
            .OrHang("the channel");
        await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");

        Broker.PauseForwarding();
        Task closing = channel.CloseAsync();
        time.Advance(stepLimit);
        await closing.OrHang("the channel close with a silent broker");
        Broker.ResumeForwarding();
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task AConnectThatGetsNoAnswerEndsByTheStepLimit()
    {
        Broker.PauseForwarding();
        var settings = Settings(stepLimit: TimeSpan.FromMilliseconds(300));
        BrokerException error = await Assert.ThrowsAsync<BrokerException>(() =>
            ConnectAsync(settings, new ConnectionListener(), new FakeTimeProvider(Start), ct: TestContext.Current.CancellationToken));
        Assert.True(error.TimedOut);
        Broker.ResumeForwarding();
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task ClosingTheConnectionLeavesNoSocketAndSaysEverythingEnded()
    {
        var time = new FakeTimeProvider(Start);
        var connectionListener = new ConnectionListener();
        var connection = await ConnectAsync(Settings(), connectionListener, time, ct: TestContext.Current.CancellationToken);
        var listener = new ChannelListener();
        var channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken)
            .OrHang("the channel");
        await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");

        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        Assert.Null(report.NotEnded);
        Assert.Equal(0, connectionListener.LostCount);
        Assert.Equal(0, listener.LostCount);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task ClosingAfterACutSaysEverythingEnded()
    {
        var time = new FakeTimeProvider(Start);
        var connectionListener = new ConnectionListener();
        var connection = await ConnectAsync(Settings(), connectionListener, time, ct: TestContext.Current.CancellationToken);
        var channel = await connection.OpenChannelAsync(new ChannelListener(), TestContext.Current.CancellationToken)
            .OrHang("the channel");
        await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");
        await Broker.CutConnectionsAsync().OrHang("cutting the connections");
        await connectionListener.LostTask.OrHang("the lost connection");

        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        Assert.Equal(1, connectionListener.LostCount);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task CuttingTheConnectionResetsItsSocketAndCloseStillEnds()
    {
        var time = new FakeTimeProvider(Start);
        var connectionListener = new ConnectionListener();
        var connection = await ConnectAsync(Settings(), connectionListener, time, ct: TestContext.Current.CancellationToken);
        var channel = await connection.OpenChannelAsync(new ChannelListener(), TestContext.Current.CancellationToken)
            .OrHang("the channel");
        await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");

        connection.Cut();
        connection.Cut();
        CloseReport report = await connection.CloseAsync().OrHang("the close after a cut");
        Assert.True(report.AllEnded);
        Assert.Equal(0, connectionListener.LostCount);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task ClosingWithASilentBrokerReturnsAfterGraceAndCut()
    {
        var time = new FakeTimeProvider(Start);
        TimeSpan grace = TimeSpan.FromSeconds(30);
        var settings = Settings(closeGrace: grace, closeLimit: TimeSpan.FromSeconds(10));
        var connection = await ConnectAsync(settings, new ConnectionListener(), time, ct: TestContext.Current.CancellationToken);
        var channel = await connection.OpenChannelAsync(new ChannelListener(), TestContext.Current.CancellationToken)
            .OrHang("the channel");
        await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");

        Broker.PauseForwarding();
        Task<CloseReport> closing = connection.CloseAsync();
        time.Advance(grace);
        CloseReport report = await closing.OrHang("the close with a silent broker");
        Assert.True(report.AllEnded);
        Broker.ResumeForwarding();
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task ClosingTwiceAtOnceReturnsTheSameReport()
    {
        var time = new FakeTimeProvider(Start);
        var connection = await ConnectAsync(Settings(), new ConnectionListener(), time, ct: TestContext.Current.CancellationToken);
        Task<CloseReport> first = connection.CloseAsync();
        Task<CloseReport> second = connection.CloseAsync();
        Assert.Same(first, second);
        CloseReport report = await first.OrHang("the close");
        Assert.True(report.AllEnded);
        CloseReport third = await connection.CloseAsync().OrHang("the second close");
        Assert.Same(report, third);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task ClosingWhileADeliveryIsHeldInTheListener()
    {
        var time = new FakeTimeProvider(Start);
        TimeSpan grace = TimeSpan.FromSeconds(1);
        var settings = Settings(closeGrace: grace, closeLimit: TimeSpan.FromSeconds(10));
        var connection = await ConnectAsync(settings, new ConnectionListener(), time, ct: TestContext.Current.CancellationToken);
        using var listener = new HoldingChannelListener();
        var channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken)
            .OrHang("the channel");
        string queue = await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");
        await channel.BindQueueAsync(queue, "oddinfeed", "#", TestContext.Current.CancellationToken)
            .OrHang("the bind");
        await channel.QosAsync(1, TestContext.Current.CancellationToken).OrHang("the qos");
        await channel.ConsumeAsync(queue, autoAck: false, TestContext.Current.CancellationToken)
            .OrHang("the consume");
        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:401")).OrHang("the publish");
        await listener.Entered.OrHang("the delivery in the listener");

        Task<CloseReport> closing = connection.CloseAsync();
        time.Advance(grace);
        listener.Release();
        CloseReport report = await closing.OrHang("the close during a delivery");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task ACancelledConnectLeavesNoConnectionAtEachStage()
    {
        // TCP accepted and silent
        Broker.PauseForwarding();
        using (var cancellation = new CancellationTokenSource())
        {
            Task<IBrokerConnection> connecting = ConnectAsync(
                Settings(stepLimit: TimeSpan.FromSeconds(30)),
                new ConnectionListener(),
                new FakeTimeProvider(Start),
                ct: cancellation.Token);
            await Broker.WaitForRelayConnectionAsync().OrHang("the relay to accept the connection");
            await cancellation.CancelAsync();
            OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => connecting);
            Assert.Equal(cancellation.Token, error.CancellationToken);
            Broker.ResumeForwarding();
            await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
        }

        // after TLS
        await using var listener = new TlsListener(TestCertificates.ServerCertificate);
        using (var cancellation = new CancellationTokenSource())
        {
            var settings = Settings(
                host: "127.0.0.1",
                port: listener.Port,
                stepLimit: TimeSpan.FromSeconds(30));
            Task<IBrokerConnection> connecting = ConnectAsync(
                settings,
                new ConnectionListener(),
                new FakeTimeProvider(Start),
                ct: cancellation.Token);
            await listener.HandshakeCompleted.OrHang("the TLS handshake");
            await cancellation.CancelAsync();
            OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => connecting);
            Assert.Equal(cancellation.Token, error.CancellationToken);
            await listener.WhenNoConnectionsAsync().OrHang("the listener to have no connection");
        }
    }

    [Fact]
    public async Task ADeliveryCarriesTheMessageTimestampAsSentOrNull()
    {
        var time = new FakeTimeProvider(Start);
        var connection = await ConnectAsync(Settings(), new ConnectionListener(), time, ct: TestContext.Current.CancellationToken);
        var listener = new ChannelListener();
        var channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken)
            .OrHang("the channel");
        string queue = await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");
        await channel.BindQueueAsync(queue, "oddinfeed", "#", TestContext.Current.CancellationToken)
            .OrHang("the bind");
        await channel.QosAsync(1, TestContext.Current.CancellationToken).OrHang("the qos");
        await channel.ConsumeAsync(queue, autoAck: false, TestContext.Current.CancellationToken)
            .OrHang("the consume");

        await using (IConnection publisher = await BrokerClient.ConnectAsync(Broker).OrHang("the publisher"))
        await using (IChannel publishing = await publisher
            .CreateChannelAsync(cancellationToken: TestContext.Current.CancellationToken)
            .OrHang("the publishing channel"))
        {
            await publishing.BasicPublishAsync(
                "oddinfeed",
                "od:match:501",
                mandatory: false,
                new BasicProperties { Timestamp = new AmqpTimestamp(1_700_000_000L) },
                Encoding.UTF8.GetBytes(BrokerClient.EventMessage("od:match:501")),
                TestContext.Current.CancellationToken);
            ReceivedDelivery withTimestamp = await listener.NextAsync("the delivery with a timestamp");
            Assert.Equal(1_700_000_000_000L, withTimestamp.SentAt);
            await channel.AckAsync(withTimestamp.DeliveryTag, TestContext.Current.CancellationToken)
                .OrHang("the first ack");

            await publishing.BasicPublishAsync(
                "oddinfeed",
                "od:match:502",
                mandatory: false,
                new BasicProperties(),
                Encoding.UTF8.GetBytes(BrokerClient.EventMessage("od:match:502")),
                TestContext.Current.CancellationToken);
            ReceivedDelivery withoutTimestamp = await listener.NextAsync("the delivery without a timestamp");
            Assert.Null(withoutTimestamp.SentAt);
            await channel.AckAsync(withoutTimestamp.DeliveryTag, TestContext.Current.CancellationToken)
                .OrHang("the second ack");

            await publishing.BasicPublishAsync(
                "oddinfeed",
                "od:match:503",
                mandatory: false,
                new BasicProperties { Timestamp = new AmqpTimestamp(253_402_300_800L) },
                Encoding.UTF8.GetBytes(BrokerClient.EventMessage("od:match:503")),
                TestContext.Current.CancellationToken);
            ReceivedDelivery outOfRange = await listener.NextAsync("the delivery with a timestamp out of range");
            Assert.Equal(253_402_300_800_000L, outOfRange.SentAt);
            await channel.AckAsync(outOfRange.DeliveryTag, TestContext.Current.CancellationToken)
                .OrHang("the third ack");

            await publishing.BasicPublishAsync(
                "oddinfeed",
                "od:match:504",
                mandatory: false,
                new BasicProperties
                {
                    Timestamp = new AmqpTimestamp(1_700_000_000L),
                    Headers = new Dictionary<string, object?> { ["timestamp_in_ms"] = 1_700_000_123_456L },
                },
                Encoding.UTF8.GetBytes(BrokerClient.EventMessage("od:match:504")),
                TestContext.Current.CancellationToken);
            ReceivedDelivery withHeader = await listener.NextAsync("the delivery with the header");
            Assert.Equal(1_700_000_123_456L, withHeader.SentAt);
            await channel.AckAsync(withHeader.DeliveryTag, TestContext.Current.CancellationToken)
                .OrHang("the fourth ack");
        }

        await channel.CloseAsync().OrHang("the channel close");
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task ClosingWhenTheConnectionIsLostDuringTheNormalCloseSaysEverythingEnded()
    {
        var time = new FakeTimeProvider(Start);
        var connectionListener = new ConnectionListener();
        var connection = await ConnectAsync(Settings(), connectionListener, time, ct: TestContext.Current.CancellationToken);
        var channel = await connection.OpenChannelAsync(new ChannelListener(), TestContext.Current.CancellationToken)
            .OrHang("the channel");
        await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");

        Broker.PauseForwarding();
        Task<CloseReport> closing = connection.CloseAsync();
        await Broker.CutConnectionsAsync().OrHang("cutting the connections");
        CloseReport report = await closing.OrHang("the close after the loss");
        Assert.True(report.AllEnded);
        Broker.ResumeForwarding();
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task AStepCancelledByTheCallerLeavesTheChannelUnusable()
    {
        var time = new FakeTimeProvider(Start);
        var connection = await ConnectAsync(Settings(), new ConnectionListener(), time, ct: TestContext.Current.CancellationToken);
        var channel = await connection.OpenChannelAsync(new ChannelListener(), TestContext.Current.CancellationToken)
            .OrHang("the channel");
        await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");

        Broker.PauseForwarding();
        using var cancellation = new CancellationTokenSource();
        Task<string> declaring = channel.DeclareQueueAsync(cancellation.Token);
        await cancellation.CancelAsync();
        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => declaring);
        Assert.Equal(cancellation.Token, error.CancellationToken);

        BrokerException later = await Assert.ThrowsAsync<BrokerException>(
            () => channel.DeclareQueueAsync(TestContext.Current.CancellationToken));
        Assert.False(later.TimedOut);
        Assert.Contains("unknown", later.Message, StringComparison.OrdinalIgnoreCase);

        Broker.ResumeForwarding();
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task TwoConnectionsOfOneConnectorShareTheCallbackFailureCount()
    {
        var logger = new RecordingLogger();
        var connector = new RabbitBrokerConnector(Settings(), logger, new FakeTimeProvider(Start));
        IBrokerConnection first = await connector.ConnectAsync(
                Broker.VirtualHost,
                new ThrowingConnectionListener(),
                TestContext.Current.CancellationToken)
            .OrHang("the first connection");
        IBrokerConnection second = await connector.ConnectAsync(
                Broker.VirtualHost,
                new ThrowingConnectionListener(),
                TestContext.Current.CancellationToken)
            .OrHang("the second connection");

        await Broker.CutConnectionsAsync().OrHang("cutting the connections");
        await logger.WhenLinesAsync(2).OrHang("the two callback failures");
        Assert.Equal(1, logger.Lines.Count(line => line.Level == LogLevel.Error));
        Assert.Equal(1, logger.Lines.Count(line => line.Level == LogLevel.Debug));

        CloseReport firstReport = await first.CloseAsync().OrHang("the first close");
        CloseReport secondReport = await second.CloseAsync().OrHang("the second close");
        Assert.True(firstReport.AllEnded);
        Assert.True(secondReport.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task TlsCannotBeSwitchedOffByTheConfiguration()
    {
        var configuration = new TestFeedConfiguration
        {
            Host = Broker.Host,
            Port = Broker.Port,
            AccessToken = Broker.Token,
            UseSsl = false,
            Options = new FeedOptions
            {
                MessagingTrustedCertificates = [TestCertificates.AuthorityCertificate()]
            }
        };
        Assert.False(configuration.UseSsl);
        AmqpSettings settings = AmqpSettings.Of(FeedSettings.From(configuration), "broker-port-test");
        var connection = await ConnectAsync(
            settings,
            new ConnectionListener(),
            new FakeTimeProvider(Start),
            ct: TestContext.Current.CancellationToken);
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");

        await using var listener = new TlsListener(TestCertificates.ServerCertificate);
        var untrusted = configuration with
        {
            Host = "127.0.0.1",
            Port = listener.Port,
            Options = new FeedOptions
            {
                MessagingTrustedCertificates = [TestCertificates.ForeignAuthorityCertificate()]
            }
        };
        AmqpSettings untrustedSettings = AmqpSettings.Of(FeedSettings.From(untrusted), "broker-port-test");
        BrokerException error = await Assert.ThrowsAsync<BrokerException>(() =>
            ConnectAsync(
                untrustedSettings,
                new ConnectionListener(),
                new FakeTimeProvider(Start),
                ct: TestContext.Current.CancellationToken));
        Assert.False(error.TimedOut);
        Assert.Contains("certificate", error.Failure.Reason, StringComparison.OrdinalIgnoreCase);
        await listener.Accepted.OrHang("the listener to accept the connection");
        await listener.WhenNoConnectionsAsync().OrHang("the listener to have no connection");
        Assert.Equal(0, listener.ApplicationBytes);
    }

    [Fact]
    public async Task AConnectToAServerThatNeverSendsConnectionStartTimesOut()
    {
        await using var listener = new TlsListener(TestCertificates.ServerCertificate);
        var settings = Settings(
            host: "127.0.0.1",
            port: listener.Port,
            trusted: [TestCertificates.AuthorityCertificate()],
            stepLimit: TimeSpan.FromMilliseconds(300));
        BrokerException error = await Assert.ThrowsAsync<BrokerException>(() =>
            ConnectAsync(
                settings,
                new ConnectionListener(),
                new FakeTimeProvider(Start),
                ct: TestContext.Current.CancellationToken));
        Assert.True(error.TimedOut);
        await listener.WhenNoConnectionsAsync().OrHang("the listener to have no connection");
    }

    private static void AssertNoToken(Exception exception, string token)
    {
        Assert.DoesNotContain(token, exception.Message);
        Assert.DoesNotContain(token, exception.ToString());
        for (Exception? current = exception.InnerException; current is not null; current = current.InnerException)
        {
            Assert.DoesNotContain(token, current.Message);
            Assert.DoesNotContain(token, current.ToString());
        }
    }

    private AmqpSettings Settings(
        string? token = null,
        string? host = null,
        int? port = null,
        IReadOnlyList<X509Certificate2>? trusted = null,
        bool systemTrust = false,
        TimeSpan? stepLimit = null,
        TimeSpan? closeGrace = null,
        TimeSpan? closeLimit = null,
        TimeSpan? heartbeat = null,
        int maxMessageSize = 1 << 20)
    {
        IReadOnlyList<X509Certificate2>? certificates = systemTrust
            ? null
            : trusted ?? [TestCertificates.AuthorityCertificate()];
        return new AmqpSettings(
            host ?? Broker.Host,
            port ?? Broker.Port,
            token ?? Broker.Token,
            "broker-port-test",
            certificates,
            heartbeat ?? TimeSpan.FromSeconds(10),
            stepLimit ?? TimeSpan.FromSeconds(10),
            maxMessageSize,
            200,
            closeGrace ?? TimeSpan.FromSeconds(1),
            closeLimit ?? TimeSpan.FromSeconds(8));
    }

    private sealed record TestFeedConfiguration : IFeedConfiguration, IFeedOptionsConfiguration
    {
        public string AccessToken { get; init; } = "token";

        public CultureInfo DefaultLocale { get; init; } = CultureInfo.GetCultureInfo("en");

        public int MaxInactivitySeconds { get; init; } = 20;

        public int MaxRecoveryExecutionMinutes { get; init; } = 360;

        public int? NodeId { get; init; }

        public ExceptionHandlingStrategy ExceptionHandlingStrategy { get; init; } = ExceptionHandlingStrategy.THROW;

        public string Host { get; init; } = "mq.invalid";

        public int Port { get; init; } = 5671;

        public bool UseSsl { get; init; } = true;

        public string ApiHost { get; init; } = "api.invalid";

        public bool UseApiSsl { get; init; } = true;

        public int HttpClientTimeout { get; init; } = 30;

        public int InitialSnapshotTimeInMinutes { get; init; }

        public FeedOptions Options { get; init; } = new();
    }

    private async Task<IBrokerConnection> ConnectAsync(
        AmqpSettings settings,
        IConnectionListener listener,
        TimeProvider time,
        string? virtualHost = null,
        CancellationToken ct = default)
    {
        var connector = new RabbitBrokerConnector(settings, NullLogger.Instance, time);
        return await connector.ConnectAsync(virtualHost ?? Broker.VirtualHost, listener, ct).OrHang("the connection");
    }

    private sealed record ReceivedDelivery(
        ulong DeliveryTag,
        string RoutingKey,
        string? ContentEncoding,
        long? SentAt,
        byte[] Body);

    private sealed class ConnectionListener : IConnectionListener
    {
        private readonly TaskCompletionSource<BrokerFailure> _lost =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _lostCount;

        internal Task<BrokerFailure> LostTask => _lost.Task;

        internal int LostCount => Volatile.Read(ref _lostCount);

        public void Lost(BrokerFailure failure)
        {
            Interlocked.Increment(ref _lostCount);
            _lost.TrySetResult(failure);
        }
    }

    private sealed class ThrowingConnectionListener : IConnectionListener
    {
        public void Lost(BrokerFailure failure) => throw new InvalidOperationException("the listener failed");
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<(LogLevel Level, string Text)> _lines = [];
        private readonly List<(int Count, TaskCompletionSource Signal)> _waiters = [];

        internal IReadOnlyList<(LogLevel Level, string Text)> Lines
        {
            get
            {
                lock (_lines)
                    return [.. _lines];
            }
        }

        internal Task WhenLinesAsync(int count)
        {
            lock (_lines)
            {
                if (_lines.Count >= count)
                    return Task.CompletedTask;
                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, signal));
                return signal.Task;
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_lines)
            {
                _lines.Add((logLevel, formatter(state, exception)));
                for (int i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Count <= _lines.Count)
                    {
                        _waiters[i].Signal.TrySetResult();
                        _waiters.RemoveAt(i);
                    }
                }
            }
        }
    }

    private sealed class ChannelListener : IChannelListener
    {
        private readonly Channel<ReceivedDelivery> _deliveries = Channel.CreateUnbounded<ReceivedDelivery>();
        private readonly TaskCompletionSource<BrokerFailure> _lost =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _lostCount;
        private int _deliveredCount;

        internal Task<BrokerFailure> LostTask => _lost.Task;

        internal int LostCount => Volatile.Read(ref _lostCount);

        internal int DeliveredCount => Volatile.Read(ref _deliveredCount);

        internal Task<ReceivedDelivery> NextAsync(string what) =>
            _deliveries.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang(what);

        /// <summary>Read it only after <see cref="LostTask"/>.</summary>
        internal bool ConnectionLost { get; private set; }

        public void Lost(BrokerFailure failure, bool connectionLost)
        {
            ConnectionLost = connectionLost;
            Interlocked.Increment(ref _lostCount);
            _lost.TrySetResult(failure);
        }

        public void Delivered(in BrokerDelivery delivery)
        {
            Interlocked.Increment(ref _deliveredCount);
            _deliveries.Writer.TryWrite(new ReceivedDelivery(
                delivery.DeliveryTag,
                delivery.RoutingKey,
                delivery.ContentEncoding,
                delivery.SentAt,
                delivery.Body.ToArray()));
        }
    }

    private sealed class ThrowingChannelListener : IChannelListener
    {
        private readonly TaskCompletionSource<BrokerFailure> _lost =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _lostCount;
        private int _deliveredCount;

        internal Task<BrokerFailure> LostTask => _lost.Task;

        internal int LostCount => Volatile.Read(ref _lostCount);

        internal int DeliveredCount => Volatile.Read(ref _deliveredCount);

        public void Lost(BrokerFailure failure, bool connectionLost)
        {
            Interlocked.Increment(ref _lostCount);
            _lost.TrySetResult(failure);
        }

        public void Delivered(in BrokerDelivery delivery)
        {
            Interlocked.Increment(ref _deliveredCount);
            throw new InvalidOperationException("the listener failed");
        }
    }

    private sealed class HoldingChannelListener : IChannelListener, IDisposable
    {
        private readonly ManualResetEventSlim _release = new(false);
        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _deliveredCount;

        internal Task Entered => _entered.Task;

        internal int DeliveredCount => Volatile.Read(ref _deliveredCount);

        internal void Release() => _release.Set();

        public void Lost(BrokerFailure failure, bool connectionLost)
        {
        }

        public void Delivered(in BrokerDelivery delivery)
        {
            Interlocked.Increment(ref _deliveredCount);
            _entered.TrySetResult();
            _release.Wait(CancellationToken.None);
        }

        public void Dispose() => _release.Dispose();
    }
}
