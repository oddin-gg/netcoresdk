using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>The transport against the real broker: deliveries, bounds, channel replacement and close.</summary>
public class AmqpTransportTest : ScenarioTest
{
    private const string OddsChange = "feed/odds_change/odds_change_markets_only.xml";
    private const string Alive = "feed/alive/alive.xml";

    public AmqpTransportTest(FakeBroker broker)
        : base(broker)
    {
    }

    [Fact]
    public async Task ASessionGetsWhatItsKeysSelectAndTheSdksConsumerTheAlives()
    {
        var events = new ScenarioConnectionEvents();
        string connectionName = "of-sdk-test-" + Guid.NewGuid().ToString("N");
        BrokerTransport transport = Transport(events: events, connectionName: connectionName);
        var session = transport.AddSession(
            RoutingKeys.ForSession(MessageInterest.AllMessages, null),
            new NoSessionEvents());
        await OpenAsync(transport);

        Assert.Equal(["connecting", "up"], events.Events);
        Assert.True(transport.IsConnected);

        await Broker.PublishAsync(Fixtures.Read(OddsChange)).OrHang("publishing the odds change");
        RawDelivery change = await NextAsync(session.Queue, "the odds change");
        Assert.Contains(".odds_change.", change.RoutingKey, StringComparison.Ordinal);
        Assert.NotNull(change.Body);
        Assert.NotNull(change.SentAt);
        Assert.Equal(session.Epoch(), change.Epoch);
        await session.AckAsync(change).OrHang("the ack");

        await Broker.PublishAsync(Fixtures.Read(Alive)).OrHang("publishing the alive");
        RawDelivery sessionAlive = await NextAsync(session.Queue, "the alive on the session");
        Assert.Contains(".alive.", sessionAlive.RoutingKey, StringComparison.Ordinal);
        RawDelivery alive = await NextAsync(transport.AliveQueue, "the alive on the sdk's consumer");
        Assert.Contains(".alive.", alive.RoutingKey, StringComparison.Ordinal);
        await session.AckAsync(sessionAlive).OrHang("the alive ack");

        IReadOnlyList<string> properties = await Broker.ConnectionPropertiesAsync().OrHang("the connection properties");
        Assert.Contains(
            properties,
            line => line.Contains(connectionName, StringComparison.Ordinal)
                && line.Contains("SDK_version", StringComparison.Ordinal)
                && line.Contains("net", StringComparison.Ordinal));

        await CloseAsync(transport);
    }

    [Fact]
    public async Task TheBrokerHandsASessionNoMoreThanThePrefetch()
    {
        var three = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var four = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int queued = 0;
        BrokerTransport transport = Transport(settings: Settings(prefetch: 3));
        var session = transport.AddSession(
            RoutingKeys.ForSession(MessageInterest.AllMessages, null),
            new NoSessionEvents(),
            _ =>
            {
                int count = Interlocked.Increment(ref queued);
                if (count == 3)
                    three.TrySetResult();
                else if (count == 4)
                    four.TrySetResult();
            });
        await OpenAsync(transport);
        for (int i = 0; i < 8; i++)
            await Broker.PublishAsync(BrokerClient.EventMessage("od:match:" + (100 + i))).OrHang("publishing");

        await three.Task.OrHang("the three queued");
        Assert.Equal(3, session.Queue.Size);
        Assert.Equal(0, session.Queue.Overflowed);

        RawDelivery first = await NextAsync(session.Queue, "the first delivery");
        await session.AckAsync(first).OrHang("the ack");
        await four.Task.OrHang("the fourth queued");
        Assert.Equal(3, session.Queue.Size);
        Assert.Equal(0, session.Queue.Overflowed);

        await CloseAsync(transport);
    }

    [Fact]
    public async Task ABodyOverTheMaximumSizeArrivesWithoutItsBody()
    {
        BrokerTransport transport = Transport(settings: Settings(maxMessageSize: 100));
        var session = transport.AddSession(
            RoutingKeys.ForSession(MessageInterest.AllMessages, null),
            new NoSessionEvents());
        await OpenAsync(transport);

        await Broker.PublishAsync(Fixtures.Read(OddsChange)).OrHang("publishing");
        RawDelivery delivery = await NextAsync(session.Queue, "the delivery");
        Assert.True(delivery.Oversized);
        Assert.Null(delivery.Body);
        Assert.True(delivery.Size > 100);
        await session.AckAsync(delivery).OrHang("the ack");

        await CloseAsync(transport);
    }

