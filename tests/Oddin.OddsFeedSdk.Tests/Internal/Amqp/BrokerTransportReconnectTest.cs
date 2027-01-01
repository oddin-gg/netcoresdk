using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>A lost connection: down, backoff, a new connection, the channels on it, and giving up after refusals.</summary>
public class BrokerTransportReconnectTest : LossTests
{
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
    public async Task ASteadyConnectionLostWithResourcesWaitsTheResourcePause()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection(kind: Failure.Resources);
        await RecoverAndAdvanceAsync(1, 60000);

        Assert.Equal(60000, _connectionEvents.Waits[0]);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ALossWithRefusedCountsAsTheFirstRefusalAndTwoMoreRefusedConnectsEndIt()
    {
        BrokerTransport transport = Transport(refusalWindow: TimeSpan.FromSeconds(2));
        transport.AddSession(["#"], new RecordingSessionEvents());
        BrokerException refused = FakeBroker.BrokerError("the broker refused the login", Failure.Refused, code: 403);
        _broker.Script(
            FakeBroker.ConnectStep,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection(kind: Failure.Refused);
        await RecoverAndAdvanceAsync(1, 1000);
        await RecoverAndAdvanceAsync(2, 2000);
        await Wait.UntilAsync(
            () => _connectionEvents.Events.Any(e => e.StartsWith("fatal:", StringComparison.Ordinal))
                || _connectionEvents.Events.Count(e => e == "up") == 2,
            "the fatal or a second up");

        string fatal = Assert.Single(_connectionEvents.Events, e => e.StartsWith("fatal:", StringComparison.Ordinal));
        Assert.Contains("3 times over 3 s", fatal, StringComparison.Ordinal);
        Assert.True(transport.HasFailed);
        Assert.Equal(3, _broker.StepCount(FakeBroker.ConnectStep));
        int connects = _broker.StepCount(FakeBroker.ConnectStep);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(connects, _broker.StepCount(FakeBroker.ConnectStep));
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ALossOfTheNewConnectionWithResourcesDuringAChannelStepGetsTheResourcePause()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Pass.Then(Loss.Connection, Failure.Resources),
            StepScript.Pass,
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await Wait.UntilAsync(
            () => _connectionEvents.Events.Count(e => e == "recovering") == 2, "the second recovering");

        Assert.Equal(60000, _connectionEvents.Waits[1]);
        await _time.WhenTimersAsync(2).OrHang("the resource pause");
        _time.Advance(TimeSpan.FromMilliseconds(60000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");

        Assert.Equal(1, transport.Reconnects);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task TheRefusalCountCountsMixedFailuresAndEndsOnTheThirdRefusal()
    {
        BrokerTransport transport = Transport(refusalWindow: TimeSpan.FromSeconds(10));
        transport.AddSession(["#"], new RecordingSessionEvents());
        BrokerException refusedLogin = FakeBroker.BrokerError(
            "the broker refused the login", Failure.Refused, code: 403);
        BrokerException resources = FakeBroker.BrokerError(
            "the broker refused the connection: connection limit reached", Failure.Resources);
        BrokerException refusedBind = FakeBroker.BrokerError(
            "the bind was refused", Failure.Refused, code: 403);
        _broker.Script(
            FakeBroker.ConnectStep,
            StepScript.Pass,
            StepScript.Fail(refusedLogin),
            StepScript.Fail(refusedLogin),
            StepScript.Fail(resources),
            StepScript.Pass);
        _broker.Script(
            FakeBroker.BindStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(refusedBind));
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await RecoverAndAdvanceAsync(2, 2000);
        await RecoverAndAdvanceAsync(3, 4000);
        await RecoverAndAdvanceAsync(4, 60000);
        await Wait.UntilAsync(
            () => _connectionEvents.Events.Any(e => e.StartsWith("fatal:", StringComparison.Ordinal))
                || _connectionEvents.Events.Count(e => e == "up") == 2,
            "the fatal or a second up");

        string fatal = Assert.Single(_connectionEvents.Events, e => e.StartsWith("fatal:", StringComparison.Ordinal));
        Assert.Equal(
            "fatal: the broker refused the login 3 times over 66 s: the bind was refused",
            fatal);
        Assert.Equal(4, _connectionEvents.Events.Count(e => e == "recovering"));
        Assert.True(transport.HasFailed);
        Assert.Equal(5, _broker.StepCount(FakeBroker.ConnectStep));
        int connects = _broker.StepCount(FakeBroker.ConnectStep);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(connects, _broker.StepCount(FakeBroker.ConnectStep));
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
        var library = new IOException("None of the specified endpoints were reachable");
        var refused = new BrokerException(
            new BrokerFailure(Failure.Refused, 403, "the broker refused the login", library),
            timedOut: false,
            connectionLost: false);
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
        Exception? cause = _connectionEvents.FatalCauses[0];
        Assert.NotNull(cause);
        Assert.Equal("the broker refused the login", cause.Message);
        Assert.Same(library, cause.InnerException);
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
        Assert.Equal([1, 2, 3, 1, 2, 3, 4], _connectionEvents.Attempts);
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
    public async Task ALossOfResourcesBetweenTheLastChannelAndUpGetsTheResourcePause()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        _broker.Script(
            FakeBroker.ConsumeStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Pass.Then(Loss.Connection, Failure.Resources),
            StepScript.Pass,
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await Wait.UntilAsync(
            () => _connectionEvents.Events.Count(e => e == "recovering") == 2, "the second recovering");

        Assert.Equal(60000, _connectionEvents.Waits[1]);
        Assert.Equal(
            ["connecting", "up", "down", "recovering", "up", "down", "recovering"],
            _connectionEvents.Events.Select(e => e.Split(':')[0]));
        await _time.WhenTimersAsync(2).OrHang("the resource pause");
        _time.Advance(TimeSpan.FromMilliseconds(60000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 3, "the third up");

        Assert.Equal(2, transport.Reconnects);
        Assert.True(transport.IsConnected);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ChannelRefusalsThatGoOnForTheWindowEndTheReconnectingAndNothingIsTriedAfter()
    {
        BrokerTransport transport = Transport(refusalWindow: TimeSpan.FromSeconds(10));
        transport.AddSession(["#"], new RecordingSessionEvents());
        BrokerException refused = FakeBroker.BrokerError("the bind was refused", Failure.Refused, code: 403);
        _broker.Script(
            FakeBroker.BindStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Pass,
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await RecoverAndAdvanceAsync(2, 2000);
        await RecoverAndAdvanceAsync(3, 4000);
        await RecoverAndAdvanceAsync(4, 8000);
        await _connectionEvents.WhenAsync(e => e.StartsWith("fatal:", StringComparison.Ordinal)).OrHang("the fatal");

        string fatal = _connectionEvents.Events.Single(e => e.StartsWith("fatal:", StringComparison.Ordinal));
        Assert.Equal("fatal: the broker refused the login 4 times over 14 s: the bind was refused", fatal);
        Assert.True(transport.HasFailed);
        Assert.False(transport.IsConnected);
        int connects = _broker.StepCount(FakeBroker.ConnectStep);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(connects, _broker.StepCount(FakeBroker.ConnectStep));
        Assert.Single(_connectionEvents.Events, e => e.StartsWith("fatal:", StringComparison.Ordinal));

        TransportCloseReport report = await CloseAsync(transport);
        Assert.True(report.AllEnded);
        Assert.True(transport.LoopTask!.IsCompleted);
    }

    [Fact]
    public async Task AChannelClosedWith403OnEveryReconnectEndsWithFatalOnceTheWindowHasPassed()
    {
        BrokerTransport transport = Transport(refusalWindow: TimeSpan.FromSeconds(10));
        transport.AddSession(["#"], new RecordingSessionEvents());
        StepScript refused = StepScript.Pass.Then(Loss.Channel, Failure.Refused, 403);
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            refused,
            refused,
            refused,
            refused,
            refused,
            refused,
            StepScript.Pass,
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await RecoverAndAdvanceAsync(2, 2000);
        await RecoverAndAdvanceAsync(3, 4000);
        await Wait.UntilAsync(
            () => _connectionEvents.Events.Count(e => e == "recovering") == 4, "the fourth recovering");
        Assert.Equal(8000, _connectionEvents.Waits[3]);
        Assert.False(transport.HasFailed);
        Assert.DoesNotContain(_connectionEvents.Events, e => e.StartsWith("fatal:", StringComparison.Ordinal));

        await _time.WhenTimersAsync(4).OrHang("the fourth pause");
        _time.Advance(TimeSpan.FromMilliseconds(8000));
        await _connectionEvents.WhenAsync(e => e.StartsWith("fatal:", StringComparison.Ordinal)).OrHang("the fatal");

        string fatal = _connectionEvents.Events.Single(e => e.StartsWith("fatal:", StringComparison.Ordinal));
        Assert.Equal(
            "fatal: the broker refused the login 4 times over 14 s: the channel was closed by the broker",
            fatal);
        Assert.True(transport.HasFailed);
        Assert.False(transport.IsConnected);
        var cause = Assert.IsType<BrokerException>(Assert.Single(_connectionEvents.FatalCauses));
        Assert.Equal(Failure.Refused, cause.Failure.Kind);
        Assert.Equal(403, cause.Failure.ReplyCode);
        int connects = _broker.StepCount(FakeBroker.ConnectStep);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(connects, _broker.StepCount(FakeBroker.ConnectStep));
        Assert.Single(_connectionEvents.Events, e => e.StartsWith("fatal:", StringComparison.Ordinal));
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AChannelClosedForLackOfResourcesDuringAReconnectGetsTheResourcePause()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Pass.Then(Loss.Channel, Failure.Resources),
            StepScript.Pass,
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await Wait.UntilAsync(
            () => _connectionEvents.Events.Count(e => e == "recovering") == 2, "the second recovering");

        Assert.Equal(60000, _connectionEvents.Waits[1]);
        await _time.WhenTimersAsync(2).OrHang("the resource pause");
        _time.Advance(TimeSpan.FromMilliseconds(60000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");

        Assert.Equal(1, transport.Reconnects);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ChannelRefusalsThatEndBeforeTheWindowAreForgottenOnceTheConnectionIsUp()
    {
        BrokerTransport transport = Transport(refusalWindow: TimeSpan.FromSeconds(10));
        transport.AddSession(["#"], new RecordingSessionEvents());
        BrokerException refused = FakeBroker.BrokerError("the bind was refused", Failure.Refused, code: 403);
        _broker.Script(
            FakeBroker.BindStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Pass,
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await RecoverAndAdvanceAsync(2, 2000);
        await RecoverAndAdvanceAsync(3, 4000);
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");

        _time.Advance(TimeSpan.FromSeconds(10));
        _broker.Connections[^1].LoseConnection();
        await RecoverAndAdvanceAsync(4, 1000);
        await RecoverAndAdvanceAsync(5, 2000);
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 3, "the third up");

        Assert.Equal([1000L, 2000L, 4000L, 1000L, 2000L], _connectionEvents.Waits);
        Assert.False(transport.HasFailed);
        Assert.Equal(2, transport.Reconnects);
        Assert.DoesNotContain(_connectionEvents.Events, e => e.StartsWith("fatal:", StringComparison.Ordinal));
        await CloseAsync(transport);
    }

    [Theory]
    [InlineData(0.0, 700L, 1400L, 21000L)]
    [InlineData(1.0, 1300L, 2600L, 39000L)]
    public async Task TheBackoffDoublesFromOneSecondAndIsCappedAtThirtySecondsTimesTheFactor(
        double random, long first, long second, long capped)
    {
        BrokerTransport transport = Transport(random: () => random);
        transport.AddSession(["#"], new RecordingSessionEvents());
        _broker.Script(
            FakeBroker.ConnectStep,
            StepScript.Pass,
            StepScript.Fail(FakeBroker.BrokerError("the broker could not be reached")),
            StepScript.Fail(FakeBroker.BrokerError("the broker could not be reached")),
            StepScript.Fail(FakeBroker.BrokerError("the broker could not be reached")),
            StepScript.Fail(FakeBroker.BrokerError("the broker could not be reached")),
            StepScript.Fail(FakeBroker.BrokerError("the broker could not be reached")),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();

        long[] waits = [first, second, second * 2, second * 4, second * 8, capped];
        for (int i = 0; i < waits.Length; i++)
            await RecoverAndAdvanceAsync(i + 1, waits[i]);
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");

        Assert.Equal(waits, _connectionEvents.Waits);
        Assert.Equal([1, 2, 3, 4, 5, 6], _connectionEvents.Attempts);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task SeventyFailedConnectsInARowKeepTheCapAndStillComeUp()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        var scripts = new List<StepScript> { StepScript.Pass };
        for (int i = 0; i < 70; i++)
            scripts.Add(StepScript.Fail(FakeBroker.BrokerError("the broker could not be reached")));
        scripts.Add(StepScript.Pass);
        _broker.Script(FakeBroker.ConnectStep, [.. scripts]);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();

        for (int round = 1; round <= 71; round++)
        {
            long expected = round <= 5 ? 1000L << (round - 1) : 30000L;
            await RecoverAndAdvanceAsync(round, expected);
        }

        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");

        Assert.Equal(71, _connectionEvents.Waits.Count);
        Assert.All(_connectionEvents.Waits.Skip(5), wait => Assert.Equal(30000, wait));
        Assert.True(transport.IsConnected);
        Assert.Equal(1, transport.Reconnects);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task TheOldConnectionsCloseFinishesBeforeTheNextConnectBegins()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        _broker.Script(FakeBroker.CloseConnectionStep, StepScript.Hold());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await _broker.WhenStepCountAsync(FakeBroker.CloseConnectionStep, 1).OrHang("the held close");
        await Task.Yield();
        Assert.Equal(0, _time.PendingTimers);
        // over the pause, but not over the close's own limit
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, _broker.StepCount(FakeBroker.ConnectStep));
        Assert.DoesNotContain("recovering", _connectionEvents.Events);

        _broker.Release(FakeBroker.CloseConnectionStep);
        await _connectionEvents.WhenAsync(e => e == "recovering").OrHang("the recovering");
        await _time.WhenTimersAsync(1).OrHang("the pause");
        Assert.Equal(1000, _connectionEvents.Waits[0]);
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");

        Assert.Equal(2, _broker.StepCount(FakeBroker.ConnectStep));
        Assert.True(transport.IsConnected);
        Assert.Equal(1, transport.Reconnects);
        await CloseAsync(transport);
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
    public async Task ALateConnectionLossOfTheOldSessionChannelChangesNothing()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        FakeBrokerChannel oldChannel = CurrentSessionChannel();

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");
        await events.WhenAsync(e => e.StartsWith("reopened:", StringComparison.Ordinal)).OrHang("the reopened");
        events.Clear();
        long epoch = session.Epoch();

        oldChannel.ReportLostLate("the old connection was lost late");
        CurrentSessionChannel().Deliver(1, "key", [1]);
        RawDelivery delivery = Take(session.Queue);
        Assert.Equal(epoch, delivery.Epoch);

        // A reset wakes the loop: a loss reported to the new connection would be told before the new channel consumes.
        int beforeConsume = _broker.CompletedCount(FakeBroker.ConsumeStep);
        session.Reset();
        await Wait.UntilAsync(
            () => _broker.CompletedCount(FakeBroker.ConsumeStep) > beforeConsume
                || _connectionEvents.Events.Count(e => e.StartsWith("down:", StringComparison.Ordinal)) > 1
                || _connectionEvents.Events.Count(e => e == "recovering") > 1,
            "the new channel or a loss of the new connection");

        Assert.Equal(beforeConsume + 1, _broker.CompletedCount(FakeBroker.ConsumeStep));
        // The broker's answer comes before the transport marks the channel open.
        await Wait.UntilAsync(() => session.IsOpen(), "the session open");
        Assert.True(transport.IsConnected);
        Assert.Equal(1, transport.Reconnects);
        Assert.Equal(1, _broker.OpenConnections);
        Assert.Equal(1, _connectionEvents.Events.Count(e => e.StartsWith("down:", StringComparison.Ordinal)));
        Assert.Equal(1, _connectionEvents.Events.Count(e => e == "recovering"));
        Assert.Equal(2, _connectionEvents.Events.Count(e => e == "up"));
        Assert.Empty(events.Events);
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
        await Wait.UntilAsync(
            () => transport.ListenerFailures == 5 && _logger.Lines.Count == 5,
            "the listener failures and their log lines");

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
        var common = new List<string>();
        void Record(string text)
        {
            lock (common)
                common.Add(text);
        }

        _connectionEvents.OnEvent = Record;
        eventsA.OnEvent = Record;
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
        // the common list gets an event after the waiters of eventsA
        await Wait.UntilAsync(
            () =>
            {
                lock (common)
                    return common.Contains("reopened:3");
            },
            "A's reopened in the common list");

        Assert.True(sessionA.IsOpen());
        Assert.True(sessionB.IsOpen());
        Assert.Equal(1, transport.Reconnects);
        Assert.Equal(["reopened:2", "lost:2", "reopened:3"], eventsA.Events);
        Assert.Equal(["reopened:2"], eventsB.Events);
        string[] all;
        lock (common)
            all = [.. common];
        int[] ups = [.. all.Select((text, index) => (text, index)).Where(pair => pair.text == "up").Select(pair => pair.index)];
        Assert.True(ups.Length >= 2, string.Join(", ", all));
        int lost = Array.IndexOf(all, "lost:2");
        int reopened = Array.IndexOf(all, "reopened:3");
        Assert.True(lost > ups[1], string.Join(", ", all));
        Assert.True(reopened > lost, string.Join(", ", all));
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
        await Wait.UntilAsync(
            () => transport.ListenerFailures == 2 && _logger.Lines.Count == 2,
            "the listener failures and their log lines");
        CurrentSessionChannel().Deliver(1, "key", [1]);

        Assert.Equal(1, session.Queue.Size);
        Assert.Equal(2, transport.ListenerFailures);
        Assert.Equal(2, _logger.Lines.Count);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ALossAfterTheLastConsumeTellsUpThenDownThoughAClosedSessionComesAfterIt()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["s0"], new RecordingSessionEvents());
        BrokerSession closed = transport.AddSession(["s1"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        closed.Close();
        await _broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 1).OrHang("the closed session's channel");
        _broker.Script(FakeBroker.ConsumeStep, StepScript.Pass, StepScript.Pass.Then(Loss.Connection));

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await Wait.UntilAsync(
            () => _connectionEvents.Events.Count(e => e == "recovering") == 2, "the second recovering");

        // A loss between the last channel and up is up, then down, and the backoff starts again.
        Assert.Equal(
            ["connecting", "up", "down", "recovering", "up", "down", "recovering"],
            _connectionEvents.Events.Select(e => e.Split(':')[0]));
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ALossBetweenTwoChannelsAsksTheLostConnectionForNoMore()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["s0"], new RecordingSessionEvents());
        transport.AddSession(["s1"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        int opened = _broker.StepCount(FakeBroker.OpenChannelStep);
        // the alive channel and the first session's open, and the connection goes with the latter
        _broker.Script(FakeBroker.ConsumeStep, StepScript.Pass, StepScript.Pass.Then(Loss.Connection));

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await Wait.UntilAsync(
            () => _connectionEvents.Events.Count(e => e == "recovering") == 2, "the second recovering");

        Assert.Equal(opened + 2, _broker.StepCount(FakeBroker.OpenChannelStep));
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AChannelLostWhileAReconnectOpensItIsNoLossOfItsOwn()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        BrokerSession session = transport.AddSession(["s0"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        _broker.Script(FakeBroker.ConsumeStep, StepScript.Pass, StepScript.Hold());

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await _broker.WhenStepCountAsync(FakeBroker.ConsumeStep, 4).OrHang("the held consume");
        FakeBrokerChannel channel = _broker.Channels[^1];
        long epoch = session.Epoch();
        // The link is current before the consume: its delivery is admitted.
        channel.Deliver(1, "key", [1]);
        Assert.True(session.Queue.TryTake(out RawDelivery delivery));
        Assert.Equal(epoch, delivery.Epoch);
        channel.LoseChannel();
        _broker.Release(FakeBroker.ConsumeStep);
        await Wait.UntilAsync(
            () => _connectionEvents.Events.Count(e => e == "recovering") == 2, "the second recovering");
        await _time.WhenTimersAsync(2).OrHang("the second pause");
        _time.Advance(TimeSpan.FromMilliseconds(2000));
        await events.WhenAsync(e => e.StartsWith("reopened:", StringComparison.Ordinal)).OrHang("the reopened");

        // Down was told and up was not: the session knows it has nothing until its channel is reopened.
        Assert.Equal(["reopened:" + session.Epoch()], events.Events);
        await CloseAsync(transport);
    }
}
