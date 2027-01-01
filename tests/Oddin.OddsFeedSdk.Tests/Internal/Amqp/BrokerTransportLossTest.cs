using Oddin.OddsFeedSdk.Exceptions;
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
        Assert.Equal(
            ["connecting", "up", "down:the connection was lost"],
            _connectionEvents.Events.Take(3));
        Assert.Single(_connectionEvents.Events, e => e.StartsWith("down:", StringComparison.Ordinal));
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
        Assert.Equal(
            ["connecting", "up", "down:the socket was closed"],
            _connectionEvents.Events.Take(3));
        Assert.Single(_connectionEvents.Events, e => e.StartsWith("down:", StringComparison.Ordinal));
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
        Assert.Equal(
            ["connecting", "up", "down:no channel is left"],
            _connectionEvents.Events.Take(3));
        Assert.Single(_connectionEvents.Events, e => e.StartsWith("down:", StringComparison.Ordinal));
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

    [Fact]
    public async Task EveryReporterAtOnceTellsOneDownAndNoLost()
    {
        for (int round = 0; round < 100; round++)
        {
            var broker = new FakeBroker();
            var connectionEvents = new RecordingConnectionEvents();
            BrokerTransport transport = Transport(broker, connectionEvents);
            var events = new RecordingSessionEvents[3];
            var sessions = new BrokerSession[3];
            for (int i = 0; i < 3; i++)
            {
                events[i] = new RecordingSessionEvents();
                sessions[i] = transport.AddSession(["#"], events[i]);
            }

            await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
            foreach (RecordingSessionEvents e in events)
                e.Clear();
            var random = new Random(round);
            FakeBrokerChannel[] channels = [.. broker.Channels];
            channels[1].Deliver(1, "k", [1]);
            Assert.True(sessions[0].Queue.TryTake(out RawDelivery? delivery));
            broker.Script(
                FakeBroker.AckStep,
                StepScript.Fail(FakeBroker.BrokerError("the socket was closed", connectionLost: true)));

            static Func<Task> Now(Action action) => () =>
            {
                action();
                return Task.CompletedTask;
            };

            var actions = new List<Func<Task>>
            {
                Now(() => broker.Connections[0].LoseConnection()),
                () => sessions[0].AckAsync(delivery!),
                Now(() => sessions[1].Reset()),
                Now(() => sessions[2].Reset()),
            };
            foreach (FakeBrokerChannel channel in channels)
                actions.Add(Now(() => channel.LoseFromConnection()));
            Func<Task>[] shuffled = [.. actions.OrderBy(_ => random.Next())];
            await Task.WhenAll(shuffled.Select(a => Task.Run(a, TestContext.Current.CancellationToken)))
                .OrHang("the reporters");

            await connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");
            // The links are retired before the connection is closed; the queues are still open here.
            await broker.WhenCompletedCountAsync(FakeBroker.CloseConnectionStep, 1).OrHang("the teardown");
            int[] queued = [.. sessions.Select(s => s.Queue.Size)];
            foreach (FakeBrokerChannel channel in broker.Channels)
                channel.Deliver(99, "late", [1]);
            Assert.Equal(queued, sessions.Select(s => s.Queue.Size));
            await transport.CloseAsync().OrHang("the close");
            await transport.LoopTask!.OrHang("the loop");

            Assert.Equal(1, connectionEvents.Events.Count(e => e.StartsWith("down:", StringComparison.Ordinal)));
            Assert.Equal(["connecting", "up"], connectionEvents.Events.Take(2));
            foreach (RecordingSessionEvents e in events)
                Assert.True(e.Events.Count == 0, $"round {round}: {string.Join(",", e.Events)}");
            Assert.True(broker.OpenConnections == 0, $"round {round}: connection left open");
            Assert.True(broker.OpenChannels == 0, $"round {round}: channel left open");
        }
    }

    public static IEnumerable<object[]> ReopenSteps()
    {
        foreach (string step in new[]
        {
            FakeBroker.OpenChannelStep, FakeBroker.DeleteQueueStep, FakeBroker.DeclareStep, FakeBroker.BindStep,
            FakeBroker.QosStep, FakeBroker.ConsumeStep,
        })
        {
            yield return [step, false, false];
            yield return [step, true, false];
            yield return [step, false, true];
            yield return [step, true, true];
        }
    }

    /// <summary>A told loss, then the connection goes while the reopen holds a step: no Reopened, no second Lost.</summary>
    [Theory]
    [MemberData(nameof(ReopenSteps))]
    public async Task ALossDuringAReopenIsTheConnectionsLoss(string step, bool channelShutdownOnly, bool toldLoss)
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        if (toldLoss)
        {
            _broker.Channels[1].LoseChannel();
            await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the told loss");
            events.Clear();
        }

        if (step == FakeBroker.DeleteQueueStep)
        {
            // a refused bind leaves an orphan for the next channel to delete
            _broker.Script(FakeBroker.BindStep, StepScript.Fail());
            session.Reset();
            await _broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 2).OrHang("the refused channel closed");
        }

        _broker.Script(step, StepScript.Hold());
        int before = _broker.StepCount(step);
        session.Reset();
        await _broker.WhenStepCountAsync(step, before + 1).OrHang("the held step");
        FakeBrokerChannel current = _broker.Channels[^1];
        if (channelShutdownOnly && step != FakeBroker.OpenChannelStep)
            current.LoseFromConnection();
        else
            _broker.Connections[0].LoseConnection();
        _broker.Release(step);
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");
        await transport.CloseAsync().OrHang("the close");

        Assert.Empty(events.Events);
        Assert.Equal(1, _connectionEvents.Events.Count(e => e.StartsWith("down:", StringComparison.Ordinal)));
        Assert.Equal(["connecting", "up"], _connectionEvents.Events.Take(2));
        Assert.Equal(0, _broker.OpenConnections);
    }

    [Fact]
    public async Task AnAckInFlightOverAResetThatFindsTheConnectionGoneIsTheConnectionsLoss()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        _broker.Channels[1].Deliver(1, "k", [1]);
        Assert.True(session.Queue.TryTake(out RawDelivery? delivery));
        _broker.Script(
            FakeBroker.AckStep,
            StepScript.HoldThenFail(FakeBroker.BrokerError("the socket was closed", connectionLost: true)));
        Task ack = session.AckAsync(delivery!);
        await _broker.WhenStepCountAsync(FakeBroker.AckStep, 1).OrHang("the held ack");
        session.Reset();
        _broker.Release(FakeBroker.AckStep);
        await ack.OrHang("the ack");
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");
        await transport.CloseAsync().OrHang("the close");

        Assert.Empty(events.Events);
        Assert.Equal(
            ["connecting", "up", "down:the socket was closed"],
            _connectionEvents.Events.Take(3));
        Assert.Equal(1, _connectionEvents.Events.Count(e => e.StartsWith("down:", StringComparison.Ordinal)));
        Assert.Equal(1, session.SkippedAcks);
    }

    /// <summary>A told loss, and the connection goes as the broker answers the reopen's consume: no Reopened.</summary>
    [Fact]
    public async Task AReopenAnsweredAsTheConnectionGoesTellsDownAndNoReopened()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        _broker.Channels[1].LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the told loss");
        events.Clear();
        _broker.Script(FakeBroker.ConsumeStep, StepScript.Pass.Then(Loss.Connection));

        session.Reset();
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");

        Assert.Equal(3, _broker.CompletedCount(FakeBroker.ConsumeStep));
        Assert.Empty(events.Events);
        Assert.False(session.IsOpen());
        await transport.CloseAsync().OrHang("the close");
        Assert.Empty(events.Events);
    }

    /// <summary>A channel lost and reset while the loop is at another session: the loss is told before the new channel.</summary>
    [Fact]
    public async Task ALossThatAResetOvertakesIsStillToldBeforeReopened()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["a"], events);
        var busy = transport.AddSession(["b"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        long lost = session.Epoch();
        _broker.Script(FakeBroker.DeclareStep, StepScript.Hold());
        busy.Reset();
        await _broker.WhenStepCountAsync(FakeBroker.DeclareStep, 4).OrHang("the held declare");

        _broker.Channels[1].LoseChannel();
        session.Reset();
        _broker.Release(FakeBroker.DeclareStep);
        await events.WhenAsync(e => e == "reopened:" + (lost + 1)).OrHang("the reopened");
        await transport.CloseAsync().OrHang("the close");

        Assert.Equal(["lost:" + lost, "reopened:" + (lost + 1)], events.Events);
    }

    /// <summary>A told loss waits for the channel that does open, through every one that does not.</summary>
    [Theory]
    [InlineData(FakeBroker.DeclareStep)]
    [InlineData(FakeBroker.ConsumeStep)]
    public async Task AToldLossIsFollowedByReopenedAfterAReopenThatFailed(string step)
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        long lost = session.Epoch();
        _broker.Channels[1].LoseChannel();
        await events.WhenAsync(e => e == "lost:" + lost).OrHang("the told loss");
        _broker.Script(step, StepScript.Fail());

        session.Reset();
        await _broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 2).OrHang("the failed channel closed");
        session.Reset();
        await events.WhenAsync(e => e == "reopened:" + (lost + 2)).OrHang("the reopened");
        await transport.CloseAsync().OrHang("the close");

        Assert.Equal(["lost:" + lost, "reopened:" + (lost + 2)], events.Events);
    }

    /// <summary>A channel lost alone and, before the loop looked, the connection: Down covers it.</summary>
    [Fact]
    public async Task AChannelLostAloneAndThenTheConnectionBeforeTheLoopLooks()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], events);
        var other = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        _broker.Script(FakeBroker.DeclareStep, StepScript.Hold());
        other.Reset();
        await _broker.WhenStepCountAsync(FakeBroker.DeclareStep, 4).OrHang("the held declare");
        _broker.Channels[1].LoseChannel();
        _broker.Connections[0].LoseConnection();
        _broker.Release(FakeBroker.DeclareStep);
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");
        await transport.CloseAsync().OrHang("the close");

        Assert.Empty(events.Events);
    }

    [Fact]
    public async Task ASessionClosedInItsOwnLostHearsNoReopened()
    {
        var events = new RecordingSessionEvents();
        var otherEvents = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["a"], events);
        var other = transport.AddSession(["b"], otherEvents);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        otherEvents.Clear();
        events.OnEvent = _ =>
        {
            session.Reset();
            session.Close();
        };
        _broker.Channels[1].LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost");
        _broker.Channels[2].LoseChannel();
        await otherEvents.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the other's lost");
        other.Reset();
        await otherEvents.WhenAsync(e => e.StartsWith("reopened:", StringComparison.Ordinal)).OrHang("the other's reopened");
        await transport.CloseAsync().OrHang("the close");

        Assert.Single(events.Events);
        Assert.Equal(2, otherEvents.Events.Count);
    }

    [Fact]
    public async Task ASessionClosedWhileItsReopenIsHeldHearsNoReopened()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["a"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        _broker.Channels[1].LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost");
        _broker.Script(FakeBroker.ConsumeStep, StepScript.Hold());
        session.Reset();
        await _broker.WhenStepCountAsync(FakeBroker.ConsumeStep, 3).OrHang("the held consume");
        session.Close();
        _broker.Release(FakeBroker.ConsumeStep);
        await _broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 2).OrHang("the channel closed");
        await transport.CloseAsync().OrHang("the close");

        Assert.Single(events.Events);
    }

    [Fact]
    public async Task ASessionClosedByAnothersListenerDuringTheOpenHearsNothing()
    {
        var first = new RecordingSessionEvents();
        var second = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        transport.AddSession(["a"], first);
        var b = transport.AddSession(["b"], second);
        first.OnEvent = _ => b.Close();
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        await transport.CloseAsync().OrHang("the close");

        Assert.Empty(second.Events);
    }

    [Fact]
    public async Task ACloseFromALostListenerTellsNothingMore()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["a"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        Task<TransportCloseReport>? closing = null;
        events.OnEvent = _ =>
        {
            session.Reset();
            closing = transport.CloseAsync();
            _broker.Connections[0].LoseConnection();
        };
        _broker.Channels[1].LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost");
        await transport.LoopTask!.OrHang("the loop");
        await closing!.OrHang("the close");

        Assert.Single(events.Events);
        Assert.Equal(2, _connectionEvents.Events.Count);
    }

    public static IEnumerable<object[]> EndedOpenCases()
    {
        foreach (string step in new[]
        {
            FakeBroker.OpenChannelStep, FakeBroker.DeclareStep, FakeBroker.BindStep, FakeBroker.QosStep,
            FakeBroker.ConsumeStep,
        })
        {
            yield return [step, "closed"];
            yield return [step, "cancelled"];
        }
    }

    /// <summary>The open is closed or cancelled, and only then the port sees the connection gone.</summary>
    [Theory]
    [MemberData(nameof(EndedOpenCases))]
    public async Task AnEndedOpenTellsNeitherDownNorLost(string step, string how)
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        transport.AddSession(["a"], events);
        _broker.Script(step, StepScript.Never());
        using var cancel = new CancellationTokenSource();
        Task open = transport.OpenAsync("/vhost", cancel.Token);
        await _broker.WhenStepCountAsync(step, 1).OrHang("the held step");
        Task<TransportCloseReport>? closing = null;
        if (how == "closed")
            closing = transport.CloseAsync();
        else
            await cancel.CancelAsync();
        foreach (FakeBrokerChannel channel in _broker.Channels)
            channel.LoseFromConnection();
        _broker.Connections[0].LoseConnection();
        _broker.Release(step);
        if (how == "closed")
        {
            CommunicationException error = await Assert.ThrowsAsync<CommunicationException>(
                () => open.OrHang("the open"));
            Assert.StartsWith("Failed to open the feed", error.Message, StringComparison.Ordinal);
        }
        else
        {
            OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => open.OrHang("the open"));
            Assert.Equal(cancel.Token, error.CancellationToken);
        }

        await (closing ?? transport.CloseAsync()).OrHang("the close");

        Assert.DoesNotContain(events.Events, e => e.StartsWith("lost", StringComparison.Ordinal));
        Assert.DoesNotContain(_connectionEvents.Events, e => e.StartsWith("down", StringComparison.Ordinal));
    }

    private BrokerTransport Transport() => Transport(_broker, _connectionEvents);

    private BrokerTransport Transport(FakeBroker broker, RecordingConnectionEvents connectionEvents) =>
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
            broker,
            "oddinfeed",
            FeedClock.Of(_time),
            connectionEvents,
            new RecordingLogger());
}
