using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>The transport against the real broker: what a lost connection tells, and the reserved capacity.</summary>
public class AmqpTransportLimitsTest : ScenarioTest
{
    public AmqpTransportLimitsTest(FakeBroker broker)
        : base(broker)
    {
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALostConnectionTellsNoSessionLost(bool cut)
    {
        const int Rounds = 10;
        const int Sessions = 3;
        var wrong = new List<string>();
        for (int round = 0; round < Rounds; round++)
        {
            var events = new Events();
            BrokerTransport transport = Transport(events);
            for (int i = 0; i < Sessions; i++)
                transport.AddSession(["nothing." + i.ToString(CultureInfo.InvariantCulture)], events.For("s" + i));
            await transport.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken).OrHang("the open");

            if (cut)
                await Broker.CutConnectionsAsync().OrHang("the cut");
            else
                await Broker.CloseConnectionsAsync().OrHang("the close of the connections");
            await events.Down.Task.OrHang("the down event");
            await transport.CloseAsync().OrHang("the close");

            string[] lost = events.All.Where(e => e.Contains("lost", StringComparison.Ordinal)).ToArray();
            if (lost.Length > 0)
                wrong.Add($"round {round}: {string.Join(", ", events.All)}");
        }

        Assert.True(wrong.Count == 0, $"{wrong.Count} of {Rounds} told Lost: {string.Join(" | ", wrong.Take(3))}");
    }

    /// <summary>
    /// The virtual host takes two connections, the feed's one and the one a publish request takes for itself; each
    /// reset comes while the old channel holds its full prefetch unacknowledged. No limit on the queues: the broker answers the close of a channel before it has deleted the
    /// channel's queue, so for a moment it counts one more than sessions + 1.
    /// </summary>
    [Fact]
    public async Task ResetsOnTheOneReservedConnectionComeBack()
    {
        const int Prefetch = 3;
        var events = new Events();
        BrokerTransport transport = Transport(events, Prefetch);
        var full = new SemaphoreSlim(0);
        var one = transport.AddSession(
            ["hi.-.live.odds_change.-.od:match.1.#"], events.For("a"), _ => full.Release());
        var two = transport.AddSession(
            ["hi.-.live.odds_change.-.od:match.2.#"], events.For("b"), _ => full.Release());
        await Broker.SetLimitAsync("max-connections", 2).OrHang("the connection limit");
        await transport.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken).OrHang("the open");

        for (int round = 0; round < 15; round++)
        {
            foreach ((BrokerSession session, int match) in new[] { (one, 1), (two, 2) })
            {
                for (int i = 0; i < Prefetch; i++)
                {
                    await Broker.PublishAsync(BrokerClient.EventMessage("od:match:" + match))
                        .OrHang($"publishing, round {round} session {match}");
                }

                for (int i = 0; i < Prefetch; i++)
                    await full.WaitAsync(TestContext.Current.CancellationToken).OrHang($"delivery, round {round}");
                long epoch = session.Epoch();

                session.Reset();

                await WaitUntilAsync(session.IsOpen, $"the new channel, round {round} session {match}");
                Assert.Equal(epoch + 1, session.Epoch());
                Assert.Equal(0, session.Queue.Size);
            }
        }

        Assert.DoesNotContain(events.All, e => e.Contains("lost", StringComparison.Ordinal));
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded, report.NotEnded);
    }

    private BrokerTransport Transport(Events events, int prefetch = 10)
    {
        var settings = new AmqpSettings(
            Broker.Host,
            Broker.Port,
            Broker.Token,
            "of-sdk-limits",
            [TestCertificates.AuthorityCertificate()],
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(10),
            1 << 20,
            prefetch,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(10));
        return new BrokerTransport(
            settings,
            new RabbitBrokerConnector(settings, NullLogger.Instance, Clock),
            BrokerSpace.Exchange,
            FeedClock.Of(Clock),
            events,
            NullLogger.Instance);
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

    private sealed class Events : IConnectionEvents
    {
        private readonly object _gate = new();
        private readonly List<string> _events = [];

        internal TaskCompletionSource Down { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal IReadOnlyList<string> All
        {
            get
            {
                lock (_gate)
                    return [.. _events];
            }
        }

        void IConnectionEvents.Down(string reason)
        {
            Add("down:" + reason);
            Down.TrySetResult();
        }

        internal ISessionChannelEvents For(string name) => new Session(this, name);

        private void Add(string text)
        {
            lock (_gate)
                _events.Add(text);
        }

        private sealed class Session : ISessionChannelEvents
        {
            private readonly Events _owner;
            private readonly string _name;

            internal Session(Events owner, string name) => (_owner, _name) = (owner, name);

            public void Lost(long epoch) => _owner.Add(_name + " lost:" + epoch);
        }
    }
}
