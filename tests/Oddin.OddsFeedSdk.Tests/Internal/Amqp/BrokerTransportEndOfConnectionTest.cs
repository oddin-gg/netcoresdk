using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>What ends with a connection, and what its end reports.</summary>
public class BrokerTransportEndOfConnectionTest
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly ManualTimeProvider _time = new(Start);
    private readonly FakeBroker _broker = new();
    private readonly RecordingConnectionEvents _connectionEvents = new();
    private readonly RecordingLogger _logger = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AQueueLeftOnALostConnectionIsNotDeletedFromTheNextOne(bool alive)
    {
        BrokerTransport transport = Transport();
        BrokerSession session = transport.AddSession(["#"], new RecordingSessionEvents());
        _broker.Script(FakeBroker.BindStep, StepScript.Pass, StepScript.Pass, StepScript.Fail());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Channels.Last(c => c.Consuming && c.AutoAck == alive).LoseChannel();
        await _time.WhenTimersAsync(1).OrHang("the pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => transport.ChannelRefusals().Total == 1, "the failed reopen");

        _broker.Connections[0].LoseConnection();
        await UpAgainAsync(recoverings: 1);

        Assert.Equal(0, _broker.StepCount(FakeBroker.DeleteQueueStep));
        Assert.Equal(1, transport.Reconnects);
        Assert.True(session.IsOpen());
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AQueueLeftByAFailedReconnectIsNotDeletedFromTheNextConnection()
    {
        BrokerTransport transport = Transport();
        BrokerSession session = transport.AddSession(["#"], new RecordingSessionEvents());
        _broker.Script(
            FakeBroker.BindStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(),
            StepScript.Pass,
            StepScript.Fail());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection();
        await UpAgainAsync(recoverings: 3);

        Assert.Equal(0, _broker.StepCount(FakeBroker.DeleteQueueStep));
        Assert.Equal(4, _broker.StepCount(FakeBroker.ConnectStep));
        Assert.True(session.IsOpen());
        await CloseAsync(transport);
    }

    [Fact]
    public async Task TheChannelsOfALostConnectionAreNotClosedOnTheNextOne()
    {
        BrokerTransport transport = Transport();
        BrokerSession session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        await UpAgainAsync(recoverings: 1);

        session.Reset();
        await Wait.UntilAsync(() => session.IsOpen(), "the reset session");

        FakeStep close = Assert.Single(_broker.Steps, step => step.Name == FakeBroker.CloseChannelStep);
        Assert.Equal(2, close.Connection);
        await CloseAsync(transport);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ACloseDuringAPauseDoesNotRepeatHowTheLostConnectionEnded(bool closeEnded, bool disposeEnded)
    {
        BrokerTransport transport = Transport();
        _broker.Script(FakeBroker.CloseConnectionStep, StepScript.Report(closeEnded, disposeEnded));
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        await _time.WhenTimersAsync(1).OrHang("the pause");

        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");

        Assert.Equal(TransportCloseReport.Ended, report);
        Assert.Equal(1, _broker.StepCount(FakeBroker.CloseConnectionStep));
        string line = Assert.Single(_logger.Lines);
        Assert.Contains(
            "While reconnecting, a connection did not end within its limit",
            line,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACloseDuringAReconnectsTeardownReportsHowTheLostConnectionEnded()
    {
        BrokerTransport transport = Transport();
        _broker.Script(
            FakeBroker.CloseConnectionStep,
            StepScript.HoldThenReport(closeEnded: false, disposeEnded: true));
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        await _broker.WhenStepCountAsync(FakeBroker.CloseConnectionStep, 1).OrHang("the held close");

        Task<TransportCloseReport> closing = transport.CloseAsync();
        await Wait.UntilAsync(() => transport.IsClosed, "the transport closed");
        _broker.Release(FakeBroker.CloseConnectionStep);

        TransportCloseReport report = await closing.OrHang("the close");

        Assert.Equal(new TransportCloseReport(LoopEnded: true, CloseEnded: false, DisposeEnded: true), report);
        string line = Assert.Single(_logger.Lines);
        Assert.Contains("While reconnecting, a connection did not end within its limit", line, StringComparison.Ordinal);
        Assert.Contains("the library's close", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACloseAfterAConnectThatFailedWhileReconnectingEnds()
    {
        BrokerTransport transport = Transport();
        _broker.Script(FakeBroker.CloseConnectionStep, StepScript.Report(closeEnded: false, disposeEnded: true));
        _broker.Script(FakeBroker.ConnectStep, StepScript.Pass, StepScript.Fail());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        await _time.WhenTimersAsync(1).OrHang("the first pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(
            () => _connectionEvents.Events.Count(e => e == "recovering") == 2,
            "the second recovering");
        await _time.WhenTimersAsync(2).OrHang("the second pause");

        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");

        Assert.Equal(TransportCloseReport.Ended, report);
        string line = Assert.Single(_logger.Lines);
        Assert.Contains("While reconnecting, a connection did not end within its limit", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACloseAfterTheThirdRefusalEndedTheReconnectingEnds()
    {
        BrokerTransport transport = Transport(refusalWindow: TimeSpan.Zero);
        BrokerException refused = FakeBroker.BrokerError("the login was refused", Failure.Refused);
        _broker.Script(FakeBroker.CloseConnectionStep, StepScript.Report(closeEnded: false, disposeEnded: true));
        _broker.Script(
            FakeBroker.ConnectStep,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Fail(refused));
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        for (int pause = 1; pause <= 3; pause++)
        {
            await _time.WhenTimersAsync(pause).OrHang($"the pause {pause}");
            _time.Advance(TimeSpan.FromMinutes(1));
        }

        await Wait.UntilAsync(() => transport.HasFailed, "the failure");
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");

        Assert.Equal(TransportCloseReport.Ended, report);
        string line = Assert.Single(_logger.Lines);
        Assert.Contains("While reconnecting, a connection did not end within its limit", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACloseDuringAReconnectsChannelStepReportsHowTheNewConnectionEnded()
    {
        BrokerTransport transport = Transport();
        _broker.Script(FakeBroker.DeclareStep, StepScript.Pass, StepScript.Hold());
        _broker.Script(
            FakeBroker.CloseConnectionStep,
            StepScript.Pass,
            StepScript.Report(closeEnded: false, disposeEnded: true));
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        await _time.WhenTimersAsync(1).OrHang("the pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await _broker.WhenStepCountAsync(FakeBroker.DeclareStep, 2).OrHang("the held declare");

        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");

        Assert.Equal(new TransportCloseReport(LoopEnded: true, CloseEnded: false, DisposeEnded: true), report);
        Assert.Equal(0, _broker.OpenConnections);
        string line = Assert.Single(_logger.Lines);
        Assert.Contains("While reconnecting, a connection did not end within its limit", line, StringComparison.Ordinal);
        Assert.Contains("the library's close", line, StringComparison.Ordinal);
        Assert.Equal([LogLevel.Warning], _logger.Levels);
    }

    [Fact]
    public async Task AReconnectThatEndsCleanlyReplacesTheReportOfTheOneBefore()
    {
        BrokerTransport transport = Transport();
        _broker.Script(FakeBroker.CloseConnectionStep, StepScript.Report(closeEnded: false, disposeEnded: false));
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        await UpAgainAsync(recoverings: 1);

        await CloseAsync(transport);

        Assert.Equal(2, _broker.StepCount(FakeBroker.CloseConnectionStep));
    }

    [Fact]
    public async Task TheStreakOfASessionEndsWithItsClose()
    {
        BrokerTransport transport = Transport();
        BrokerSession session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Script(FakeBroker.DeclareStep, StepScript.Fail());
        session.Reset();
        await Wait.UntilAsync(() => transport.ChannelRefusals().Streaks.Count == 1, "the streak");

        session.Close();

        Assert.Empty(transport.ChannelRefusals().Streaks);
        Assert.Equal(1, transport.ChannelRefusals().Total);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task TheStreaksEndAsTheCloseBegins()
    {
        BrokerTransport transport = Transport();
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Script(FakeBroker.DeclareStep, StepScript.Fail());
        _broker.Script(FakeBroker.CloseConnectionStep, StepScript.Hold());
        _broker.Channels[0].LoseChannel();
        await _time.WhenTimersAsync(1).OrHang("the pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => transport.ChannelRefusals().Streaks.Count == 1, "the streak");

        Task<TransportCloseReport> closing = transport.CloseAsync();

        Assert.Empty(transport.ChannelRefusals().Streaks);
        await _broker.WhenStepCountAsync(FakeBroker.CloseConnectionStep, 1).OrHang("the held close");
        _broker.Release(FakeBroker.CloseConnectionStep);
        Assert.True((await closing.OrHang("the close")).AllEnded);
    }

    [Fact]
    public async Task ACloseThatDidNotEndWhileReconnectingIsLoggedOnceAndTheFinalReportEnds()
    {
        BrokerTransport transport = Transport();
        _broker.Script(
            FakeBroker.CloseConnectionStep,
            StepScript.Report(closeEnded: false, disposeEnded: false),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        await UpAgainAsync(recoverings: 1);

        await CloseAsync(transport);

        string line = Assert.Single(_logger.Lines);
        Assert.Contains(
            "While reconnecting, a connection did not end within its limit",
            line,
            StringComparison.Ordinal);
        Assert.Contains("the library's close, the library's dispose", line, StringComparison.Ordinal);
        Assert.Equal([LogLevel.Warning], _logger.Levels);
    }

    [Fact]
    public async Task ADisposeThatDidNotEndWhileReconnectingIsLoggedWithWhatDidNotEnd()
    {
        BrokerTransport transport = Transport();
        _broker.Script(
            FakeBroker.CloseConnectionStep,
            StepScript.Report(closeEnded: true, disposeEnded: false),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        await UpAgainAsync(recoverings: 1);

        await CloseAsync(transport);

        string line = Assert.Single(_logger.Lines);
        Assert.Contains("the library's dispose", line, StringComparison.Ordinal);
        Assert.DoesNotContain("the library's close", line, StringComparison.Ordinal);
        Assert.Equal([LogLevel.Warning], _logger.Levels);
    }

    [Fact]
    public async Task AConnectionOfAFailedChannelStepThatDidNotEndIsLogged()
    {
        BrokerTransport transport = Transport();
        _broker.Script(FakeBroker.DeclareStep, StepScript.Pass, StepScript.Fail(), StepScript.Pass);
        _broker.Script(
            FakeBroker.CloseConnectionStep,
            StepScript.Pass,
            StepScript.Report(closeEnded: false, disposeEnded: true),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        await UpAgainAsync(recoverings: 2);

        await CloseAsync(transport);

        string line = Assert.Single(_logger.Lines);
        Assert.Contains("the library's close", line, StringComparison.Ordinal);
        Assert.Equal([LogLevel.Warning], _logger.Levels);
    }

    [Fact]
    public async Task AConnectionLostAsItCameUpThatDidNotEndIsLogged()
    {
        BrokerTransport transport = Transport();
        _broker.Script(
            FakeBroker.ConsumeStep,
            StepScript.Pass,
            StepScript.Pass.Then(Loss.Connection),
            StepScript.Pass);
        _broker.Script(
            FakeBroker.CloseConnectionStep,
            StepScript.Pass,
            StepScript.Report(closeEnded: false, disposeEnded: true),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        await _connectionEvents.WhenAsync(e => e == "recovering").OrHang("the first recovering");
        await _time.WhenTimersAsync(1).OrHang("the first pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(
            () => _connectionEvents.Events.Count(e => e == "recovering") == 2,
            "the second recovering");
        await _time.WhenTimersAsync(2).OrHang("the second pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 3, "the third up");

        await CloseAsync(transport);

        string line = Assert.Single(_logger.Lines);
        Assert.Contains("the library's close", line, StringComparison.Ordinal);
        Assert.Equal([LogLevel.Warning], _logger.Levels);
    }

    [Fact]
    public async Task ACleanReconnectLogsNoWarning()
    {
        BrokerTransport transport = Transport();
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        await UpAgainAsync(recoverings: 1);

        await CloseAsync(transport);

        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task ACloseThatDidNotEndAtTheFinalCloseIsOnlyInTheReport()
    {
        BrokerTransport transport = Transport();
        _broker.Script(
            FakeBroker.CloseConnectionStep,
            StepScript.Report(closeEnded: false, disposeEnded: false));
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");

        Assert.Equal(new TransportCloseReport(LoopEnded: true, CloseEnded: false, DisposeEnded: false), report);
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task ACloseThatDidNotEndAfterAFailedOpenIsOnlyInTheReport()
    {
        BrokerTransport transport = Transport();
        _broker.Script(FakeBroker.DeclareStep, StepScript.Fail());
        _broker.Script(
            FakeBroker.CloseConnectionStep,
            StepScript.Report(closeEnded: false, disposeEnded: false));
        await Assert.ThrowsAnyAsync<CommunicationException>(
            () => transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open"));

        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");

        Assert.Equal(new TransportCloseReport(LoopEnded: true, CloseEnded: false, DisposeEnded: false), report);
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task TheTransportHasFailedByTheTimeItTellsFatal()
    {
        BrokerTransport transport = Transport(refusalWindow: TimeSpan.Zero);
        BrokerException refused = FakeBroker.BrokerError("the login was refused", Failure.Refused);
        _broker.Script(
            FakeBroker.ConnectStep,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Fail(refused));
        bool? failedWhenTold = null;
        _connectionEvents.OnEvent = told =>
        {
            if (told.StartsWith("fatal", StringComparison.Ordinal))
                failedWhenTold = transport.HasFailed;
        };
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Connections[0].LoseConnection();
        for (int pause = 1; pause <= 3; pause++)
        {
            await _time.WhenTimersAsync(pause).OrHang($"the pause {pause}");
            Assert.False(transport.HasFailed);
            _time.Advance(TimeSpan.FromMinutes(1));
        }

        await Wait.UntilAsync(() => transport.HasFailed, "the failure");
        await CloseAsync(transport);

        Assert.True(failedWhenTold);
    }

    private async Task UpAgainAsync(int recoverings)
    {
        for (int i = 1; i <= recoverings; i++)
        {
            int count = i;
            await Wait.UntilAsync(
                () => _connectionEvents.Events.Count(e => e == "recovering") == count && _time.PendingTimers == 1,
                $"the pause {count}");
            _time.Advance(TimeSpan.FromMilliseconds(_connectionEvents.Waits[^1]));
        }

        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");
    }

    private BrokerTransport Transport(TimeSpan? refusalWindow = null)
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
            random: () => 0.5,
            refusalWindow: refusalWindow);
    }

    private static async Task CloseAsync(BrokerTransport transport) =>
        Assert.True((await transport.CloseAsync().OrHang("the close")).AllEnded);
}
