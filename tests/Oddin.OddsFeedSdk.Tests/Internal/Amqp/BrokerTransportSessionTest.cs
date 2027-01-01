using System.IO.Compression;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>Acknowledgements, deliveries and the session's channel.</summary>
public class BrokerTransportSessionTest
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly ManualTimeProvider _time = new(Start);
    private readonly FakeBroker _broker = new();
    private readonly RecordingConnectionEvents _connectionEvents = new();
    private readonly RecordingLogger _logger = new();

    [Fact]
    public async Task AnAckOfAnotherSessionsDeliveryIsSkipped()
    {
        BrokerTransport transport = Transport();
        var sessionA = transport.AddSession(["a"], new RecordingSessionEvents());
        var sessionB = transport.AddSession(["b"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channelA = _broker.Channels[1];
        channelA.Deliver(1, "key", [1]);
        RawDelivery delivery = Take(sessionA.Queue);

        await sessionB.AckAsync(delivery).OrHang("the skipped ack");

        Assert.Equal(1, sessionB.SkippedAcks);
        Assert.Equal(0, sessionA.SkippedAcks);
        Assert.Equal(0, _broker.StepCount(FakeBroker.AckStep));
        Assert.All(_broker.Channels, channel => Assert.Empty(channel.Acks));
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AnAckWhileTheConnectionsCloseIsHeldIsSkipped()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channel = _broker.Channels[1];
        channel.Deliver(1, "key", [1]);
        RawDelivery delivery = Take(session.Queue);
        _broker.Script(FakeBroker.CloseConnectionStep, StepScript.Hold());
        Task<TransportCloseReport> closing = transport.CloseAsync();
        await _broker.WhenStepCountAsync(FakeBroker.CloseConnectionStep, 1).OrHang("the held connection close");

        await session.AckAsync(delivery).OrHang("the skipped ack");

        Assert.Equal(1, session.SkippedAcks);
        Assert.Equal(0, _broker.StepCount(FakeBroker.AckStep));
        Assert.All(_broker.Channels, each => Assert.Empty(each.Acks));
        _broker.Release(FakeBroker.CloseConnectionStep);
        TransportCloseReport report = await closing.OrHang("the close");
        Assert.True(report.AllEnded);
    }

    [Fact]
    public async Task AnAckOnceTheCloseHasBegunAndBeforeItsAbortIsSkipped()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Channels[1].Deliver(1, "key", [1]);
        RawDelivery delivery = Take(session.Queue);
        using var release = new ManualResetEventSlim(false);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task holder = Task.Run(
            () =>
            {
                // the close takes the alive channel's queue away first, so it waits here
                lock (transport.AliveQueue.Gate)
                {
                    held.SetResult();
                    release.Wait();
                }
            },
            TestContext.Current.CancellationToken);
        await held.Task.OrHang("the held alive queue");
        Task<TransportCloseReport> closing = Task.Run(() => transport.CloseAsync(), TestContext.Current.CancellationToken);
        await Wait.UntilAsync(() => transport.IsClosed, "the close to begin");

        await session.AckAsync(delivery).OrHang("the skipped ack");

        Assert.Equal(1, session.SkippedAcks);
        Assert.Equal(0, _broker.StepCount(FakeBroker.AckStep));
        release.Set();
        await holder.OrHang("the holder");
        TransportCloseReport report = await closing.OrHang("the close");
        Assert.True(report.AllEnded);
    }

    [Fact]
    public async Task AnAckOfADeliveryWhoseChannelWasLostWhileTheLoopIsHeldIsSkipped()
    {
        BrokerTransport transport = Transport();
        var sessionA = transport.AddSession(["a"], new RecordingSessionEvents());
        var sessionB = transport.AddSession(["b"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channelA = _broker.Channels[1];
        channelA.Deliver(1, "key", [1]);
        RawDelivery delivery = Take(sessionA.Queue);
        _broker.Script(FakeBroker.DeclareStep, StepScript.Hold());
        sessionB.Reset();
        await _broker.WhenStepCountAsync(FakeBroker.DeclareStep, 4).OrHang("the held declare");

        channelA.LoseChannel();
        await sessionA.AckAsync(delivery).OrHang("the skipped ack");

        Assert.Equal(1, sessionA.SkippedAcks);
        Assert.Equal(0, _broker.StepCount(FakeBroker.AckStep));
        Assert.All(_broker.Channels, channel => Assert.Empty(channel.Acks));
        _broker.Release(FakeBroker.DeclareStep);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ADeliveryAndItsAckWhileTheConsumeStepIsHeldReachTheNewChannel()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Script(FakeBroker.ConsumeStep, StepScript.Hold());
        session.Reset();
        await _broker.WhenStepCountAsync(FakeBroker.ConsumeStep, 3).OrHang("the held consume");
        FakeBrokerChannel channel = _broker.Channels[^1];

        channel.Deliver(1, "key", [1]);
        RawDelivery delivery = Take(session.Queue);
        await session.AckAsync(delivery).OrHang("the ack");

        Assert.Equal(0, session.SkippedAcks);
        Assert.Equal(new ulong[] { 1 }, channel.Acks);
        _broker.Release(FakeBroker.ConsumeStep);
        await _broker.WhenCompletedCountAsync(FakeBroker.ConsumeStep, 3).OrHang("the consume");
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ADeliveryKeepsItsEncodingAndItsBytesForTheDecode()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        byte[] plain = [1, 2, 3, 4];
        byte[] packed = Gzip(plain);

        _broker.Channels[1].Deliver(1, "key", packed, contentEncoding: "gzip");
        RawDelivery delivery = Take(session.Queue);

        Assert.Equal("gzip", delivery.ContentEncoding);
        Assert.Equal(packed, delivery.Body);
        Assert.Equal(plain, MessageBody.Read(delivery.Body!, delivery.ContentEncoding, 1 << 20).Body);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ADeliveryWhoseAdmissionThrowsBreaksTheChannelAndTellsLostOnce()
    {
        var events = new RecordingSessionEvents();
        var time = new ThrowingOnceTimeProvider(_time);
        BrokerTransport transport = Transport(time: time);
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        FakeBrokerChannel channel = _broker.Channels[1];

        channel.Deliver(1, "key-1", [1]);
        channel.Deliver(2, "key-2", [2]);
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost event");
        await _broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 1).OrHang("the lost channel closed");

        Assert.Equal(0, session.Queue.Size);
        Assert.False(session.Queue.TryTake(out _));
        Assert.Equal(["lost:" + session.Epoch()], events.Events);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ADeliveryOnAReplacedChannelsOldChannelIsStaleAndNotDropped()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel oldChannel = _broker.Channels[1];
        int beforeConsume = _broker.CompletedCount(FakeBroker.ConsumeStep);

        session.Reset();
        await _broker.WhenCompletedCountAsync(FakeBroker.ConsumeStep, beforeConsume + 1).OrHang("the new consume");
        await Wait.UntilAsync(() => session.IsOpen(), "the reopened session");
        oldChannel.Deliver(1, "late", [1]);

        Assert.Equal(1, session.Queue.Stale);
        Assert.Equal(1, session.Queue.EpochDiscards);
        Assert.Equal(0, session.Dropped());
        Assert.Equal(0, session.Queue.Size);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ADeliveryOnALostChannelThatWasNotResetIsNotStale()
    {
        var events = new RecordingSessionEvents();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        FakeBrokerChannel channel = _broker.Channels[1];

        channel.LoseChannel();
        await events.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost event");
        channel.Deliver(1, "late", [1]);

        Assert.Equal(0, session.Queue.Stale);
        Assert.Equal(0, session.Queue.EpochDiscards);
        Assert.Equal(0, session.Dropped());
        Assert.Equal(0, session.Queue.Size);
        await CloseAsync(transport);
    }

    private BrokerTransport Transport(TimeProvider? time = null)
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
            FeedClock.Of(time ?? _time),
            _connectionEvents,
            _logger);
    }

    private static byte[] Gzip(byte[] plain)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(plain, 0, plain.Length);
        return output.ToArray();
    }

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

    private sealed class ThrowingOnceTimeProvider : TimeProvider
    {
        private readonly TimeProvider _inner;
        private int _thrown;

        internal ThrowingOnceTimeProvider(TimeProvider inner) => _inner = inner;

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override DateTimeOffset GetUtcNow()
        {
            if (Interlocked.Exchange(ref _thrown, 1) == 0)
                throw new InvalidOperationException("the clock failed");
            return _inner.GetUtcNow();
        }

        public override long GetTimestamp() => _inner.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _inner.CreateTimer(callback, state, dueTime, period);
    }
}
