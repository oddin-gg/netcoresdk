using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>The broker port's limits against the real broker: channels, cancellations, resources and secrets.</summary>
public class BrokerPortLimitsTest : ScenarioTest
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public BrokerPortLimitsTest(FakeBroker broker)
        : base(broker)
    {
    }

    [Fact]
    public async Task ManyChannelsOpenedLostAndClosedLeaveNothingBehind()
    {
        var connection = await ConnectAsync(new FakeTimeProvider(Start), new Listener());
        for (int i = 0; i < 24; i++)
        {
            var listener = new Listener();
            var channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken)
                .OrHang("the channel");
            string queue = await ConsumeAsync(channel);
            bool lose = i % 3 == 0;
            if (lose)
            {
                await Broker.CloseChannelAsync(queue).OrHang("the broker's channel close");
                await listener.LostTask.OrHang("the loss");
            }

            await channel.CloseAsync().OrHang("the channel close");
            Assert.Equal(lose ? 1 : 0, listener.LostCount);
        }

        var field = connection.GetType().GetField("_channels", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.Empty((IEnumerable)field.GetValue(connection)!);
        Assert.Equal(0, await BrokerChannelCountAsync());
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    /// <summary>A cancelled open whose answer is still out does not hold up the close or a cut.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ACloseWithACancelledOpenInFlightEndsEverything(bool cut, bool answered)
    {
        var connectionListener = new Listener();
        var connection = await ConnectAsync(new FakeTimeProvider(Start), connectionListener);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var listener = new Listener();
        Broker.PauseForwarding();
        Task<IBrokerChannel> opening = connection.OpenChannelAsync(listener, cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening).OrHang("the cancelled open");

        if (answered)
            Broker.ResumeForwarding();
        if (cut)
            connection.Cut();
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Broker.ResumeForwarding();

        Assert.True(report.AllEnded);
        Assert.Equal((0, 0), (connectionListener.LostCount, listener.LostCount));
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Theory]
    [InlineData("declare")]
    [InlineData("bind")]
    [InlineData("qos")]
    [InlineData("consume")]
    [InlineData("delete")]
    public async Task ACancelledStepAndACloseBeforeItsReplyLeaveTheConnectionUsable(string step)
    {
        var connectionListener = new Listener();
        var connection = await ConnectAsync(new FakeTimeProvider(Start), connectionListener);
        var listener = new Listener();
        var channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken)
            .OrHang("the channel");
        CancellationToken none = TestContext.Current.CancellationToken;
        string queue = await channel.DeclareQueueAsync(none).OrHang("the declare");
        await channel.BindQueueAsync(queue, "oddinfeed", "#", none).OrHang("the bind");
        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:1")).OrHang("the publish");

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(none);
        Broker.PauseForwarding();
        Task pending = step switch
        {
            "declare" => channel.DeclareQueueAsync(cancel.Token),
            "bind" => channel.BindQueueAsync(queue, "oddinfeed", "a.b", cancel.Token),
            "qos" => channel.QosAsync(5, cancel.Token),
            "consume" => channel.ConsumeAsync(queue, autoAck: false, cancel.Token),
            _ => channel.DeleteQueueAsync(queue, cancel.Token),
        };
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending).OrHang("the cancelled step");
        await Assert.ThrowsAsync<BrokerException>(() => channel.QosAsync(1, none)).OrHang("a later step");
        Task closing = channel.CloseAsync();
        Broker.ResumeForwarding();
        await closing.OrHang("the channel close");

        var next = await connection.OpenChannelAsync(new Listener(), none).OrHang("the next channel");
        await next.DeclareQueueAsync(none).OrHang("the next declare");
        int count = await BrokerChannelCountAsync();
        int told = connectionListener.LostCount;
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        Assert.Equal((0, 0, 1), (told, listener.LostCount, count));
        await Broker.WhenRelayIdleAsync().OrHang("the relay to be idle");
    }

    [Fact]
    public async Task AConnectCancelledAtAnyStageLeavesNoSocket()
    {
        int stages = 0;
        for (int forwarded = 0; forwarded < 24; forwarded++)
        {
            await using var relay = new FaultRelay(Broker.Host, Broker.Port, forwarded);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var connector = new RabbitBrokerConnector(
                Settings(port: relay.Port), NullLogger.Instance, new FakeTimeProvider(Start));
            Task<IBrokerConnection> connecting = connector.ConnectAsync(Broker.VirtualHost, new Listener(), cancel.Token);
            await Task.WhenAny(connecting, relay.Holding).OrHang("a stage");
            if (!relay.Holding.IsCompleted)
            {
                IBrokerConnection connection = await connecting.OrHang("the connect");
                await connection.CloseAsync().OrHang("the close");
                await relay.ClientGone.OrHang("the client's socket to end");
                break;
            }

            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting).OrHang($"cancel at {forwarded}");
            await relay.ClientGone.OrHang($"the client's socket to end after a cancel at {forwarded}");
            stages++;
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"cancelled at {stages} stages");
        Assert.InRange(stages, 3, 23);
    }

    [Fact]
    public async Task AConnectionCutWhileTheBrokerStillHoldsItIsOutOfResourcesUntilTheBrokerLetsGo()
    {
        await Broker.SetLimitAsync("max-connections", 1).OrHang("the limit");
        await using var halfOpen = new FaultRelay(Broker.Host, Broker.Port, int.MaxValue);
        var first = await ConnectAsync(new FakeTimeProvider(Start), new Listener(), Settings(port: halfOpen.Port));
        var channel = await first.OpenChannelAsync(new Listener(), TestContext.Current.CancellationToken)
            .OrHang("the channel");
        await ConsumeAsync(channel);

        halfOpen.Freeze();
        first.Cut();
        CloseReport report = await first.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);

        for (int i = 0; i < 3; i++)
        {
            BrokerException refused = await Assert.ThrowsAsync<BrokerException>(() =>
                ConnectAsync(new FakeTimeProvider(Start), new Listener()));
            Assert.Equal(Failure.Resources, refused.Failure.Kind);
        }

        halfOpen.DropBroker();
        await Broker.CutConnectionsAsync().OrHang("the broker to let go");
        var second = await ConnectAsync(new FakeTimeProvider(Start), new Listener());
        Assert.True((await second.CloseAsync().OrHang("the second close")).AllEnded);
    }

    [Fact]
    public async Task ASilentlyDeadConnectionIsToldLostByTheHeartbeatAndClosesWhole()
    {
        await using var relay = new FaultRelay(Broker.Host, Broker.Port, int.MaxValue);
        var connectionListener = new Listener();
        var connection = await ConnectAsync(
            new FakeTimeProvider(Start),
            connectionListener,
            Settings(port: relay.Port, heartbeat: TimeSpan.FromSeconds(1)));
        var listener = new Listener();
        var channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken)
            .OrHang("the channel");
        await ConsumeAsync(channel);

        relay.Freeze();

        await connectionListener.LostTask.OrHang("the loss");
        await listener.LostTask.OrHang("the channel loss");
        await channel.CloseAsync().OrHang("the channel close");
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        Assert.Equal((1, 1), (connectionListener.LostCount, listener.LostCount));
        await relay.ClientGone.OrHang("the client's socket to end");
    }

    [Fact]
    public async Task AReasonInWhichTheBrokerQuotesTheTokenReachesNobody()
    {
        var connectionListener = new Listener();
        var connection = await ConnectAsync(new FakeTimeProvider(Start), connectionListener);
        var listener = new Listener();
        var channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken)
            .OrHang("the channel");

        var result = await CtlAsync(
            ["rabbitmqctl", "close_all_connections", "--vhost", Broker.VirtualHost, "user '" + Broker.Token + "' " + Broker.Token]);
        Assert.Equal(0, result.ExitCode);
        BrokerFailure lost = await connectionListener.LostTask.OrHang("the loss");
        BrokerFailure channelLost = await listener.LostTask.OrHang("the channel loss");
        BrokerException step = await Assert.ThrowsAsync<BrokerException>(() =>
            channel.DeclareQueueAsync(TestContext.Current.CancellationToken));
        BrokerException open = await Assert.ThrowsAsync<BrokerException>(() =>
            connection.OpenChannelAsync(new Listener(), TestContext.Current.CancellationToken));
        BrokerException ack = await Assert.ThrowsAsync<BrokerException>(() =>
            channel.AckAsync(1, TestContext.Current.CancellationToken));
        Assert.Contains("<access token>", lost.Reason, StringComparison.Ordinal);

        AssertNowhere(Broker.Token, lost);
        AssertNowhere(Broker.Token, channelLost);
        AssertNowhere(Broker.Token, step);
        AssertNowhere(Broker.Token, open);
        AssertNowhere(Broker.Token, ack);
        await channel.CloseAsync().OrHang("the channel close");
        await connection.CloseAsync().OrHang("the close");
    }

    private static void AssertNowhere(string token, object root)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var pending = new Queue<(object Value, string Path)>();
        pending.Enqueue((root, root.GetType().Name));
        while (pending.TryDequeue(out var item))
        {
            var (value, path) = item;
            if (value is string text)
            {
                Assert.False(text.Contains(token, StringComparison.Ordinal), $"the token is in {path}: {text}");
                continue;
            }

            if (!value.GetType().IsValueType && !seen.Add(value))
                continue;
            if (value is Exception exception)
            {
                pending.Enqueue((exception.ToString(), path + ".ToString()"));
                foreach (DictionaryEntry entry in exception.Data)
                {
                    pending.Enqueue((entry.Key, path + ".Data.Key"));
                    if (entry.Value is not null)
                        pending.Enqueue((entry.Value, path + ".Data.Value"));
                }
            }

            if (value is IEnumerable sequence)
            {
                foreach (object? element in sequence)
                {
                    if (element is not null)
                        pending.Enqueue((element, path + "[]"));
                }

                continue;
            }

            string? space = value.GetType().Namespace;
            bool ours = value is Exception
                || (space is not null
                    && (space.StartsWith("Oddin", StringComparison.Ordinal)
                        || space.StartsWith("RabbitMQ", StringComparison.Ordinal)));
            if (!ours)
                continue;
            foreach (PropertyInfo property in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (property.GetIndexParameters().Length != 0 || property.Name is "TargetSite")
                    continue;
                object? next;
                try
                {
                    next = property.GetValue(value);
                }
                catch (TargetInvocationException)
                {
                    continue;
                }

                if (next is not null && (next is string || !next.GetType().IsPrimitive))
                    pending.Enqueue((next, path + "." + property.Name));
            }
        }
    }

    private async Task<DotNet.Testcontainers.Containers.ExecResult> CtlAsync(string[] command)
    {
        // The fake broker is an assembly fixture; the space keeps it in a private field.
        var broker = (FakeBroker)typeof(BrokerSpace)
            .GetField("_broker", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(Broker)!;
        return await broker.ExecAsync(command).OrHang("rabbitmqctl");
    }

    private async Task<int> BrokerChannelCountAsync()
    {
        var result = await CtlAsync(["rabbitmqctl", "-q", "list_channels", "vhost", "number", "--no-table-headers"]);
        Assert.Equal(0, result.ExitCode);
        return result.Stdout.Split('\n')
            .Count(line => line.StartsWith(Broker.VirtualHost + "\t", StringComparison.Ordinal));
    }

    private static async Task<string> ConsumeAsync(IBrokerChannel channel)
    {
        string queue = await channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the declare");
        await channel.BindQueueAsync(queue, "oddinfeed", "#", TestContext.Current.CancellationToken)
            .OrHang("the bind");
        await channel.QosAsync(1, TestContext.Current.CancellationToken).OrHang("the qos");
        await channel.ConsumeAsync(queue, autoAck: false, TestContext.Current.CancellationToken)
            .OrHang("the consume");
        return queue;
    }

    private AmqpSettings Settings(int? port = null, TimeSpan? heartbeat = null) =>
        new(
            Broker.Host,
            port ?? Broker.Port,
            Broker.Token,
            "broker-port-limits-test",
            [TestCertificates.AuthorityCertificate()],
            heartbeat ?? TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(10),
            1 << 20,
            200,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(10));

    private async Task<IBrokerConnection> ConnectAsync(
        TimeProvider time,
        IConnectionListener listener,
        AmqpSettings? settings = null)
    {
        var connector = new RabbitBrokerConnector(settings ?? Settings(), NullLogger.Instance, time);
        return await connector
            .ConnectAsync(Broker.VirtualHost, listener, TestContext.Current.CancellationToken)
            .OrHang("the connection");
    }

    private sealed class Listener : IConnectionListener, IChannelListener
    {
        private readonly TaskCompletionSource<BrokerFailure> _lost =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _lostCount;

        internal Task<BrokerFailure> LostTask => _lost.Task;

        internal int LostCount => Volatile.Read(ref _lostCount);

        public void Lost(BrokerFailure failure, bool connectionLost) => Lost(failure);

        public void Lost(BrokerFailure failure)
        {
            Interlocked.Increment(ref _lostCount);
            _lost.TrySetResult(failure);
        }

        public void Delivered(in BrokerDelivery delivery)
        {
        }
    }

    /// <summary>
    /// A relay that forwards only so many reads of the broker's side and then holds, and that keeps the broker's
    /// side open when the client's side ends.
    /// </summary>
    private sealed class FaultRelay : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _clientGone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _run;
        private readonly int _forwarded;
        private Socket? _broker;
        private volatile bool _frozen;

        internal FaultRelay(string host, int port, int forwarded)
        {
            _forwarded = forwarded;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _run = RunAsync(host, port);
        }

        internal int Port { get; }

        internal Task Holding => _holding.Task;

        internal Task ClientGone => _clientGone.Task;

        internal void Freeze() => _frozen = true;

        internal void DropBroker() => _broker?.Dispose();

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Dispose();
            _broker?.Dispose();
            await _run;
            _stop.Dispose();
        }

        private async Task RunAsync(string host, int port)
        {
            try
            {
                using Socket client = await _listener.AcceptSocketAsync(_stop.Token);
                using var broker = new Socket(SocketType.Stream, ProtocolType.Tcp);
                _broker = broker;
                await broker.ConnectAsync(host, port, _stop.Token);
                Task up = UpAsync(client, broker);
                Task down = DownAsync(broker, client);
                await up;
                await down;
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // The test is over.
            }
        }

        private async Task UpAsync(Socket client, Socket broker)
        {
            byte[] buffer = new byte[64 * 1024];
            try
            {
                while (true)
                {
                    int read = await client.ReceiveAsync(buffer, _stop.Token);
                    if (read == 0)
                        break;
                    if (!_frozen)
                        await broker.SendAsync(buffer.AsMemory(0, read), _stop.Token);
                }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // Reset by the client.
            }

            _clientGone.TrySetResult();
        }

        private async Task DownAsync(Socket broker, Socket client)
        {
            byte[] buffer = new byte[64 * 1024];
            int reads = 0;
            try
            {
                while (true)
                {
                    int read = await broker.ReceiveAsync(buffer, _stop.Token);
                    if (read == 0)
                        break;
                    if (reads++ >= _forwarded)
                        _holding.TrySetResult();
                    else if (!_frozen)
                        await client.SendAsync(buffer.AsMemory(0, read), _stop.Token);
                }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // Dropped by the test, or the client is gone.
            }
        }
    }
}
