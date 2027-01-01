using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>The reconnect against the real broker with exactly the reserved capacity.</summary>
public class AmqpTransportReservedCapacityTest : ScenarioTest
{
    private const int Sessions = 3;

    public AmqpTransportReservedCapacityTest(FakeBroker broker)
        : base(broker)
    {
    }

    /// <summary>
    /// One connection, whose slot the lost old one holds. In each round the feed is refused by the limit, then the
    /// slot is freed between two tries: by the broker's heartbeat, or at once by the test. Sessions are reset while
    /// the feed is down.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LossesInARowOnTheOneReservedConnectionComeBack(bool freedByTheTest)
    {
        const int Rounds = 2;
        var events = new RecordedConnectionEvents();
        BrokerTransport transport = Transport(events, TimeSpan.FromSeconds(2));
        BrokerSession[] sessions = AddSessions(transport);
        await Broker.SetLimitAsync("max-connections", 1).OrHang("the connection limit");
        try
        {
            await transport.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken).OrHang("the open");
            int freed = 0;
            for (int round = 1; round <= Rounds; round++)
            {
                int limitsBefore = Limits(events);
                int upBefore = Count(events, "up");
                long[] epochs = [.. sessions.Select(s => s.Epoch())];

                Broker.CutClientsOnly();
                await WaitUntilAsync(() => Limits(events) > limitsBefore, $"refused by the limit, round {round}");
                foreach (BrokerSession session in sessions)
                    session.Reset();
                if (freedByTheTest && Count(events, "up") == upBefore)
                {
                    // It closes every connection of the virtual host: the lost one, which holds the slot.
                    await Broker.CloseConnectionsAsync().OrHang("freeing the slot");
                    freed++;
                }

                await WaitUntilAsync(
                    () => Count(events, "up") > upBefore
                        && transport.AliveOpen
                        && sessions.Select((s, i) => s.IsOpen() && s.Epoch() > epochs[i]).All(open => open),
                    $"up again, round {round}");
            }

            await WaitUntilAsync(() => transport.IsConnected && transport.AliveOpen, "open at the end");
            Assert.DoesNotContain(events.Events, e => e.StartsWith("fatal:", StringComparison.Ordinal));
            Assert.False(transport.HasFailed);
            Assert.Equal(Count(events, "up") - 1, transport.Reconnects);
            Assert.True(await Broker.OpenConnectionsAsync() <= 1);
            TestContext.Current.SendDiagnosticMessage(
                $"rounds {Rounds}, freed by the test {freed}, ups {Count(events, "up")}, limits {Limits(events)}");
        }
        finally
        {
            await Broker.SetLimitAsync("max-connections", -1).OrHang("removing the connection limit");
        }

        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded, report.NotEnded);
    }

    /// <summary>
    /// Exactly the queues of the alive channel and the sessions, resets and connection losses mixed: a cut, a close by
    /// the broker, and a lost connection whose queues the broker still holds while the feed tries again.
    /// </summary>
    [Fact]
    public async Task ResetsAndLossesMixedWithMaxQueuesAtSessionsPlusOneComeBack()
    {
        const int Rounds = 8;
        var events = new RecordedConnectionEvents();
        BrokerTransport transport = Transport(events, TimeSpan.FromSeconds(2));
        BrokerSession[] sessions = AddSessions(transport);
        await Broker.SetLimitAsync("max-queues", Sessions + 1).OrHang("the queue limit");
        await transport.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken).OrHang("the open");
        var random = new Random(7);
        var done = new List<string>();

        for (int round = 0; round < Rounds; round++)
        {
            int what = round % 4;
            int upBefore = Count(events, "up");
            int first = random.Next(Sessions);
            done.Add($"{round}:{what}:{first}");
            sessions[first].Reset();
            switch (what)
            {
                case 0:
                    await Broker.CutConnectionsAsync().OrHang($"the cut, round {round}");
                    break;
                case 1:
                    await Broker.CloseConnectionsAsync().OrHang($"the close by the broker, round {round}");
                    break;
                case 2:
                    Broker.CutClientsOnly();
                    break;
                default:
                    for (int i = 0; i < 20; i++)
                    {
                        BrokerSession reset = sessions[random.Next(Sessions)];
                        reset.Reset();
                        // every other one comes while the channel is being opened
                        if (i % 2 == 0)
                            await WaitUntilAsync(reset.IsOpen, $"the reset session, round {round}");
                    }

                    break;
            }

            sessions[random.Next(Sessions)].Reset();
            await WaitUntilAsync(
                () => (what == 3 || Count(events, "up") > upBefore)
                    && transport.IsConnected
                    && transport.AliveOpen
                    && sessions.All(s => s.IsOpen()),
                $"all open, round {round}: {string.Join(" ", done.TakeLast(3))}; "
                + string.Join(" | ", events.Reasons.TakeLast(3)));
        }

        Assert.DoesNotContain(events.Events, e => e.StartsWith("fatal:", StringComparison.Ordinal));
        // The queue limit bit: a lost connection's queues were still there when the feed tried again.
        Assert.True(Limits(events) > 0, "the broker never refused for a limit");
        await WaitForQueuesAsync(Sessions + 1);
        sessions[0].Close();
        await WaitForQueuesAsync(Sessions);
        TestContext.Current.SendDiagnosticMessage(
            $"ups {Count(events, "up")}, refused for a limit {Limits(events)}, reopen streaks "
            + transport.ChannelRefusals().Total.ToString(CultureInfo.InvariantCulture));
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded, report.NotEnded);
        await Broker.WaitNoConnectionsAsync().OrHang("no connection left");
        await WaitForQueuesAsync(0);
    }

    private static int Count(RecordedConnectionEvents events, string name) => events.Events.Count(e => e == name);

    private static int Limits(RecordedConnectionEvents events) =>
        events.Reasons.Count(reason => reason.Contains("limit", StringComparison.Ordinal));

    private static BrokerSession[] AddSessions(BrokerTransport transport) =>
        [.. Enumerable.Range(1, Sessions).Select(i => transport.AddSession(
            ["hi.-.live.odds_change.-.od:match." + i.ToString(CultureInfo.InvariantCulture) + ".#"],
            new NoSessionEvents()))];

    private async Task WaitForQueuesAsync(int count)
    {
        long started = Clock.GetTimestamp();
        IReadOnlyList<string> queues = await Broker.ClientQueuesAsync().OrHang("the queues");
        while (queues.Count != count)
        {
            Assert.True(
                Clock.GetElapsedTime(started) < TimeSpan.FromSeconds(30),
                $"{queues.Count} queues, {count} expected");
            await Task.Delay(TimeSpan.FromMilliseconds(100), Clock, TestContext.Current.CancellationToken);
            queues = await Broker.ClientQueuesAsync().OrHang("the queues");
        }
    }

    private BrokerTransport Transport(RecordedConnectionEvents events, TimeSpan heartbeat) =>
        ScenarioTransports.Transport(
            Broker,
            Clock,
            ScenarioTransports.Settings(Broker, Broker.Token, heartbeat: heartbeat),
            events,
            random: () => 0.5,
            firstBackoff: TimeSpan.FromMilliseconds(100),
            maxBackoff: TimeSpan.FromSeconds(1),
            resourceBackoff: TimeSpan.FromMilliseconds(300));
}
