using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>A close at each broker step of a reconnect, and from inside each listener.</summary>
public class BrokerTransportCloseAtEveryStepTest : LossTests
{
    [Theory]
    [InlineData(FakeBroker.ConnectStep, true)]
    [InlineData(FakeBroker.ConnectStep, false)]
    [InlineData(FakeBroker.OpenChannelStep, true)]
    [InlineData(FakeBroker.OpenChannelStep, false)]
    [InlineData(FakeBroker.DeclareStep, true)]
    [InlineData(FakeBroker.DeclareStep, false)]
    [InlineData(FakeBroker.BindStep, true)]
    [InlineData(FakeBroker.BindStep, false)]
    [InlineData(FakeBroker.QosStep, true)]
    [InlineData(FakeBroker.QosStep, false)]
    [InlineData(FakeBroker.ConsumeStep, true)]
    [InlineData(FakeBroker.ConsumeStep, false)]
    [InlineData(FakeBroker.CloseConnectionStep, false)]
    [InlineData(FakeBroker.CloseChannelStep, false)]
    public async Task ACloseAtEveryStepOfAReconnectEndsEverything(string step, bool honorCancellation)
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        BrokerSession session = transport.AddSession(["s0"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        bool sessionsStep = step != FakeBroker.ConnectStep && step != FakeBroker.CloseConnectionStep
            && step != FakeBroker.CloseChannelStep && step != FakeBroker.QosStep;
        if (step == FakeBroker.CloseChannelStep)
            _broker.Script(FakeBroker.DeclareStep, StepScript.Pass, StepScript.Fail());
        // The session's step: the second of the reconnect, behind the alive channel's.
        if (sessionsStep)
            _broker.Script(step, StepScript.Pass);
        _broker.Script(step, StepScript.Hold(honorCancellation));
        int before = _broker.StepCount(step);

        _broker.Connections[0].LoseConnection();
        if (step != FakeBroker.CloseConnectionStep)
            await RecoverAndAdvanceAsync(1, 1000);
        await _broker.WhenStepCountAsync(step, before + (sessionsStep ? 2 : 1)).OrHang("the held step");

        Task<TransportCloseReport> close = transport.CloseAsync();
        Task<TransportCloseReport> second = transport.CloseAsync();
        if (!honorCancellation)
        {
            await Wait.UntilAsync(
                () =>
                {
                    if (close.IsCompleted)
                        return true;
                    _time.Advance(TimeSpan.FromSeconds(1));
                    return false;
                },
                "the close by its limit");
            Assert.Equal(0, _broker.OpenConnections);
            if (step != FakeBroker.ConnectStep)
            {
                int cuts = _broker.StepCount(FakeBroker.CutStep);
                if (step == FakeBroker.CloseChannelStep)
                {
                    // The close cancels the token the link's close waits with, so the loop may end without a cut.
                    Assert.InRange(cuts, 0, 1);
                    if (cuts == 1)
                        Assert.Equal(
                            _broker.Connections[^1].Id,
                            _broker.Steps.Last(s => s.Name == FakeBroker.CutStep).Connection);
                }
                else
                {
                    Assert.Equal(1, cuts);
                    Assert.Equal(
                        _broker.Connections[^1].Id,
                        _broker.Steps.Last(s => s.Name == FakeBroker.CutStep).Connection);
                }
            }
        }

        TransportCloseReport report = await close.OrHang("the close");
        Assert.Same(close, second);
        int told = _connectionEvents.Events.Count;
        int toldSession = events.Events.Count;
        bool ended = transport.LoopTask!.IsCompleted;
        Assert.True(!report.LoopEnded || ended, $"the report says {report}, the loop ended: {ended}");
        if (honorCancellation)
            Assert.True(report.AllEnded, report.ToString());
        Assert.False(session.IsOpen());
        Assert.False(transport.AliveOpen);
        Assert.False(transport.IsConnected);

        _broker.Release(step);
        await transport.LoopTask!.ContinueWith(_ => { }, TaskScheduler.Default).OrHang("the loop");
        await Wait.UntilAsync(
            () => _broker.OpenConnections == 0 && _broker.OpenChannels == 0, "nothing is left on the broker");
        await Wait.UntilAsync(() => _time.PendingTimers == 0, "no timer is left");
        _time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(told, _connectionEvents.Events.Count);
        Assert.Equal(toldSession, events.Events.Count);
        TestContext.Current.SendDiagnosticMessage($"{step} {honorCancellation}: {report}");
    }

    [Theory]
    [InlineData("down")]
    [InlineData("recovering")]
    [InlineData("up")]
    [InlineData("reopened-in-reconnect")]
    [InlineData("lost")]
    [InlineData("reopened-after-loss")]
    public async Task ACloseFromInsideAListenerTellsNothingMoreAndEndsEverything(string at)
    {
        var events = new RecordingSessionEvents();
        var second = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        BrokerSession session = transport.AddSession(["s0"], events);
        transport.AddSession(["s1"], second);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int told = 0;
        int toldFirst = 0;
        int toldSecond = 0;

        void CloseHere()
        {
            if (called.Task.IsCompleted)
                return;
            _ = transport.CloseAsync();
            told = _connectionEvents.Events.Count;
            toldFirst = events.Events.Count;
            toldSecond = second.Events.Count;
            called.SetResult();
        }

        _connectionEvents.OnEvent = text =>
        {
            if (text.Split(':')[0] == at)
                CloseHere();
        };
        events.OnEvent = text =>
        {
            if ((at == "reopened-in-reconnect" || at == "reopened-after-loss")
                && text.StartsWith("reopened:", StringComparison.Ordinal))
            {
                CloseHere();
            }

            if (at == "lost" && text.StartsWith("lost:", StringComparison.Ordinal))
                CloseHere();
        };

        if (at is "lost" or "reopened-after-loss")
        {
            CurrentChannel("s0").LoseChannel();
            if (at == "reopened-after-loss")
            {
                await Wait.UntilAsync(() => _time.PendingTimers >= 1, "the reopen's pause");
                _time.Advance(TimeSpan.FromSeconds(1));
            }
        }
        else
        {
            _broker.Connections[0].LoseConnection();
            if (at is "up" or "reopened-in-reconnect")
                await RecoverAndAdvanceAsync(1, 1000);
        }

        await called.Task.OrHang("the listener's close");
        await transport.CloseAsync().OrHang("the close");
        Assert.True(transport.LoopTask!.IsCompleted);
        Assert.Equal(0, _broker.OpenConnections);
        Assert.Equal(0, _broker.OpenChannels);
        await _time.WhenNoTimersAsync().OrHang("no timer is left");
        Assert.False(session.IsOpen());
        Assert.False(transport.IsConnected);
        _time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(told, _connectionEvents.Events.Count);
        Assert.Equal(toldFirst, events.Events.Count);
        Assert.Equal(toldSecond, second.Events.Count);
    }

    [Fact]
    public async Task ACloseFromInsideTheFatalListenerEndsEverything()
    {
        BrokerTransport transport = Transport(refusalWindow: TimeSpan.FromSeconds(1));
        transport.AddSession(["s0"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _connectionEvents.OnEvent = text =>
        {
            if (text.StartsWith("fatal:", StringComparison.Ordinal))
            {
                _ = transport.CloseAsync();
                called.SetResult();
            }
        };
        BrokerException refused = FakeBroker.BrokerError(
            "ACCESS_REFUSED - login of 'secret-token' refused", Failure.Refused, 403);
        _broker.Script(
            FakeBroker.ConnectStep, StepScript.Fail(refused), StepScript.Fail(refused), StepScript.Fail(refused));

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await RecoverAndAdvanceAsync(2, 2000);
        await RecoverAndAdvanceAsync(3, 4000);
        await called.Task.OrHang("the fatal");
        await transport.CloseAsync().OrHang("the close");

        Assert.True(transport.LoopTask!.IsCompleted);
        Assert.True(transport.HasFailed);
        Assert.Equal(0, _broker.OpenConnections);
        await _time.WhenNoTimersAsync().OrHang("no timer is left");
        Assert.DoesNotContain(_connectionEvents.Told, text => text.Contains("secret-token", StringComparison.Ordinal));
        Assert.DoesNotContain(_logger.Lines, line => line.Contains("secret-token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFatalCauseMasksTheReasonAndTheInnerException()
    {
        BrokerTransport transport = Transport(refusalWindow: TimeSpan.FromSeconds(1));
        transport.AddSession(["s0"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        BrokerException refused = FakeBroker.BrokerError(
            "ACCESS_REFUSED - login of 'secret-token' refused",
            Failure.Refused,
            403,
            inner: new IOException("the inner failure for secret-token"));
        _broker.Script(
            FakeBroker.ConnectStep, StepScript.Fail(refused), StepScript.Fail(refused), StepScript.Fail(refused));

        _broker.Connections[0].LoseConnection();
        await RecoverAndAdvanceAsync(1, 1000);
        await RecoverAndAdvanceAsync(2, 2000);
        await RecoverAndAdvanceAsync(3, 4000);
        await _connectionEvents.WhenAsync(e => e.StartsWith("fatal:", StringComparison.Ordinal)).OrHang("the fatal");

        Exception? cause = Assert.Single(_connectionEvents.FatalCauses);
        Assert.NotNull(cause);
        Assert.Contains("ACCESS_REFUSED", cause.Message, StringComparison.Ordinal);
        Assert.Contains(TokenMask.Token, cause.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", cause.ToString(), StringComparison.Ordinal);
        for (Exception? each = cause; each is not null; each = each.InnerException)
        {
            Assert.DoesNotContain("secret-token", each.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-token", each.ToString(), StringComparison.Ordinal);
        }

        await CloseAsync(transport);
    }
}
