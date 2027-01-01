using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>The transport against the real broker: reconnect, reopen and close while reconnecting.</summary>
public partial class AmqpTransportTest
{
    [Fact]
    public async Task ALostConnectionIsMadeAgainAndTheSessionsReadOnInANewEpoch()
    {
        var events = new RecordedConnectionEvents();
        BrokerTransport transport = Transport(
            events: events,
            firstBackoff: TimeSpan.FromMilliseconds(100),
            maxBackoff: TimeSpan.FromSeconds(1));
        var session = transport.AddSession(
            RoutingKeys.ForSession(MessageInterest.AllMessages, null),
            new NoSessionEvents());
        await OpenAsync(transport);
        long before = session.Epoch();

        await Broker.CloseConnectionsAsync().OrHang("the close of the connections");
        await events.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down event");
        await events.WhenCountAsync("up", 2).OrHang("the second up");
        events.AssertInOrder("connecting", "up", "down", "recovering", "up");
        Assert.True(session.Epoch() > before);
        Assert.Equal(1, transport.Reconnects);
        Assert.True(transport.IsConnected);

        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:401")).OrHang("publishing");
        RawDelivery delivery = await NextAsync(session.Queue, "the delivery after the reconnect");
        Assert.Equal(session.Epoch(), delivery.Epoch);
        await session.AckAsync(delivery).OrHang("the ack");
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AChannelTheBrokerClosesIsOpenedAgainOnTheLiveConnection()
    {
        var events = new RecordedConnectionEvents();
        var sessionEvents = new ScenarioSessionEvents();
        BrokerTransport transport = Transport(
            events: events,
            firstBackoff: TimeSpan.FromMilliseconds(100),
            maxBackoff: TimeSpan.FromSeconds(1));
        var session = transport.AddSession(
            RoutingKeys.ForSession(MessageInterest.AllMessages, null),
            sessionEvents);
        await OpenAsync(transport);
        sessionEvents.Clear();
        long before = session.Epoch();

        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:402")).OrHang("publishing");
        await NextAsync(session.Queue, "the delivery of the first channel");
        string sessionQueue = await Broker.QueueWithMessageAsync().OrHang("the session's queue");
        await Broker.CloseChannelAsync(sessionQueue).OrHang("the broker's close of the session's channel");
        await sessionEvents.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost event");
        await sessionEvents.WhenAsync(e => e.StartsWith("reopened:", StringComparison.Ordinal))
            .OrHang("the reopened event");
        await WaitUntilAsync(() => session.IsOpen() && session.Epoch() > before, "the session's new channel");
        Assert.Equal(["lost:" + before, "reopened:" + session.Epoch()], sessionEvents.Events);

        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:403")).OrHang("publishing after the reopen");
        RawDelivery next = await NextAsync(session.Queue, "the delivery of the new channel");
        Assert.Equal(session.Epoch(), next.Epoch);
        await session.AckAsync(next).OrHang("the ack");

        // and the SDK's own alive consumer
        string aliveQueue = await Broker.AliveQueueAsync().OrHang("the alive queue");
        await Broker.CloseChannelAsync(aliveQueue).OrHang("the broker's close of the alive channel");
        await WaitUntilAsync(() => !transport.AliveOpen, "the alive channel's loss");
        await WaitUntilAsync(() => transport.AliveOpen, "the alive channel's reopen");
        string newAliveQueue = await Broker.AliveQueueAsync().OrHang("the new alive queue");
        Assert.NotEqual(aliveQueue, newAliveQueue);
        await Broker.PublishAsync(Fixtures.Read(Alive)).OrHang("publishing an alive");
        RawDelivery alive = await NextAsync(transport.AliveQueue, "the alive on the SDK's consumer");
        Assert.Contains(".alive.", alive.RoutingKey, StringComparison.Ordinal);

        Assert.Equal(0, transport.Reconnects);
        Assert.Equal(["connecting", "up"], events.Events);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AChannelThatWillNotOpenIsTriedAgainWithoutLeavingQueuesBehind()
    {
        var events = new RecordedConnectionEvents();
        var sessionEvents = new ScenarioSessionEvents();
        BrokerTransport transport = Transport(
            events: events,
            firstBackoff: TimeSpan.FromMilliseconds(100),
            maxBackoff: TimeSpan.FromSeconds(1));
        var session = transport.AddSession(
            RoutingKeys.ForSession(MessageInterest.AllMessages, null),
            sessionEvents);
        await OpenAsync(transport);
        sessionEvents.Clear();

        await Broker.RemoveExchangeAsync().OrHang("removing the exchange");
        try
        {
            // the queue goes, and every new one fails to bind to the exchange that is gone
            await Broker.DeleteClientQueuesAsync().OrHang("deleting the client queues");
            await WaitUntilAsync(
                () => transport.ChannelRefusals().Streaks.Count == 2
                    && transport.ChannelRefusals().Streaks.All(streak => streak.Count >= 2),
                "two failed reopens of both channels");
            IReadOnlyList<string> queues = await Broker.ClientQueuesAsync().OrHang("the client queues");
            Assert.True(queues.Count <= 2, $"a queue that could not be bound is deleted: {string.Join(", ", queues)}");
        }
        finally
        {
            await Broker.RestoreExchangeAsync().OrHang("restoring the exchange");
        }

        // open again: not "a later epoch", since an attempt under way may already have taken it
        await WaitUntilAsync(() => session.IsOpen() && transport.AliveOpen, "the channels open again");
        Assert.Empty(transport.ChannelRefusals().Streaks);
        Assert.True(transport.ChannelRefusals().Total >= 4, $"refusals: {transport.ChannelRefusals().Total}");
        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:404")).OrHang("publishing");
        RawDelivery delivery = await NextAsync(session.Queue, "the delivery after the reopen");
        Assert.Equal(session.Epoch(), delivery.Epoch);
        await session.AckAsync(delivery).OrHang("the ack");
        await Broker.PublishAsync(Fixtures.Read(Alive)).OrHang("publishing an alive");
        RawDelivery alive = await NextAsync(transport.AliveQueue, "the alive after the reopen");
        Assert.Contains(".alive.", alive.RoutingKey, StringComparison.Ordinal);
        Assert.Empty(transport.ChannelRefusals().Streaks);
        Assert.Equal(["connecting", "up"], events.Events);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ABrokerThatStopsAnsweringIsNoticedByTheHeartbeatAndReconnected()
    {
        var events = new RecordedConnectionEvents();
        BrokerTransport transport = Transport(
            settings: Settings(heartbeat: TimeSpan.FromSeconds(1)),
            events: events,
            firstBackoff: TimeSpan.FromMilliseconds(100),
            maxBackoff: TimeSpan.FromSeconds(1));
        var session = transport.AddSession(
            RoutingKeys.ForSession(MessageInterest.AllMessages, null),
            new NoSessionEvents());
        await OpenAsync(transport);
        long before = session.Epoch();

        Broker.PauseForwarding();
        try
        {
            // frozen with the connection open, as a network that drops everything looks
            await events.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal))
                .OrHang("the down event after the heartbeat stopped");
            Assert.Contains(events.Told, reason => reason.Contains("heartbeat", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Broker.ResumeForwarding();
        }

        await events.WhenCountAsync("up", 2).OrHang("the second up");
        Assert.True(session.Epoch() > before);
        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:405")).OrHang("publishing");
        RawDelivery delivery = await NextAsync(session.Queue, "the delivery after the reconnect");
        Assert.Equal(session.Epoch(), delivery.Epoch);
        await session.AckAsync(delivery).OrHang("the ack");
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ABrokerAtItsConnectionLimitIsRetriedWithTheLongPauseAndSaysSo()
    {
        var events = new RecordedConnectionEvents();
        BrokerTransport transport = Transport(
            events: events,
            random: () => 0.5,
            firstBackoff: TimeSpan.FromMilliseconds(100),
            maxBackoff: TimeSpan.FromSeconds(1),
            resourceBackoff: TimeSpan.FromSeconds(1));
        transport.AddSession(RoutingKeys.ForSession(MessageInterest.AllMessages, null), new NoSessionEvents());
        await OpenAsync(transport);
        await Broker.SetLimitAsync("max-connections", 0).OrHang("the connection limit");
        try
        {
            await Broker.CloseConnectionsAsync().OrHang("the close of the connections");
            await WaitUntilAsync(() => events.Reasons.Count >= 2, "the second recovering");
            Assert.Contains("limit", events.Reasons[1], StringComparison.Ordinal);
            Assert.Equal(1000, events.Waits[1]);
            string told = string.Join(" ", events.Told);
            Assert.DoesNotContain(Broker.Token, told, StringComparison.Ordinal);
            Assert.Contains(TokenMask.Token, told, StringComparison.Ordinal);
        }
        finally
        {
            await Broker.SetLimitAsync("max-connections", -1).OrHang("removing the connection limit");
        }

        await events.WhenCountAsync("up", 2).OrHang("the second up");
        await CloseAsync(transport);
    }

    [Fact]
    public async Task CloseDoesNotWaitForAReconnectsHandshake()
    {
        var events = new RecordedConnectionEvents();
        BrokerTransport transport = Transport(
            settings: Settings(heartbeat: TimeSpan.FromSeconds(1), stepLimit: TimeSpan.FromSeconds(30)),
            events: events,
            firstBackoff: TimeSpan.FromMilliseconds(100),
            maxBackoff: TimeSpan.FromSeconds(1));
        transport.AddSession(RoutingKeys.ForSession(MessageInterest.AllMessages, null), new NoSessionEvents());
        await OpenAsync(transport);
        Broker.PauseForwarding();
        try
        {
            await events.WhenAsync(e => e == "recovering").OrHang("the recovering event");
            // past the first pause, so the reconnect waits on a broker that does not answer
            await Broker.WaitForRelayConnectionsAsync(2).OrHang("the reconnect's connect");
            long started = Clock.GetTimestamp();
            TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
            TimeSpan elapsed = Clock.GetElapsedTime(started);
            Assert.True(elapsed < TimeSpan.FromSeconds(5), $"close while a reconnect waits for the handshake: {elapsed}");
            Assert.True(report.AllEnded, report.NotEnded);
        }
        finally
        {
            Broker.ResumeForwarding();
        }

        Assert.Equal(1, events.Count("up"));
        await Broker.WaitNoConnectionsAsync().OrHang("the connections to end");
        Assert.Equal(0, await Broker.OpenConnectionsAsync().OrHang("the open connections"));
    }

    [Fact]
    public async Task CloseCutsOffADeclareTheBrokerDoesNotAnswer()
    {
        var events = new RecordedConnectionEvents();
        var sessionEvents = new ScenarioSessionEvents();
        BrokerTransport transport = Transport(
            settings: Settings(
                heartbeat: TimeSpan.FromSeconds(60),
                stepLimit: TimeSpan.FromSeconds(20),
                closeGrace: TimeSpan.FromMilliseconds(200)),
            events: events,
            // the time to set the pause before the reopen starts
            firstBackoff: TimeSpan.FromSeconds(1),
            maxBackoff: TimeSpan.FromSeconds(1));
        var session = transport.AddSession(
            RoutingKeys.ForSession(MessageInterest.AllMessages, null),
            sessionEvents);
        await OpenAsync(transport);
        sessionEvents.Clear();

        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:406")).OrHang("publishing");
        await NextAsync(session.Queue, "the delivery of the session");
        string sessionQueue = await Broker.QueueWithMessageAsync().OrHang("the session's queue");
        await Broker.CloseChannelAsync(sessionQueue).OrHang("the broker's close of the session's channel");
        await sessionEvents.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost event");

        // the reopen's channel.open is answered; the declare after it is held back from the broker
        Broker.PauseAfterNextBrokerChunk();
        await Broker.WhenClientBytesAreHeldAsync().OrHang("the declare held back from the broker");
        long started = Clock.GetTimestamp();
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        TimeSpan elapsed = Clock.GetElapsedTime(started);
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"close with a channel waiting on the broker: {elapsed}");
        Assert.True(report.AllEnded, report.NotEnded);
        Broker.ResumeForwarding();
        await Broker.WaitNoConnectionsAsync().OrHang("the connections to end");
        Assert.Equal(0, await Broker.OpenConnectionsAsync().OrHang("the open connections"));
    }
}
