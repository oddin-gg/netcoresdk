using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>Each broker step of a reconnect and of a reopen, with each way it can end.</summary>
public class BrokerTransportStepFailureTest : LossTests
{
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

    public static IEnumerable<object[]> SessionReconnectStepCases()
    {
        yield return [FakeBroker.OpenChannelStep];
        yield return [FakeBroker.DeclareStep];
        yield return [FakeBroker.BindStep];
        yield return [FakeBroker.ConsumeStep];
    }

    [Theory]
    [MemberData(nameof(SessionReconnectStepCases))]
    public async Task AResetWhileTheSessionsStepOfAReconnectIsHeldRetriesItInTheResetEpoch(string step)
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        for (int i = 0; i < 3; i++)
            _broker.Script(step, StepScript.Pass);
        _broker.Script(step, StepScript.Hold());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await _broker.WhenStepCountAsync(step, 4).OrHang("the held session step");

        session.Reset();
        long resetEpoch = session.Epoch();
        _broker.Release(step);
        await Wait.UntilAsync(
            () => events.Events.Contains("reopened:" + resetEpoch)
                || _connectionEvents.Events.Count(e => e == "recovering") > 1,
            "the reopened in the reset epoch or a second recovering");

        Assert.Equal(["reopened:" + resetEpoch], events.Events);
        Assert.True(session.IsOpen());
        Assert.Equal(resetEpoch, session.Epoch());
        Assert.Same(_broker.Connections[1], CurrentSessionChannel().Connection);
        Assert.Equal(1, transport.Reconnects);
        Assert.Equal(1, _connectionEvents.Events.Count(e => e == "recovering"));
        Assert.Equal(2, _broker.Queues.Count);
        Assert.Equal(2, _broker.OpenChannels);
        await CloseAsync(transport);
    }

    public static IEnumerable<object[]> ReopenStepCases()
    {
        var steps = new (string Step, int PriorPasses)[]
        {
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
    [MemberData(nameof(ReopenStepCases))]
    public async Task AReopenFailsAtEachStepWithEachOutcome(string step, int priorPasses, string outcome)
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
        CurrentSessionChannel().LoseChannel();
        await events.WhenAsync(e => e == "lost:1").OrHang("the lost");
        await _time.WhenTimersAsync(1).OrHang("the first pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));

        if (outcome is "reset" or "closed")
        {
            await _broker.WhenStepCountAsync(step, priorPasses + 1).OrHang("the held step");
            if (outcome == "reset")
            {
                session.Reset();
                _broker.Release(step);
                await events.WhenAsync(e => e.StartsWith("reopened:", StringComparison.Ordinal)).OrHang("the reopened");
                Assert.Equal(0, transport.ChannelRefusals().Total);
                Assert.Empty(transport.ChannelRefusals().Streaks);
                Assert.Contains("lost:1", events.Events);
                Assert.Single(events.Events, e => e.StartsWith("reopened:", StringComparison.Ordinal));
                Assert.Equal(2, _broker.Queues.Count);
                await CloseAsync(transport);
                return;
            }

            Task<TransportCloseReport> closing = transport.CloseAsync();
            _broker.Release(step);
            TransportCloseReport report = await closing.OrHang("the close");
            Assert.True(report.AllEnded);
            Assert.True(transport.LoopTask!.IsCompleted);
            Assert.Equal(["lost:1"], events.Events);
            Assert.Equal(0, _broker.OpenChannels);
            Assert.Equal(0, _broker.OpenConnections);
            Assert.Empty(_broker.Queues);
            return;
        }

        if (outcome == "connection-lost")
        {
            await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");
            Assert.Equal(0, transport.ChannelRefusals().Total);
            Assert.Empty(transport.ChannelRefusals().Streaks);
            await _connectionEvents.WhenAsync(e => e == "recovering").OrHang("the recovering");
            await WaitForTimerAsync();
            _time.Advance(TimeSpan.FromMilliseconds(1000));
            await Wait.UntilAsync(() => _connectionEvents.Events.Count(e => e == "up") == 2, "the second up");
            await events.WhenAsync(e => e.StartsWith("reopened:", StringComparison.Ordinal)).OrHang("the reopened");
            Assert.Equal(0, transport.ChannelRefusals().Total);
            Assert.Equal(2, _broker.Queues.Count);
            await CloseAsync(transport);
            return;
        }

        await Wait.UntilAsync(() => transport.ChannelRefusals().Total == 1, "the refusal");
        Assert.Equal(1, transport.ChannelRefusals().Streaks.Single().Count);
        Assert.Equal(["lost:1"], events.Events);
        await _time.WhenTimersAsync(2).OrHang("the second pause");
        _time.Advance(TimeSpan.FromMilliseconds(2000));
        await events.WhenAsync(e => e.StartsWith("reopened:", StringComparison.Ordinal)).OrHang("the reopened");

        Assert.Equal(["lost:1", "reopened:3"], events.Events);
        Assert.Equal(1, transport.ChannelRefusals().Total);
        Assert.Empty(transport.ChannelRefusals().Streaks);
        Assert.True(_broker.Queues.Count <= 3, $"queues: {_broker.Queues.Count}");
        Assert.True(_broker.OpenChannels <= 3);
        Assert.Equal(1, _broker.OpenConnections);
        await CloseAsync(transport);
    }
}
