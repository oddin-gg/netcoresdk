using System.Globalization;
using System.Xml.Linq;
using Oddin.OddsFeedSdk.TestFakes;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

public class ScenarioIsolationTest
{
    private readonly FakeBroker _broker;

    public ScenarioIsolationTest(FakeBroker broker) => _broker = broker;

    [Fact]
    public async Task TwoScenariosStayIsolatedWhileOneSuffersEveryFault()
    {
        var first = new IsolationScenario(_broker);
        var second = new IsolationScenario(_broker);
        try
        {
            await first.InitializeAsync().AsTask().OrHang("the first setup");
            await second.InitializeAsync().AsTask().OrHang("the second setup");
            var signals = new Signals();
            await Task.WhenAll(
                first.RunAsync(signals, isFirst: true),
                second.RunAsync(signals, isFirst: false));
            first.AssertOnlyOwnRestRequests();
            second.AssertOnlyOwnRestRequests();
        }
        finally
        {
            try
            {
                await first.DisposeAsync().AsTask().OrHang("the first teardown");
            }
            finally
            {
                await second.DisposeAsync().AsTask().OrHang("the second teardown");
            }
        }
    }

    private sealed class Signals
    {
        public TaskCompletionSource FirstReady { get; } = New();

        public TaskCompletionSource SecondReady { get; } = New();

        public TaskCompletionSource FaultsStarted { get; } = New();

        public TaskCompletionSource SecondGotAnother { get; } = New();

        public TaskCompletionSource FirstDone { get; } = New();

        /// <summary>The other scenario ends at once with this error, not with a wait that ran out.</summary>
        public void Fail(Exception error)
        {
            foreach (var signal in new[] { FirstReady, SecondReady, FaultsStarted, SecondGotAnother, FirstDone })
                signal.TrySetException(error);
        }

