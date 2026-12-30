using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Fakes;

public class HangGuardTest
{
    [Fact]
    public async Task AFinishedTaskPassesThrough()
    {
        await Task.CompletedTask.OrHang("the finished task");
    }

    [Fact]
    public async Task AFailedTaskPassesItsOwnException()
    {
        var failed = Task.FromException(new InvalidOperationException("boom"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => failed.OrHang("the failed task"));
        Assert.Equal("boom", error.Message);

        var timedOut = Task.FromException(new TimeoutException("its own timeout"));
        var own = await Assert.ThrowsAsync<TimeoutException>(() => timedOut.OrHang("the timed out task"));
        Assert.Equal("its own timeout", own.Message);
    }

    [Fact]
    public async Task AResultPassesThrough()
    {
        Assert.Equal(7, await Task.FromResult(7).OrHang("the result"));
    }

    [Fact]
    public async Task AHangingTaskTimesOutWithWhatWasWaitedFor()
    {
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var error = await Assert.ThrowsAsync<TimeoutException>(
            () => never.Task.OrHang("the answer", TimeSpan.FromMilliseconds(20)));

        Assert.Contains("the answer", error.Message);
    }

    [Fact]
    public async Task AHangingResultTimesOutWithWhatWasWaitedFor()
    {
        var never = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var error = await Assert.ThrowsAsync<TimeoutException>(
            () => never.Task.OrHang("the answer", TimeSpan.FromMilliseconds(20)));
        Assert.Contains("the answer", error.Message);

        var timedOut = Task.FromException<int>(new TimeoutException("its own timeout"));
        var own = await Assert.ThrowsAsync<TimeoutException>(() => timedOut.OrHang("the timed out task"));
        Assert.Equal("its own timeout", own.Message);
    }
}
