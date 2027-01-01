using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>The open, the alive queue's own limit and the losses only a later step notices.</summary>
public class BrokerTransportLeftItemsTest
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly ManualTimeProvider _time = new(Start);
    private readonly FakeBroker _broker = new();
    private readonly RecordingConnectionEvents _connectionEvents = new();
    private readonly RecordingLogger _logger = new();

    [Fact]
    public async Task AnOpenWithAnAlreadyCancelledTokenStartsNothing()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());

        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => transport.OpenAsync("/vhost", cancellation.Token).OrHang("the open"));
        await transport.LoopTask!.OrHang("the loop");

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(0, _broker.StepCount(FakeBroker.ConnectStep));
        Assert.Empty(_broker.Connections);
        Assert.Empty(_connectionEvents.Events);
        Assert.True(transport.LoopTask!.IsCompleted);
        Assert.False(transport.IsConnected);
        TransportCloseReport report = await CloseAsync(transport);
        Assert.True(report.AllEnded);
    }

    [Fact]
    public async Task TheAliveQueueKeepsBodiesOfExactlyOneMebibyteAndDropsOneByteMore()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel alive = _broker.Channels[0];
        byte[] half = new byte[512 * 1024];

        alive.Deliver(1, "-.-.-.alive.-.-.-.-", half);
        alive.Deliver(2, "-.-.-.alive.-.-.-.-", half);
        Assert.Equal(2, transport.AliveQueue.Size);
        Assert.Equal(0, transport.AliveQueue.Overflowed);

        alive.Deliver(3, "-.-.-.alive.-.-.-.-", [1]);
        Assert.Equal(2, transport.AliveQueue.Size);
        Assert.Equal(1, transport.AliveQueue.Overflowed);
        Assert.True(transport.AliveOpen);
        Assert.True(transport.IsConnected);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ALostConnectionOnlyTheOrphanCleanupNoticesTellsOneDownAndNoLost()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        _broker.Script(FakeBroker.BindStep, StepScript.Pass, StepScript.Pass, StepScript.Fail());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        session.Reset();
        await _broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 2).OrHang("the failed reopen closed");
        _broker.Script(
            FakeBroker.DeleteQueueStep,
            StepScript.Fail(FakeBroker.BrokerError("the connection was lost", connectionLost: true)));

        session.Close();
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");

        Assert.False(transport.IsConnected);
        Assert.Single(_connectionEvents.Events, e => e.StartsWith("down:", StringComparison.Ordinal));
        Assert.Empty(events.Events);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ASessionAlreadyConsumingLostWhileALaterOneOpensFailsNothingAndIsToldOnce()
    {
        var eventsA = new RecordingSessionEvents();
        var eventsB = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var sessionA = transport.AddSession(["a"], eventsA);
        var sessionB = transport.AddSession(["b"], eventsB);
        _broker.Script(FakeBroker.ConsumeStep, StepScript.Pass, StepScript.Pass, StepScript.Hold());
        Task open = transport.OpenAsync("/vhost", TestContext.Current.CancellationToken);
        await _broker.WhenStepCountAsync(FakeBroker.ConsumeStep, 3).OrHang("the held consume of B");
        _broker.Channels[1].LoseChannel();
        _broker.Release(FakeBroker.ConsumeStep);
        await open.OrHang("the open");
        await eventsA.WhenAsync(e => e == "lost:1").OrHang("A's lost");

        Assert.Equal(["connecting", "up"], _connectionEvents.Events);
        Assert.Equal(["reopened:1", "lost:1"], eventsA.Events);
        Assert.Equal(["reopened:1"], eventsB.Events);
        Assert.True(transport.IsConnected);
        Assert.False(sessionA.IsOpen());
        Assert.True(sessionB.IsOpen());
        _broker.Channels[2].Deliver(1, "key", [1]);
        Assert.Equal(1, sessionB.Queue.Size);

        await _time.WhenTimersAsync(1).OrHang("A's pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await eventsA.WhenAsync(e => e == "reopened:2").OrHang("A's reopened");
        Assert.True(sessionA.IsOpen());
        Assert.Equal(2, sessionA.Epoch());
        await CloseAsync(transport);
    }

    private BrokerTransport Transport()
    {
        var settings = new AmqpSettings(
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
            TimeSpan.FromSeconds(10));
        return new BrokerTransport(
            settings,
            _broker,
            "oddinfeed",
            FeedClock.Of(_time),
            _connectionEvents,
            _logger,
            aliveAtReceipt: null,
            random: () => 0.5);
    }

    private static async Task<TransportCloseReport> CloseAsync(BrokerTransport transport)
    {
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        return report;
    }
}
