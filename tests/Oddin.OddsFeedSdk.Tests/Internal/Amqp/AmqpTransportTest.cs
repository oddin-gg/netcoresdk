using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Xunit;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>The transport on the fake broker and a fake clock: deliveries, resets, close and events.</summary>
public class AmqpTransportTest
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly ManualTimeProvider _time = new(Start);
    private readonly FakeBroker _broker = new();
    private readonly RecordingConnectionEvents _connectionEvents = new();
    private readonly RecordingLogger _logger = new();

    [Fact]
    public async Task ADeliveryCarriesBothReadingsOfTheFeedClockFromWhenItArrived()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _time.Advance(TimeSpan.FromSeconds(7));
        long wall = _time.GetUtcNow().ToUnixTimeMilliseconds();

        FakeBrokerChannel sessionChannel = SessionChannel();
        sessionChannel.Deliver(1, "hi.-.live.odds_change.-.od:match.1.-", [1, 2, 3], sentAt: 1234567890);
        RawDelivery change = Take(session.Queue);
        Assert.Equal(wall, change.ReceivedAt.Wall);
        Assert.Equal(7001, change.ReceivedAt.Mono);
        Assert.Equal(1234567890, change.SentAt);
        Assert.Equal(session.Epoch(), change.Epoch);

        FakeBrokerChannel aliveChannel = AliveChannel();
        aliveChannel.Deliver(2, "-.-.-.alive.-.-.-.-", [4, 5]);
        RawDelivery alive = Take(transport.AliveQueue);
        Assert.Equal(wall, alive.ReceivedAt.Wall);
        Assert.Equal(7001, alive.ReceivedAt.Mono);
        Assert.Equal(1, alive.Epoch);

        await CloseAsync(transport);
    }

    [Fact]
    public async Task ABodyOverTheMaximumSizeIsNotCopiedAndOneAtTheLimitIs()
    {
        BrokerTransport transport = Transport(maxMessageSize: 4);
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channel = SessionChannel();

        channel.Deliver(1, "key-1", [1, 2, 3, 4]);
        RawDelivery atLimit = Take(session.Queue);
        Assert.False(atLimit.Oversized);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, atLimit.Body);
        Assert.Equal(4, atLimit.Size);

        channel.Deliver(2, "key-2", [1, 2, 3, 4, 5]);
        RawDelivery over = Take(session.Queue);
        Assert.True(over.Oversized);
        Assert.Null(over.Body);
        Assert.Equal(5, over.Size);

        await CloseAsync(transport);
    }

    [Fact]
    public async Task AReceiptReadsBothClocksThenCallsTheAtReceiptFunctionThenCopiesTheBody()
    {
        var order = new List<string>();
        var clock = new OrderRecordingTimeProvider(_time, order);
        byte[] body = [1, 2, 3];
        BrokerTransport transport = Transport(time: clock, aliveAtReceipt: () =>
        {
            order.Add("at-receipt");
            body[0] = 9;
            return 7;
        });
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel aliveChannel = AliveChannel();

        // the transport's loop reads the clock too, on its own thread
        order.Clear();
        clock.RecordedThread = Thread.CurrentThread;
        aliveChannel.Deliver(1, "-.-.-.alive.-.-.-.-", body);
        clock.RecordedThread = null;

        RawDelivery alive = Take(transport.AliveQueue);
        Assert.Equal(["wall", "mono", "at-receipt"], order);
        Assert.Equal(new byte[] { 9, 2, 3 }, alive.Body);
        Assert.Equal(7, alive.AtReceipt);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AnAliveHandlerThatThrowsKeepsTheAliveConsumer()
    {
        int calls = 0;
        BrokerTransport transport = Transport(aliveAtReceipt: () =>
        {
            if (++calls == 1)
                throw new InvalidOperationException("the first alive fails");
            return 42;
        });
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        FakeBrokerChannel aliveChannel = AliveChannel();
        aliveChannel.Deliver(1, "-.-.-.alive.-.-.-.-", [1]);
        RawDelivery first = Take(transport.AliveQueue);
        Assert.Equal(0, first.AtReceipt);
        Assert.Equal(1, transport.AliveHandlerFailures);
        Assert.True(transport.AliveOpen);

        aliveChannel.Deliver(2, "-.-.-.alive.-.-.-.-", [1]);
        RawDelivery second = Take(transport.AliveQueue);
        Assert.Equal(42, second.AtReceipt);
        Assert.Equal(1, transport.AliveHandlerFailures);
        Assert.True(transport.AliveOpen);

        await CloseAsync(transport);
    }

    [Fact]
    public async Task ASessionsQueuedHookThatThrowsKeepsTheSessionsConsumer()
    {
        var told = new List<string>();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents(), routingKey =>
        {
            told.Add(routingKey);
            if (told.Count == 1)
                throw new InvalidOperationException("the first hook fails");
        });
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        FakeBrokerChannel channel = SessionChannel();
        channel.Deliver(1, "key-1", [1]);
        channel.Deliver(2, "key-2", [2]);
        Assert.Equal(2, session.Queue.Size);
        Assert.Equal(["key-1", "key-2"], told);
        Assert.Equal(1, session.HandlerFailures);
        Assert.True(session.IsOpen());

        channel.Deliver(3, "key-3", [3]);
        Assert.Equal(3, session.Queue.Size);

        await CloseAsync(transport);
    }

    [Fact]
    public async Task ASessionsQueuedHookHearsOnlyOfTheDeliveriesTheQueueTook()
    {
        var told = new List<string>();
        BrokerTransport transport = Transport(prefetch: 1);
        var session = transport.AddSession(["#"], new RecordingSessionEvents(), told.Add);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        FakeBrokerChannel channel = SessionChannel();
        for (ulong i = 1; i <= 5; i++)
            channel.Deliver(i, "key-" + i, [1]);

        Assert.Equal(1, session.Queue.Overflowed);
        Assert.Single(told);
        RawDelivery taken = Take(session.Queue);
        Assert.Equal(taken.RoutingKey, told[0]);
        Assert.Equal(0, session.Queue.Size);

        await CloseAsync(transport);
    }

    [Fact]
    public async Task AResetAfterTheChannelClosedOpensNothing()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        long before = session.Epoch();
        int channelsBefore = _broker.Channels.Count;

        session.Close();
        session.Reset();

        Assert.False(session.IsOpen());
        Assert.Equal(before, session.Epoch());
        Assert.Equal(channelsBefore, _broker.Channels.Count);
        Assert.Equal(Offer.Closed, session.Queue.Offer(Delivery(session.Epoch())));

        await CloseAsync(transport);
    }

    [Fact]
    public async Task AResetAfterTheTransportClosedMovesNoEpoch()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        long before = session.Epoch();
        int channelsBefore = _broker.Channels.Count;

        await CloseAsync(transport);
        session.Reset();

        Assert.Equal(before, session.Epoch());
        Assert.False(session.IsOpen());
        Assert.Equal(channelsBefore, _broker.Channels.Count);
    }

    [Fact]
    public async Task AResetBetweenTheClosesAbortAndTheChannelsCloseMovesNoEpochAndDiscardsNothing()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channel = SessionChannel();
        channel.Deliver(1, "key-1", [1]);
        channel.Deliver(2, "key-2", [2]);
        Assert.Equal(2, session.Queue.Size);
        long before = session.Epoch();

        _broker.Script(FakeBroker.CloseConnectionStep, StepScript.Hold());
        Task<TransportCloseReport> closing = transport.CloseAsync();
        await _broker.WhenStepCountAsync(FakeBroker.CloseConnectionStep, 1).OrHang("the connection close");
        session.Reset();

        Assert.Equal(before, session.Epoch());
        Assert.Equal(0, session.Dropped());
        Assert.False(session.IsOpen());

        _broker.Release(FakeBroker.CloseConnectionStep);
        TransportCloseReport report = await closing.OrHang("the close");
        Assert.True(report.AllEnded);
    }

    [Fact]
    public async Task AClosedTransportDropsWhatItsSessionsHeldAndWhatComesLate()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channel = SessionChannel();
        channel.Deliver(1, "key-1", [1]);
        channel.Deliver(2, "key-2", [2]);
        Assert.Equal(2, session.Queue.Size);

        await CloseAsync(transport);

        Assert.Equal(0, session.Queue.Size);
        Assert.Equal(Offer.Closed, session.Queue.Offer(Delivery(session.Epoch())));
        Assert.Equal(0, session.Queue.Size);
        Assert.Equal(0, session.Queue.EpochDiscards);
    }

    [Fact]
    public async Task CloseDoesNotWaitForAConsumerCallbackThatIsStillRunning()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents(), _ =>
        {
            entered.TrySetResult();
            release.Wait();
        });
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channel = SessionChannel();

        Task delivering = Task.Run(() => channel.Deliver(1, "key-1", [1]), TestContext.Current.CancellationToken);
        await entered.Task.OrHang("the hook");
        try
        {
            Task<TransportCloseReport> closing = transport.CloseAsync();
            TransportCloseReport report = await closing.OrHang("the close");
            Assert.True(report.AllEnded);
        }
        finally
        {
            release.Set();
        }

        await delivering.OrHang("the delivery to end");
        Assert.Equal(0, session.Queue.Size);
    }

    [Fact]
    public async Task DeliveriesThatWaitedInASessionsChannelAreDroppedUndecodedAfterClose()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var told = new List<string>();
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents(), key =>
        {
            told.Add(key);
            entered.TrySetResult();
            release.Wait();
        });
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channel = SessionChannel();

        Task delivering = Task.Run(() => channel.Deliver(1, "key-1", [1]), TestContext.Current.CancellationToken);
        await entered.Task.OrHang("the hook");
        Task<TransportCloseReport> closing = transport.CloseAsync();
        TransportCloseReport report = await closing.OrHang("the close");
        Assert.True(report.AllEnded);
        release.Set();
        await delivering.OrHang("the delivery to end");

        for (ulong i = 2; i <= 8; i++)
            channel.Deliver(i, "key-" + i, [1]);

        Assert.Equal(["key-1"], told);
        Assert.Equal(0, session.Queue.Size);
        Assert.False(session.IsOpen());
    }

    [Fact]
    public async Task AResetOnceTheCloseHasBegunAndBeforeItsAbortMovesNoEpochAndDiscardsNothing()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        FakeBrokerChannel channel = SessionChannel();
        channel.Deliver(1, "key-1", [1]);
        channel.Deliver(2, "key-2", [2]);
        Assert.Equal(2, session.Queue.Size);
        long before = session.Epoch();

        using var holding = new ManualResetEventSlim(false);
        using var held = new ManualResetEventSlim(false);
        Task holder = Task.Run(
            () =>
            {
                lock (transport.AliveQueue.Gate)
                {
                    held.Set();
                    holding.Wait();
                }
            },
            TestContext.Current.CancellationToken);
        await Wait.UntilAsync(() => held.IsSet, "the held alive queue");
        Task<TransportCloseReport> closing = Task.Run(() => transport.CloseAsync(), TestContext.Current.CancellationToken);
        await Wait.UntilAsync(() => transport.IsClosed, "the close to begin");
        session.Reset();

        Assert.Equal(before, session.Epoch());
        Assert.Equal(0, session.Dropped());
        Assert.Equal(2, session.Queue.Size);

        holding.Set();
        TransportCloseReport report = await closing.OrHang("the close");
        Assert.True(report.AllEnded);
        await holder.OrHang("the holder");
        Assert.False(session.IsOpen());
    }

    [Fact]
    public async Task AnAliveCountsInTheEnableEpochItWasReceivedInWhenItsProducerIsEnabledBeforeItsBodyIsRead()
    {
        var producers = new ProducersType(
            [
                new ProducerDescription(
                    1,
                    "pre",
                    "pre feed",
                    "https://api.example.invalid/v1/pre",
                    true,
                    "prematch",
                    60),
            ],
            _time);
        producers.SetProducerState(1, false);
        long disabled = producers.StateChanges();
        var calls = Channel.CreateUnbounded<AliveCall>();
        int enabled = 0;
        BrokerTransport transport = Transport(aliveAtReceipt: () =>
        {
            long changes = producers.StateChanges();
            if (Interlocked.CompareExchange(ref enabled, 1, 0) == 0)
            {
                producers.SetProducerState(1, true);
            }

            return changes;
        });
        transport.AddSession(["#"], new RecordingSessionEvents());
        var dispatcher = new AliveDispatcher(
            transport.AliveQueue,
            1 << 20,
            new ClockOffsets(producers.IsKnown),
            new DelegateAliveFacts((producerId, generatedAt, markAt, received, subscribed, changes) =>
                calls.Writer.TryWrite(new AliveCall(
                    producerId, generatedAt, markAt, received, subscribed, changes))),
            FeedClock.Of(_time));
        dispatcher.Start();
        try
        {
            await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
            long now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            string xml = string.Create(
                CultureInfo.InvariantCulture,
                $"<alive product=\"1\" timestamp=\"{now}\" subscribed=\"1\"/>");
            AliveChannel().Deliver(1, "-.-.-.alive.-.-.-.-", Encoding.UTF8.GetBytes(xml));

            AliveCall call = await calls.Reader
                .ReadAsync(TestContext.Current.CancellationToken)
                .AsTask()
                .OrHang("the alive told");
            Assert.Equal(1, Volatile.Read(ref enabled));
            Assert.Equal(disabled, call.StateChanges);
            Assert.True(producers.EnableEpochAt(1, call.StateChanges) < producers.EnableEpoch(1));
        }
        finally
        {
            dispatcher.Stop();
            await dispatcher.Ended.OrHang("the alive dispatcher ended");
            await CloseAsync(transport);
        }
    }

    [Fact]
    public async Task TheAliveConsumersCallbackNeitherWaitsForTheActorNorRunsAnythingOfTheDispatchers()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["nothing.for.this.session"], new RecordingSessionEvents());
        var cancellation = TestContext.Current.CancellationToken;
        using var release = new ManualResetEventSlim(false);
        var inTheActor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var threads = new ConcurrentQueue<Thread>();
        var told = Channel.CreateUnbounded<long>();
        var dispatcher = new AliveDispatcher(
            transport.AliveQueue,
            1 << 20,
            new ClockOffsets(id =>
            {
                threads.Enqueue(Thread.CurrentThread);
                return id == 1;
            }),
            new DelegateAliveFacts((producerId, generatedAt, markAt, received, subscribed, changes) =>
            {
                threads.Enqueue(Thread.CurrentThread);
                inTheActor.TrySetResult();
                release.Wait(cancellation);
                told.Writer.TryWrite(generatedAt);
            }),
            FeedClock.Of(_time));
        dispatcher.Start();
        try
        {
            await transport.OpenAsync("/vhost", cancellation).OrHang("the open");
            byte[] alive = Encoding.UTF8.GetBytes(Fixtures.Read("feed/alive/alive.xml"));
            Thread first = await Task.Run(
                () =>
                {
                    AliveChannel().Deliver(1, "-.-.-.alive.-.-.-.-", alive);
                    return Thread.CurrentThread;
                },
                cancellation).OrHang("the first alive's consumer callback");
            await inTheActor.Task.OrHang("the first alive held in the actor");

            // the actor holds the dispatcher's thread: what the consumer's callback would wait for is not free
            Thread consumer = await Task.Run(
                () =>
                {
                    AliveChannel().Deliver(2, "-.-.-.alive.-.-.-.-", alive);
                    AliveChannel().Deliver(3, "-.-.-.alive.-.-.-.-", Encoding.UTF8.GetBytes("<alive"));
                    AliveChannel().Deliver(4, "-.-.-.alive.-.-.-.-", alive);
                    return Thread.CurrentThread;
                },
                cancellation).OrHang("the consumer's callbacks");
            Assert.Equal(3, transport.AliveQueue.Size);
            Assert.DoesNotContain(first, threads);
            Assert.DoesNotContain(consumer, threads);

            release.Set();
            for (int i = 0; i < 3; i++)
            {
                await told.Reader.ReadAsync(cancellation).AsTask().OrHang("the alives told");
            }

            Assert.Equal(1, dispatcher.Unreadable);
            Assert.Single(threads.Distinct());
        }
        finally
        {
            release.Set();
            dispatcher.Stop();
            await dispatcher.Ended.OrHang("the alive dispatcher ended");
            await CloseAsync(transport);
        }
    }

    [Fact]
    public async Task TheSdksAliveConsumerGetsAGzipBodyDecoded()
    {
        string aliveXml = Fixtures.Read("feed/alive/alive.xml");
        byte[] plain = Encoding.UTF8.GetBytes(aliveXml);
        byte[] gzipped = Gzip(plain);
        // a body this small is longer gzipped: the limit has room for both
        int maxMessageSize = gzipped.Length + plain.Length;
        var calls = Channel.CreateUnbounded<AliveCall>();
        BrokerTransport transport = Transport(maxMessageSize: maxMessageSize);
        transport.AddSession(["nothing.for.this.session"], new RecordingSessionEvents());
        var dispatcher = new AliveDispatcher(
            transport.AliveQueue,
            maxMessageSize,
            new ClockOffsets(id => id == 1),
            new DelegateAliveFacts((producerId, generatedAt, markAt, received, subscribed, changes) =>
                calls.Writer.TryWrite(new AliveCall(
                    producerId, generatedAt, markAt, received, subscribed, changes))),
            FeedClock.Of(_time));
        dispatcher.Start();
        try
        {
            await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
            AliveChannel().Deliver(1, "-.-.-.alive.-.-.-.-", gzipped, contentEncoding: "gzip");
            AliveCall first = await calls.Reader
                .ReadAsync(TestContext.Current.CancellationToken)
                .AsTask()
                .OrHang("the first alive");
            Assert.Equal(1, first.ProducerId);
            Assert.Equal(1777832981632, first.GeneratedAt);
            Assert.True(first.Subscribed);

            AliveChannel().Deliver(2, "-.-.-.alive.-.-.-.-", gzipped, contentEncoding: "gzip");
            AliveCall second = await calls.Reader
                .ReadAsync(TestContext.Current.CancellationToken)
                .AsTask()
                .OrHang("the second alive");
            Assert.Equal(1, second.ProducerId);
            Assert.Equal(1777832981632, second.GeneratedAt);
            Assert.True(second.Subscribed);
        }
        finally
        {
            dispatcher.Stop();
            await dispatcher.Ended.OrHang("the alive dispatcher ended");
            await CloseAsync(transport);
        }
    }

    [Fact]
    public async Task AnIdleCloseLeavesNoDriverThreadsAndLogsNothing()
    {
        BrokerTransport transport = Transport(logger: _logger);
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");

        Assert.True(report.AllEnded);
        Assert.Null(report.NotEnded);
        Assert.NotNull(transport.LoopTask);
        Assert.True(transport.LoopTask!.IsCompleted);
        Assert.Empty(_logger.Lines);
        Assert.Equal(0, _broker.OpenConnections);
        Assert.Equal(0, _broker.OpenChannels);
        Assert.Empty(_broker.Queues);
    }

    private BrokerTransport Transport(
        int prefetch = 10,
        int maxMessageSize = 1 << 20,
        TimeSpan? stepLimit = null,
        Func<long>? aliveAtReceipt = null,
        ILogger? logger = null,
        TimeProvider? time = null)
    {
        var settings = new AmqpSettings(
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
        return new BrokerTransport(
            settings,
            _broker,
            "oddinfeed",
            FeedClock.Of(time ?? _time),
            _connectionEvents,
            logger ?? _logger,
            aliveAtReceipt);
    }

    private FakeBrokerChannel AliveChannel() => _broker.Channels[0];

    private FakeBrokerChannel SessionChannel() => _broker.Channels[1];

    private static RawDelivery Take(SessionQueue queue)
    {
        Assert.True(queue.TryTake(out RawDelivery delivery));
        return delivery;
    }

    private static RawDelivery Delivery(long epoch) =>
        new([], 0, "key", null, 1, epoch, new Stamp(0, 1), null);

    private static byte[] Gzip(byte[] plain)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(plain, 0, plain.Length);
        return output.ToArray();
    }

    private sealed record AliveCall(
        long ProducerId, long GeneratedAt, long MarkAt, Stamp Received, bool Subscribed, long StateChanges);

    private static async Task<TransportCloseReport> CloseAsync(BrokerTransport transport)
    {
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        return report;
    }

    private sealed class OrderRecordingTimeProvider : TimeProvider
    {
        private readonly TimeProvider _inner;
        private readonly List<string> _order;

        internal OrderRecordingTimeProvider(TimeProvider inner, List<string> order)
        {
            _inner = inner;
            _order = order;
        }

        /// <summary>The thread whose reads are recorded; none while null.</summary>
        internal volatile Thread? RecordedThread;

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override DateTimeOffset GetUtcNow()
        {
            Record("wall");
            return _inner.GetUtcNow();
        }

        public override long GetTimestamp()
        {
            Record("mono");
            return _inner.GetTimestamp();
        }

        private void Record(string read)
        {
            if (ReferenceEquals(RecordedThread, Thread.CurrentThread))
            {
                _order.Add(read);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _inner.CreateTimer(callback, state, dueTime, period);
    }
}
