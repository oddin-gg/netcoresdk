using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>A lost connection: down, backoff, a new connection, the channels on it, and giving up after refusals.</summary>
public class BrokerTransportReconnectTest
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly ManualTimeProvider _time = new(Start);
    private readonly FakeBroker _broker = new();
    private readonly RecordingConnectionEvents _connectionEvents = new();
    private readonly RecordingLogger _logger = new();

    [Fact]
    public async Task ALostConnectionIsMadeAgainAndTheSessionsReadOnInANewEpoch()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        long before = session.Epoch();
        Task? loop = transport.LoopTask;

        _broker.Connections[0].LoseConnection();
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");
        await _connectionEvents.WhenAsync(e => e == "recovering").OrHang("the recovering");
        await _time.WhenTimersAsync(1).OrHang("the pause");
        Assert.Equal(1000, _connectionEvents.Waits[0]);
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");
        await events.WhenAsync(e => e.StartsWith("reopened:", StringComparison.Ordinal)).OrHang("the reopened");

        Assert.Equal(["connecting", "up", "down:the connection was lost", "recovering", "up"], _connectionEvents.Events);
        Assert.Equal(1, transport.Reconnects);
        Assert.True(transport.IsConnected);
        Assert.True(session.IsOpen());
        Assert.True(session.Epoch() > before);
        Assert.Equal(["reopened:" + session.Epoch()], events.Events);
        Assert.Same(loop, transport.LoopTask);
        Assert.Equal(1, _broker.MaxOpenConnections);
        Assert.Equal(1, _broker.OpenConnections);
        Assert.Equal(2, _broker.MaxOpenChannels);
        Assert.Equal(2, _broker.OpenChannels);
        Assert.Equal(2, _broker.Queues.Count);
        Assert.True(_broker.Steps.ToList().FindIndex(s => s.Name == FakeBroker.CloseConnectionStep)
            < _broker.Steps.ToList().FindIndex(s => s.Name == FakeBroker.ConnectStep && s.Connection == 2));

        FakeBrokerChannel channel = CurrentSessionChannel();
        channel.Deliver(1, "key", [1]);
        RawDelivery delivery = Take(session.Queue);
        Assert.Equal(session.Epoch(), delivery.Epoch);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ARefusedChannelFailsAReconnectAttemptAsAWhole()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(FakeBroker.BrokerError("the declare was refused")),
            StepScript.Pass,
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();

        _broker.Connections[0].LoseConnection();
        await _connectionEvents.WhenAsync(e => e == "recovering").OrHang("the first recovering");
        await _time.WhenTimersAsync(1).OrHang("the first pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "recovering") == 2, "the second recovering");

        Assert.Equal([1000L, 2000L], _connectionEvents.Waits);
        Assert.Equal(0, _broker.OpenConnections);
        Assert.Equal(0, _broker.OpenChannels);
        await _time.WhenTimersAsync(2).OrHang("the second pause");
        _time.Advance(TimeSpan.FromMilliseconds(2000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");

        Assert.Equal(3, _broker.StepCount(FakeBroker.ConnectStep));
        Assert.Equal(1, transport.Reconnects);
        Assert.Equal(2, _broker.OpenChannels);
        Assert.Equal(2, _broker.Queues.Count);
        Assert.True(session.IsOpen());
        Assert.Equal(["reopened:" + session.Epoch()], events.Events);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task RefusalsThatGoOnForTheWindowEndTheReconnectingAndNothingIsTriedAfter()
    {
        BrokerTransport transport = Transport(refusalWindow: TimeSpan.FromSeconds(10));
        transport.AddSession(["#"], new RecordingSessionEvents());
        BrokerException refused = FakeBroker.BrokerError("the broker refused the login", Failure.Refused, code: 403);
        _broker.Script(
            FakeBroker.ConnectStep,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await RecoverAndAdvanceAsync(2, 2000);
        await RecoverAndAdvanceAsync(3, 4000);
        await RecoverAndAdvanceAsync(4, 8000);
        await _connectionEvents.WhenAsync(e => e.StartsWith("fatal:", StringComparison.Ordinal)).OrHang("the fatal");

        string fatal = _connectionEvents.Events.Single(e => e.StartsWith("fatal:", StringComparison.Ordinal));
        Assert.Equal("fatal: the broker refused the login 4 times over 14 s: the broker refused the login", fatal);
        Assert.True(transport.HasFailed);
        Assert.False(transport.IsConnected);
        Assert.NotNull(_connectionEvents.FatalCauses[0]);
        int connects = _broker.StepCount(FakeBroker.ConnectStep);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(connects, _broker.StepCount(FakeBroker.ConnectStep));
        Assert.Single(_connectionEvents.Events, e => e.StartsWith("fatal:", StringComparison.Ordinal));

        TransportCloseReport report = await CloseAsync(transport);
        Assert.True(report.AllEnded);
        Assert.True(transport.LoopTask!.IsCompleted);
    }

    [Fact]
    public async Task AConnectionThatCameUpInBetweenStartsTheRefusalsAgain()
    {
        BrokerTransport transport = Transport(refusalWindow: TimeSpan.FromSeconds(10));
        transport.AddSession(["#"], new RecordingSessionEvents());
        BrokerException refused = FakeBroker.BrokerError("the broker refused the login", Failure.Refused, code: 403);
        _broker.Script(
            FakeBroker.ConnectStep,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await RecoverAndAdvanceAsync(2, 2000);
        await RecoverAndAdvanceAsync(3, 4000);
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");

        _broker.Connections[1].LoseConnection();
        await RecoverAndAdvanceAsync(4, 1000);
        await RecoverAndAdvanceAsync(5, 2000);
        await RecoverAndAdvanceAsync(6, 4000);
        await RecoverAndAdvanceAsync(7, 8000);
        await _connectionEvents.WhenAsync(e => e.StartsWith("fatal:", StringComparison.Ordinal)).OrHang("the fatal");

        Assert.Contains(
            "the broker refused the login 4 times over 14 s",
            _connectionEvents.Events.Single(e => e.StartsWith("fatal:", StringComparison.Ordinal)),
            StringComparison.Ordinal);
        Assert.True(transport.HasFailed);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ABrokerAtItsLimitIsRetriedEveryMinuteWithoutEndAndNeverFatal()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        BrokerException limit = FakeBroker.BrokerError("the broker refused the connection: connection limit reached", Failure.Resources);
        _broker.Script(
            FakeBroker.ConnectStep,
            StepScript.Pass,
            StepScript.Fail(limit),
            StepScript.Fail(limit),
            StepScript.Fail(limit),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await RecoverAndAdvanceAsync(2, 60000);
        await RecoverAndAdvanceAsync(3, 60000);
        await RecoverAndAdvanceAsync(4, 60000);
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");

        Assert.Equal([1000L, 60000L, 60000L, 60000L], _connectionEvents.Waits);
        Assert.All(_connectionEvents.Reasons.Skip(1), r => Assert.Contains("limit", r, StringComparison.Ordinal));
        Assert.False(transport.HasFailed);
        Assert.Equal(1, transport.Reconnects);
        Assert.DoesNotContain(_connectionEvents.Events, e => e.StartsWith("fatal:", StringComparison.Ordinal));
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ARefusedChannelStepSetsTheNextPauseByItsKind()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(FakeBroker.BrokerError("the queue limit was reached", Failure.Resources)),
            StepScript.Pass,
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "recovering") == 2, "the second recovering");
        Assert.Equal(60000, _connectionEvents.Waits[1]);
        await _time.WhenTimersAsync(2).OrHang("the resource pause");
        _time.Advance(TimeSpan.FromMilliseconds(60000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");

        Assert.Equal(1, transport.Reconnects);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ALossBetweenTheLastChannelAndUpTellsUpThenDownAndStartsAgainFromTheFirstPause()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        _broker.Script(
            FakeBroker.ConsumeStep,
            StepScript.Pass,
            StepScript.Pass.Then(Loss.Connection),
            StepScript.Pass,
            StepScript.Pass.Then(Loss.Connection),
            StepScript.Pass,
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        await _connectionEvents.WhenAsync(e => e == "recovering").OrHang("the first recovering");
        await _time.WhenTimersAsync(1).OrHang("the first pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "recovering") == 2, "the second recovering");
        await _time.WhenTimersAsync(2).OrHang("the second pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 3, "the third up");

        Assert.Empty(_broker.HeldAtTheNextConnect());
        Assert.Equal([1000L, 1000L], _connectionEvents.Waits);
        Assert.Equal(2, transport.Reconnects);
        Assert.Equal(3, _connectionEvents.Events.Count(e => e == "up"));
        Assert.Equal(2, _connectionEvents.Events.Count(e => e.StartsWith("down:", StringComparison.Ordinal)));
        Assert.Equal(["connecting", "up", "down:the connection was lost", "recovering", "up", "down:the connection was lost", "recovering", "up"], _connectionEvents.Events);
        await CloseAsync(transport);
    }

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
        Assert.Equal(0, _time.PendingTimers);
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
        Assert.Equal(0, _time.PendingTimers);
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
        Assert.Equal(0, _time.PendingTimers);
    }

    [Fact]
    public async Task AResetWhileTheConnectionIsDownMovesTheEpochAndLeavesTheOpeningToTheReconnect()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        FakeBrokerChannel channel = CurrentSessionChannel();
        channel.Deliver(1, "key", [1]);
        channel.Deliver(2, "key", [2]);
        RawDelivery old = Take(session.Queue);

        _broker.Connections[0].LoseConnection();
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");
        long before = session.Epoch();
        session.Reset();
        long resetIn = session.Epoch();
        Assert.Equal(before + 1, resetIn);
        Assert.Equal(0, session.Queue.Size);
        Assert.False(session.IsOpen());
        Assert.Equal(0, transport.ChannelRefusals().Total);
        await session.AckAsync(old).OrHang("the skipped ack");
        Assert.Equal(1, session.SkippedAcks);

        await RecoverAndAdvanceAsync(1, 1000);
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");
        await events.WhenAsync(e => e.StartsWith("reopened:", StringComparison.Ordinal)).OrHang("the reopened");

        // a reset moved the epoch and no link used it yet: the reconnect's open keeps it
        Assert.Equal(resetIn, session.Epoch());
        Assert.Equal(["reopened:" + resetIn], events.Events);
        CurrentSessionChannel().Deliver(3, "key", [3]);
        RawDelivery after = Take(session.Queue);
        Assert.Equal(resetIn, after.Epoch);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ALateLostOfTheReplacedConnectionChangesNothing()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerConnection old = _broker.Connections[0];

        old.LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");
        old.ReportLostLate();
        int beforeConsume = _broker.CompletedCount(FakeBroker.ConsumeStep);
        session.Reset();
        await _broker.WhenCompletedCountAsync(FakeBroker.ConsumeStep, beforeConsume + 1).OrHang("the reopen");
        await Wait.UntilAsync(() => session.IsOpen(), "the reopened session");

        Assert.True(transport.IsConnected);
        Assert.Equal(1, transport.Reconnects);
        Assert.Equal(2, _broker.StepCount(FakeBroker.ConnectStep));
        Assert.Equal(1, _connectionEvents.Events.Count(e => e.StartsWith("down:", StringComparison.Ordinal)));
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ALateAckFailureOfAnOldLinkDoesNotEndTheNewConnection()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel oldChannel = CurrentSessionChannel();
        oldChannel.Deliver(1, "key", [1]);
        RawDelivery delivery = Take(session.Queue);
        _broker.Script(FakeBroker.AckStep, StepScript.Hold(honorCancellation: false));
        Task ackTask = session.AckAsync(delivery);
        await _broker.WhenStepCountAsync(FakeBroker.AckStep, 1).OrHang("the held ack");

        _broker.Connections[0].LoseConnection();
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");
        await _time.WhenTimersAsync(1).OrHang("the close grace");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await _connectionEvents.WhenAsync(e => e == "recovering").OrHang("the recovering");
        await _time.WhenTimersAsync(2).OrHang("the pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");

        _broker.Release(FakeBroker.AckStep);
        await ackTask.OrHang("the old ack");
        int beforeConsume = _broker.CompletedCount(FakeBroker.ConsumeStep);
        session.Reset();
        await _broker.WhenCompletedCountAsync(FakeBroker.ConsumeStep, beforeConsume + 1).OrHang("the reopen");
        await Wait.UntilAsync(() => session.IsOpen(), "the reopened session");

        Assert.True(transport.IsConnected);
        Assert.Equal(1, transport.Reconnects);
        Assert.Equal(1, _connectionEvents.Events.Count(e => e.StartsWith("down:", StringComparison.Ordinal)));
        Assert.Equal(2, _connectionEvents.Events.Count(e => e == "up"));
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AFailedOpenStepReportsToTheConnectionItWasOpenedOn()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        _broker.Script(
            FakeBroker.OpenChannelStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(FakeBroker.BrokerError("the connection was lost", connectionLost: true)),
            StepScript.Pass,
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "recovering") == 2, "the second recovering");
        Assert.Equal(2000, _connectionEvents.Waits[1]);
        Assert.Equal(1, _connectionEvents.Events.Count(e => e.StartsWith("down:", StringComparison.Ordinal)));
        await _time.WhenTimersAsync(2).OrHang("the second pause");
        _time.Advance(TimeSpan.FromMilliseconds(2000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");

        Assert.Equal(3, _broker.StepCount(FakeBroker.ConnectStep));
        Assert.Equal(1, transport.Reconnects);
        Assert.True(transport.IsConnected);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task FiftyConnectionLossesInARowHoldTheLimits()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        Task? loop = transport.LoopTask;

        for (int round = 0; round < 50; round++)
        {
            int down = _connectionEvents.Events.Count(e => e.StartsWith("down:", StringComparison.Ordinal));
            int up = _connectionEvents.Events.Count(e => e == "up");
            _broker.Connections[^1].LoseConnection();
            await Wait.UntilAsync(
                () => _connectionEvents.Events.Count(e => e.StartsWith("down:", StringComparison.Ordinal)) == down + 1,
                $"the down, round {round}");
            await Wait.UntilAsync(
                () => _connectionEvents.Events.Count(e => e == "recovering") == round + 1,
                $"the recovering, round {round}");
            await _time.WhenTimersAsync(round + 1).OrHang($"the pause, round {round}");
            _time.Advance(TimeSpan.FromMilliseconds(_connectionEvents.Waits[^1]));
            await Wait.UntilAsync(
                () => _connectionEvents.Events.Count(e => e == "up") == up + 1,
                $"the up, round {round}");

            Assert.True(_broker.MaxOpenConnections <= 1, $"round {round}: max connections {_broker.MaxOpenConnections}");
            Assert.True(_broker.MaxOpenChannels <= 3, $"round {round}: max channels {_broker.MaxOpenChannels}");
            Assert.Equal(1, _broker.OpenConnections);
            Assert.Equal(3, _broker.OpenChannels);
            Assert.Equal(3, _broker.Queues.Count);
            Assert.Same(loop, transport.LoopTask);
            Assert.True(_time.PendingTimers <= 1, $"round {round}: timers {_time.PendingTimers}");
        }

        Assert.Equal(50, transport.Reconnects);
        Assert.Empty(_broker.HeldAtTheNextConnect());
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ThePauseOfAReconnectIsNotShortenedByAReset()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        await _connectionEvents.WhenAsync(e => e == "recovering").OrHang("the recovering");
        await _time.WhenTimersAsync(1).OrHang("the pause");

        session.Reset();
        long resetEpoch = session.Epoch();
        _time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(1, _broker.StepCount(FakeBroker.ConnectStep));
        _time.Advance(TimeSpan.FromMilliseconds(500));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");

        Assert.Equal(resetEpoch, session.Epoch());
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ARecoveringOrFatalListenerThatThrowsIsCountedAndLoggedAndTheLoopGoesOn()
    {
        BrokerTransport transport = Transport(refusalWindow: TimeSpan.FromSeconds(10));
        transport.AddSession(["#"], new RecordingSessionEvents());
        _connectionEvents.OnEvent = text =>
        {
            if (text == "recovering" || text.StartsWith("fatal:", StringComparison.Ordinal))
                throw new InvalidOperationException("the listener failed");
        };
        BrokerException refused = FakeBroker.BrokerError("the broker refused the login", Failure.Refused, code: 403);
        _broker.Script(
            FakeBroker.ConnectStep,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Fail(refused));
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await RecoverAndAdvanceAsync(2, 2000);
        await RecoverAndAdvanceAsync(3, 4000);
        await RecoverAndAdvanceAsync(4, 8000);
        await _connectionEvents.WhenAsync(e => e.StartsWith("fatal:", StringComparison.Ordinal)).OrHang("the fatal");

        Assert.True(transport.HasFailed);
        Assert.Equal(5, transport.ListenerFailures);
        Assert.Equal(5, _logger.Lines.Count);
        Assert.All(_logger.Lines, line => Assert.Contains("A listener threw", line, StringComparison.Ordinal));
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AChannelTakenWhileAReconnectOpensTheOthersIsReopenedWhenItHandsOver()
    {
        var eventsA = new RecordingSessionEvents();
        var eventsB = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var sessionA = transport.AddSession(["a"], eventsA);
        var sessionB = transport.AddSession(["b"], eventsB);
        _broker.Script(
            FakeBroker.ConsumeStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Hold());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        eventsA.Clear();
        eventsB.Clear();

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await _broker.WhenStepCountAsync(FakeBroker.ConsumeStep, 6).OrHang("the held consume of B");
        _broker.Channels.Last(c => c.Consuming && !c.AutoAck && c.Bindings.Contains("a")).LoseChannel();
        _broker.Release(FakeBroker.ConsumeStep);
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");
        await eventsA.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("A's lost");
        await Wait.UntilAsync(() => _time.PendingTimers >= 1, "A's reopen pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => sessionA.IsOpen(), "A's reopened");

        Assert.True(sessionA.IsOpen());
        Assert.True(sessionB.IsOpen());
        Assert.Equal(1, transport.Reconnects);
        Assert.Equal(["reopened:2", "lost:2", "reopened:3"], eventsA.Events);
        Assert.Equal(["reopened:2"], eventsB.Events);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ALostConnectionAndAResetAreNotToldAsALostChannelAndTheReconnectTellsItsNewChannel()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();

        session.Reset();
        await Wait.UntilAsync(() => session.IsOpen() && session.Epoch() == 2, "the reset's channel");
        Assert.Empty(events.Events);

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");
        await events.WhenAsync(e => e.StartsWith("reopened:", StringComparison.Ordinal)).OrHang("the reopened");

        Assert.Equal(["reopened:" + session.Epoch()], events.Events);
        Assert.True(session.Epoch() > 2);
        await CloseAsync(transport);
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
    public async Task AListenerThatThrowsDoesNotBreakTheTransport()
    {
        _connectionEvents.OnEvent = text =>
        {
            if (text == "up")
                throw new InvalidOperationException("the listener failed");
        };
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");
        await Wait.UntilAsync(() => session.IsOpen(), "the reopened session");
        CurrentSessionChannel().Deliver(1, "key", [1]);

        Assert.Equal(1, session.Queue.Size);
        Assert.Equal(2, transport.ListenerFailures);
        await CloseAsync(transport);
    }

    public static IEnumerable<object[]> ReconnectStepCases()
    {
        var steps = new (string Step, int PriorPasses)[]
        {
            (FakeBroker.ConnectStep, 1),
            (FakeBroker.OpenChannelStep, 2),
            (FakeBroker.DeclareStep, 2),
            (FakeBroker.BindStep, 2),
            (FakeBroker.QosStep, 1),
            (FakeBroker.ConsumeStep, 2),
        };
        foreach ((string step, int prior) in steps)
        {
            foreach (string outcome in new[] { "fail", "apply-then-fail", "timeout", "connection-lost", "reset", "closed" })
                yield return [step, prior, outcome];
        }
    }

    [Theory]
    [MemberData(nameof(ReconnectStepCases))]
    public async Task AReconnectFailsAtEachStepWithEachOutcome(string step, int priorPasses, string outcome)
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        for (int i = 0; i < priorPasses; i++)
            _broker.Script(step, StepScript.Pass);
        switch (outcome)
        {
            case "fail":
                _broker.Script(step, StepScript.Fail(FakeBroker.BrokerError("the step failed")));
                break;
            case "apply-then-fail":
                _broker.Script(step, StepScript.ApplyThenFail(FakeBroker.BrokerError("the step failed after applying")));
                break;
            case "timeout":
                _broker.Script(step, StepScript.Fail(FakeBroker.BrokerError("the step ran out of time", timedOut: true)));
                break;
            case "connection-lost":
                _broker.Script(step, StepScript.Fail(FakeBroker.BrokerError("the connection was lost", connectionLost: true)));
                break;
            default:
                _broker.Script(step, StepScript.Hold());
                break;
        }

        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        _broker.Connections[0].LoseConnection();
        await _connectionEvents.WhenAsync(e => e == "recovering").OrHang("the first recovering");
        await _time.WhenTimersAsync(1).OrHang("the first pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));

        if (outcome is "reset" or "closed")
        {
            await _broker.WhenStepCountAsync(step, priorPasses + 1).OrHang("the held step");
            if (outcome == "reset")
            {
                session.Reset();
                _broker.Release(step);
                await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");
                await Wait.UntilAsync(() => session.IsOpen(), "the reopened session");
                Assert.Equal(1, transport.Reconnects);
                Assert.Equal(2, _broker.Queues.Count);
                Assert.True(transport.IsConnected);
                await CloseAsync(transport);
                return;
            }

            Task<TransportCloseReport> closing = transport.CloseAsync();
            _broker.Release(step);
            TransportCloseReport report = await closing.OrHang("the close");
            Assert.True(report.AllEnded);
            Assert.True(transport.LoopTask!.IsCompleted);
            Assert.Equal(1, _connectionEvents.Events.Count(e => e == "up"));
            Assert.Equal(0, _broker.OpenConnections);
            Assert.Equal(0, _broker.OpenChannels);
            Assert.Empty(_broker.Queues);
            return;
        }

        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "recovering") == 2, "the second recovering");
        Assert.Equal(2000, _connectionEvents.Waits[1]);
        Assert.Equal(0, _broker.OpenConnections);
        Assert.Equal(0, _broker.OpenChannels);
        await _time.WhenTimersAsync(2).OrHang("the second pause");
        _time.Advance(TimeSpan.FromMilliseconds(2000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");
        await Wait.UntilAsync(() => session.IsOpen(), "the reopened session");

        Assert.Equal(1, transport.Reconnects);
        Assert.Equal(1, _broker.OpenConnections);
        Assert.Equal(2, _broker.OpenChannels);
        Assert.Equal(2, _broker.Queues.Count);
        Assert.True(_broker.MaxOpenConnections <= 1);
        Assert.Empty(_broker.HeldAtTheNextConnect());
        Assert.True(_broker.MaxOpenChannels <= 2);
        await CloseAsync(transport);
    }

    private async Task RecoverAndAdvanceAsync(int recoveringCount, long waitMillis)
    {
        await Wait.UntilAsync(
            () => _connectionEvents.Events.Count(e => e == "recovering") == recoveringCount,
            $"recovering {recoveringCount}");
        await _time.WhenTimersAsync(recoveringCount).OrHang($"the pause {recoveringCount}");
        Assert.Equal(waitMillis, _connectionEvents.Waits[recoveringCount - 1]);
        _time.Advance(TimeSpan.FromMilliseconds(waitMillis));
    }

    private BrokerTransport Transport(
        Func<double>? random = null,
        TimeSpan? firstBackoff = null,
        TimeSpan? maxBackoff = null,
        TimeSpan? resourceBackoff = null,
        TimeSpan? refusalWindow = null,
        ILogger? logger = null,
        string token = "secret-token")
    {
        var settings = new AmqpSettings(
            "mq.example.invalid",
            5671,
            token,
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
            logger ?? _logger,
            aliveAtReceipt: null,
            random: random ?? (() => 0.5),
            firstBackoff: firstBackoff,
            maxBackoff: maxBackoff,
            resourceBackoff: resourceBackoff,
            refusalWindow: refusalWindow);
    }

    private FakeBrokerChannel CurrentSessionChannel() =>
        _broker.Channels.Last(c => c.Consuming && !c.AutoAck);

    private static RawDelivery Take(SessionQueue queue)
    {
        Assert.True(queue.TryTake(out RawDelivery delivery));
        return delivery;
    }

    private static async Task<TransportCloseReport> CloseAsync(BrokerTransport transport)
    {
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        return report;
    }
}
