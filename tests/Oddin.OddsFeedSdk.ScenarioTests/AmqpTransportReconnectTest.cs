using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>The transport against the real broker: a cut connection, a broker down at the open and the connection limit.</summary>
public class AmqpTransportReconnectTest : ScenarioTest
{
    public AmqpTransportReconnectTest(FakeBroker broker)
        : base(broker)
    {
    }

    [Fact]
    public async Task AConnectionCutByTheNetworkIsMadeAgainAndTheSessionsReadOn()
    {
        var events = new RecordedConnectionEvents();
        BrokerTransport transport = Transport(
            events,
            firstBackoff: TimeSpan.FromMilliseconds(100),
            maxBackoff: TimeSpan.FromSeconds(1));
        var session = transport.AddSession(
            RoutingKeys.ForSession(MessageInterest.AllMessages, null),
            new NoSessionEvents());
        await transport.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken).OrHang("the open");
        long before = session.Epoch();

        await Broker.CutConnectionsAsync().OrHang("the cut of the connections");
        await events.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down event");
        await events.WhenCountAsync("up", 2).OrHang("the second up");

        events.AssertInOrder("connecting", "up", "down", "recovering", "up");
        Assert.True(session.Epoch() > before);
        Assert.Equal(1, transport.Reconnects);
        Assert.True(transport.IsConnected);

        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:501")).OrHang("publishing");
        RawDelivery delivery = await NextAsync(session.Queue, "the delivery after the reconnect");
        Assert.Equal(session.Epoch(), delivery.Epoch);
        await session.AckAsync(delivery).OrHang("the ack");
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AnOpenAgainstABrokerThatIsDownFailsAndLeavesNothingOpen()
    {
        var events = new RecordedConnectionEvents();
        BrokerTransport transport = Transport(
            events,
            settings: ScenarioTransports.Settings(
                Broker,
                Broker.Token,
                stepLimit: TimeSpan.FromMilliseconds(500)));
        transport.AddSession(["#"], new NoSessionEvents());
        Broker.PauseForwarding();
        try
        {
            Task opening = transport.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken);
            await Broker.WhenClientBytesAreHeldAsync().OrHang("the client's handshake bytes held");
            CommunicationException error = await Assert.ThrowsAsync<CommunicationException>(
                () => opening.OrHang("the open"));
            Assert.StartsWith("Failed to open the feed: the broker", error.Message, StringComparison.Ordinal);
            Assert.Contains("could not be reached", error.Message, StringComparison.Ordinal);
            Assert.Equal(["connecting"], events.Events);
            Assert.False(transport.IsConnected);
            Assert.Equal(0, transport.Reconnects);
        }
        finally
        {
            Broker.ResumeForwarding();
        }

