using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>A close while the transport waits, connects or opens a channel again.</summary>
public class BrokerTransportCloseWhileDownTest : LossTests
{
    [Fact]
    public async Task CloseDuringAReconnectPauseTellsNothingMoreAndLeavesNothingOpen()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        await _connectionEvents.WhenAsync(e => e == "recovering").OrHang("the recovering");
        await _time.WhenTimersAsync(1).OrHang("the pause");
        int eventsAtClose = _connectionEvents.Events.Count;

        TransportCloseReport report = await CloseAsync(transport);

        Assert.True(report.AllEnded);
        Assert.True(transport.LoopTask!.IsCompleted);
        Assert.Equal(eventsAtClose, _connectionEvents.Events.Count);
        Assert.Equal(0, _broker.OpenConnections);
        Assert.Equal(0, _broker.OpenChannels);
        Assert.Empty(_broker.Queues);
        await _time.WhenNoTimersAsync().OrHang("no timer is left");
        Assert.Equal(1, _broker.StepCount(FakeBroker.ConnectStep));
    }

    [Fact]
    public async Task CloseDuringAReconnectConnectCutsTheHandshakeAndLeavesNothingOpen()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        _broker.Script(FakeBroker.ConnectStep, StepScript.Pass, StepScript.Hold());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await _broker.WhenStepCountAsync(FakeBroker.ConnectStep, 2).OrHang("the held connect");

        TransportCloseReport report = await CloseAsync(transport);

        Assert.True(report.AllEnded);
        Assert.True(transport.LoopTask!.IsCompleted);
        Assert.Equal(1, _connectionEvents.Events.Count(e => e == "up"));
        Assert.Equal(0, _broker.OpenConnections);
        Assert.Equal(0, _broker.OpenChannels);
        Assert.Empty(_broker.Queues);
        await _time.WhenNoTimersAsync().OrHang("no timer is left");
    }

    [Fact]
    public async Task CloseDuringAReconnectChannelStepLeavesNothingOpen()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        _broker.Script(FakeBroker.ConsumeStep, StepScript.Pass, StepScript.Pass, StepScript.Hold());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await _broker.WhenStepCountAsync(FakeBroker.ConsumeStep, 3).OrHang("the held consume");

        TransportCloseReport report = await CloseAsync(transport);

        Assert.True(report.AllEnded);
        Assert.True(transport.LoopTask!.IsCompleted);
        Assert.Equal(1, _connectionEvents.Events.Count(e => e == "up"));
        Assert.Equal(0, _broker.OpenConnections);
        Assert.Equal(0, _broker.OpenChannels);
        Assert.Empty(_broker.Queues);
        await _time.WhenNoTimersAsync().OrHang("no timer is left");
    }

    [Theory]
    [InlineData("secret-token")]
    [InlineData("closed")]
    public async Task CloseDoesNotWaitForTheFirstConnectsHandshake(string token)
    {
        BrokerTransport transport = Transport(token: token);
        transport.AddSession(["#"], new RecordingSessionEvents());
        _broker.Script(FakeBroker.ConnectStep, StepScript.Hold());
        Task open = transport.OpenAsync("/vhost", TestContext.Current.CancellationToken);
        await _broker.WhenStepCountAsync(FakeBroker.ConnectStep, 1).OrHang("the held connect");

        TransportCloseReport report = await CloseAsync(transport);

        Assert.True(report.AllEnded);
        Assert.True(transport.LoopTask!.IsCompleted);
        Exception error = await Assert.ThrowsAsync<Oddin.OddsFeedSdk.Exceptions.CommunicationException>(
            () => open.OrHang("the open"));
        Assert.StartsWith("Failed to open the feed", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(token, error.Message, StringComparison.Ordinal);
        Assert.Equal(["connecting"], _connectionEvents.Events);
        Assert.Equal(0, _broker.OpenConnections);
        Assert.Equal(0, _broker.OpenChannels);
    }

    [Fact]
    public async Task CloseDuringAChannelReopenPauseTellsNothingAndLeavesNothing()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        CurrentSessionChannel().LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost");
        await _time.WhenTimersAsync(1).OrHang("the pause");
        int eventsAtClose = events.Events.Count;

        TransportCloseReport report = await CloseAsync(transport);

        Assert.True(report.AllEnded);
        Assert.True(transport.LoopTask!.IsCompleted);
        Assert.Equal(eventsAtClose, events.Events.Count);
        Assert.Equal(0, _broker.OpenChannels);
        Assert.Equal(0, _broker.OpenConnections);
        Assert.Empty(_broker.Queues);
        await _time.WhenNoTimersAsync().OrHang("no timer is left");
    }

    [Fact]
    public async Task CloseDuringAChannelReopenStepLeavesNothing()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], events);
        _broker.Script(FakeBroker.DeclareStep, StepScript.Pass, StepScript.Pass, StepScript.Hold());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        CurrentSessionChannel().LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost");
        await _time.WhenTimersAsync(1).OrHang("the pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await _broker.WhenStepCountAsync(FakeBroker.DeclareStep, 3).OrHang("the held declare");

        TransportCloseReport report = await CloseAsync(transport);

        Assert.True(report.AllEnded);
        Assert.True(transport.LoopTask!.IsCompleted);
        Assert.Equal(["lost:" + 1], events.Events);
        Assert.Equal(0, _broker.OpenChannels);
        Assert.Equal(0, _broker.OpenConnections);
        Assert.Empty(_broker.Queues);
        await _time.WhenNoTimersAsync().OrHang("no timer is left");
    }
}
