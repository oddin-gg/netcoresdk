using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

public class RunningClockTest
{
    [Fact]
    public async Task ATimerFiresWithoutAnybodyAdvancing()
    {
        await using var clock = new RunningClock();
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timer = clock.CreateTimer(
            _ => fired.TrySetResult(),
            state: null,
            dueTime: TimeSpan.FromMilliseconds(50),
            period: Timeout.InfiniteTimeSpan);

        await fired.Task.OrHang("the timer");
    }

    [Fact]
    public async Task ATimerInOneDayFiresAtOnceAfterAdvanceOfOneDay()
    {
        await using var clock = new RunningClock();
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timer = clock.CreateTimer(
            _ => fired.TrySetResult(),
            state: null,
            dueTime: TimeSpan.FromDays(1),
            period: Timeout.InfiniteTimeSpan);

        Assert.False(fired.Task.IsCompleted);

        clock.Advance(TimeSpan.FromDays(1));

        await fired.Task.OrHang("the timer after one day");
    }

    [Fact]
    public async Task AfterDisposeTheTimeStandsStill()
    {
        var clock = new RunningClock();
        await clock.DisposeAsync();
        var stopped = clock.GetUtcNow();

        await using var real = new RunningClock();
        var waited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timer = real.CreateTimer(
            _ => waited.TrySetResult(),
            state: null,
            dueTime: TimeSpan.FromMilliseconds(100),
            period: Timeout.InfiniteTimeSpan);
        await waited.Task.OrHang("the real time to pass");

        Assert.Equal(stopped, clock.GetUtcNow());
    }
}
