using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.TestFakes;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>The broker port's connection and channel, with a fake of the client library where a real broker cannot show it.</summary>
public class BrokerPortTest
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Token = "secret-token";

    /// <summary>
    /// The library's open returns a channel that the SDK's own cut or close has already shut down; the library
    /// then calls a new shutdown handler at once. The loss must not be told: the SDK asked for the end.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChannelTheSdksOwnCutOrCloseShutBeforeTheOpenReturnedIsNotToldLost(bool cut)
    {
        var time = new ManualTimeProvider(Start);
        var opened = new TaskCompletionSource<IChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeConnection = new FakeConnection { CreateChannel = _ => opened.Task };
        var connection = Connection(fakeConnection, time);
        var listener = new RecordingChannelListener();
        Task<IBrokerChannel> opening = connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken);

        if (cut)
            connection.Cut();
        else
            await connection.CloseAsync().OrHang("the close");
        fakeConnection.IsOpen = false;
        opened.SetResult(ShutChannelProxy.Create(
            new ShutdownEventArgs(ShutdownInitiator.Application, 200, "Normal shutdown")));
        await opening.OrHang("the channel");

        Assert.Equal(0, listener.LostCount);
    }

    [Fact]
    public async Task AConsumerCancelAndADeliveryFailureAfterTheSdksOwnCutAreNotToldLost()
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = true };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        var connection = Connection(fakeConnection, time);
        using var listener = new BlockingThrowingChannelListener();
        IBrokerChannel channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken);
        await channel.ConsumeAsync("queue", autoAck: false, TestContext.Current.CancellationToken)
            .OrHang("the consume");
        IAsyncBasicConsumer consumer = fakeChannel.Consumer!;

        Task delivering = Task.Run(
            () => consumer.HandleBasicDeliverAsync(
                "tag",
                1,
                false,
                string.Empty,
                "key",
                new BasicProperties(),
                new byte[] { 1 },
                TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        await listener.Entered.OrHang("the delivery");
        connection.Cut();
        listener.Release();
        await delivering.OrHang("the delivery to end");

        await consumer.HandleBasicCancelAsync("tag", TestContext.Current.CancellationToken);
        Assert.Equal(0, listener.LostCount);
    }

    [Fact]
    public async Task AnAckIsNotEndedByTheStepLimitButByTheCallersToken()
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = true };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        fakeChannel.BasicAckAsync = (_, _, token) =>
        {
            var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return never.Task.WaitAsync(token);
        };
        var connection = Connection(fakeConnection, time, settings: Settings(stepLimit: TimeSpan.FromSeconds(1)));
        IBrokerChannel channel = await connection.OpenChannelAsync(
            new RecordingChannelListener(),
            TestContext.Current.CancellationToken);

        using var cancellation = new CancellationTokenSource();
        Task ack = channel.AckAsync(1, cancellation.Token);
        time.Advance(TimeSpan.FromHours(1));
        Assert.False(ack.IsCompleted);

        await cancellation.CancelAsync();
        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ack.OrHang("the cancelled ack"));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Fact]
    public async Task AnAckEndedByTheCallersTokenLeavesTheChannelUnusable()
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = true };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        fakeChannel.BasicAckAsync = (_, _, token) =>
        {
            var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return never.Task.WaitAsync(token);
        };
        var connection = Connection(fakeConnection, time);
        IBrokerChannel channel = await connection.OpenChannelAsync(
            new RecordingChannelListener(),
            TestContext.Current.CancellationToken);

        using var cancellation = new CancellationTokenSource();
        Task ack = channel.AckAsync(1, cancellation.Token);
        await cancellation.CancelAsync();
        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ack.OrHang("the cancelled ack"));
        Assert.Equal(cancellation.Token, error.CancellationToken);

        BrokerException later = await Assert.ThrowsAsync<BrokerException>(
            () => channel.AckAsync(2, TestContext.Current.CancellationToken).OrHang("the later ack"));
        Assert.False(later.TimedOut);
        Assert.Contains("unknown", later.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChannelsLeaveTheConnectionWhenTheirCloseEnded()
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var opened = new List<FakeChannel>();
        fakeConnection.CreateChannel = _ =>
        {
            var fakeChannel = new FakeChannel { IsOpen = true };
            opened.Add(fakeChannel);
            return Task.FromResult(fakeChannel.Instance);
        };
        var connection = Connection(fakeConnection, time, settings: Settings(stepLimit: TimeSpan.FromSeconds(1)));
        var listener = new RecordingChannelListener();

        for (int i = 0; i < 3; i++)
        {
            IBrokerChannel channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken);
            Assert.Equal(1, ChannelCount(connection));
            await channel.CloseAsync().OrHang("the channel close");
            Assert.Equal(0, ChannelCount(connection));
        }

        var lost = new FakeChannel { IsOpen = true };
        fakeConnection.CreateChannel = _ => Task.FromResult(lost.Instance);
        IBrokerChannel lostChannel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken);
        Assert.Equal(1, ChannelCount(connection));
        lost.IsOpen = false;
        await lost.ShutdownAsync(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND"));
        await lostChannel.CloseAsync().OrHang("the lost channel close");
        Assert.Equal(0, ChannelCount(connection));
        Assert.Equal(1, lost.DisposeCalls);

        var late = new FakeChannel { IsOpen = true };
        var closing = new TaskCompletionSource(TaskCreationOptions.None);
        var closeCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        late.CloseAsync = (_, _, _, _) =>
        {
            closeCalled.TrySetResult();
            return closing.Task;
        };
        fakeConnection.CreateChannel = _ => Task.FromResult(late.Instance);
        IBrokerChannel lateChannel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken);
        Task close = lateChannel.CloseAsync();
        await closeCalled.Task.OrHang("the library close to start");
        await time.WhenTimersAsync(1).OrHang("the step timer");
        time.Advance(TimeSpan.FromSeconds(1));
        await close.OrHang("the channel close at the step limit");
        Assert.Equal(1, ChannelCount(connection));

        Task ending = ((RabbitBrokerChannel)lateChannel).EndAsync();
        closing.SetResult();
        await ending.OrHang("the late channel end");
        Assert.Equal(0, ChannelCount(connection));
        Assert.Equal(1, late.DisposeCalls);
    }

    [Fact]
    public async Task AChannelCloseDisposesTheChannelWithinTheSameStepLimit()
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = true };
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeChannel.CloseAsync = (_, _, _, _) =>
        {
            closeCalled.TrySetResult();
            return closing.Task;
        };
        fakeChannel.DisposeAsync = () =>
        {
            disposeCalled.TrySetResult();
            return disposing.Task;
        };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        var connection = Connection(fakeConnection, time, settings: Settings(stepLimit: TimeSpan.FromSeconds(10)));
        IBrokerChannel channel = await connection.OpenChannelAsync(
            new RecordingChannelListener(),
            TestContext.Current.CancellationToken);

        Task close = channel.CloseAsync();
        await closeCalled.Task.OrHang("the library close to start");
        await time.WhenTimersAsync(1).OrHang("the close timer");
        time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(0, fakeChannel.DisposeCalls);

        closing.SetResult();
        await disposeCalled.Task.OrHang("the library dispose to start");
        Assert.Equal(1, fakeChannel.DisposeCalls);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.False(close.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        await close.OrHang("the channel close at the step limit");
    }

    [Fact]
    public async Task AChannelCloseOfAShutChannelDisposesItWithinTheStepLimit()
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = false };
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeChannel.DisposeAsync = () =>
        {
            disposeCalled.TrySetResult();
            return disposing.Task;
        };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        var connection = Connection(fakeConnection, time, settings: Settings(stepLimit: TimeSpan.FromSeconds(10)));
        IBrokerChannel channel = await connection.OpenChannelAsync(
            new RecordingChannelListener(),
            TestContext.Current.CancellationToken);

        Task close = channel.CloseAsync();
        await disposeCalled.Task.OrHang("the library dispose to start");
        await time.WhenTimersAsync(1).OrHang("the dispose timer");
        Assert.Equal(0, fakeChannel.CloseCalls);
        time.Advance(TimeSpan.FromSeconds(9));
        Assert.False(close.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        await close.OrHang("the channel close at the step limit");
        disposing.SetResult();
    }

    [Fact]
    public async Task AChannelCloseNeverThrows()
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = true };
        fakeChannel.CloseAsync = (_, _, _, _) => throw new InvalidOperationException("the close threw");
        fakeChannel.DisposeAsync = () => throw new InvalidOperationException("the dispose threw");
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        var connection = Connection(fakeConnection, time);
        IBrokerChannel channel = await connection.OpenChannelAsync(
            new RecordingChannelListener(),
            TestContext.Current.CancellationToken);
        await channel.CloseAsync().OrHang("the throwing channel close");

        var faulted = new FakeChannel { IsOpen = true };
        faulted.CloseAsync = (_, _, _, _) => Task.FromException(new InvalidOperationException("the close failed"));
        faulted.DisposeAsync = () => Task.FromException(new InvalidOperationException("the dispose failed"));
        fakeConnection.CreateChannel = _ => Task.FromResult(faulted.Instance);
        IBrokerChannel faultedChannel = await connection.OpenChannelAsync(
            new RecordingChannelListener(),
            TestContext.Current.CancellationToken);
        await faultedChannel.CloseAsync().OrHang("the faulting channel close");
    }

    [Fact]
    public async Task TheConnectionCloseWaitsForTheAbortCloseBeforeDisposing()
    {
        var time = new ManualTimeProvider(Start);
        var tracker = new SocketTracker();
        ITcpClient socket = tracker.CreateSocket(AddressFamily.InterNetwork);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var normal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var normalCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abortCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeConnection.CloseAsync = (_, _, _, isAbort, _) =>
        {
            if (isAbort)
            {
                abortCalled.TrySetResult();
                return abort.Task;
            }

            normalCalled.TrySetResult();
            return normal.Task;
        };
        var connection = Connection(
            fakeConnection,
            time,
            tracker,
            Settings(closeGrace: TimeSpan.FromSeconds(1), closeLimit: TimeSpan.FromSeconds(10)));

        Task<CloseReport> closing = connection.CloseAsync();
        await normalCalled.Task.OrHang("the normal close to start");
        await time.WhenTimersAsync(1).OrHang("the grace timer");
        time.Advance(TimeSpan.FromSeconds(1));
        await abortCalled.Task.OrHang("the abort close to start");
        Assert.True(IsClosed(socket));
        Assert.False(closing.IsCompleted);
        Assert.Equal(0, fakeConnection.DisposeCalls);

        abort.SetResult();
        normal.SetResult();
        CloseReport report = await closing.OrHang("the close");
        Assert.True(report.AllEnded);
        Assert.Equal(1, fakeConnection.DisposeCalls);
        Assert.Equal(2, fakeConnection.CloseCalls.Count);
        Assert.False(fakeConnection.CloseCalls[0].Abort);
        Assert.True(fakeConnection.CloseCalls[1].Abort);
    }

    [Fact]
    public async Task TheConnectionCloseClosesAndDisposesTheChannelsStillHeld()
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = false };
        var fakeChannel = new FakeChannel { IsOpen = true };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        var connection = Connection(fakeConnection, time);
        IBrokerChannel channel = await connection.OpenChannelAsync(
            new RecordingChannelListener(),
            TestContext.Current.CancellationToken);
        Assert.Equal(1, ChannelCount(connection));

        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        Assert.Equal(1, fakeChannel.CloseCalls);
        Assert.Equal(1, fakeChannel.DisposeCalls);
        Assert.Equal(0, ChannelCount(connection));
    }

    [Fact]
    public async Task TheConnectionCloseReportNamesWhatDidNotEnd()
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = false };
        var abort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abortCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeConnection.CloseAsync = (_, _, _, _, _) =>
        {
            abortCalled.TrySetResult();
            return abort.Task;
        };
        var connection = Connection(fakeConnection, time, settings: Settings(closeLimit: TimeSpan.FromSeconds(10)));
        Task<CloseReport> closing = connection.CloseAsync();
        await abortCalled.Task.OrHang("the abort close to start");
        await time.WhenTimersAsync(1).OrHang("the close limit timer");
        time.Advance(TimeSpan.FromSeconds(10));
        CloseReport report = await closing.OrHang("the close");
        Assert.False(report.CloseEnded);
        Assert.True(report.DisposeEnded);
        Assert.Equal("the library's close", report.NotEnded);
        abort.SetResult();

        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new FakeConnection { IsOpen = false };
        second.DisposeAsync = () =>
        {
            disposeCalled.TrySetResult();
            return disposing.Task;
        };
        var secondConnection = Connection(second, time, settings: Settings(closeLimit: TimeSpan.FromSeconds(10)));
        Task<CloseReport> secondClosing = secondConnection.CloseAsync();
        await disposeCalled.Task.OrHang("the dispose to start");
        await time.WhenTimersAsync(2).OrHang("the dispose timer");
        time.Advance(TimeSpan.FromSeconds(10));
        CloseReport secondReport = await secondClosing.OrHang("the second close");
        Assert.True(secondReport.CloseEnded);
        Assert.False(secondReport.DisposeEnded);
        Assert.Equal("the library's dispose", secondReport.NotEnded);
        disposing.SetResult();
    }

    [Fact]
    public async Task TheConnectionCloseReportNamesANormalCloseThatNeverEnds()
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var normal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var normalCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeConnection.CloseAsync = (_, _, _, isAbort, _) =>
        {
            if (isAbort)
                return Task.CompletedTask;
            normalCalled.TrySetResult();
            return normal.Task;
        };
        var connection = Connection(
            fakeConnection,
            time,
            settings: Settings(closeGrace: TimeSpan.FromSeconds(1), closeLimit: TimeSpan.FromSeconds(10)));
        Task<CloseReport> closing = connection.CloseAsync();
        await normalCalled.Task.OrHang("the normal close to start");
        await time.WhenTimersAsync(1).OrHang("the grace timer");
        time.Advance(TimeSpan.FromSeconds(1));
        await time.WhenTimersAsync(2).OrHang("the close limit timer");
        time.Advance(TimeSpan.FromSeconds(10));
        CloseReport report = await closing.OrHang("the close");
        Assert.False(report.CloseEnded);
        Assert.True(report.DisposeEnded);
        Assert.Equal("the library's close", report.NotEnded);
        normal.SetResult();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task ACloseGraceIsNotChangedByAJumpOfTheWallClock(int hours)
    {
        var time = new ManualTimeProvider(Start);
        time.WallJumpOnRead = TimeSpan.FromHours(hours);
        var tracker = new SocketTracker();
        ITcpClient socket = tracker.CreateSocket(AddressFamily.InterNetwork);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var normal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var normalCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abortCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeConnection.CloseAsync = (_, _, _, isAbort, _) =>
        {
            if (isAbort)
            {
                abortCalled.TrySetResult();
                return Task.CompletedTask;
            }

            normalCalled.TrySetResult();
            return normal.Task;
        };
        var connection = Connection(
            fakeConnection,
            time,
            tracker,
            Settings(closeGrace: TimeSpan.FromSeconds(1), closeLimit: TimeSpan.FromSeconds(10)));

        Task<CloseReport> closing = connection.CloseAsync();
        await normalCalled.Task.OrHang("the normal close to start");
        await time.WhenTimersAsync(1).OrHang("the grace timer");
        TimeSpan due = time.DueTime(0);
        Assert.InRange(due, TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(1));
        time.StepWall(TimeSpan.FromHours(hours));
        Assert.False(IsClosed(socket));
        time.Advance(due - TimeSpan.FromMilliseconds(100));
        Assert.False(IsClosed(socket));
        time.Advance(TimeSpan.FromMilliseconds(200));
        await abortCalled.Task.OrHang("the abort close after the grace");
        Assert.True(IsClosed(socket));

        normal.SetResult();
        CloseReport report = await closing.OrHang("the close");
        Assert.True(report.AllEnded);
    }

    [Fact]
    public async Task CutReturnsWhileTheConnectionsCloseIsHeldInItsSynchronousPart()
    {
        var time = new ManualTimeProvider(Start);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var fakeConnection = new FakeConnection { IsOpen = true };
        fakeConnection.CloseAsync = (_, _, _, _, _) =>
        {
            entered.TrySetResult();
            release.Wait(CancellationToken.None);
            return Task.CompletedTask;
        };
        var connection = Connection(fakeConnection, time, settings: Settings(closeGrace: TimeSpan.FromHours(1)));
        Task<CloseReport> closing = Task.Run(connection.CloseAsync, TestContext.Current.CancellationToken);
        try
        {
            await entered.Task.OrHang("the library's close to start");
            Task cut = Task.Run(connection.Cut, TestContext.Current.CancellationToken);
            await cut.OrHang("Cut to return while the close is held");
            Assert.False(closing.IsCompleted);
        }
        finally
        {
            release.Set();
        }

        CloseReport report = await closing.OrHang("the close");
        Assert.True(report.AllEnded);
    }

    [Fact]
    public async Task CutReturnsWhileTheChannelsCloseIsHeldInItsSynchronousPart()
    {
        var time = new ManualTimeProvider(Start);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = true };
        fakeChannel.CloseAsync = (_, _, _, _) =>
        {
            entered.TrySetResult();
            release.Wait(CancellationToken.None);
            return Task.CompletedTask;
        };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        var connection = Connection(fakeConnection, time);
        IBrokerChannel channel = await connection.OpenChannelAsync(
            new RecordingChannelListener(),
            TestContext.Current.CancellationToken);
        Task closing = Task.Run(channel.CloseAsync, TestContext.Current.CancellationToken);
        try
        {
            await entered.Task.OrHang("the library's close to start");
            Task cut = Task.Run(connection.Cut, TestContext.Current.CancellationToken);
            await cut.OrHang("Cut to return while the close is held");
            Assert.False(closing.IsCompleted);
        }
        finally
        {
            release.Set();
        }

        await closing.OrHang("the channel close");
    }

    [Fact]
    public async Task AStepCancelledByTheCallerLeavesTheChannelUnusableAndDropsDeliveries()
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = true };
        fakeChannel.QueueDeclareAsync = _ => new TaskCompletionSource<QueueDeclareOk>().Task;
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        var connection = Connection(fakeConnection, time);
        var listener = new RecordingChannelListener();
        IBrokerChannel channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken);
        await channel.ConsumeAsync("queue", autoAck: false, TestContext.Current.CancellationToken)
            .OrHang("the consume");
        IAsyncBasicConsumer consumer = fakeChannel.Consumer!;
        await consumer.HandleBasicDeliverAsync(
            "tag",
            1,
            false,
            string.Empty,
            "key",
            new BasicProperties(),
            new byte[] { 1 },
            TestContext.Current.CancellationToken);
        Assert.Equal(1, listener.DeliveredCount);

        using var cancellation = new CancellationTokenSource();
        Task<string> declaring = channel.DeclareQueueAsync(cancellation.Token);
        await cancellation.CancelAsync();
        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => declaring.OrHang("the cancelled declare"));
        Assert.Equal(cancellation.Token, error.CancellationToken);

        BrokerException later = await Assert.ThrowsAsync<BrokerException>(
            () => channel.DeclareQueueAsync(TestContext.Current.CancellationToken).OrHang("the later declare"));
        Assert.False(later.TimedOut);
        Assert.Contains("unknown", later.Message, StringComparison.OrdinalIgnoreCase);

        await consumer.HandleBasicDeliverAsync(
            "tag",
            2,
            false,
            string.Empty,
            "key",
            new BasicProperties(),
            new byte[] { 2 },
            TestContext.Current.CancellationToken);
        Assert.Equal(1, listener.DeliveredCount);
    }

    private static AmqpSettings Settings(
        TimeSpan? stepLimit = null,
        TimeSpan? closeGrace = null,
        TimeSpan? closeLimit = null) =>
        new(
            "mq.example.invalid",
            5671,
            Token,
            "broker-port-test",
            null,
            TimeSpan.FromSeconds(10),
            stepLimit ?? TimeSpan.FromSeconds(1),
            1 << 20,
            closeGrace ?? TimeSpan.FromSeconds(1),
            closeLimit ?? TimeSpan.FromSeconds(10));

    private static RabbitBrokerConnection Connection(
        FakeConnection fake,
        TimeProvider time,
        SocketTracker? tracker = null,
        AmqpSettings? settings = null,
        IConnectionListener? listener = null)
    {
        var mask = new TokenMask(Token);
        return new RabbitBrokerConnection(
            fake.Instance,
            tracker ?? new SocketTracker(),
            settings ?? Settings(),
            mask,
            time,
            listener ?? new NoConnectionListener(),
            new BrokerCallbackHandler(NullLogger.Instance, mask));
    }

    private static int ChannelCount(RabbitBrokerConnection connection)
    {
        FieldInfo field = typeof(RabbitBrokerConnection).GetField(
            "_channels",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var channels = (System.Collections.ICollection)field.GetValue(connection)!;
        return channels.Count;
    }

    private static bool IsClosed(ITcpClient client) =>
        ((TcpClientAdapter)client).Client.SafeHandle.IsClosed;

    private sealed class NoConnectionListener : IConnectionListener
    {
        public void Lost(BrokerFailure failure)
        {
        }
    }

    private sealed class RecordingChannelListener : IChannelListener
    {
        private int _lostCount;
        private int _deliveredCount;

        internal int LostCount => Volatile.Read(ref _lostCount);

        internal int DeliveredCount => Volatile.Read(ref _deliveredCount);

        public void Lost(BrokerFailure failure) => Interlocked.Increment(ref _lostCount);

        public void Delivered(in BrokerDelivery delivery) => Interlocked.Increment(ref _deliveredCount);
    }

    private sealed class BlockingThrowingChannelListener : IChannelListener, IDisposable
    {
        private readonly ManualResetEventSlim _release = new(false);
        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _lostCount;

        internal Task Entered => _entered.Task;

        internal int LostCount => Volatile.Read(ref _lostCount);

        internal void Release() => _release.Set();

        public void Lost(BrokerFailure failure) => Interlocked.Increment(ref _lostCount);

        public void Delivered(in BrokerDelivery delivery)
        {
            _entered.TrySetResult();
            _release.Wait(CancellationToken.None);
            throw new InvalidOperationException("the listener failed");
        }

        public void Dispose() => _release.Dispose();
    }
}
