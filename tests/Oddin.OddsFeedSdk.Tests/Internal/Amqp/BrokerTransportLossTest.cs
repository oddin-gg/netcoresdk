using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>Whose loss it is: a session's channel or the connection under it, and when none is told.</summary>
public class BrokerTransportLossTest
{
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly FakeBroker _broker = new();
    private readonly RecordingConnectionEvents _connectionEvents = new();

    /// <summary>The library shuts every channel before it reports the connection; the loop runs in between.</summary>
    [Fact]
    public async Task AChannelShutByTheConnectionsLossBeforeTheConnectionReportsItIsNotToldLost()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();

        _broker.Channels[1].LoseFromConnection();
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");
        _broker.Connections[0].LoseConnection();

        await transport.CloseAsync().OrHang("the close");
        Assert.Empty(events.Events);
        Assert.Equal(["connecting", "up", "down:the connection was lost"], _connectionEvents.Events);
    }

    [Fact]
    public async Task AnAckThatFindsTheConnectionGoneIsTheConnectionsLoss()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        _broker.Script(
            FakeBroker.AckStep,
            StepScript.Fail(FakeBroker.BrokerError("the socket was closed", connectionLost: true)));
        _broker.Channels[1].Deliver(1, "key", [1]);
        Assert.True(session.Queue.TryTake(out RawDelivery? delivery));

        await session.AckAsync(delivery!).OrHang("the ack");
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");

        await transport.CloseAsync().OrHang("the close");
        Assert.Empty(events.Events);
        Assert.Equal(["connecting", "up", "down:the socket was closed"], _connectionEvents.Events);
    }

    /// <summary>The port says so also when the connection has no channel number left, and then nobody else tells.</summary>
    [Fact]
    public async Task AResetWhoseChannelFindsTheConnectionGoneIsTheConnectionsLoss()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        _broker.Script(
            FakeBroker.OpenChannelStep,
            StepScript.Fail(FakeBroker.BrokerError("no channel is left", connectionLost: true)));

        session.Reset();
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");

        Assert.False(transport.IsConnected);
        await transport.CloseAsync().OrHang("the close");
        Assert.Empty(events.Events);
        Assert.Equal(["connecting", "up", "down:no channel is left"], _connectionEvents.Events);
    }

    [Fact]
    public async Task ALossIsNotToldOnceTheSessionIsClosed()
    {
        var eventsA = new RecordingSessionEvents();
        var eventsB = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var sessionA = transport.AddSession(["a"], eventsA);
        var sessionB = transport.AddSession(["b"], eventsB);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        eventsA.Clear();
        FakeBrokerChannel channelA = _broker.Channels[1];

        // the loop is held in B's reopen while A is lost and then closed
        _broker.Script(FakeBroker.DeclareStep, StepScript.Hold());
        sessionB.Reset();
        await _broker.WhenStepCountAsync(FakeBroker.DeclareStep, 4).OrHang("the held declare");
        channelA.LoseChannel();
        sessionA.Close();
        _broker.Release(FakeBroker.DeclareStep);
        await _broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 2).OrHang("A's channel closed");

        await transport.CloseAsync().OrHang("the close");
        Assert.Empty(eventsA.Events);
    }

    private BrokerTransport Transport() =>
        new(
            new AmqpSettings(
                "mq.example.invalid",
                5671,
                "secret-token",
                "of-sdk-test",
                null,
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(5),
                1 << 20,
                10,
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(10)),
            _broker,
            "oddinfeed",
            FeedClock.Of(_time),
            _connectionEvents,
            new RecordingLogger());
}
