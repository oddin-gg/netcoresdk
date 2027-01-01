using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>The transport's close, its report and the alive channel.</summary>
public class BrokerTransportCloseTest
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly ManualTimeProvider _time = new(Start);
    private readonly FakeBroker _broker = new();
    private readonly RecordingConnectionEvents _connectionEvents = new();
    private readonly RecordingLogger _logger = new();

    [Fact]
    public async Task ACloseWaitsForALostListenerThatBlocks()
    {
        var events = new RecordingSessionEvents();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        events.OnEvent = text =>
        {
            if (text.StartsWith("lost:", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                release.Wait();
            }
        };
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        FakeBrokerChannel channel = _broker.Channels[1];

        channel.LoseChannel();
        await entered.Task.OrHang("the held lost listener");
        var returned = new TaskCompletionSource<Task<TransportCloseReport>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var closer = new Thread(() => returned.SetResult(transport.CloseAsync())) { IsBackground = true };
        closer.Start();
        await Wait.UntilAsync(
            () => returned.Task.IsCompleted || (closer.ThreadState & ThreadState.WaitSleepJoin) != 0,
            "the close at the listener's lock");
        Assert.False(returned.Task.IsCompleted);
        Assert.False(transport.IsClosed);

        release.Set();
        TransportCloseReport report = await (await returned.Task.OrHang("the close to return")).OrHang("the close");
        await transport.LoopTask!.OrHang("the loop");

        Assert.True(report.AllEnded);
        Assert.Equal(["lost:" + session.Epoch()], events.Events);
        Assert.Equal(["connecting", "up"], _connectionEvents.Events);
    }

    [Theory]
    [InlineData("connecting")]
    [InlineData("up")]
    public async Task ACloseFromTheConnectingOrUpListenerReturnsUnderWayAndTheOpenThrows(string at)
    {
        Task<TransportCloseReport>? closing = null;
        var sessionEvents = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        _connectionEvents.OnEvent = text =>
        {
            if (text == at)
                closing = transport.CloseAsync();
        };
        transport.AddSession(["#"], sessionEvents);

        CommunicationException error = await Assert.ThrowsAsync<CommunicationException>(
            () => transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open"));

        Assert.Contains("closed as it opened", error.Message, StringComparison.Ordinal);
        Assert.NotNull(closing);
        Assert.True(closing!.IsCompleted);
        Assert.Equal(TransportCloseReport.UnderWay, await closing);
        if (at == "connecting")
        {
            Assert.Equal(0, _broker.StepCount(FakeBroker.ConnectStep));
            Assert.Empty(_broker.Connections);
            Assert.Equal(["connecting"], _connectionEvents.Events);
            Assert.Empty(sessionEvents.Events);
        }
        else
        {
            Assert.Equal(1, _broker.StepCount(FakeBroker.ConnectStep));
            Assert.Equal(["connecting", "up"], _connectionEvents.Events);
            Assert.Equal(["reopened:1"], sessionEvents.Events);
        }

        AssertNothingOpen();
        await transport.LoopTask!.OrHang("the loop");
        TransportCloseReport final = await transport.CloseAsync().OrHang("the close");
        Assert.True(final.AllEnded);
    }

    [Fact]
    public async Task ACloseAtItsDeadlineLeavesTheTransportDisconnectedWhileTheLoopIsStuck()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Script(FakeBroker.CloseConnectionStep, StepScript.Hold());

        Task<TransportCloseReport> closing = transport.CloseAsync();
        await _broker.WhenStepCountAsync(FakeBroker.CloseConnectionStep, 1).OrHang("the held connection close");
        _time.Advance(TimeSpan.FromSeconds(15));
        TransportCloseReport report = await closing.OrHang("the close at its deadline");

        Assert.False(report.LoopEnded);
        Assert.False(transport.IsConnected);
        Assert.False(transport.LoopTask!.IsCompleted);
        Assert.Contains(_broker.Steps, s => s.Name == FakeBroker.CutStep);
        _broker.Release(FakeBroker.CloseConnectionStep);
        await transport.LoopTask!.OrHang("the loop after the release");
    }

    /// <summary>Also with a token that is a word of what the failure says: no message holds it.</summary>
    [Theory]
    [InlineData("secret-token")]
    [InlineData("closed")]
    public async Task AConnectThatAnswersAfterTheCloseDeadlineDoesNotMakeItConnected(string token)
    {
        _broker.Script(FakeBroker.ConnectStep, StepScript.Never());
        BrokerTransport transport = Transport(token);
        transport.AddSession(["#"], new RecordingSessionEvents());
        Task openTask = transport.OpenAsync("/vhost", TestContext.Current.CancellationToken);
        await _broker.WhenStepCountAsync(FakeBroker.ConnectStep, 1).OrHang("the held connect");

        Task<TransportCloseReport> closing = transport.CloseAsync();
        _time.Advance(TimeSpan.FromSeconds(15));
        TransportCloseReport report = await closing.OrHang("the close at its deadline");
        Assert.False(report.LoopEnded);
        Assert.False(transport.IsConnected);

        _broker.Release(FakeBroker.ConnectStep);
        CommunicationException error = await Assert.ThrowsAsync<CommunicationException>(
            () => openTask.OrHang("the open"));
        Assert.Equal(
            "Failed to open the feed: the feed was closed as it opened".Replace(token, TokenMask.Token, StringComparison.Ordinal),
            error.Message);
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
            Assert.DoesNotContain(token, cause.Message, StringComparison.Ordinal);
        await transport.LoopTask!.OrHang("the loop");

        Assert.False(transport.IsConnected);
        AssertNothingOpen();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task ACloseReportCarriesTheConnectionsReport(bool closeEnded, bool disposeEnded)
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Script(FakeBroker.CloseConnectionStep, StepScript.Report(closeEnded, disposeEnded));

        Task<TransportCloseReport> first = transport.CloseAsync();
        TransportCloseReport report = await first.OrHang("the close");

        Assert.True(report.LoopEnded);
        Assert.Equal(closeEnded, report.CloseEnded);
        Assert.Equal(disposeEnded, report.DisposeEnded);
        Assert.False(report.AllEnded);
        Task<TransportCloseReport> second = transport.CloseAsync();
        Assert.Same(first, second);
        Assert.Equal(report, await second.OrHang("the second close"));
    }

    [Fact]
    public async Task ACloseWaitsNoLongerThanFifteenSecondsWhateverLimitItIsGiven()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Script(FakeBroker.CloseConnectionStep, StepScript.Never());

        Task<TransportCloseReport> closing = transport.CloseAsync(TimeSpan.FromMinutes(1));
        await _broker.WhenStepCountAsync(FakeBroker.CloseConnectionStep, 1).OrHang("the held connection close");
        _time.Advance(TimeSpan.FromSeconds(14));
        Assert.False(closing.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(1));
        TransportCloseReport report = await closing.OrHang("the close at the fixed deadline", TimeSpan.FromSeconds(2));

        Assert.False(report.LoopEnded);
        Assert.Contains(_broker.Steps, s => s.Name == FakeBroker.CutStep);
        _broker.Release(FakeBroker.CloseConnectionStep);
        await transport.LoopTask!.OrHang("the loop");
    }

    [Fact]
    public async Task TheFirstCloseSetsTheLimitAndALaterCallGetsTheSameTask()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Script(FakeBroker.CloseConnectionStep, StepScript.Never());

        Task<TransportCloseReport> first = transport.CloseAsync(TimeSpan.FromSeconds(1));
        Task<TransportCloseReport> second = transport.CloseAsync(TimeSpan.FromMinutes(1));
        Assert.Same(first, second);
        await _broker.WhenStepCountAsync(FakeBroker.CloseConnectionStep, 1).OrHang("the held connection close");
        _time.Advance(TimeSpan.FromSeconds(1));
        TransportCloseReport report = await first.OrHang("the close at the first limit", TimeSpan.FromSeconds(2));

        Assert.False(report.LoopEnded);
        Assert.Contains(_broker.Steps, s => s.Name == FakeBroker.CutStep);
        _broker.Release(FakeBroker.CloseConnectionStep);
        await transport.LoopTask!.OrHang("the loop");
    }

    [Fact]
    public async Task ACloseWithALimitAndAnAnsweringBrokerEndsInOrder()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        TransportCloseReport report = await transport.CloseAsync(TimeSpan.FromSeconds(1)).OrHang("the close");

        Assert.True(report.AllEnded);
        Assert.Equal(1, _broker.StepCount(FakeBroker.CloseConnectionStep));
        Assert.Equal(0, _broker.StepCount(FakeBroker.CutStep));
        Assert.Equal(FakeBroker.CloseConnectionStep, _broker.Steps[^1].Name);
        AssertNothingOpen();
    }

    [Fact]
    public async Task AddSessionAfterACloseBeforeAnyOpenThrows()
    {
        BrokerTransport transport = Transport();
        await transport.CloseAsync().OrHang("the close");

        Assert.Throws<InvalidOperationException>(
            () => transport.AddSession(["#"], new RecordingSessionEvents()));
    }

    [Fact]
    public async Task ALostAliveChannelClosesWithoutTellingASessionOrTheConnection()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        FakeBrokerChannel alive = _broker.Channels[0];

        alive.LoseChannel();
        await _broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 1).OrHang("the alive channel closed");

        Assert.False(transport.AliveOpen);
        Assert.False(alive.IsOpen);
        Assert.Empty(events.Events);
        Assert.Equal(["connecting", "up"], _connectionEvents.Events);
        Assert.True(transport.IsConnected);
        Assert.True(session.IsOpen());
        await CloseAsync(transport);
    }

    private BrokerTransport Transport(string token = "secret-token")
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
            _logger);
    }

    private static async Task<TransportCloseReport> CloseAsync(BrokerTransport transport)
    {
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        return report;
    }

    private void AssertNothingOpen()
    {
        Assert.Equal(0, _broker.OpenConnections);
        Assert.Equal(0, _broker.OpenChannels);
        Assert.Empty(_broker.Queues);
    }
}
