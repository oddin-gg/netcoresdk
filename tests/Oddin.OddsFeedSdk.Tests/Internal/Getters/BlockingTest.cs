using System.Threading.Tasks.Sources;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Getters;

/// <summary>The synchronous wait on a getter's asynchronous core.</summary>
public sealed class BlockingTest
{
    [Fact]
    public async Task TheCoresOwnExceptionIsThrownAndNotAnAggregateException()
    {
        var expected = new InvalidOperationException("failed");
        var thrown = Assert.Throws<InvalidOperationException>(
            () => Blocking.Wait(ValueTask.FromException<int>(expected)));
        Assert.Same(expected, thrown);

        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiter = Task.Run(() =>
        {
            started.TrySetResult();
            return Blocking.Wait(new ValueTask<int>(completion.Task));
        });
        await started.Task.OrHang("the waiter started");
        completion.SetException(expected);
        var later = await Assert.ThrowsAsync<InvalidOperationException>(() => waiter.OrHang("the wait"));
        Assert.Same(expected, later);
    }

    [Fact]
    public void ACompletedCoreIsNotWaitedFor()
    {
        var source = new CompletedSource();
        Assert.Equal(42, Blocking.Wait(new ValueTask<int>(source, 0)));
        Assert.Equal(0, source.OnCompletedCalls);
        Assert.Equal(1, source.GetResultCalls);
        Assert.Equal(7, Blocking.Wait(new ValueTask<int>(7)));
    }

    [Fact]
    public async Task AnIncompleteSourceCoreIsWaitedFor()
    {
        var source = new ManualStringSource();
        var waiter = Task.Run(() => Blocking.Wait(source.ValueTask));
        await source.Awaited.OrHang("the core awaited");
        source.SetResult("value");
        Assert.Equal("value", await waiter.OrHang("the wait"));
    }

    private sealed class CompletedSource : IValueTaskSource<int>
    {
        internal int OnCompletedCalls { get; private set; }

        internal int GetResultCalls { get; private set; }

        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Succeeded;

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            OnCompletedCalls++;
            throw new InvalidOperationException("a completed core was waited for");
        }

        public int GetResult(short token)
        {
            GetResultCalls++;
            return 42;
        }
    }
}
