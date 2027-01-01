using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>The transport's own guarantees: epochs, acknowledgements, the open's steps, close and limits.</summary>
public class BrokerTransportTest
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly ManualTimeProvider _time = new(Start);
    private readonly FakeBroker _broker = new();
    private readonly RecordingConnectionEvents _connectionEvents = new();
    private readonly RecordingLogger _logger = new();

    public static IEnumerable<object[]> OpenStepCases()
    {
        var cases = new (string Step, int Channel, int PriorPasses)[]
        {
            (FakeBroker.OpenChannelStep, 0, 0),
            (FakeBroker.OpenChannelStep, 1, 1),
            (FakeBroker.DeclareStep, 0, 0),
            (FakeBroker.DeclareStep, 1, 1),
            (FakeBroker.BindStep, 0, 0),
            (FakeBroker.BindStep, 1, 1),
            (FakeBroker.QosStep, 1, 0),
            (FakeBroker.ConsumeStep, 0, 0),
            (FakeBroker.ConsumeStep, 1, 1),
        };
        foreach ((string step, int channel, int priorPasses) in cases)
        {
            string[] outcomes = ["fail", "apply-then-fail", "timeout", "epoch-moved", "connection-lost", "closed"];
            foreach (string outcome in outcomes)
                yield return [step, channel, priorPasses, outcome];
        }
    }

    public static IEnumerable<object[]> CloseDuringOpenCases()
    {
        var cases = new (string Step, int PriorPasses)[]
        {
            (FakeBroker.ConnectStep, 0),
            (FakeBroker.OpenChannelStep, 1),
            (FakeBroker.DeclareStep, 1),
            (FakeBroker.BindStep, 1),
            (FakeBroker.QosStep, 0),
            (FakeBroker.ConsumeStep, 1),
        };
        foreach ((string step, int priorPasses) in cases)
        {
            yield return [step, priorPasses, false];
            yield return [step, priorPasses, true];
        }
    }

    public static IEnumerable<object[]> DeleteOrphanCases()
    {
        string[] outcomes = ["fail", "apply-then-fail", "timeout", "epoch-moved", "connection-lost", "closed"];
        foreach (string outcome in outcomes)
            yield return [outcome];
    }

    public static IEnumerable<object[]> ClosedSessionDuringOpenCases()
    {
        var cases = new (string Step, int PriorPasses)[]
        {
            (FakeBroker.OpenChannelStep, 1),
            (FakeBroker.DeclareStep, 1),
            (FakeBroker.BindStep, 1),
            (FakeBroker.QosStep, 0),
            (FakeBroker.ConsumeStep, 1),
        };
        foreach ((string step, int priorPasses) in cases)
            yield return [step, priorPasses];
    }

    public static IEnumerable<object[]> OpenStoppedCases()
    {
        yield return ["closed"];
        yield return ["cancelled"];
        yield return ["connection-lost"];
    }

    [Fact]
    public async Task AFullQueueBreaksTheEpochAndTellsTheLossOnce()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport(prefetch: 1);
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        FakeBrokerChannel channel = SessionChannel();

        channel.Deliver(1, "key-1", [1]);
        channel.Deliver(2, "key-2", [2]);
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost event");
        Assert.Equal(["lost:" + session.Epoch()], events.Events);
        Assert.Equal(1, session.Queue.Overflowed);
        Assert.False(session.IsOpen());

        RawDelivery first = Take(session.Queue);
        Assert.Equal(1UL, first.DeliveryTag);
        channel.Deliver(3, "key-3", [3]);
        Assert.Equal(0, session.Queue.Size);
        Assert.Single(events.Events);

        await CloseAsync(transport);
    }

    [Fact]
    public async Task AResetOfALiveChannelTellsNeitherLostNorReopened()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        _broker.Script(FakeBroker.ConsumeStep, StepScript.Pass, StepScript.Pass, StepScript.Hold());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        long before = session.Epoch();

        session.Reset();

        Assert.Equal(before + 1, session.Epoch());
        await _broker.WhenStepCountAsync(FakeBroker.ConsumeStep, 3).OrHang("the held consume");
        Assert.False(session.IsOpen());
        _broker.Release(FakeBroker.ConsumeStep);
        await _broker.WhenCompletedCountAsync(FakeBroker.ConsumeStep, 3).OrHang("the new consume");
        FakeBrokerChannel newChannel = _broker.Channels[^1];
        newChannel.LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost of the new channel");
        Assert.Equal(["lost:" + session.Epoch()], events.Events);

        await CloseAsync(transport);
    }

    [Fact]
    public async Task ALostChannelIsToldOnceAndResetOpensTheNextWithReopened()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        long lost = session.Epoch();
        FakeBrokerChannel channel = SessionChannel();

        channel.LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost event");
        await _broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 1).OrHang("the closed channel");
        Assert.Equal(["lost:" + lost], events.Events);
        Assert.False(session.IsOpen());
        Assert.Equal(1, _broker.OpenChannels);
        Assert.True(transport.IsConnected);
        channel.Deliver(1, "late", [1]);
        Assert.Equal(0, session.Queue.Size);

        int beforeConsume = _broker.CompletedCount(FakeBroker.ConsumeStep);
        session.Reset();
        await events.WhenAsync(e => e.StartsWith("reopened:", StringComparison.Ordinal)).OrHang("the reopened event");
        Assert.Equal(["lost:" + lost, "reopened:" + (lost + 1)], events.Events);
        Assert.Equal(lost + 1, session.Epoch());
        await _broker.WhenCompletedCountAsync(FakeBroker.ConsumeStep, beforeConsume + 1).OrHang("the new consume");
        await Wait.UntilAsync(() => session.IsOpen(), "the reopened session");

        await CloseAsync(transport);
    }

    [Fact]
    public async Task AConnectionLossTellsDownOnceAndNoLostPerSession()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();

        _broker.Connections[0].LoseConnection();
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down event");
        await _connectionEvents.WhenAsync(e => e == "recovering").OrHang("the recovering event");

        Assert.Equal(["connecting", "up", "down:the connection was lost", "recovering"], _connectionEvents.Events);
        Assert.Empty(events.Events);
        Assert.False(transport.IsConnected);
        TransportCloseReport report = await CloseAsync(transport);
        Assert.True(report.AllEnded);
        Assert.Single(_connectionEvents.Events, e => e.StartsWith("down:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALossBetweenTheLastChannelAndUpTellsUpThenDown()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        _broker.Script(
            FakeBroker.ConsumeStep,
            StepScript.Pass,
            StepScript.Pass.Then(Loss.Connection));

        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down event");
        await _connectionEvents.WhenAsync(e => e == "recovering").OrHang("the recovering event");

        Assert.Equal(["connecting", "up", "down:the connection was lost", "recovering"], _connectionEvents.Events);
        TransportCloseReport report = await CloseAsync(transport);
        Assert.True(report.AllEnded);
    }

    [Fact]
    public async Task AResetBetweenTheTakeAndTheAckSkipsTheAck()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channel = SessionChannel();
        channel.Deliver(7, "key", [1]);
        RawDelivery delivery = Take(session.Queue);
        int beforeConsume = _broker.CompletedCount(FakeBroker.ConsumeStep);

        session.Reset();
        await _broker.WhenCompletedCountAsync(FakeBroker.ConsumeStep, beforeConsume + 1).OrHang("the new consume");
        await session.AckAsync(delivery).OrHang("the skipped ack");

        Assert.Equal(1, session.SkippedAcks);
        Assert.Empty(channel.Acks);
        FakeBrokerChannel newChannel = _broker.Channels[^1];
        Assert.NotSame(channel, newChannel);
        Assert.Empty(newChannel.Acks);

        await CloseAsync(transport);
    }

    [Fact]
    public async Task AnAckAfterAResetBeforeTheOldChannelClosesIsSkipped()
    {
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Hold());
        BrokerTransport transport = Transport();
        var sessionA = transport.AddSession(["#"], new RecordingSessionEvents());
        var sessionB = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channelA = _broker.Channels[1];
        channelA.Deliver(5, "key", [1]);
        RawDelivery old = Take(sessionA.Queue);

        sessionB.Reset();
        await _broker.WhenStepCountAsync(FakeBroker.DeclareStep, 4).OrHang("the held declare");
        sessionA.Reset();
        await sessionA.AckAsync(old).OrHang("the skipped ack");

        Assert.Equal(1, sessionA.SkippedAcks);
        Assert.Empty(channelA.Acks);
        Assert.True(channelA.IsOpen);
        _broker.Release(FakeBroker.DeclareStep);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AnAckHeldWhileAResetAndTheCloseOfItsChannelComeIsSentBeforeTheClose()
    {
        _broker.Script(FakeBroker.AckStep, StepScript.Hold());
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channel = SessionChannel();
        channel.Deliver(9, "key", [1]);
        RawDelivery delivery = Take(session.Queue);

        Task ackTask = session.AckAsync(delivery);
        await _broker.WhenStepCountAsync(FakeBroker.AckStep, 1).OrHang("the held ack");
        int beforeConsume = _broker.CompletedCount(FakeBroker.ConsumeStep);
        session.Reset();
        Assert.True(channel.IsOpen);

        _broker.Release(FakeBroker.AckStep);
        await ackTask.OrHang("the ack");
        await _broker.WhenCompletedCountAsync(FakeBroker.ConsumeStep, beforeConsume + 1).OrHang("the new consume");

        Assert.Contains(9UL, channel.Acks);
        FakeBrokerChannel newChannel = _broker.Channels[^1];
        Assert.NotSame(channel, newChannel);
        Assert.Empty(newChannel.Acks);
        Assert.Equal(0, session.SkippedAcks);
        IReadOnlyList<FakeStep> steps = _broker.Steps;
        int ackIndex = -1;
        int closeIndex = -1;
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i].Name == FakeBroker.AckStep && ackIndex < 0)
                ackIndex = i;
            if (steps[i].Name == FakeBroker.CloseChannelStep && steps[i].Channel == channel.Id && closeIndex < 0)
                closeIndex = i;
        }

        Assert.True(ackIndex >= 0);
        Assert.True(closeIndex > ackIndex, "the channel close follows the ack");

        await CloseAsync(transport);
    }

    [Fact]
    public async Task ALateDeliveryOfTheOldChannelAfterTheNewOneConsumesIsRefused()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel oldChannel = SessionChannel();
        oldChannel.Deliver(1, "old", [1]);
        int beforeConsume = _broker.CompletedCount(FakeBroker.ConsumeStep);

        session.Reset();
        await _broker.WhenCompletedCountAsync(FakeBroker.ConsumeStep, beforeConsume + 1).OrHang("the new consume");
        FakeBrokerChannel newChannel = _broker.Channels[^1];
        Assert.NotSame(oldChannel, newChannel);

        oldChannel.Deliver(2, "late", [2]);
        newChannel.Deliver(3, "new", [3]);

        Assert.Equal(1, session.Queue.Size);
        RawDelivery delivery = Take(session.Queue);
        Assert.Equal(3UL, delivery.DeliveryTag);
        Assert.Equal(session.Epoch(), delivery.Epoch);
        Assert.Equal(0, session.Queue.Size);
        Assert.Equal(1, session.Dropped());

        await CloseAsync(transport);
    }

    [Fact]
    public async Task TheSameDeliveryTagOnBothChannelsAcksOnlyTheNewChannel()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel oldChannel = SessionChannel();
        oldChannel.Deliver(1, "old", [1]);
        RawDelivery old = Take(session.Queue);
        int beforeConsume = _broker.CompletedCount(FakeBroker.ConsumeStep);

        session.Reset();
        await _broker.WhenCompletedCountAsync(FakeBroker.ConsumeStep, beforeConsume + 1).OrHang("the new consume");
        FakeBrokerChannel newChannel = _broker.Channels[^1];
        newChannel.Deliver(1, "new", [1]);
        RawDelivery fresh = Take(session.Queue);

        await session.AckAsync(old).OrHang("the old ack");
        Assert.Equal(1, session.SkippedAcks);
        Assert.Empty(oldChannel.Acks);
        Assert.Empty(newChannel.Acks);

        await session.AckAsync(fresh).OrHang("the new ack");
        Assert.Equal(1, session.SkippedAcks);
        Assert.Empty(oldChannel.Acks);
        Assert.Equal(new ulong[] { 1 }, newChannel.Acks);

        await CloseAsync(transport);
    }

    /// <summary>The recovery side reads the count once, right after the reset; the loop is held meanwhile.</summary>
    [Fact]
    public async Task AResetHasCountedWhatItDroppedWhenItReturns()
    {
        BrokerTransport transport = Transport();
        BrokerSession session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel old = _broker.Channels[1];
        for (ulong tag = 1; tag <= 3; tag++)
            old.Deliver(tag, "key", [1]);
        _broker.Script(FakeBroker.CloseChannelStep, StepScript.Hold());
        long epoch = session.Epoch();
        Assert.Equal(0, session.Dropped());

        session.Reset();

        Assert.Equal((3, epoch + 1), (session.Dropped(), session.Epoch()));
        old.Deliver(4, "late", [1]);
        session.Reset();
        Assert.Equal((3, epoch + 2), (session.Dropped(), session.Epoch()));

        await _broker.WhenStepCountAsync(FakeBroker.CloseChannelStep, 1).OrHang("the held close");
        _broker.Release(FakeBroker.CloseChannelStep);
        await CloseAsync(transport);
    }

    [Theory]
    [MemberData(nameof(OpenStepCases))]
    public async Task AnOpenFailsAtEachChannelStepWithEachOutcome(
        string step,
        int channelIndex,
        int priorPasses,
        string outcome)
    {
        for (int i = 0; i < priorPasses; i++)
            _broker.Script(step, StepScript.Pass);
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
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
            case "epoch-moved":
            case "connection-lost":
            case "closed":
                _broker.Script(step, StepScript.Hold());
                break;
        }

        Task openTask = transport.OpenAsync("/vhost", TestContext.Current.CancellationToken);
        if (outcome is "epoch-moved" or "connection-lost" or "closed")
        {
            await _broker.WhenStepCountAsync(step, priorPasses + 1).OrHang("the held step");
            if (outcome == "epoch-moved")
            {
                session.Reset();
                _broker.Release(step);
            }
            else if (outcome == "connection-lost")
            {
                _broker.Connections[0].LoseConnection();
                _broker.Release(step);
            }
            else
            {
                Task<TransportCloseReport> closing = transport.CloseAsync();
                _broker.Release(step);
                CommunicationException closedError = await Assert.ThrowsAsync<CommunicationException>(
                    () => openTask.OrHang("the open"));
                Assert.StartsWith("Failed to open the feed", closedError.Message, StringComparison.Ordinal);
                TransportCloseReport report = await closing.OrHang("the close");
                Assert.True(report.AllEnded);
                Assert.Equal(["connecting"], _connectionEvents.Events);
                Assert.Empty(events.Events);
                AssertNothingOpen();
                Assert.True(transport.LoopTask!.IsCompleted);
                return;
            }
        }

        if (outcome == "epoch-moved")
        {
            await openTask.OrHang("the open");
            long expectedEpoch = channelIndex == 0 ? 1 : 2;
            Assert.Equal(expectedEpoch, session.Epoch());
            Assert.Equal(["connecting", "up"], _connectionEvents.Events);
            Assert.Equal(["reopened:" + expectedEpoch], events.Events);
            Assert.Equal(1, _broker.OpenConnections);
            Assert.Equal(2, _broker.OpenChannels);
            Assert.Equal(2, _broker.Queues.Count);
            Assert.True(_broker.MaxOpenChannels <= 2);
            Assert.True(session.IsOpen());
            await CloseAsync(transport);
            return;
        }

        CommunicationException error = await Assert.ThrowsAsync<CommunicationException>(
            () => openTask.OrHang("the open"));
        Assert.StartsWith(
            "Failed to open the feed: the broker mq.example.invalid:5671 could not be reached: ",
            error.Message,
            StringComparison.Ordinal);
        Assert.Equal(["connecting"], _connectionEvents.Events);
        Assert.Empty(events.Events);
        AssertNothingOpen();
        await transport.LoopTask!.OrHang("the loop");
        Assert.True(transport.LoopTask!.IsCompleted);
        TransportCloseReport after = await CloseAsync(transport);
        Assert.True(after.AllEnded);
    }

    [Theory]
    [MemberData(nameof(CloseDuringOpenCases))]
    public async Task CloseDuringEachOpenStepTellsNothingAdmitsNothingAndCutsOrNamesTheLoop(
        string step,
        int priorPasses,
        bool neverAnswers)
    {
        for (int i = 0; i < priorPasses; i++)
            _broker.Script(step, StepScript.Pass);
        _broker.Script(step, neverAnswers ? StepScript.Never() : StepScript.Hold());
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        Task openTask = transport.OpenAsync("/vhost", TestContext.Current.CancellationToken);
        await _broker.WhenStepCountAsync(step, priorPasses + 1).OrHang("the held step");

        Task<TransportCloseReport> closing = transport.CloseAsync();
        if (neverAnswers)
        {
            _time.Advance(TimeSpan.FromSeconds(15));
            TransportCloseReport report = await closing.OrHang("the close at its deadline");
            Assert.False(report.LoopEnded);
            Assert.Contains("the transport's loop", report.NotEnded, StringComparison.Ordinal);
            if (step != FakeBroker.ConnectStep)
                Assert.Contains(_broker.Steps, s => s.Name == FakeBroker.CutStep);
            AssertNothingOpen();
            Assert.Equal(["connecting"], _connectionEvents.Events);
            Assert.Empty(events.Events);
            Assert.Equal(Offer.Closed, session.Queue.Offer(Delivery(session.Epoch())));
            Assert.Equal(0, session.Queue.Size);

            _broker.Release(step);
            CommunicationException error = await Assert.ThrowsAsync<CommunicationException>(
                () => openTask.OrHang("the open"));
            Assert.StartsWith("Failed to open the feed", error.Message, StringComparison.Ordinal);
            await transport.LoopTask!.OrHang("the loop after the release");
            Assert.True(transport.LoopTask!.IsCompleted);
            Assert.Equal(["connecting"], _connectionEvents.Events);
            Assert.Empty(events.Events);
            Assert.Equal(Offer.Closed, session.Queue.Offer(Delivery(session.Epoch())));
        }
        else
        {
            TransportCloseReport report = await closing.OrHang("the close");
            Assert.True(report.AllEnded);
            Assert.True(transport.LoopTask!.IsCompleted);
            Assert.Equal(["connecting"], _connectionEvents.Events);
            Assert.Empty(events.Events);
            AssertNothingOpen();
            Assert.Equal(Offer.Closed, session.Queue.Offer(Delivery(session.Epoch())));
            Assert.Equal(0, session.Queue.Size);

            CommunicationException error = await Assert.ThrowsAsync<CommunicationException>(
                () => openTask.OrHang("the open"));
            Assert.StartsWith("Failed to open the feed", error.Message, StringComparison.Ordinal);
            foreach (FakeBrokerChannel channel in _broker.Channels)
                channel.Deliver(1, "late", [1]);
            Assert.Equal(0, session.Queue.Size);
            Assert.Empty(events.Events);
            Assert.Equal(["connecting"], _connectionEvents.Events);
        }
    }

    [Fact]
    public async Task CloseDuringADeliveryDropsWhatItHeldAndTellsNothing()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        FakeBrokerChannel channel = SessionChannel();
        channel.Deliver(1, "key-1", [1]);
        channel.Deliver(2, "key-2", [2]);
        Assert.Equal(2, session.Queue.Size);

        TransportCloseReport report = await CloseAsync(transport);

        Assert.True(report.AllEnded);
        Assert.Equal(0, session.Queue.Size);
        Assert.Equal(["connecting", "up"], _connectionEvents.Events);
        Assert.Empty(events.Events);
        channel.Deliver(3, "key-3", [3]);
        Assert.Equal(0, session.Queue.Size);
        Assert.Equal(["connecting", "up"], _connectionEvents.Events);
        AssertNothingOpen();
    }

    [Fact]
    public async Task ClosingTwiceAtOnceReturnsTheSameTask()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        Task<TransportCloseReport> first = transport.CloseAsync();
        Task<TransportCloseReport> second = transport.CloseAsync();

        Assert.Same(first, second);
        TransportCloseReport one = await first.OrHang("the first close");
        TransportCloseReport two = await second.OrHang("the second close");
        Assert.Equal(one, two);
        Assert.True(one.AllEnded);
    }

    [Fact]
    public async Task ClosingFromInsideAListenerReturnsAtOnceAndCloses()
    {
        var events = new RecordingSessionEvents();
        var inside = new TaskCompletionSource<Task<TransportCloseReport>>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerTransport transport = Transport();
        events.OnEvent = text =>
        {
            if (text.StartsWith("lost:", StringComparison.Ordinal))
                inside.TrySetResult(transport.CloseAsync());
        };
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        FakeBrokerChannel channel = SessionChannel();

        channel.LoseChannel();
        Task<TransportCloseReport> closing = await inside.Task.OrHang("the close from the listener");

        Assert.True(closing.IsCompleted);
        TransportCloseReport underWay = await closing;
        Assert.False(underWay.AllEnded);
        await transport.LoopTask!.OrHang("the loop after the listener closed");
        TransportCloseReport final = await transport.CloseAsync().OrHang("the close");
        Assert.True(final.AllEnded);
        Assert.Equal(["connecting", "up"], _connectionEvents.Events);
        Assert.Equal(["lost:" + session.Epoch()], events.Events);
        AssertNothingOpen();
    }

    [Fact]
    public async Task ADeliveryReturnsWhileTheLoopIsHeldInABrokerCall()
    {
        BrokerTransport transport = Transport();
        var sessionA = transport.AddSession(["#"], new RecordingSessionEvents());
        var sessionB = transport.AddSession(["#"], new RecordingSessionEvents());
        _broker.Script(
            FakeBroker.DeclareStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Hold());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channelB = _broker.Channels[2];
        int beforeConsume = _broker.CompletedCount(FakeBroker.ConsumeStep);

        sessionA.Reset();
        await _broker.WhenStepCountAsync(FakeBroker.DeclareStep, 4).OrHang("the held declare");
        channelB.Deliver(1, "key", [1]);
        Assert.Equal(1, sessionB.Queue.Size);
        RawDelivery delivery = Take(sessionB.Queue);
        Assert.Equal(1UL, delivery.DeliveryTag);

        _broker.Release(FakeBroker.DeclareStep);
        await _broker.WhenCompletedCountAsync(FakeBroker.ConsumeStep, beforeConsume + 1).OrHang("the new consume");
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ADeliveryReturnsWhileAnAckIsHeld()
    {
        _broker.Script(FakeBroker.AckStep, StepScript.Hold());
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channel = SessionChannel();
        channel.Deliver(1, "key", [1]);
        RawDelivery first = Take(session.Queue);

        Task ackTask = session.AckAsync(first);
        await _broker.WhenStepCountAsync(FakeBroker.AckStep, 1).OrHang("the held ack");
        channel.Deliver(2, "key", [2]);
        Assert.Equal(1, session.Queue.Size);
        RawDelivery second = Take(session.Queue);
        Assert.Equal(2UL, second.DeliveryTag);

        _broker.Release(FakeBroker.AckStep);
        await ackTask.OrHang("the ack");
        await CloseAsync(transport);
    }

    [Fact]
    public async Task NoMoreThanOneConnectionAndSessionsPlusOneChannelsThroughManyResets()
    {
        BrokerTransport transport = Transport();
        var first = transport.AddSession(["#"], new RecordingSessionEvents());
        var second = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        Assert.Equal(1, _broker.MaxOpenConnections);
        Assert.Equal(3, _broker.MaxOpenChannels);
        Task? loop = transport.LoopTask;

        for (int i = 0; i < 100; i++)
        {
            BrokerSession session = i % 2 == 0 ? first : second;
            int before = _broker.CompletedCount(FakeBroker.ConsumeStep);
            session.Reset();
            await _broker.WhenCompletedCountAsync(FakeBroker.ConsumeStep, before + 1).OrHang("the new consume");
            Assert.Equal(1, _broker.OpenConnections);
            Assert.True(_broker.OpenChannels <= 3, $"open={_broker.OpenChannels} max={_broker.MaxOpenChannels}");
            Assert.True(_broker.MaxOpenChannels <= 3);
            Assert.True(_broker.MaxOpenConnections <= 1);
            Assert.Same(loop, transport.LoopTask);
        }

        await CloseAsync(transport);
    }

    [Fact]
    public async Task ACancelledOpenTokenTearsEverythingDownAndThrows()
    {
        _broker.Script(FakeBroker.DeclareStep, StepScript.Hold());
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        using var cancellation = new CancellationTokenSource();
        Task openTask = transport.OpenAsync("/vhost", cancellation.Token);
        await _broker.WhenStepCountAsync(FakeBroker.DeclareStep, 1).OrHang("the held declare");

        await cancellation.CancelAsync();

        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => openTask.OrHang("the open"));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        await transport.LoopTask!.OrHang("the loop");
        Assert.True(transport.LoopTask!.IsCompleted);
        Assert.Equal(["connecting"], _connectionEvents.Events);
        Assert.Empty(events.Events);
        AssertNothingOpen();
        Assert.Equal(Offer.Closed, session.Queue.Offer(Delivery(session.Epoch())));
        TransportCloseReport report = await CloseAsync(transport);
        Assert.True(report.AllEnded);
    }

    [Theory]
    [MemberData(nameof(DeleteOrphanCases))]
    public async Task AResetDeletesTheOrphanQueueOfAFailedChannelWithEachOutcome(string outcome)
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        string aliveQueue = AliveQueueName();
        _broker.Script(FakeBroker.ConsumeStep, StepScript.Fail(FakeBroker.BrokerError("consume failed")));
        session.Reset();
        await _broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 2).OrHang("the failed channel closed");
        Assert.False(session.IsOpen());
        Assert.Empty(events.Events);
        Assert.Equal(1, _broker.OpenChannels);
        Assert.Equal(2, _broker.Queues.Count);
        string orphan = _broker.Queues.Single(q => q != aliveQueue);
        Assert.Contains(orphan, _broker.Queues);

        switch (outcome)
        {
            case "fail":
                _broker.Script(FakeBroker.DeleteQueueStep, StepScript.Fail(FakeBroker.BrokerError("delete failed")));
                break;
            case "apply-then-fail":
                _broker.Script(
                    FakeBroker.DeleteQueueStep,
                    StepScript.ApplyThenFail(FakeBroker.BrokerError("delete failed after applying")));
                break;
            case "timeout":
                _broker.Script(
                    FakeBroker.DeleteQueueStep,
                    StepScript.Fail(FakeBroker.BrokerError("delete ran out of time", timedOut: true)));
                break;
            default:
                _broker.Script(FakeBroker.DeleteQueueStep, StepScript.Hold());
                break;
        }

        session.Reset();
        if (outcome is "fail" or "apply-then-fail" or "timeout")
        {
            await _broker.WhenCompletedCountAsync(FakeBroker.DeleteQueueStep, 1).OrHang("the delete step");
            await _broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 3).OrHang("the failed channel closed");
            Assert.False(session.IsOpen());
            Assert.Empty(events.Events);
            Assert.Equal(1, _broker.OpenChannels);
            Assert.Equal(1, _broker.OpenConnections);
            Assert.Equal(orphan, _broker.Steps.Single(s => s.Name == FakeBroker.DeleteQueueStep).Detail);
            if (outcome == "apply-then-fail")
            {
                Assert.Single(_broker.Queues);
                Assert.DoesNotContain(orphan, _broker.Queues);
            }
            else
            {
                Assert.Equal(2, _broker.Queues.Count);
                Assert.Contains(orphan, _broker.Queues);
            }

            session.Reset();
            await _broker.WhenCompletedCountAsync(FakeBroker.DeleteQueueStep, 2).OrHang("the second delete");
            await _broker.WhenCompletedCountAsync(FakeBroker.ConsumeStep, 4).OrHang("the new consume");
            await Wait.UntilAsync(() => session.IsOpen(), "the reopened session");
            Assert.Equal(
                orphan,
                _broker.Steps.Where(s => s.Name == FakeBroker.DeleteQueueStep).ElementAt(1).Detail);
            Assert.Empty(events.Events);
            Assert.Equal(2, _broker.Queues.Count);
            Assert.Contains(aliveQueue, _broker.Queues);
            Assert.DoesNotContain(orphan, _broker.Queues);
            await CloseAsync(transport);
            return;
        }

        await _broker.WhenStepCountAsync(FakeBroker.DeleteQueueStep, 1).OrHang("the held delete");
        Assert.Equal(orphan, _broker.Steps.Single(s => s.Name == FakeBroker.DeleteQueueStep).Detail);
        if (outcome == "epoch-moved")
        {
            session.Reset();
            _broker.Release(FakeBroker.DeleteQueueStep);
            await _broker.WhenCompletedCountAsync(FakeBroker.ConsumeStep, 4).OrHang("the new consume");
            FakeBrokerChannel newChannel = _broker.Channels[^1];
            newChannel.Deliver(1, "key", [1]);
            Assert.Equal(1, session.Queue.Size);
            RawDelivery delivery = Take(session.Queue);
            Assert.Equal(session.Epoch(), delivery.Epoch);
            Assert.Empty(events.Events);
            Assert.Equal(2, _broker.OpenChannels);
            Assert.Equal(2, _broker.Queues.Count);
            await CloseAsync(transport);
        }
        else if (outcome == "connection-lost")
        {
            _broker.Connections[0].LoseConnection();
            _broker.Release(FakeBroker.DeleteQueueStep);
            await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal))
                .OrHang("the down event");
            Assert.Equal(
                ["connecting", "up", "down:the connection was lost"],
                _connectionEvents.Events.Take(3));
            Assert.Single(_connectionEvents.Events, e => e.StartsWith("down:", StringComparison.Ordinal));
            Assert.Empty(events.Events);
            TransportCloseReport report = await CloseAsync(transport);
            Assert.True(report.AllEnded);
        }
        else
        {
            Task<TransportCloseReport> closing = transport.CloseAsync();
            _broker.Release(FakeBroker.DeleteQueueStep);
            TransportCloseReport report = await closing.OrHang("the close");
            Assert.True(report.AllEnded);
            Assert.Empty(events.Events);
            AssertNothingOpen();
        }
    }

    [Fact]
    public async Task AnAliveQueueThatIsFullDropsAndKeepsTheAliveConsumer()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel aliveChannel = _broker.Channels[0];

        for (ulong i = 1; i <= 1001; i++)
            aliveChannel.Deliver(i, "-.-.-.alive.-.-.-.-", [1]);

        Assert.Equal(1000, transport.AliveQueue.Size);
        Assert.Equal(1, transport.AliveQueue.Overflowed);
        Assert.True(transport.AliveOpen);
        Assert.True(transport.IsConnected);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AFailedAckLosesTheChannelAndTellsItOnce()
    {
        _broker.Script(FakeBroker.AckStep, StepScript.Fail(FakeBroker.BrokerError("the ack failed")));
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        FakeBrokerChannel channel = SessionChannel();
        channel.Deliver(1, "key", [1]);
        RawDelivery delivery = Take(session.Queue);

        await session.AckAsync(delivery).OrHang("the failed ack");
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost event");

        Assert.Equal(1, session.SkippedAcks);
        Assert.Equal(["lost:" + session.Epoch()], events.Events);
        Assert.False(session.IsOpen());
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AnAckThatOutlivesTheStepLimitIsCancelledAndTheChannelCloses()
    {
        _broker.Script(FakeBroker.AckStep, StepScript.Hold());
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channel = SessionChannel();
        channel.Deliver(1, "key", [1]);
        RawDelivery delivery = Take(session.Queue);

        Task ackTask = session.AckAsync(delivery);
        await _broker.WhenStepCountAsync(FakeBroker.AckStep, 1).OrHang("the held ack");
        session.Reset();
        await _time.WhenTimersAsync(1).OrHang("the ack wait");
        _time.Advance(TimeSpan.FromSeconds(5));

        await _broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 1).OrHang("the closed channel");
        await ackTask.OrHang("the cancelled ack");
        Assert.False(channel.IsOpen);
        Assert.Equal(1, session.SkippedAcks);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AListenerThatThrowsIsCountedAndLoggedAndTheLoopGoesOn()
    {
        var events = new RecordingSessionEvents
        {
            OnEvent = text =>
            {
                if (text.StartsWith("lost:", StringComparison.Ordinal))
                    throw new InvalidOperationException("the listener fails");
            },
        };
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        FakeBrokerChannel channel = SessionChannel();

        channel.LoseChannel();
        await _broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 1).OrHang("the closed channel");

        Assert.Equal(1, transport.ListenerFailures);
        Assert.Single(_logger.Lines);
        Assert.Contains("A listener threw", _logger.Lines[0], StringComparison.Ordinal);
        Assert.True(transport.IsConnected);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ALostListenerHeldDoesNotBlockResetDeliveryOrStateReads()
    {
        var heldEvents = new RecordingSessionEvents();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        heldEvents.OnEvent = text =>
        {
            if (text.StartsWith("lost:", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                release.Wait();
            }
        };
        BrokerTransport transport = Transport(prefetch: 1);
        var sessionA = transport.AddSession(["#"], heldEvents);
        var sessionB = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channelA = _broker.Channels[1];
        FakeBrokerChannel channelB = _broker.Channels[2];
        channelB.Deliver(1, "key-1", [1]);
        try
        {
            channelA.LoseChannel();
            await entered.Task.OrHang("the held lost listener");

            await Task.Run(() => channelB.Deliver(2, "key-2", [2]), TestContext.Current.CancellationToken)
                .OrHang("the delivery that finds a full queue");
            Assert.Equal(1, sessionB.Queue.Overflowed);
            Assert.True(transport.IsConnected);
            Assert.False(sessionB.IsOpen());
            long before = sessionB.Epoch();
            await Task.Run(sessionB.Reset, TestContext.Current.CancellationToken).OrHang("the reset of another session");
            Assert.Equal(before + 1, sessionB.Epoch());
        }
        finally
        {
            release.Set();
        }

        await CloseAsync(transport);
    }

    [Fact]
    public async Task AListenerThatThrowsOnUpDoesNotFailTheOpen()
    {
        _connectionEvents.OnEvent = text =>
        {
            if (text == "up")
                throw new InvalidOperationException("the up listener fails");
        };
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());

        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        Assert.True(transport.IsConnected);
        Assert.True(session.IsOpen());
        Assert.Equal(1, transport.ListenerFailures);
        Assert.Single(_logger.Lines);
        Assert.Contains("A listener threw on up", _logger.Lines[0], StringComparison.Ordinal);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AListenerThatThrowsOnConnectingDoesNotFailTheOpen()
    {
        _connectionEvents.OnEvent = text =>
        {
            if (text == "connecting")
                throw new InvalidOperationException("the connecting listener fails");
        };
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());

        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        Assert.True(transport.IsConnected);
        Assert.True(session.IsOpen());
        Assert.Equal(["connecting", "up"], _connectionEvents.Events);
        Assert.Equal(1, transport.ListenerFailures);
        Assert.Single(_logger.Lines);
        Assert.Contains("A listener threw on connecting", _logger.Lines[0], StringComparison.Ordinal);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ACallerTokenCancelledAsUpIsToldDoesNotEndTheOpen()
    {
        using var cancellation = new CancellationTokenSource();
        _connectionEvents.OnEvent = text =>
        {
            if (text == "up")
                cancellation.Cancel();
        };
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());

        await transport.OpenAsync("/vhost", cancellation.Token).OrHang("the open");

        Assert.True(transport.IsConnected);
        int beforeConsume = _broker.CompletedCount(FakeBroker.ConsumeStep);
        session.Reset();
        await _broker.WhenCompletedCountAsync(FakeBroker.ConsumeStep, beforeConsume + 1).OrHang("the new consume");
        await Wait.UntilAsync(() => session.IsOpen(), "the reopened session");
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ACloseStartedByATaskFromAListenerGetsTheFullReport()
    {
        var events = new RecordingSessionEvents();
        var closeTask = new TaskCompletionSource<Task<TransportCloseReport>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerTransport transport = Transport();
        events.OnEvent = text =>
        {
            if (text.StartsWith("lost:", StringComparison.Ordinal))
                closeTask.TrySetResult(Task.Run(() => transport.CloseAsync()));
        };
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        FakeBrokerChannel channel = SessionChannel();

        channel.LoseChannel();
        Task<TransportCloseReport> closing = await closeTask.Task.OrHang("the close from the task");
        TransportCloseReport report = await closing.OrHang("the close");

        Assert.True(report.AllEnded);
        Assert.True(report.LoopEnded);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ACloseDoesNotRunTheLoopsCallbacksOnItsCallersThread()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        CancellationToken loopToken = _broker.ConnectToken;
        int callerThread = Environment.CurrentManagedThreadId;
        bool ranOnCaller = false;
        using CancellationTokenRegistration registration = loopToken.Register(() =>
        {
            if (Environment.CurrentManagedThreadId == callerThread)
                ranOnCaller = true;
        });

        Task<TransportCloseReport> closing = transport.CloseAsync();

        Assert.False(ranOnCaller);
        Assert.Equal(Offer.Closed, session.Queue.Offer(Delivery(session.Epoch())));
        TransportCloseReport report = await closing.OrHang("the close");
        Assert.True(report.AllEnded);
    }

    [Fact]
    public async Task ACloseLeavesAChannelCloseTheLoopIsWaitingFor()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Script(FakeBroker.CloseChannelStep, StepScript.Hold());
        session.Reset();
        await _broker.WhenStepCountAsync(FakeBroker.CloseChannelStep, 1).OrHang("the held channel close");
        try
        {
            TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
            Assert.True(report.AllEnded);
            Assert.True(transport.LoopTask!.IsCompleted);
        }
        finally
        {
            _broker.Release(FakeBroker.CloseChannelStep);
        }

        AssertNothingOpen();
    }

    [Fact]
    public async Task AConnectionLossLeavesAChannelCloseTheLoopIsWaitingFor()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Script(FakeBroker.CloseChannelStep, StepScript.Hold());
        session.Reset();
        await _broker.WhenStepCountAsync(FakeBroker.CloseChannelStep, 1).OrHang("the held channel close");
        try
        {
            _broker.Connections[0].LoseConnection();
            await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal))
                .OrHang("the down event");
            TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
            Assert.True(report.AllEnded);
            Assert.True(transport.LoopTask!.IsCompleted);
        }
        finally
        {
            _broker.Release(FakeBroker.CloseChannelStep);
        }

        AssertNothingOpen();
    }

    [Fact]
    public async Task ACloseWaitsForAcksForAtMostTheCloseGrace()
    {
        _broker.Script(FakeBroker.AckStep, StepScript.Hold());
        BrokerTransport transport = Transport(stepLimit: TimeSpan.FromSeconds(60));
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channel = SessionChannel();
        channel.Deliver(1, "key", [1]);
        RawDelivery delivery = Take(session.Queue);
        Task ackTask = session.AckAsync(delivery);
        await _broker.WhenStepCountAsync(FakeBroker.AckStep, 1).OrHang("the held ack");

        Task<TransportCloseReport> closing = transport.CloseAsync();
        await _time.WhenTimersAsync(2).OrHang("the close timers");
        _time.Advance(TimeSpan.FromSeconds(1));
        TransportCloseReport report = await closing.OrHang("the close");
        await ackTask.OrHang("the cancelled ack");

        Assert.True(report.AllEnded);
        Assert.Equal(1, session.SkippedAcks);
    }

    [Theory]
    [MemberData(nameof(OpenStoppedCases))]
    public async Task AnOpenStoppedByCloseCancellationOrLossClosesNoChannel(string outcome)
    {
        _broker.Script(FakeBroker.DeclareStep, StepScript.Hold());
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        using var cancellation = new CancellationTokenSource();
        Task openTask = transport.OpenAsync("/vhost", cancellation.Token);
        await _broker.WhenStepCountAsync(FakeBroker.DeclareStep, 1).OrHang("the held declare");
        Task<TransportCloseReport>? closing = null;
        switch (outcome)
        {
            case "closed":
                closing = transport.CloseAsync();
                _broker.Release(FakeBroker.DeclareStep);
                CommunicationException error = await Assert.ThrowsAsync<CommunicationException>(
                    () => openTask.OrHang("the open"));
                Assert.StartsWith("Failed to open the feed", error.Message, StringComparison.Ordinal);
                TransportCloseReport report = await closing.OrHang("the close");
                Assert.True(report.AllEnded);
                break;
            case "cancelled":
                await cancellation.CancelAsync();
                _broker.Release(FakeBroker.DeclareStep);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => openTask.OrHang("the open"));
                await transport.LoopTask!.OrHang("the loop");
                await CloseAsync(transport);
                break;
            default:
                _broker.Connections[0].LoseConnection();
                _broker.Release(FakeBroker.DeclareStep);
                await Assert.ThrowsAsync<CommunicationException>(() => openTask.OrHang("the open"));
                await transport.LoopTask!.OrHang("the loop");
                await CloseAsync(transport);
                break;
        }

        Assert.Equal(0, _broker.StepCount(FakeBroker.CloseChannelStep));
        AssertNothingOpen();
    }

    [Fact]
    public async Task APublishedLinkLostWhileItsConsumeWasNotAnsweredAfterAResetTellsLost()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        _broker.Script(FakeBroker.ConsumeStep, StepScript.Hold());
        session.Reset();
        await _broker.WhenStepCountAsync(FakeBroker.ConsumeStep, 3).OrHang("the held consume");
        FakeBrokerChannel channel = _broker.Channels[^1];

        channel.LoseChannel();
        _broker.Release(FakeBroker.ConsumeStep);
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost event");

        Assert.Equal(["lost:" + session.Epoch()], events.Events);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ALinkLostAndThenResetBeforeItsConsumeWasAnsweredTellsLostThenReopened()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        _broker.Script(FakeBroker.ConsumeStep, StepScript.Hold());
        session.Reset();
        await _broker.WhenStepCountAsync(FakeBroker.ConsumeStep, 3).OrHang("the held consume");
        long lost = session.Epoch();

        _broker.Channels[^1].LoseChannel();
        session.Reset();
        _broker.Release(FakeBroker.ConsumeStep);
        await events.WhenAsync(e => e.StartsWith("reopened:", StringComparison.Ordinal)).OrHang("the reopened event");

        Assert.Equal(["lost:" + lost, "reopened:" + (lost + 1)], events.Events);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AFirstOpenWhoseConsumeIsLostTellsNothingAndFails()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], events);
        _broker.Script(FakeBroker.ConsumeStep, StepScript.Pass, StepScript.Hold());
        Task openTask = transport.OpenAsync("/vhost", TestContext.Current.CancellationToken);
        await _broker.WhenStepCountAsync(FakeBroker.ConsumeStep, 2).OrHang("the held session consume");
        FakeBrokerChannel channel = _broker.Channels[^1];

        channel.LoseChannel();
        _broker.Release(FakeBroker.ConsumeStep);
        await Assert.ThrowsAsync<CommunicationException>(() => openTask.OrHang("the open"));

        Assert.Empty(events.Events);
        await transport.LoopTask!.OrHang("the loop");
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AnUnexpectedExceptionAfterTheOpenIsLoggedAndTellsDownAndCloses()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Script(FakeBroker.CloseChannelStep, StepScript.Fail(FakeBroker.BrokerError("the close threw")));

        session.Reset();
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal))
            .OrHang("the down event");
        await transport.LoopTask!.OrHang("the loop");

        Assert.True(transport.LoopTask!.IsCompleted);
        Assert.Single(_logger.Lines);
        Assert.Contains("The transport's loop failed", _logger.Lines[0], StringComparison.Ordinal);
        Assert.False(transport.IsConnected);
        Assert.Equal(Offer.Closed, session.Queue.Offer(Delivery(session.Epoch())));
        AssertNothingOpen();
    }

    [Fact]
    public async Task ASessionClosedBeforeTheOpenGetsNoChannel()
    {
        BrokerTransport transport = Transport();
        var closed = transport.AddSession(["#"], new RecordingSessionEvents());
        var open = transport.AddSession(["#"], new RecordingSessionEvents());
        closed.Close();

        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        Assert.False(closed.IsOpen());
        Assert.True(open.IsOpen());
        Assert.Equal(2, _broker.Channels.Count);
        Assert.Equal(2, _broker.OpenChannels);
        Assert.Equal(Offer.Closed, closed.Queue.Offer(Delivery(closed.Epoch())));
        await CloseAsync(transport);
    }

    [Theory]
    [MemberData(nameof(ClosedSessionDuringOpenCases))]
    public async Task ASessionClosedDuringItsFirstChannelOpenGetsNoChannel(string step, int priorPasses)
    {
        for (int i = 0; i < priorPasses; i++)
            _broker.Script(step, StepScript.Pass);
        _broker.Script(step, StepScript.Hold());
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        Task openTask = transport.OpenAsync("/vhost", TestContext.Current.CancellationToken);
        await _broker.WhenStepCountAsync(step, priorPasses + 1).OrHang("the held step");

        session.Close();
        _broker.Release(step);
        await openTask.OrHang("the open");
        if (step != FakeBroker.OpenChannelStep)
            await _broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 2).OrHang("the orphan channel closed");

        Assert.False(session.IsOpen());
        Assert.True(transport.IsConnected);
        Assert.Empty(events.Events);
        Assert.Equal(1, _broker.OpenChannels);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ACloseAtItsDeadlineCutsTheConnectionItIsClosing()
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
        Assert.Contains(_broker.Steps, s => s.Name == FakeBroker.CutStep);
        _broker.Release(FakeBroker.CloseConnectionStep);
        await transport.LoopTask!.OrHang("the loop after the release");
    }

    [Fact]
    public async Task ACloseAtItsDeadlineCancelsTheAcksOfAReplacedLink()
    {
        BrokerTransport transport = Transport(stepLimit: TimeSpan.FromSeconds(60));
        var session = transport.AddSession(["a"], new RecordingSessionEvents());
        var other = transport.AddSession(["b"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        // the loop stands in the other session's declare, which no cancellation ends
        _broker.Script(FakeBroker.DeclareStep, StepScript.Never());
        other.Reset();
        await _broker.WhenStepCountAsync(FakeBroker.DeclareStep, 4).OrHang("the held declare");
        _broker.Script(FakeBroker.AckStep, StepScript.Hold());
        _broker.Channels[1].Deliver(1, "key", [1]);
        Task ackTask = session.AckAsync(Take(session.Queue));
        await _broker.WhenStepCountAsync(FakeBroker.AckStep, 1).OrHang("the held ack");
        session.Reset();

        Task<TransportCloseReport> closing = transport.CloseAsync();
        Assert.False(ackTask.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(15));
        TransportCloseReport report = await closing.OrHang("the close at its deadline");

        Assert.False(report.LoopEnded);
        await ackTask.OrHang("the cancelled ack");
        _broker.Release(FakeBroker.DeclareStep);
        await transport.LoopTask!.OrHang("the loop");
    }

    [Fact]
    public async Task ACommunicationExceptionFromTheConnectorIsMasked()
    {
        var error = new CommunicationException("the broker said secret-token", null, null);
        var transport = new BrokerTransport(
            Settings(),
            new ThrowingConnector(error),
            "oddinfeed",
            FeedClock.Of(_time),
            _connectionEvents,
            _logger);
        transport.AddSession(["#"], new RecordingSessionEvents());

        CommunicationException thrown = await Assert.ThrowsAsync<CommunicationException>(
            () => transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open"));

        Assert.NotSame(error, thrown);
        Assert.StartsWith("Failed to open the feed", thrown.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", thrown.Message, StringComparison.Ordinal);
        Assert.Contains(TokenMask.Token, thrown.Message, StringComparison.Ordinal);
        for (Exception? cause = thrown; cause is not null; cause = cause.InnerException)
            Assert.DoesNotContain("secret-token", cause.Message ?? string.Empty, StringComparison.Ordinal);
        await CloseAsync(transport);
    }

    private static AmqpSettings Settings(
        int prefetch = 10,
        int maxMessageSize = 1 << 20,
        TimeSpan? stepLimit = null) =>
        new(
            "mq.example.invalid",
            5671,
            "secret-token",
            "of-sdk-test",
            null,
            TimeSpan.FromSeconds(10),
            stepLimit ?? TimeSpan.FromSeconds(5),
            maxMessageSize,
            prefetch,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(10));

    private BrokerTransport Transport(
        int prefetch = 10,
        int maxMessageSize = 1 << 20,
        TimeSpan? stepLimit = null,
        Func<long>? aliveAtReceipt = null,
        ILogger? logger = null)
    {
        return new BrokerTransport(
            Settings(prefetch, maxMessageSize, stepLimit),
            _broker,
            "oddinfeed",
            FeedClock.Of(_time),
            _connectionEvents,
            logger ?? _logger,
            aliveAtReceipt);
    }

    private sealed class ThrowingConnector : IBrokerConnector
    {
        private readonly Exception _error;

        internal ThrowingConnector(Exception error) => _error = error;

        public Task<IBrokerConnection> ConnectAsync(
            string virtualHost,
            IConnectionListener listener,
            CancellationToken cancellationToken) =>
            Task.FromException<IBrokerConnection>(_error);
    }

    private FakeBrokerChannel SessionChannel() => _broker.Channels[1];

    private string AliveQueueName() =>
        _broker.Steps.Single(s => s.Name == FakeBroker.ConsumeStep && s.Channel == _broker.Channels[0].Id).Detail!;

    private static RawDelivery Take(SessionQueue queue)
    {
        Assert.True(queue.TryTake(out RawDelivery delivery));
        return delivery;
    }

    private static RawDelivery Delivery(long epoch) =>
        new([], 0, "key", null, 1, epoch, new Stamp(0, 1), null);

    private void AssertNothingOpen()
    {
        Assert.Equal(0, _broker.OpenConnections);
        Assert.Equal(0, _broker.OpenChannels);
        Assert.Empty(_broker.Queues);
    }

    private static async Task<TransportCloseReport> CloseAsync(BrokerTransport transport)
    {
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        return report;
    }
}
