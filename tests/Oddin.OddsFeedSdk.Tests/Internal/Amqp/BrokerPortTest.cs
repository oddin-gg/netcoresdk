using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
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
        IBrokerChannel channel = await opening.OrHang("the channel");

        Assert.Equal(0, listener.LostCount);
        BrokerException declaring = await Assert.ThrowsAsync<BrokerException>(
            () => channel.DeclareQueueAsync(TestContext.Current.CancellationToken));
        Assert.Contains("the channel was closed", declaring.Message, StringComparison.Ordinal);
        BrokerException acking = await Assert.ThrowsAsync<BrokerException>(
            () => channel.AckAsync(1, TestContext.Current.CancellationToken));
        Assert.Contains("the channel was closed", acking.Message, StringComparison.Ordinal);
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
        var dispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeConnection.DisposeAsync = () => dispose.Task;
        var connection = Connection(fakeConnection, time, settings: Settings(closeLimit: TimeSpan.FromSeconds(10)));
        Task<CloseReport> closing = connection.CloseAsync();
        await abortCalled.Task.OrHang("the abort close to start");
        await time.WhenTimersAsync(1).OrHang("the close limit timer");
        time.Advance(TimeSpan.FromSeconds(10));
        CloseReport report = await closing.OrHang("the close");
        Assert.False(report.CloseEnded);
        Assert.False(report.DisposeEnded);
        Assert.Equal("the library's close and dispose", report.NotEnded);
        dispose.SetResult();
        abort.SetResult();

        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new FakeConnection { IsOpen = false };
        var secondAbort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAbortCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.CloseAsync = (_, _, _, _, _) =>
        {
            secondAbortCalled.TrySetResult();
            return secondAbort.Task;
        };
        second.DisposeAsync = () =>
        {
            disposeCalled.TrySetResult();
            return disposing.Task;
        };
        var secondConnection = Connection(second, time, settings: Settings(closeLimit: TimeSpan.FromSeconds(10)));
        Task<CloseReport> secondClosing = secondConnection.CloseAsync();
        await secondAbortCalled.Task.OrHang("the second abort to start");
        await time.WhenTimersAsync(2).OrHang("the second abort timer");
        secondAbort.SetResult();
        await disposeCalled.Task.OrHang("the dispose to start");
        await time.WhenTimersAsync(3).OrHang("the dispose timer");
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
        var dispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeConnection.DisposeAsync = () => dispose.Task;
        var connection = Connection(
            fakeConnection,
            time,
            settings: Settings(closeGrace: TimeSpan.FromSeconds(1), closeLimit: TimeSpan.FromSeconds(10)));
        Task<CloseReport> closing = connection.CloseAsync();
        await normalCalled.Task.OrHang("the normal close to start");
        await time.WhenTimersAsync(1).OrHang("the grace timer");
        time.Advance(TimeSpan.FromSeconds(1));
        await abortCalled.Task.OrHang("the abort close to start");
        await time.WhenTimersAsync(2).OrHang("the abort timer");
        abort.SetResult();
        await time.WhenTimersAsync(3).OrHang("the close limit timer");
        time.Advance(TimeSpan.FromSeconds(10));
        CloseReport report = await closing.OrHang("the close");
        Assert.False(report.CloseEnded);
        Assert.False(report.DisposeEnded);
        Assert.Equal("the library's close and dispose", report.NotEnded);
        normal.SetResult();
        dispose.SetResult();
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

    [Fact]
    public async Task TheConnectionCloseCutsAndReportsWhenTheLibraryBlocksInItsCalls()
    {
        var time = new ManualTimeProvider(Start);
        var tracker = new SocketTracker();
        ITcpClient socket = tracker.CreateSocket(AddressFamily.InterNetwork);
        using var release = new ManualResetEventSlim(false);
        var normalCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abortCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeConnection = new FakeConnection { IsOpen = true };
        fakeConnection.CloseAsync = (_, _, _, isAbort, _) =>
        {
            (isAbort ? abortCalled : normalCalled).TrySetResult();
            release.Wait(CancellationToken.None);
            return Task.CompletedTask;
        };
        fakeConnection.DisposeAsync = () =>
        {
            disposeCalled.TrySetResult();
            release.Wait(CancellationToken.None);
            return Task.CompletedTask;
        };
        var connection = Connection(
            fakeConnection,
            time,
            tracker,
            Settings(closeGrace: TimeSpan.FromSeconds(1), closeLimit: TimeSpan.FromSeconds(8)));
        Task<CloseReport> closing = Task.Run(connection.CloseAsync, TestContext.Current.CancellationToken);
        try
        {
            await normalCalled.Task.OrHang("the normal close to start");
            await time.WhenTimersAsync(1).OrHang("the grace timer");
            time.Advance(TimeSpan.FromSeconds(1));
            await abortCalled.Task.OrHang("the abort close to start");
            Assert.True(IsClosed(socket));
            await time.WhenTimersAsync(2).OrHang("the abort timer");
            _ = Task.Run(() => time.Advance(TimeSpan.FromSeconds(8)), TestContext.Current.CancellationToken);
            CloseReport report = await closing.OrHang("the close");
            Assert.False(report.CloseEnded);
            Assert.False(report.DisposeEnded);
            Assert.False(report.AllEnded);
        }
        finally
        {
            release.Set();
        }

        Assert.True(IsClosed(socket));
    }

    [Fact]
    public async Task TheAbortIsAskedForTheLongestTheLibraryAllowsAndTheDefaultLimitIsBelowIt()
    {
        Assert.Equal(TimeSpan.FromSeconds(8), AmqpSettings.DefaultCloseLimit);
        Assert.True(AmqpSettings.DefaultCloseLimit < TimeSpan.FromSeconds(10));
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = false };
        var connection = Connection(fakeConnection, time, settings: Settings(closeLimit: TimeSpan.FromSeconds(3)));
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        Assert.Single(fakeConnection.CloseCalls);
        Assert.True(fakeConnection.CloseCalls[0].Abort);
        Assert.Equal(TimeSpan.FromSeconds(10), fakeConnection.CloseCalls[0].Timeout);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("threw")]
    public async Task ALostChannelTakesNoMoreSteps(string loss)
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = true };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        var connection = Connection(fakeConnection, time);
        IChannelListener listener = loss == "threw" ? new ThrowingChannelListener() : new RecordingChannelListener();
        IBrokerChannel channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken);
        await channel.ConsumeAsync("queue", autoAck: false, TestContext.Current.CancellationToken)
            .OrHang("the consume");
        IAsyncBasicConsumer consumer = fakeChannel.Consumer!;
        if (loss == "cancel")
        {
            await consumer.HandleBasicCancelAsync("tag", TestContext.Current.CancellationToken);
        }
        else
        {
            await consumer.HandleBasicDeliverAsync(
                "tag",
                1,
                false,
                string.Empty,
                "key",
                new BasicProperties(),
                new byte[] { 1 },
                TestContext.Current.CancellationToken);
        }

        BrokerFailure lost = loss == "cancel"
            ? ((RecordingChannelListener)listener).LastFailure!
            : ((ThrowingChannelListener)listener).LastFailure!;
        int consumes = fakeChannel.ConsumeCalls;
        int declares = fakeChannel.DeclareCalls;
        int acks = fakeChannel.AckCalls;
        BrokerException consuming = await Assert.ThrowsAsync<BrokerException>(
            () => channel.ConsumeAsync("queue", autoAck: false, TestContext.Current.CancellationToken));
        BrokerException acking = await Assert.ThrowsAsync<BrokerException>(
            () => channel.AckAsync(1, TestContext.Current.CancellationToken));
        Assert.Equal(consumes, fakeChannel.ConsumeCalls);
        Assert.Equal(declares, fakeChannel.DeclareCalls);
        Assert.Equal(acks, fakeChannel.AckCalls);
        Assert.False(consuming.TimedOut);
        Assert.False(acking.TimedOut);
        Assert.Equal(lost, consuming.Failure);
        Assert.Equal(lost, acking.Failure);
        Assert.Equal(lost.Reason, consuming.Message);
        Assert.Equal(lost.Reason, acking.Message);
        Assert.Equal(loss == "cancel" ? "the broker cancelled the consumer" : "the listener failed", consuming.Message);

        await channel.CloseAsync().OrHang("the close of a lost channel");
    }

    [Fact]
    public async Task AChannelTheBrokerClosedWith403RefusesTheNextStep()
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = true };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        var connection = Connection(fakeConnection, time);
        var listener = new RecordingChannelListener();
        IBrokerChannel channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken);
        fakeChannel.IsOpen = false;
        await fakeChannel.ShutdownAsync(new ShutdownEventArgs(
            ShutdownInitiator.Peer,
            403,
            "ACCESS_REFUSED - access to queue 'amq.gen-1' refused"));
        int declares = fakeChannel.DeclareCalls;

        BrokerException error = await Assert.ThrowsAsync<BrokerException>(
            () => channel.DeclareQueueAsync(TestContext.Current.CancellationToken));
        Assert.Equal(Failure.Refused, error.Failure.Kind);
        Assert.Equal(403, error.Failure.ReplyCode);
        Assert.False(error.TimedOut);
        Assert.False(error.ConnectionLost);
        Assert.Contains("ACCESS_REFUSED", error.Message, StringComparison.Ordinal);
        Assert.Equal(declares, fakeChannel.DeclareCalls);
        Assert.Equal(error.Failure, listener.LastFailure);
    }

    [Theory]
    [InlineData("declare", true)]
    [InlineData("declare", false)]
    [InlineData("ack", true)]
    [InlineData("ack", false)]
    public async Task AStepTheLibraryEndsByTimeoutLeavesTheChannelUnusable(string step, bool canceled)
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = true };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        var connection = Connection(fakeConnection, time);
        var listener = new RecordingChannelListener();
        IBrokerChannel channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken);
        await channel.ConsumeAsync("queue", autoAck: false, TestContext.Current.CancellationToken)
            .OrHang("the consume");
        IAsyncBasicConsumer consumer = fakeChannel.Consumer!;
        Exception libraryFailure = canceled
            ? new TaskCanceledException("the library timed out")
            : new TimeoutException("the library timed out");
        if (step == "declare")
            fakeChannel.QueueDeclareAsync = _ => throw libraryFailure;
        else
            fakeChannel.BasicAckAsync = (_, _, _) => throw libraryFailure;

        BrokerException error = step == "declare"
            ? await Assert.ThrowsAsync<BrokerException>(
                () => channel.DeclareQueueAsync(TestContext.Current.CancellationToken))
            : await Assert.ThrowsAsync<BrokerException>(
                () => channel.AckAsync(1, TestContext.Current.CancellationToken));
        Assert.True(error.TimedOut);
        Assert.False(error.ConnectionLost);

        int declares = fakeChannel.DeclareCalls;
        int acks = fakeChannel.AckCalls;
        BrokerException later = step == "declare"
            ? await Assert.ThrowsAsync<BrokerException>(
                () => channel.AckAsync(2, TestContext.Current.CancellationToken))
            : await Assert.ThrowsAsync<BrokerException>(
                () => channel.DeclareQueueAsync(TestContext.Current.CancellationToken));
        Assert.True(later.TimedOut);
        Assert.Equal(declares, fakeChannel.DeclareCalls);
        Assert.Equal(acks, fakeChannel.AckCalls);

        await consumer.HandleBasicDeliverAsync(
            "tag",
            1,
            false,
            string.Empty,
            "key",
            new BasicProperties(),
            new byte[] { 1 },
            TestContext.Current.CancellationToken);
        Assert.Equal(0, listener.DeliveredCount);
    }

    [Fact]
    public async Task AnOpenChannelTheLibraryEndsByTimeoutIsTimedOut()
    {
        const string token = TokenForms.Prefix + "!$&'()*+,;=:@/?#[]";
        string encoded = Uri.EscapeDataString(token);
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var library = new TaskCanceledException(
            "the library timed out for " + token + " and " + encoded,
            new IOException("the inner failure for " + token + " and " + encoded));
        fakeConnection.CreateChannel = _ => Task.FromException<IChannel>(library);
        var connection = Connection(fakeConnection, time, settings: Settings(token), token: token);
        Assert.Contains(token, library.Message, StringComparison.Ordinal);
        Assert.Contains(encoded, library.Message, StringComparison.Ordinal);
        Assert.Contains(token, library.InnerException!.Message, StringComparison.Ordinal);
        Assert.Contains(encoded, library.InnerException!.Message, StringComparison.Ordinal);

        BrokerException error = await Assert.ThrowsAsync<BrokerException>(
            () => connection.OpenChannelAsync(new RecordingChannelListener(), TestContext.Current.CancellationToken));
        Assert.True(error.TimedOut);
        Assert.False(error.ConnectionLost);
        Assert.NotNull(error.InnerException);
        Assert.Contains(TokenMask.Token, error.InnerException!.Message, StringComparison.Ordinal);

        var texts = new List<string> { error.Message, error.ToString(), error.Failure.Reason };
        for (Exception? each = error.Failure.Exception; each is not null; each = each.InnerException)
        {
            texts.Add(each.Message);
            texts.Add(each.ToString());
        }

        for (Exception? each = error.InnerException; each is not null; each = each.InnerException)
        {
            texts.Add(each.Message);
            texts.Add(each.ToString());
        }

        foreach (string text in texts)
            Assert.Empty(TokenForms.In(text, token));
    }

    [Theory]
    [InlineData("shutdown")]
    [InlineData("cut")]
    [InlineData("closed")]
    public async Task ConnectionLostIsToldForAStepAndAnOpenAfterTheConnectionIsGone(string how)
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = true };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        var connection = Connection(fakeConnection, time);
        IBrokerChannel channel = await connection.OpenChannelAsync(
            new RecordingChannelListener(),
            TestContext.Current.CancellationToken);
        switch (how)
        {
            case "shutdown":
                await fakeConnection.ShutdownAsync(new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "CONNECTION_FORCED"));
                break;
            case "cut":
                connection.Cut();
                break;
            default:
                fakeConnection.IsOpen = false;
                break;
        }

        fakeChannel.QueueDeclareAsync = _ => Task.FromException<QueueDeclareOk>(new IOException("the connection is gone"));
        BrokerException step = await Assert.ThrowsAsync<BrokerException>(
            () => channel.DeclareQueueAsync(TestContext.Current.CancellationToken));
        Assert.True(step.ConnectionLost);

        fakeConnection.CreateChannel = _ => Task.FromException<IChannel>(new IOException("the connection is gone"));
        BrokerException open = await Assert.ThrowsAsync<BrokerException>(
            () => connection.OpenChannelAsync(new RecordingChannelListener(), TestContext.Current.CancellationToken));
        Assert.True(open.ConnectionLost);
    }

    [Fact]
    public async Task AChannelAllocationFailureOnAnOpenConnectionIsConnectionLost()
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        fakeConnection.CreateChannel = _ => throw new ChannelAllocationException(1);
        var connection = Connection(fakeConnection, time);

        BrokerException error = await Assert.ThrowsAsync<BrokerException>(
            () => connection.OpenChannelAsync(new RecordingChannelListener(), TestContext.Current.CancellationToken));
        Assert.True(error.ConnectionLost);
    }

    [Fact]
    public async Task ALossIsToldOnce()
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = true };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        var connection = Connection(fakeConnection, time);
        var listener = new ThrowingChannelListener();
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
        await consumer.HandleBasicDeliverAsync(
            "tag",
            2,
            false,
            string.Empty,
            "key",
            new BasicProperties(),
            new byte[] { 2 },
            TestContext.Current.CancellationToken);
        await consumer.HandleBasicCancelAsync("tag", TestContext.Current.CancellationToken);
        fakeChannel.IsOpen = false;
        await fakeChannel.ShutdownAsync(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND"));

        Assert.Equal(1, listener.DeliveredCount);
        Assert.Equal(1, listener.LostCount);
    }

    [Fact]
    public async Task TheCloseReportNamesAHeldChannelsDisposeThatNeverEnds()
    {
        var time = new ManualTimeProvider(Start);
        var tracker = new SocketTracker();
        ITcpClient socket = tracker.CreateSocket(AddressFamily.InterNetwork);
        var fakeConnection = new FakeConnection { IsOpen = false };
        var abort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abortCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeConnection.CloseAsync = (_, _, _, _, _) =>
        {
            abortCalled.TrySetResult();
            return abort.Task;
        };
        var dispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeConnection.DisposeAsync = () =>
        {
            disposeCalled.TrySetResult();
            return dispose.Task;
        };
        var fakeChannel = new FakeChannel { IsOpen = true };
        var channelDisposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channelDisposeCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeChannel.DisposeAsync = () =>
        {
            channelDisposeCalled.TrySetResult();
            return channelDisposing.Task;
        };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        var connection = Connection(
            fakeConnection,
            time,
            tracker,
            Settings(closeLimit: TimeSpan.FromSeconds(8)));
        await connection.OpenChannelAsync(new RecordingChannelListener(), TestContext.Current.CancellationToken);

        Task<CloseReport> closing = connection.CloseAsync();
        await abortCalled.Task.OrHang("the abort close to start");
        await time.WhenTimersAsync(1).OrHang("the abort timer");
        abort.SetResult();
        await disposeCalled.Task.OrHang("the dispose to start");
        await time.WhenTimersAsync(2).OrHang("the dispose timer");
        dispose.SetResult();
        await channelDisposeCalled.Task.OrHang("the channel dispose to start");
        await time.WhenTimersAsync(3).OrHang("the channel timer");
        Assert.True(IsClosed(socket));
        Assert.False(closing.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(8));
        CloseReport report = await closing.OrHang("the close");
        Assert.True(report.CloseEnded);
        Assert.False(report.DisposeEnded);
        Assert.Equal("the library's dispose", report.NotEnded);
        channelDisposing.SetResult();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheConnectionCloseReturnsAReportWhenTheLibraryCloseAndDisposeThrow(bool faulted)
    {
        var time = new ManualTimeProvider(Start);
        var tracker = new SocketTracker();
        ITcpClient socket = tracker.CreateSocket(AddressFamily.InterNetwork);
        var fakeConnection = new FakeConnection { IsOpen = true };
        if (faulted)
        {
            fakeConnection.CloseAsync = (_, _, _, _, _) =>
                Task.FromException(new InvalidOperationException("the close failed"));
            fakeConnection.DisposeAsync = () =>
                Task.FromException(new InvalidOperationException("the dispose failed"));
        }
        else
        {
            fakeConnection.CloseAsync = (_, _, _, _, _) => throw new InvalidOperationException("the close threw");
            fakeConnection.DisposeAsync = () => throw new InvalidOperationException("the dispose threw");
        }

        var connection = Connection(fakeConnection, time, tracker);
        CloseReport report = await connection.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        Assert.True(IsClosed(socket));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClosedChannelRefusesStepsWithoutReachingTheLibrary(bool cut)
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = true };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        var connection = Connection(fakeConnection, time);
        IBrokerChannel channel = await connection.OpenChannelAsync(
            new RecordingChannelListener(),
            TestContext.Current.CancellationToken);
        if (cut)
            connection.Cut();
        else
            await channel.CloseAsync().OrHang("the channel close");
        int declares = fakeChannel.DeclareCalls;
        int acks = fakeChannel.AckCalls;

        BrokerException declaring = await Assert.ThrowsAsync<BrokerException>(
            () => channel.DeclareQueueAsync(TestContext.Current.CancellationToken));
        BrokerException acking = await Assert.ThrowsAsync<BrokerException>(
            () => channel.AckAsync(1, TestContext.Current.CancellationToken));
        Assert.Contains("the channel was closed", declaring.Message, StringComparison.Ordinal);
        Assert.Contains("the channel was closed", acking.Message, StringComparison.Ordinal);
        Assert.Equal(declares, fakeChannel.DeclareCalls);
        Assert.Equal(acks, fakeChannel.AckCalls);
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("grace")]
    [InlineData("cut")]
    public async Task AfterAChannelEndsNoDeliveryReachesTheListenerAndNoStepReachesTheLibrary(string how)
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = true };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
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
            settings: Settings(closeGrace: TimeSpan.FromSeconds(1), closeLimit: TimeSpan.FromSeconds(8)));
        var listener = new RecordingChannelListener();
        IBrokerChannel channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken);
        await channel.ConsumeAsync("queue", autoAck: false, TestContext.Current.CancellationToken)
            .OrHang("the consume");
        IAsyncBasicConsumer consumer = fakeChannel.Consumer!;
        Task<CloseReport>? closing = null;
        switch (how)
        {
            case "closed":
                await channel.CloseAsync().OrHang("the channel close");
                break;
            case "grace":
                closing = connection.CloseAsync();
                await normalCalled.Task.OrHang("the library's close to start");
                break;
            default:
                connection.Cut();
                break;
        }

        await consumer.HandleBasicDeliverAsync(
            "tag",
            1,
            false,
            string.Empty,
            "key",
            new BasicProperties(),
            new byte[] { 1 },
            TestContext.Current.CancellationToken);
        Assert.Equal(0, listener.DeliveredCount);

        int declares = fakeChannel.DeclareCalls;
        int binds = fakeChannel.BindCalls;
        int qoss = fakeChannel.QosCalls;
        int consumes = fakeChannel.ConsumeCalls;
        int acks = fakeChannel.AckCalls;
        int deletes = fakeChannel.DeleteCalls;
        BrokerException declaring = await Assert.ThrowsAsync<BrokerException>(
            () => channel.DeclareQueueAsync(TestContext.Current.CancellationToken));
        BrokerException binding = await Assert.ThrowsAsync<BrokerException>(
            () => channel.BindQueueAsync("queue", "exchange", "key", TestContext.Current.CancellationToken));
        BrokerException qos = await Assert.ThrowsAsync<BrokerException>(
            () => channel.QosAsync(1, TestContext.Current.CancellationToken));
        BrokerException consuming = await Assert.ThrowsAsync<BrokerException>(
            () => channel.ConsumeAsync("queue", autoAck: false, TestContext.Current.CancellationToken));
        BrokerException acking = await Assert.ThrowsAsync<BrokerException>(
            () => channel.AckAsync(1, TestContext.Current.CancellationToken));
        BrokerException deleting = await Assert.ThrowsAsync<BrokerException>(
            () => channel.DeleteQueueAsync("queue", TestContext.Current.CancellationToken));
        foreach (BrokerException error in new[] { declaring, binding, qos, consuming, acking, deleting })
            Assert.Contains("the channel was closed", error.Message, StringComparison.Ordinal);
        Assert.Equal(declares, fakeChannel.DeclareCalls);
        Assert.Equal(binds, fakeChannel.BindCalls);
        Assert.Equal(qoss, fakeChannel.QosCalls);
        Assert.Equal(consumes, fakeChannel.ConsumeCalls);
        Assert.Equal(acks, fakeChannel.AckCalls);
        Assert.Equal(deletes, fakeChannel.DeleteCalls);

        if (closing is not null)
        {
            normal.SetResult();
            CloseReport report = await closing.OrHang("the close");
            Assert.True(report.AllEnded);
        }
    }

    [Theory]
    [InlineData("connection")]
    [InlineData("channel")]
    public async Task ACallbackFailureIsLoggedMaskedForTheConnectionAndForTheChannel(string which)
    {
        string token = TokenForms.Prefix + "!$&'()*+,;=:@/?#[]";
        var time = new ManualTimeProvider(Start);
        var logger = new RecordingLogger();
        var fakeConnection = new FakeConnection { IsOpen = true };
        var fakeChannel = new FakeChannel { IsOpen = true };
        fakeConnection.CreateChannel = _ => Task.FromResult(fakeChannel.Instance);
        var connection = Connection(fakeConnection, time, logger: logger, token: token);
        if (which == "channel")
        {
            await connection.OpenChannelAsync(new RecordingChannelListener(), TestContext.Current.CancellationToken)
                .OrHang("the channel");
        }

        string context = "AMQChannel(amqp://" + token + "@mq.example.invalid:5671//vhost/1)";
        var failure = new InvalidOperationException(
            "the callback failed for " + token + " and " + Uri.EscapeDataString(token));
        if (which == "connection")
            await fakeConnection.RaiseCallbackExceptionAsync(failure, context);
        else
            await fakeChannel.RaiseCallbackExceptionAsync(failure, context);

        string line = Assert.Single(logger.Lines);
        Assert.Contains(TokenMask.Token, line, StringComparison.Ordinal);
        Assert.Empty(TokenForms.In(line, token));
        Exception logged = Assert.Single(logger.Exceptions);
        foreach (Exception reachable in TokenForms.Reachable(logged))
        {
            Assert.Empty(TokenForms.In(reachable.Message, token));
            Assert.Empty(TokenForms.In(reachable.ToString(), token));
        }
    }

    [Fact]
    public void ACutBeforeASocketClosesTheNextSocketAtOnce()
    {
        var tracker = new SocketTracker();
        tracker.Cut();
        ITcpClient socket = tracker.CreateSocket(AddressFamily.InterNetwork);
        Assert.True(IsClosed(socket));
    }

    [Fact]
    public void TwoSocketsAndTwoCuts()
    {
        var tracker = new SocketTracker();
        ITcpClient first = tracker.CreateSocket(AddressFamily.InterNetwork);
        ITcpClient second = tracker.CreateSocket(AddressFamily.InterNetwork);
        Assert.False(IsClosed(first));
        Assert.False(IsClosed(second));
        tracker.Cut();
        Assert.True(IsClosed(first));
        Assert.True(IsClosed(second));
        tracker.Cut();
        Assert.True(IsClosed(first));
        Assert.True(IsClosed(second));
    }

    [Fact]
    public async Task ASecondCutWaitsForTheResetsOfTheFirstAndSeesThemDone()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int resets = 0;
        var tracker = new SocketTracker(socket =>
        {
            entered.TrySetResult();
            release.Wait();
            socket.Dispose();
            Interlocked.Increment(ref resets);
        });
        tracker.CreateSocket(AddressFamily.InterNetwork);
        var first = new Thread(() => tracker.Cut());
        first.Start();
        int secondEnded = 0;
        int resetsWhenSecondReturned = 0;
        var second = new Thread(() =>
        {
            tracker.Cut();
            resetsWhenSecondReturned = Volatile.Read(ref resets);
            Volatile.Write(ref secondEnded, 1);
        });
        bool secondStarted = false;
        try
        {
            await entered.Task.OrHang("the first reset");
            second.Start();
            secondStarted = true;
            await Wait.UntilAsync(
                () => Volatile.Read(ref secondEnded) == 1 || (second.ThreadState & ThreadState.WaitSleepJoin) != 0,
                "the second cut to wait or to end");
            Assert.Equal(0, Volatile.Read(ref secondEnded));
        }
        finally
        {
            release.Set();
            first.Join();
            if (secondStarted)
                second.Join();
        }

        Assert.Equal(1, Volatile.Read(ref secondEnded));
        Assert.Equal(1, resetsWhenSecondReturned);
        Assert.Equal(1, Volatile.Read(ref resets));
    }

    [Fact]
    public async Task ASocketCreatedDuringACutDoesNotWaitForTheResets()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int resets = 0;
        var tracker = new SocketTracker(socket =>
        {
            if (Interlocked.Increment(ref resets) == 1)
            {
                entered.TrySetResult();
                release.Wait();
            }

            socket.Dispose();
        });
        tracker.CreateSocket(AddressFamily.InterNetwork);
        var first = new Thread(() => tracker.Cut());
        first.Start();
        ITcpClient? created = null;
        var third = new Thread(() => Volatile.Write(
            ref created,
            tracker.CreateSocket(AddressFamily.InterNetwork)));
        bool thirdStarted = false;
        try
        {
            await entered.Task.OrHang("the first reset");
            third.Start();
            thirdStarted = true;
            await Wait.UntilAsync(() => Volatile.Read(ref created) is not null, "the socket made during the cut");
            Assert.True(IsClosed(Volatile.Read(ref created)!));
        }
        finally
        {
            release.Set();
            first.Join();
            if (thirdStarted)
                third.Join();
        }

        Assert.Equal(2, Volatile.Read(ref resets));
    }

    [Fact]
    public async Task AChannelTheBrokerShutBeforeTheOpenReturnedIsToldLostOnce()
    {
        var time = new ManualTimeProvider(Start);
        var fakeConnection = new FakeConnection { IsOpen = true };
        var reason = new ShutdownEventArgs(
            ShutdownInitiator.Peer,
            403,
            "ACCESS_REFUSED - access to queue 'amq.gen-1' refused");
        fakeConnection.CreateChannel = _ => Task.FromResult(ShutChannelProxy.Create(reason));
        var connection = Connection(fakeConnection, time);
        var listener = new RecordingChannelListener();

        IBrokerChannel channel = await connection.OpenChannelAsync(listener, TestContext.Current.CancellationToken);
        Assert.Equal(1, listener.LostCount);
        Assert.NotNull(listener.LastFailure);
        Assert.Equal(Failure.Refused, listener.LastFailure!.Kind);
        Assert.Equal(403, listener.LastFailure.ReplyCode);
        Assert.Contains("ACCESS_REFUSED", listener.LastFailure.Reason, StringComparison.Ordinal);

        await channel.CloseAsync().OrHang("the close of the lost channel");
        Assert.Equal(1, listener.LostCount);
    }

    private static AmqpSettings Settings(
        string token = Token,
        TimeSpan? stepLimit = null,
        TimeSpan? closeGrace = null,
        TimeSpan? closeLimit = null) =>
        new(
            "mq.example.invalid",
            5671,
            token,
            "broker-port-test",
            null,
            TimeSpan.FromSeconds(10),
            stepLimit ?? TimeSpan.FromSeconds(1),
            1 << 20,
            200,
            closeGrace ?? TimeSpan.FromSeconds(1),
            closeLimit ?? TimeSpan.FromSeconds(8));

    private static RabbitBrokerConnection Connection(
        FakeConnection fake,
        TimeProvider time,
        SocketTracker? tracker = null,
        AmqpSettings? settings = null,
        IConnectionListener? listener = null,
        ILogger? logger = null,
        string token = Token)
    {
        var mask = new TokenMask(token);
        return new RabbitBrokerConnection(
            fake.Instance,
            tracker ?? new SocketTracker(),
            settings ?? Settings(token),
            mask,
            time,
            listener ?? new NoConnectionListener(),
            new BrokerCallbackHandler(logger ?? NullLogger.Instance, mask));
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
        private BrokerFailure? _lastFailure;

        internal int LostCount => Volatile.Read(ref _lostCount);

        internal int DeliveredCount => Volatile.Read(ref _deliveredCount);

        internal BrokerFailure? LastFailure => Volatile.Read(ref _lastFailure);

        public void Lost(BrokerFailure failure, bool connectionLost)
        {
            Volatile.Write(ref _lastFailure, failure);
            Interlocked.Increment(ref _lostCount);
        }

        public void Delivered(in BrokerDelivery delivery) => Interlocked.Increment(ref _deliveredCount);
    }

    private sealed class ThrowingChannelListener : IChannelListener
    {
        private int _lostCount;
        private int _deliveredCount;
        private BrokerFailure? _lastFailure;

        internal int LostCount => Volatile.Read(ref _lostCount);

        internal int DeliveredCount => Volatile.Read(ref _deliveredCount);

        internal BrokerFailure? LastFailure => Volatile.Read(ref _lastFailure);

        public void Lost(BrokerFailure failure, bool connectionLost)
        {
            Volatile.Write(ref _lastFailure, failure);
            Interlocked.Increment(ref _lostCount);
        }

        public void Delivered(in BrokerDelivery delivery)
        {
            Interlocked.Increment(ref _deliveredCount);
            throw new InvalidOperationException("the listener failed");
        }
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

        public void Lost(BrokerFailure failure, bool connectionLost) => Interlocked.Increment(ref _lostCount);

        public void Delivered(in BrokerDelivery delivery)
        {
            _entered.TrySetResult();
            _release.Wait(CancellationToken.None);
            throw new InvalidOperationException("the listener failed");
        }

        public void Dispose() => _release.Dispose();
    }
}
