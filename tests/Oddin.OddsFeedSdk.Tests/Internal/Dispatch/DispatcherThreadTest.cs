using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// The dispatcher thread's wait for its end: at once when there is nothing to wait for, by the feed's
/// monotonic clock otherwise, with one warning at the deadline and no timer left behind.
/// </summary>
public class DispatcherThreadTest
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly ManualTimeProvider _time = new(Start);
    private readonly FeedClock _clock;
    private readonly RecordingLogger _logger = new();

    public DispatcherThreadTest() => _clock = FeedClock.Of(_time);

    [Fact]
    public async Task AwaitStopReturnsTrueAtOnceWhenTheThreadWasNeverStarted()
    {
        var thread = new DispatcherThread("test-dispatcher", () => { }, _clock, _logger);
        Assert.True(await thread.AwaitStop(_clock.MonoMillis() + 5_000, Thread.CurrentThread).OrHang("the wait"));
        Assert.False(thread.Ended.IsCompleted);
        Assert.Equal(0, _time.PendingTimers);
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task AwaitStopReturnsTrueAtOnceWhenTheThreadHasEnded()
    {
        var thread = new DispatcherThread("test-dispatcher", () => { }, _clock, _logger);
        thread.Start();
        await thread.Ended.OrHang("the thread ended");
        Assert.True(await thread.AwaitStop(_clock.MonoMillis() + 5_000, Thread.CurrentThread).OrHang("the wait"));
        Assert.Equal(0, _time.PendingTimers);
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task AwaitStopReturnsTrueAtOnceOnTheThreadItself()
    {
        DispatcherThread? self = null;
        bool result = false;
        self = new DispatcherThread(
            "test-dispatcher",
#pragma warning disable VSTHRD002 // The thread waits for its own end, which returns at once without awaiting anything.
            () => result = self!.AwaitStop(0, Thread.CurrentThread).GetAwaiter().GetResult(),
#pragma warning restore VSTHRD002
            _clock,
            _logger);
        self.Start();
        await self.Ended.OrHang("the thread ended");
        Assert.True(result);
        Assert.Equal(0, _time.PendingTimers);
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task AwaitStopReturnsTrueAtOnceWhenTheCallerIsTheThreadItselfAndThatThreadIsHeld()
    {
        using var release = new ManualResetEventSlim(false);
        var thread = new DispatcherThread(
            "test-dispatcher",
            () => release.Wait(TestContext.Current.CancellationToken),
            _clock,
            _logger);
        thread.Start();
        try
        {
            Task<bool> waiting = thread.AwaitStop(_clock.MonoMillis() + 5_000, thread.Thread);
            Assert.True(await waiting.OrHang("the wait"));
            Assert.Equal(0, _time.PendingTimers);
            Assert.Empty(_logger.Lines);
        }
        finally
        {
            release.Set();
        }

        await thread.Ended.OrHang("the thread ended");
    }

    [Fact]
    public void TheThreadHasItsNameAndIsABackgroundThread()
    {
        var thread = new DispatcherThread("test-dispatcher", () => { }, _clock, _logger);
        Assert.Equal("test-dispatcher", thread.Thread.Name);
        Assert.True(thread.Thread.IsBackground);
    }

    [Fact]
    public async Task AwaitStopReturnsFalseAtTheDeadlineWithOneWarningAndNoTimerLeft()
    {
        using var release = new ManualResetEventSlim(false);
        var thread = new DispatcherThread(
            "test-dispatcher",
            () => release.Wait(TestContext.Current.CancellationToken),
            _clock,
            _logger);
        thread.Start();
        Task<bool> waiting = thread.AwaitStop(_clock.MonoMillis() + 5_000, Thread.CurrentThread);
        await _time.WhenTimersAsync(1).OrHang("the deadline timer");
        _time.Advance(TimeSpan.FromMilliseconds(5_000));
        bool result = await waiting.OrHang("the deadline");
        Assert.False(result);
        await _time.WhenNoTimersAsync().OrHang("no timer is left");
        Assert.Equal(["The test-dispatcher thread did not stop in time"], _logger.Lines);
        Assert.Equal([LogLevel.Warning], _logger.Levels);
        release.Set();
        await thread.Ended.OrHang("the thread ended");
    }

    [Fact]
    public async Task AwaitStopReturnsTrueWhenTheThreadEndsJustBeforeTheDeadlineAndLeavesNoTimer()
    {
        using var release = new ManualResetEventSlim(false);
        var thread = new DispatcherThread(
            "test-dispatcher",
            () => release.Wait(TestContext.Current.CancellationToken),
            _clock,
            _logger);
        thread.Start();
        Task<bool> waiting = thread.AwaitStop(_clock.MonoMillis() + 5_000, Thread.CurrentThread);
        await _time.WhenTimersAsync(1).OrHang("the deadline timer");
        _time.Advance(TimeSpan.FromMilliseconds(4_999));
        release.Set();
        await thread.Ended.OrHang("the thread ended");
        Assert.True(await waiting.OrHang("the wait"));
        await _time.WhenNoTimersAsync().OrHang("the end of the deadline timer");
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task AwaitStopReturnsTrueWhenTheThreadHasEndedAndTheDeadlineHasPassed()
    {
        var thread = new DispatcherThread("test-dispatcher", () => { }, _clock, _logger);
        thread.Start();
        await thread.Ended.OrHang("the thread ended");
        Assert.True(await thread.AwaitStop(_clock.MonoMillis() - 1, Thread.CurrentThread).OrHang("the wait"));
        Assert.Equal(0, _time.PendingTimers);
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task StartingTheThreadTwiceThrows()
    {
        var thread = new DispatcherThread("test-dispatcher", () => { }, _clock, _logger);
        thread.Start();
        Assert.Throws<InvalidOperationException>(() => thread.Start());
        await thread.Ended.OrHang("the thread ended");
    }

    [Fact]
    public async Task AnExceptionFromTheLoopEndsTheThreadAndIsLoggedWithoutEscaping()
    {
        var thread = new DispatcherThread(
            "test-dispatcher",
            () => throw new InvalidOperationException("the loop failed"),
            _clock,
            _logger);
        thread.Start();
        await thread.Ended.OrHang("the thread ended");
        Assert.True(await thread.AwaitStop(_clock.MonoMillis(), Thread.CurrentThread).OrHang("the wait"));
        Assert.Equal(["The test-dispatcher thread failed; the dispatcher ended"], _logger.Lines);
        Assert.Equal([LogLevel.Error], _logger.Levels);
    }
}