    [Fact]
    public async Task TheSdksAliveConsumerLeavesTheBrokerNothingToAcknowledge()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["nothing.for.this.session"], new NoSessionEvents());
        await OpenAsync(transport);
        for (int i = 0; i < 3; i++)
            await Broker.PublishAsync(Fixtures.Read(Alive)).OrHang("publishing the alive");

        for (int i = 0; i < 3; i++)
        {
            RawDelivery alive = await NextAsync(transport.AliveQueue, "the alive");
            Assert.Contains(".alive.", alive.RoutingKey, StringComparison.Ordinal);
        }

        Assert.True(transport.AliveOpen);
        Assert.Equal(0, await Broker.UnacknowledgedAsync().OrHang("the unacknowledged count"));
        Assert.Equal(0, session.Queue.Size);

        await CloseAsync(transport);
    }

    [Fact]
    public async Task AnAliveOverTheMaximumSizeReachesTheSdksConsumerWithoutItsBody()
    {
        string alive = Fixtures.Read(Alive);
        int size = Encoding.UTF8.GetByteCount(alive);

        BrokerTransport atTheLimit = Transport(settings: Settings(maxMessageSize: size));
        atTheLimit.AddSession(["nothing.for.this.session"], new NoSessionEvents());
        await OpenAsync(atTheLimit);
        await Broker.PublishAsIsAsync(alive).OrHang("publishing the alive");
        RawDelivery whole = await NextAsync(atTheLimit.AliveQueue, "the whole alive");
        Assert.NotNull(whole.Body);
        Assert.Equal(size, whole.Body!.Length);
        Assert.Equal(size, whole.Size);
        await CloseAsync(atTheLimit);

        BrokerTransport overTheLimit = Transport(settings: Settings(maxMessageSize: size - 1));
        overTheLimit.AddSession(["nothing.for.this.session"], new NoSessionEvents());
        await OpenAsync(overTheLimit);
        await Broker.PublishAsIsAsync(alive).OrHang("publishing the alive");
        RawDelivery oversized = await NextAsync(overTheLimit.AliveQueue, "the oversized alive");
        Assert.True(oversized.Oversized);
        Assert.Equal(size, oversized.Size);
        await Broker.PublishAsIsAsync(alive).OrHang("publishing the alive again");
        RawDelivery again = await NextAsync(overTheLimit.AliveQueue, "the next alive");
        Assert.True(again.Oversized);
        await CloseAsync(overTheLimit);
    }

    [Fact]
    public async Task AReplacedChannelTakesItsDeliveriesWithItAndTheirAcknowledgementsAreSkipped()
    {
        var two = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int queued = 0;
        BrokerTransport transport = Transport();
        var session = transport.AddSession(
            RoutingKeys.ForSession(MessageInterest.AllMessages, null),
            new NoSessionEvents(),
            _ =>
            {
                if (Interlocked.Increment(ref queued) == 2)
                    two.TrySetResult();
            });
        await OpenAsync(transport);
        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:301")).OrHang("publishing the first");
        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:302")).OrHang("publishing the second");
        await two.Task.OrHang("the two queued");
        RawDelivery old = await NextAsync(session.Queue, "the first delivery");
        long before = session.Epoch();

        session.Reset();

        Assert.Equal(before + 1, session.Epoch());
        Assert.Equal(0, session.Queue.Size);
        await session.AckAsync(old).OrHang("the old ack");
        Assert.Equal(1, session.SkippedAcks);
        Assert.Equal(1, session.Queue.EpochDiscards);
        Assert.True(transport.IsConnected);

        await WaitUntilAsync(() => session.IsOpen(), "the new channel");
        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:303")).OrHang("publishing the third");
        RawDelivery next = await NextAsync(session.Queue, "the delivery of the new channel");
        Assert.Equal(before + 1, next.Epoch);
        await session.AckAsync(next).OrHang("the new ack");

        await CloseAsync(transport);
    }

    [Fact]
    public async Task AnOpenTheBrokerTurnsAwayDoesNotTellTheToken()
    {
        await Broker.SetLimitAsync("max-connections", 1).OrHang("the connection limit");
        await using (var holder = await BrokerClient.ConnectAsync(Broker).OrHang("the holder connection"))
        {
            BrokerTransport transport = Transport();
            transport.AddSession(
                RoutingKeys.ForSession(MessageInterest.AllMessages, null),
                new NoSessionEvents());
            CommunicationException error = await Assert.ThrowsAsync<CommunicationException>(
                () => transport.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken).OrHang("the open"));

            Assert.Contains("is out of resources", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(Broker.Token, error.Message, StringComparison.Ordinal);
            Assert.Contains(TokenMask.Token, error.Message, StringComparison.Ordinal);
            for (Exception? cause = error; cause is not null; cause = cause.InnerException)
                Assert.DoesNotContain(Broker.Token, cause.Message ?? string.Empty, StringComparison.Ordinal);
            await CloseAsync(transport);
        }
    }

    [Fact]
    public async Task AnOpenThatFailsLeavesNothingOpen()
    {
        var events = new ScenarioConnectionEvents();
        BrokerTransport transport = Transport(events: events, exchange: "no-such-exchange");
        transport.AddSession(
            RoutingKeys.ForSession(MessageInterest.AllMessages, null),
            new NoSessionEvents());
        CommunicationException error = await Assert.ThrowsAsync<CommunicationException>(
            () => transport.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken).OrHang("the open"));

        Assert.StartsWith("Failed to open the feed: the broker", error.Message, StringComparison.Ordinal);
        await Broker.WaitNoConnectionsAsync().OrHang("the connections to end");
        Assert.Equal(0, await Broker.OpenConnectionsAsync().OrHang("the open connections"));
        Assert.Equal(["connecting"], events.Events);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task CloseCutsOffAChannelCloseTheBrokerDoesNotAnswer()
    {
        AmqpSettings slow = Settings(stepLimit: TimeSpan.FromSeconds(60), closeLimit: TimeSpan.FromSeconds(20));
        BrokerTransport transport = Transport(settings: slow);
        var session = transport.AddSession(
            RoutingKeys.ForSession(MessageInterest.AllMessages, null),
            new NoSessionEvents());
        await OpenAsync(transport);
        Broker.PauseForwarding();
        try
        {
            session.Reset();
            // nothing but the old channel's close is sent after a reset
            await Broker.WhenClientBytesAreHeldAsync().OrHang("the channel's close");
            Assert.False(transport.LoopTask!.IsCompleted);
#pragma warning disable RS0030 // The broker lives in real time; the close's deadline is real time too.
            long started = TimeProvider.System.GetTimestamp();
#pragma warning restore RS0030
            Task<TransportCloseReport> closing = transport.CloseAsync();
            TransportCloseReport report = await closing.OrHang("the close");
#pragma warning disable RS0030 // The broker lives in real time; the close's deadline is real time too.
            TimeSpan elapsed = TimeProvider.System.GetElapsedTime(started);
#pragma warning restore RS0030
            Assert.True(elapsed < TimeSpan.FromSeconds(10), $"the close took {elapsed}");
            Assert.True(report.LoopEnded);
            await transport.LoopTask!.OrHang("the loop after the cut");
            Assert.True(transport.LoopTask!.IsCompleted);
        }
        finally
        {
            Broker.ResumeForwarding();
        }

        await Broker.WaitNoConnectionsAsync().OrHang("the connections to end");
    }

    [Fact]
    public async Task AChannelTheBrokerClosesOnALiveConnectionTellsLostAndResetReopensIt()
    {
        var eventsA = new ScenarioSessionEvents();
        var eventsB = new ScenarioSessionEvents();
        BrokerTransport transport = Transport();
        var sessionA = transport.AddSession(["hi.-.live.odds_change.-.od:match.1.#"], eventsA);
        var sessionB = transport.AddSession(["hi.-.live.odds_change.-.od:match.2.#"], eventsB);
        await OpenAsync(transport);
        eventsA.Clear();
        long epoch = sessionA.Epoch();

        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:1")).OrHang("publishing to session A");
        await NextAsync(sessionA.Queue, "the message of session A");
        string queue = await Broker.QueueWithMessageAsync().OrHang("the queue of session A");
        await Broker.CloseChannelAsync(queue).OrHang("closing the channel of session A");
        await eventsA.WhenAsync(e => e.StartsWith("lost:", StringComparison.Ordinal)).OrHang("the lost event");

        Assert.Equal(["lost:" + epoch], eventsA.Events);
        Assert.True(transport.IsConnected);

        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:2")).OrHang("publishing to session B");
        RawDelivery other = await NextAsync(sessionB.Queue, "the message of session B");
        await sessionB.AckAsync(other).OrHang("the ack of session B");

        sessionA.Reset();
        await eventsA.WhenAsync(e => e.StartsWith("reopened:", StringComparison.Ordinal)).OrHang("the reopened event");
        Assert.Equal(["lost:" + epoch, "reopened:" + (epoch + 1)], eventsA.Events);
        Assert.True(sessionA.IsOpen());

        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:1")).OrHang("publishing after the reopen");
        RawDelivery next = await NextAsync(sessionA.Queue, "the message of the new channel");
        Assert.Equal(epoch + 1, next.Epoch);
        await sessionA.AckAsync(next).OrHang("the ack of the new channel");

        await CloseAsync(transport);
    }

    private AmqpSettings Settings(
        int prefetch = 10,
        int maxMessageSize = 1 << 20,
        TimeSpan? stepLimit = null,
        TimeSpan? closeGrace = null,
        TimeSpan? closeLimit = null,
        string connectionName = "of-sdk-test") =>
        new(
            Broker.Host,
            Broker.Port,
            Broker.Token,
            connectionName,
            [TestCertificates.AuthorityCertificate()],
            TimeSpan.FromSeconds(10),
            stepLimit ?? TimeSpan.FromSeconds(10),
            maxMessageSize,
            prefetch,
            closeGrace ?? TimeSpan.FromSeconds(1),
            closeLimit ?? TimeSpan.FromSeconds(10));

    private BrokerTransport Transport(
        AmqpSettings? settings = null,
        IConnectionEvents? events = null,
        Func<long>? aliveAtReceipt = null,
        string exchange = BrokerSpace.Exchange,
        string? connectionName = null)
    {
        AmqpSettings actual = settings ?? Settings(connectionName: connectionName ?? "of-sdk-test");
        var connector = new RabbitBrokerConnector(actual, NullLogger.Instance, Clock);
        return new BrokerTransport(
            actual,
            connector,
            exchange,
            FeedClock.Of(Clock),
            events ?? new ScenarioConnectionEvents(),
            NullLogger.Instance,
            aliveAtReceipt);
    }

    private async Task OpenAsync(BrokerTransport transport)
    {
        await transport.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken).OrHang("the open");
    }

    private static async Task<RawDelivery> NextAsync(SessionQueue queue, string what)
    {
        RawDelivery? delivery = await Task.Run(queue.Take, TestContext.Current.CancellationToken).OrHang(what);
        return delivery ?? throw new InvalidOperationException("the queue closed while waiting for " + what);
    }

    private static async Task CloseAsync(BrokerTransport transport)
    {
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded, report.NotEnded);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
#pragma warning disable RS0030 // The broker lives in real time; the condition is the broker's answer.
        long started = TimeProvider.System.GetTimestamp();
        while (!condition())
        {
            if (TimeProvider.System.GetElapsedTime(started) > TimeSpan.FromSeconds(30))
                throw new TimeoutException($"waited 30 s for {what}");
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System);
        }
