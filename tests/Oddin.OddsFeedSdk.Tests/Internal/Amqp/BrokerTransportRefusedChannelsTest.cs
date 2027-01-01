using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>Channels the broker refuses to open again: the pauses, the count, the streaks and the log.</summary>
public class BrokerTransportRefusedChannelsTest : LossTests
{
    [Fact]
    public async Task AResetDuringTheWaitMakesTheChannelDueAtOnceAndDoesNotEndTheStreak()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(FakeBroker.BrokerError("the declare was refused")),
            StepScript.Fail(FakeBroker.BrokerError("the declare was refused")),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();

        CurrentSessionChannel().LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost");
        await _time.WhenTimersAsync(1).OrHang("the first pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => transport.ChannelRefusals().Total == 1, "the first refusal");
        await _time.WhenTimersAsync(2).OrHang("the second pause");
        Assert.Equal(1, transport.ChannelRefusals().Streaks.Single().Count);

        session.Reset();
        await Wait.UntilAsync(() => transport.ChannelRefusals().Total == 2, "the reset's refusal");
        Assert.Equal(2, transport.ChannelRefusals().Streaks.Single().Count);
        Assert.Equal(4, _broker.CompletedCount(FakeBroker.DeclareStep));
        await _time.WhenTimersAsync(3).OrHang("the third pause");
        _time.Advance(TimeSpan.FromMilliseconds(4000));
        await events.WhenAsync(e => e == "reopened:4").OrHang("the reopened");

        Assert.Empty(transport.ChannelRefusals().Streaks);
        Assert.Equal(2, transport.ChannelRefusals().Total);
        Assert.Equal(["lost:" + 1, "reopened:" + 4], events.Events);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ARefusedResetIsCountedAndTriedAgainWithBackoff()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(FakeBroker.BrokerError("the declare was refused")),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();

        session.Reset();
        await Wait.UntilAsync(() => transport.ChannelRefusals().Total == 1, "the reset's refusal");
        Assert.Equal(2, _broker.CompletedCount(FakeBroker.CloseChannelStep));
        Assert.False(session.IsOpen());
        Assert.Empty(events.Events);
        var streak = transport.ChannelRefusals().Streaks.Single();
        Assert.Equal(1, streak.Count);
        Assert.Contains("the declare was refused", streak.Failure, StringComparison.Ordinal);
        await _time.WhenTimersAsync(1).OrHang("the pause");
        _time.Advance(TimeSpan.FromMilliseconds(2000));
        await Wait.UntilAsync(() => session.IsOpen(), "the reopened session");

        Assert.Empty(events.Events);
        Assert.Empty(transport.ChannelRefusals().Streaks);
        Assert.Equal(1, transport.ChannelRefusals().Total);
        Assert.Equal(3, session.Epoch());
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ChannelsTheBrokerKeepsRefusingAreCountedAsStreaksUntilTheyOpen()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(FakeBroker.BrokerError("the declare was refused")),
            StepScript.Fail(FakeBroker.BrokerError("the declare was refused")),
            StepScript.Fail(FakeBroker.BrokerError("the declare was refused")),
            StepScript.Fail(FakeBroker.BrokerError("the declare was refused")),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        Assert.Equal(0, transport.ChannelRefusals().Total);
        Assert.Empty(transport.ChannelRefusals().Streaks);

        CurrentSessionChannel().LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost");
        await _time.WhenTimersAsync(1).OrHang("the first pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await _time.WhenTimersAsync(2).OrHang("the second pause");
        _time.Advance(TimeSpan.FromSeconds(30));
        await _time.WhenTimersAsync(3).OrHang("the third pause");
        _time.Advance(TimeSpan.FromSeconds(30));
        await _time.WhenTimersAsync(4).OrHang("the fourth pause");
        _time.Advance(TimeSpan.FromSeconds(30));
        await Wait.UntilAsync(() => transport.ChannelRefusals().Total == 4, "the fourth refusal");

        var refusals = transport.ChannelRefusals();
        Assert.Equal(4, refusals.Total);
        var streak = Assert.Single(refusals.Streaks);
        Assert.Equal("a session's channel", streak.Channel);
        Assert.Equal(4, streak.Count);
        Assert.Equal(TimeSpan.FromSeconds(90), streak.Lasted);
        Assert.StartsWith(typeof(BrokerException).FullName + ": ", streak.Failure, StringComparison.Ordinal);
        Assert.Contains("the declare was refused", streak.Failure, StringComparison.Ordinal);

        await _time.WhenTimersAsync(5).OrHang("the fifth pause");
        _time.Advance(TimeSpan.FromSeconds(30));
        await Wait.UntilAsync(() => session.IsOpen(), "the reopened session");
        var opened = transport.ChannelRefusals();
        Assert.Empty(opened.Streaks);
        Assert.Equal(4, opened.Total);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task TheFailureOfAChannelTheBrokerRefusesToOpenIsReportedWithoutTheAccessToken()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], events);
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(FakeBroker.BrokerError(
                "the broker refused user secret-token",
                Failure.Refused,
                code: 403)));
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();

        CurrentSessionChannel().LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost");
        await _time.WhenTimersAsync(1).OrHang("the pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => transport.ChannelRefusals().Total == 1, "the refusal");

        var streak = Assert.Single(transport.ChannelRefusals().Streaks);
        Assert.Contains(TokenMask.Token, streak.Failure, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", streak.Failure, StringComparison.Ordinal);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AReopenThatFailsBecauseTheConnectionWentIsNoRefusalOfTheChannel()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.HoldThenFailWithoutCancellation(
                FakeBroker.BrokerError("the connection was lost", connectionLost: true)));
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();

        CurrentSessionChannel().LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost");
        await _time.WhenTimersAsync(1).OrHang("the pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await _broker.WhenStepCountAsync(FakeBroker.DeclareStep, 3).OrHang("the held declare");
        _broker.Connections[0].LoseConnection();
        _broker.Release(FakeBroker.DeclareStep);
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");

        Assert.Equal(0, transport.ChannelRefusals().Total);
        Assert.Empty(transport.ChannelRefusals().Streaks);
        await _time.WhenTimersAsync(2).OrHang("the reconnect pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");
        await Wait.UntilAsync(() => session.IsOpen(), "the reopened session");

        Assert.Equal(0, transport.ChannelRefusals().Total);
        Assert.Empty(transport.ChannelRefusals().Streaks);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ARefusedReopenLogsAWarningOnceAMinuteAndDebugOtherwise()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport(logger: _logger);
        var session = transport.AddSession(["#"], events);
        BrokerException refused = FakeBroker.BrokerError("the declare was refused");
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        CurrentSessionChannel().LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost");

        long[] waits = [1000, 2000, 4000, 8000, 16000, 30000];
        for (int i = 0; i < waits.Length; i++)
        {
            await _time.WhenTimersAsync(i + 1).OrHang($"the pause {i + 1}");
            _time.Advance(TimeSpan.FromMilliseconds(waits[i]));
            int expected = i + 1;
            await Wait.UntilAsync(() => _logger.Lines.Count == expected, $"the log line {expected}");
        }

        Assert.Equal(2, _logger.Levels.Count(l => l == LogLevel.Warning));
        Assert.Equal(4, _logger.Levels.Count(l => l == LogLevel.Debug));
        Assert.All(
            _logger.Lines,
            line => Assert.Contains(
                "a session's channel could not be opened again on the live connection, and is tried again",
                line,
                StringComparison.Ordinal));

        await _time.WhenTimersAsync(7).OrHang("the last pause");
        _time.Advance(TimeSpan.FromMilliseconds(30000));
        await Wait.UntilAsync(() => session.IsOpen(), "the reopened session");
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AStreakEndsWithTheConnectionItHappenedOnAndWithTheClose()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], events);
        BrokerException refused = FakeBroker.BrokerError("the declare was refused");
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();

        CurrentSessionChannel().LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost");
        await _time.WhenTimersAsync(1).OrHang("the first pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => transport.ChannelRefusals().Total == 1, "the first refusal");
        Assert.Single(transport.ChannelRefusals().Streaks);

        _broker.Connections[0].LoseConnection();
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");
        Assert.Empty(transport.ChannelRefusals().Streaks);
        Assert.Equal(1, transport.ChannelRefusals().Total);
        await _connectionEvents.WhenAsync(e => e == "recovering").OrHang("the recovering");
        await WaitForTimerAsync();
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");
        await Wait.UntilAsync(() => CurrentSessionChannel().Consuming, "the session channel");
        Assert.Empty(transport.ChannelRefusals().Streaks);

        CurrentSessionChannel().LoseChannel();
        await Wait.UntilAsync(
            () => events.Events.Count(e => e.StartsWith("lost:", StringComparison.Ordinal)) == 2,
            "the second loss told");
        await WaitForTimerAsync();
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => transport.ChannelRefusals().Total == 2, "the second refusal");
        Assert.Single(transport.ChannelRefusals().Streaks);
        await CloseAsync(transport);
        Assert.Empty(transport.ChannelRefusals().Streaks);
        Assert.Equal(2, transport.ChannelRefusals().Total);
    }

    [Fact]
    public async Task ARefusalOnANewConnectionStartsANewStreakFromItsOwnFirstFailure()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], events);
        BrokerException refused = FakeBroker.BrokerError("the declare was refused");
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();

        CurrentSessionChannel().LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost");
        await _time.WhenTimersAsync(1).OrHang("the first pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => transport.ChannelRefusals().Total == 1, "the first refusal");
        await _time.WhenTimersAsync(2).OrHang("the second pause");
        _time.Advance(TimeSpan.FromSeconds(30));
        await Wait.UntilAsync(() => transport.ChannelRefusals().Total == 2, "the second refusal");
        var first = Assert.Single(transport.ChannelRefusals().Streaks);
        Assert.Equal(2, first.Count);
        Assert.Equal(TimeSpan.FromSeconds(30), first.Lasted);

        _broker.Connections[0].LoseConnection();
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");
        await _connectionEvents.WhenAsync(e => e == "recovering").OrHang("the recovering");
        await WaitForTimerAsync();
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");
        await Wait.UntilAsync(() => CurrentSessionChannel().Consuming, "the session channel");

        CurrentSessionChannel().LoseChannel();
        await Wait.UntilAsync(
            () => events.Events.Count(e => e.StartsWith("lost:", StringComparison.Ordinal)) == 2,
            "the second loss told");
        await WaitForTimerAsync();
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => transport.ChannelRefusals().Total == 3, "the third refusal");
        var second = Assert.Single(transport.ChannelRefusals().Streaks);
        Assert.Equal(1, second.Count);
        Assert.Equal(TimeSpan.Zero, second.Lasted);
        await WaitForTimerAsync();
        _time.Advance(TimeSpan.FromSeconds(20));
        await Wait.UntilAsync(() => transport.ChannelRefusals().Total == 4, "the fourth refusal");
        second = Assert.Single(transport.ChannelRefusals().Streaks);
        Assert.Equal(2, second.Count);
        Assert.Equal(TimeSpan.FromSeconds(20), second.Lasted);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AFailedReopenLogsTheMaskedTextAtWarningAndThenDebug()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport(logger: _logger);
        var session = transport.AddSession(["#"], events);
        BrokerException refused = FakeBroker.BrokerError(
            "the declare was refused for secret-token",
            Failure.Refused,
            code: 403);
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();

        CurrentSessionChannel().LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost");
        await _time.WhenTimersAsync(1).OrHang("the first pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => _logger.Lines.Count == 1, "the first log line");
        await _time.WhenTimersAsync(2).OrHang("the second pause");
        _time.Advance(TimeSpan.FromMilliseconds(2000));
        await Wait.UntilAsync(() => _logger.Lines.Count == 2, "the second log line");

        Assert.Equal([LogLevel.Warning, LogLevel.Debug], _logger.Levels);
        Assert.All(_logger.Lines, line =>
        {
            Assert.Contains(TokenMask.Token, line, StringComparison.Ordinal);
            Assert.Contains("the declare was refused for", line, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-token", line, StringComparison.Ordinal);
        });
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AResetWhileAFailedReopensCloseIsHeldOpensTheChannelAtOnceAndCountsTheFailureOnce()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        BrokerException refused = FakeBroker.BrokerError("the declare was refused");
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Pass);
        _broker.Script(FakeBroker.CloseChannelStep, StepScript.Pass, StepScript.Hold());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();

        CurrentSessionChannel().LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost");
        await _time.WhenTimersAsync(1).OrHang("the pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await _broker.WhenStepCountAsync(FakeBroker.CloseChannelStep, 2).OrHang("the held close");

        session.Reset();
        long resetEpoch = session.Epoch();
        _broker.Release(FakeBroker.CloseChannelStep);
        await Wait.UntilAsync(
            () => events.Events.Any(e => e == "reopened:" + resetEpoch) || _time.PendingTimers > 0,
            "the reopened or a pause");

        Assert.Equal(0, _time.PendingTimers);
        await events.WhenAsync(e => e == "reopened:" + resetEpoch).OrHang("the reopened");
        Assert.True(session.IsOpen());
        Assert.Equal(resetEpoch, session.Epoch());
        Assert.Equal(1, transport.ChannelRefusals().Total);
        Assert.Empty(transport.ChannelRefusals().Streaks);
        Assert.Equal(["lost:1", "reopened:" + resetEpoch], events.Events);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ChannelRefusalsReadsTheClockUnderTheSessionsGate()
    {
        var events = new RecordingSessionEvents();
        var clock = new WatchingTimeProvider(_time);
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
        var transport = new BrokerTransport(
            settings,
            _broker,
            "oddinfeed",
            FeedClock.Of(clock),
            _connectionEvents,
            random: () => 0.5);
        var session = transport.AddSession(["#"], events);
        BrokerException refused = FakeBroker.BrokerError("the declare was refused");
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail(refused),
            StepScript.Fail(refused),
            StepScript.Pass);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();

        CurrentSessionChannel().LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost");
        await _time.WhenTimersAsync(1).OrHang("the first pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(() => transport.ChannelRefusals().Total == 1, "the first refusal");
        await _time.WhenTimersAsync(2).OrHang("the second pause");
        _time.Advance(TimeSpan.FromSeconds(2));
        await Wait.UntilAsync(() => transport.ChannelRefusals().Total == 2, "the second refusal");

        clock.Watch(session.Queue.Gate);
        var refusals = transport.ChannelRefusals();
        clock.Stop();

        Assert.NotEmpty(clock.Reads);
        Assert.All(clock.Reads, entered => Assert.True(entered));
        var streak = Assert.Single(refusals.Streaks);
        Assert.Equal(2, streak.Count);
        Assert.Equal(TimeSpan.FromSeconds(2), streak.Lasted);
        await CloseAsync(transport);
    }

    private sealed class WatchingTimeProvider : TimeProvider
    {
        private readonly ManualTimeProvider _inner;
        private readonly List<bool> _reads = [];
        private volatile bool _recording;
        private object? _gate;
        private int _threadId;

        internal WatchingTimeProvider(ManualTimeProvider inner) => _inner = inner;

        internal IReadOnlyList<bool> Reads
        {
            get
            {
                lock (_reads)
                    return [.. _reads];
            }
        }

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

        public override long GetTimestamp()
        {
            if (_recording && Environment.CurrentManagedThreadId == _threadId)
            {
                lock (_reads)
                    _reads.Add(Monitor.IsEntered(_gate!));
            }

            return _inner.GetTimestamp();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _inner.CreateTimer(callback, state, dueTime, period);

        internal void Watch(object gate)
        {
            _gate = gate;
            _threadId = Environment.CurrentManagedThreadId;
            _recording = true;
        }

        internal void Stop() => _recording = false;
    }
}