        private static TaskCompletionSource New() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class IsolationScenario : ScenarioTest
    {
        public IsolationScenario(FakeBroker broker)
            : base(broker)
        {
        }

        public async Task RunAsync(Signals signals, bool isFirst)
        {
            try
            {
                var virtualHost = await WhoamiAsync();
                if (isFirst)
                    await RunFirstAsync(signals, virtualHost);
                else
                    await RunSecondAsync(signals, virtualHost);
            }
            catch (Exception error)
            {
                signals.Fail(error);
                throw;
            }
        }

        public void AssertOnlyOwnRestRequests()
        {
            var request = Assert.Single(Rest.Requests());
            Assert.Equal("GET", request.Method);
            Assert.Equal("/v1/users/whoami", request.Path);
        }

        private async Task<string> WhoamiAsync()
        {
            using var http = TestCertificates.CreateClient();
            using var response = await http.GetAsync(
                $"https://{Rest.ApiHost}/v1/users/whoami",
                TestContext.Current.CancellationToken).OrHang("the whoami request");
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
                .OrHang("the whoami answer");
            var root = XDocument.Parse(body).Root!;
            var bookmakerId = int.Parse(root.Attribute("bookmaker_id")!.Value, CultureInfo.InvariantCulture);
            var virtualHost = root.Attribute("virtual_host")!.Value;
            Assert.Equal(Broker.BookmakerId, bookmakerId);
            Assert.Equal(Broker.VirtualHost, virtualHost);
            return virtualHost;
        }

        private async Task RunFirstAsync(Signals signals, string virtualHost)
        {
            var prefix = Broker.BookmakerId.ToString(CultureInfo.InvariantCulture);
            var firstEvent = "od:match:" + prefix + "1";
            var duringSecond = "od:match:" + prefix + "2";
            var sentinel = "od:match:" + prefix + "3";
            var received = new List<string>();

            await using var session1 = await Session.OpenAsync(Broker, virtualHost).OrHang("the first session");
            await PublishAndReceiveAsync(session1, firstEvent, received);
            signals.FirstReady.TrySetResult();

            await signals.SecondReady.Task.OrHang("the second scenario to be ready");
            // Published after the second scenario's first message: one of it that went astray would come before this one.
            await PublishAndReceiveAsync(session1, duringSecond, received);
            signals.FaultsStarted.TrySetResult();

            await Broker.CloseChannelAsync(session1.Consumer.Queue).OrHang("closing the first channel");
            var channelShutdown = await session1.ChannelDown.Task.OrHang("the closed channel");
            Assert.Equal(ShutdownInitiator.Peer, channelShutdown.Initiator);
            Assert.Equal(406, channelShutdown.ReplyCode);
            Assert.True(session1.Connection.IsOpen);

            await Broker.CutConnectionsAsync().OrHang("cutting the connections");
            var cut = await session1.ConnectionDown.Task.OrHang("the cut connection");
            Assert.NotEqual(ShutdownInitiator.Peer, cut.Initiator);
            Assert.NotNull(cut.Exception);
            Assert.False(session1.Connection.IsOpen);

            await using var session2 = await Session.OpenAsync(Broker, virtualHost).OrHang("the second session");
            await Broker.CloseConnectionsAsync().OrHang("closing the connections");
            var closed = await session2.ConnectionDown.Task.OrHang("the closed connection");
            Assert.Equal(ShutdownInitiator.Peer, closed.Initiator);
            Assert.Equal(320, closed.ReplyCode);

            await signals.SecondGotAnother.Task.OrHang("the second scenario to receive another message");

            await using var session3 = await Session.OpenAsync(Broker, virtualHost).OrHang("the third session");
            await PublishAndReceiveAsync(session3, sentinel, received);
            signals.FirstDone.TrySetResult();

            Assert.Equal(new[] { firstEvent, duringSecond, sentinel }, received);
        }

        private async Task RunSecondAsync(Signals signals, string virtualHost)
        {
            var prefix = Broker.BookmakerId.ToString(CultureInfo.InvariantCulture);
            var firstEvent = "od:match:" + prefix + "1";
            var duringFaults = "od:match:" + prefix + "2";
            var sentinel = "od:match:" + prefix + "3";
            var received = new List<string>();

            await using var session = await Session.OpenAsync(Broker, virtualHost).OrHang("the session");
            await signals.FirstReady.Task.OrHang("the first scenario to receive its first message");
            await PublishAndReceiveAsync(session, firstEvent, received);
            signals.SecondReady.TrySetResult();

            await signals.FaultsStarted.Task.OrHang("the faults to start");
            await PublishAndReceiveAsync(session, duringFaults, received);
            signals.SecondGotAnother.TrySetResult();

            // Published after everything of the first scenario: one that went astray would come before this one.
            await signals.FirstDone.Task.OrHang("the first scenario to publish its last message");
            await PublishAndReceiveAsync(session, sentinel, received);

            Assert.Equal(new[] { firstEvent, duringFaults, sentinel }, received);
            Assert.True(session.Connection.IsOpen);
            Assert.True(session.Consumer.Channel.IsOpen);
            Assert.False(session.ConnectionDown.Task.IsCompleted);
            Assert.False(session.ChannelDown.Task.IsCompleted);
        }

        private async Task PublishAndReceiveAsync(Session session, string eventId, List<string> received)
        {
            await Broker.PublishAsync(BrokerClient.EventMessage(eventId)).OrHang($"publishing {eventId}");
            var message = await session.Consumer.NextAsync($"the message {eventId}");
            received.Add(BrokerClient.EventIdOf(message.Body));
        }
    }

    private sealed class Session : IAsyncDisposable
    {
        private Session(
            IConnection connection,
            QueueConsumer consumer,
            TaskCompletionSource<ShutdownEventArgs> connectionDown,
            TaskCompletionSource<ShutdownEventArgs> channelDown)
        {
            Connection = connection;
            Consumer = consumer;
            ConnectionDown = connectionDown;
            ChannelDown = channelDown;
        }

        public IConnection Connection { get; }

        public QueueConsumer Consumer { get; }

        public TaskCompletionSource<ShutdownEventArgs> ConnectionDown { get; }

        public TaskCompletionSource<ShutdownEventArgs> ChannelDown { get; }

        public static async Task<Session> OpenAsync(BrokerSpace space, string virtualHost)
        {
            var factory = BrokerClient.Factory(space);
            factory.VirtualHost = virtualHost;
            var connection = await factory.CreateConnectionAsync(TestContext.Current.CancellationToken);
            try
            {
                var connectionDown = new TaskCompletionSource<ShutdownEventArgs>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                connection.ConnectionShutdownAsync += (_, e) =>
                {
                    connectionDown.TrySetResult(e);
                    return Task.CompletedTask;
                };
                var consumer = await BrokerClient.ConsumeAsync(connection);
                var channelDown = new TaskCompletionSource<ShutdownEventArgs>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                consumer.Channel.ChannelShutdownAsync += (_, e) =>
                {
                    channelDown.TrySetResult(e);
                    return Task.CompletedTask;
                };
                return new Session(connection, consumer, connectionDown, channelDown);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Consumer.DisposeAsync();
            }
            finally
            {
                await Connection.DisposeAsync();
            }
        }
    }
}