#pragma warning restore RS0030
    }

    private sealed class ScenarioConnectionEvents : IConnectionEvents
    {
        private readonly object _gate = new();
        private readonly List<string> _events = [];

        internal IReadOnlyList<string> Events
        {
            get
            {
                lock (_gate)
                    return [.. _events];
            }
        }

        public void Connecting() => Add("connecting");

        public void Up() => Add("up");

        public void Down(string reason) => Add("down:" + reason);

        private void Add(string text)
        {
            lock (_gate)
                _events.Add(text);
        }
    }

    private sealed class NoSessionEvents : ISessionChannelEvents
    {
    }

    private sealed class ScenarioSessionEvents : ISessionChannelEvents
    {
        private readonly object _gate = new();
        private readonly List<string> _events = [];
        private readonly List<(Func<string, bool> Match, TaskCompletionSource Signal)> _waiters = [];

        internal IReadOnlyList<string> Events
        {
            get
            {
                lock (_gate)
                    return [.. _events];
            }
        }

        public void Lost(long epoch) => Add("lost:" + epoch);

        public void Reopened(long epoch) => Add("reopened:" + epoch);

        internal void Clear()
        {
            lock (_gate)
                _events.Clear();
        }

        internal Task WhenAsync(Func<string, bool> match)
        {
            lock (_gate)
            {
                if (_events.Any(match))
                    return Task.CompletedTask;
                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((match, signal));
                return signal.Task;
            }
        }

        private void Add(string text)
        {
            lock (_gate)
            {
                _events.Add(text);
                for (int i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Match(text))
                    {
                        _waiters[i].Signal.TrySetResult();
                        _waiters.RemoveAt(i);
                    }
                }
            }
        }
    }
}
