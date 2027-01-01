using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

public class BrokerTransportLateAnswerTest
{
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private BrokerTransport Transport(IBrokerConnector connector, IConnectionEvents events) =>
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
            connector,
            "oddinfeed",
            FeedClock.Of(_time),
            events);

    /// <summary>A close from a listener returns at once, and the transport is not connected from then on.</summary>
    [Fact]
    public async Task ACloseFromAListenerLeavesTheTransportNotConnectedWhenItReturns()
    {
        var broker = new FakeBroker();
        var connectionEvents = new RecordingConnectionEvents();
        BrokerTransport transport = Transport(broker, connectionEvents);
        var events = new RecordingSessionEvents();
        transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        bool? connected = null;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        events.OnEvent = e =>
        {
            if (!e.StartsWith("lost:", StringComparison.Ordinal))
                return;
#pragma warning disable VSTHRD110, CA2012
            _ = transport.CloseAsync();
#pragma warning restore VSTHRD110, CA2012
            connected = transport.IsConnected;
            closed.TrySetResult();
        };

        broker.Channels[1].LoseChannel();
        await closed.Task.OrHang("the close from the listener");
        await transport.LoopTask!.OrHang("the loop");

        Assert.False(connected);
    }

    /// <summary>
    /// The connection goes right after the last consume was answered; a session after it was closed
    /// before the open, so that consume is the last one.
    /// </summary>
    [Fact]
    public async Task ALossAfterTheLastConsumeTellsUpThenDownThoughAClosedSessionComesAfterIt()
    {
        var broker = new FakeBroker();
        var connectionEvents = new RecordingConnectionEvents();
        BrokerTransport transport = Transport(broker, connectionEvents);
        var events = new RecordingSessionEvents();
        transport.AddSession(["a"], events);
        BrokerSession closedOne = transport.AddSession(["b"], new RecordingSessionEvents());
        closedOne.Close();
        broker.Script(FakeBroker.ConsumeStep, StepScript.Pass, StepScript.Pass.Then(Loss.Connection));

        Exception? failure = await Record.ExceptionAsync(
            () => transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open"));
        Assert.Null(failure);
        await connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");
        await transport.CloseAsync().OrHang("the close");

        Assert.Equal(2, broker.CompletedCount(FakeBroker.ConsumeStep));
        Assert.Equal(["connecting", "up", "down:the connection was lost"], connectionEvents.Events);
    }

    public static TheoryData<string, string> ReopenCells()
    {
        var cells = new TheoryData<string, string>();
        foreach (string step in new[] { "open-channel", "delete-queue", "declare", "bind", "qos", "consume", "close-channel" })
        {
            foreach (string what in new[] { "connection", "close", "session", "session+connection", "session+close" })
                cells.Add(step, what);
        }

        return cells;
    }

    /// <summary>A step of a reopen, or of an orphan's delete, that never answers until released, whatever is cancelled.</summary>
    [Theory]
    [MemberData(nameof(ReopenCells))]
    public async Task AStepThatAnswersLateLeavesNothingBehind(string step, string what)
    {
        var broker = new FakeBroker();
        var connectionEvents = new RecordingConnectionEvents();
        BrokerTransport transport = Transport(broker, connectionEvents);
        var events = new RecordingSessionEvents();
        var otherEvents = new RecordingSessionEvents();
        BrokerSession session = transport.AddSession(["a"], events);
        BrokerSession other = transport.AddSession(["b"], otherEvents);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        otherEvents.Clear();
        if (step == "delete-queue")
        {
            // a first reset that fails after its declare leaves an orphan for the next one to delete
            broker.Script(FakeBroker.BindStep, StepScript.Fail());
            session.Reset();
            await broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 2).OrHang("the failed reopen");
        }

        int before = broker.StepCount(step);
        broker.Script(step, StepScript.Never());
        session.Reset();
        await broker.WhenStepCountAsync(step, before + 1).OrHang("the held " + step);

        Task<TransportCloseReport>? closing = null;
        if (what.StartsWith("session", StringComparison.Ordinal))
            session.Close();
        if (what.EndsWith("connection", StringComparison.Ordinal))
        {
            broker.Connections[0].LoseConnection();
        }

        if (what.EndsWith("close", StringComparison.Ordinal))
            closing = transport.CloseAsync();
        broker.Release(step);
        closing ??= transport.CloseAsync();
        await closing.OrHang("the close");
        await transport.LoopTask!.OrHang("the loop");

        Assert.False(transport.IsConnected);
        Assert.Equal(0, broker.OpenChannels);
        Assert.Equal(0, broker.OpenConnections);
        Assert.True(broker.MaxOpenChannels <= 3, "channels: " + broker.MaxOpenChannels);
        Assert.Empty(events.Events);
        Assert.Empty(otherEvents.Events);
    }
}