        await Broker.WaitNoConnectionsAsync().OrHang("the connections to end");
        Assert.Equal(0, await Broker.OpenConnectionsAsync().OrHang("the open connections"));
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded, report.NotEnded);
        Assert.True(transport.LoopTask!.IsCompleted);
    }

    [Fact]
    public async Task ARefusedLoginWhileReconnectingEndsTheFeedAfterTheWindow()
    {
        var events = new RecordedConnectionEvents();
        BrokerTransport transport = Transport(
            events,
            random: () => 0.5,
            firstBackoff: TimeSpan.FromMilliseconds(100),
            maxBackoff: TimeSpan.FromSeconds(1),
            resourceBackoff: TimeSpan.FromSeconds(1),
            refusalWindow: TimeSpan.FromSeconds(2));
        transport.AddSession(["#"], new NoSessionEvents());
        try
        {
            await transport.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken).OrHang("the open");
            Broker.RefuseLogin(Broker.Token);
            await Broker.CloseConnectionsAsync().OrHang("the close of the connections");
            await events.WhenAsync(e => e.StartsWith("fatal:", StringComparison.Ordinal)).OrHang("the fatal event");

            Assert.True(transport.HasFailed);
            string fatal = Assert.Single(events.Events, e => e.StartsWith("fatal:", StringComparison.Ordinal));
            Assert.StartsWith("fatal: the broker refused the login ", fatal, StringComparison.Ordinal);
            Assert.DoesNotContain(Broker.Token, string.Join(" ", events.Told), StringComparison.Ordinal);
        }
        finally
        {
            Broker.AllowLogins(Broker.Token);
            await transport.CloseAsync().OrHang("the close");
        }
    }

    /// <summary>
    /// The virtual host takes one connection, and the old one has gone silent while the broker still counts
    /// it: the reconnect is refused by the limit, tried again with the long pause and never ends, and the
    /// feed comes back once the broker lets the old connection go.
    /// </summary>
    [Fact]
    public async Task AConnectionLimitHeldByASilentOldConnectionIsRetriedUntilTheBrokerLetsGo()
    {
        var events = new RecordedConnectionEvents();
        BrokerTransport transport = Transport(
            events,
            settings: ScenarioTransports.Settings(Broker, Broker.Token, heartbeat: TimeSpan.FromSeconds(1)),
            random: () => 0.5,
            firstBackoff: TimeSpan.FromMilliseconds(100),
            maxBackoff: TimeSpan.FromSeconds(1),
            resourceBackoff: TimeSpan.FromMilliseconds(300));
        var session = transport.AddSession(["#"], new NoSessionEvents());
        await Broker.SetLimitAsync("max-connections", 1).OrHang("the connection limit");
        try
        {
            await transport.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken).OrHang("the open");
            long before = session.Epoch();
            // the old connection goes silent; the relay keeps the broker's side open, so the broker still counts it
            Broker.PauseOpenConnections();
            await events.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down event");
            await WaitUntilAsync(
                () => events.Reasons.Any(reason => reason.Contains("limit", StringComparison.Ordinal)),
                "a reconnect refused by the connection limit");
            Assert.DoesNotContain(events.Events, e => e.StartsWith("fatal:", StringComparison.Ordinal));
            Assert.False(transport.HasFailed);

            await events.WhenCountAsync("up", 2).OrHang("the feed to come back once the broker lets go");
            Assert.True(session.Epoch() > before);
            Assert.True(transport.IsConnected);
            Assert.Equal(1, transport.Reconnects);
            Assert.DoesNotContain(events.Events, e => e.StartsWith("fatal:", StringComparison.Ordinal));
            Assert.False(transport.HasFailed);
        }
        finally
        {
            await Broker.SetLimitAsync("max-connections", -1).OrHang("removing the connection limit");
        }

        // a publish through the management API takes a connection of its own: only once the limit is gone
        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:502")).OrHang("publishing");
        RawDelivery delivery = await NextAsync(session.Queue, "the delivery after the reconnect");
        Assert.Equal(session.Epoch(), delivery.Epoch);
        await session.AckAsync(delivery).OrHang("the ack");
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded, report.NotEnded);
    }

    private BrokerTransport Transport(
        RecordedConnectionEvents events,
        AmqpSettings? settings = null,
        Func<double>? random = null,
        TimeSpan? firstBackoff = null,
        TimeSpan? maxBackoff = null,
        TimeSpan? resourceBackoff = null,
        TimeSpan? refusalWindow = null)
    {
        AmqpSettings actual = settings ?? ScenarioTransports.Settings(Broker, Broker.Token);
        return ScenarioTransports.Transport(
            Broker,
            Clock,
            actual,
            events,
            random: random,
            firstBackoff: firstBackoff,
            maxBackoff: maxBackoff,
            resourceBackoff: resourceBackoff,
            refusalWindow: refusalWindow);
    }

    private static async Task<RawDelivery> NextAsync(SessionQueue queue, string what)
    {
        RawDelivery? delivery = await Task.Run(queue.Take, TestContext.Current.CancellationToken).OrHang(what);
        return delivery ?? throw new InvalidOperationException("the queue closed while waiting for " + what);
    }

    private static async Task CloseAsync(BrokerTransport transport)
    {
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded, report.NotEnded);
    }
}
