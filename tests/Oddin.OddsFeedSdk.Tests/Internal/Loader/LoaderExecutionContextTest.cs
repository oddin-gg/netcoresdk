using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;
using static Oddin.OddsFeedSdk.Tests.Internal.Loader.LoaderTestSupport;

namespace Oddin.OddsFeedSdk.Tests.Internal.Loader;

/// <summary>The first caller's execution context does not flow into the fetch, and stays the caller's.</summary>
public class LoaderExecutionContextTest
{
    [Fact]
    public async Task TheFirstCallersExecutionContextDoesNotFlowIntoTheFetch()
    {
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var ambient = new AsyncLocal<string?>();
        var seenInFetch = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new Loader<string, string>(
            "match",
            async (key, _) =>
            {
                seenInFetch.TrySetResult(ambient.Value);
                ambient.Value = "set by the fetch";
                started.TrySetResult();
                await release.Task;
                return "value of " + key;
            },
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(200),
            clock);
        var joins = CountJoins(loader);
        try
        {
            ambient.Value = "the first caller's";
            var first = loader.LoadAsync("m1", cancellation: TestContext.Current.CancellationToken);
            await joins.WaitAsync(1).OrHang("the join");
            await started.Task.OrHang("the fetch started");
            Assert.Null(await seenInFetch.Task.OrHang("the fetch's look"));
            Assert.Equal("the first caller's", ambient.Value);
            release.TrySetResult();
            Assert.Equal("value of m1", await first.OrHang("the first caller"));
            Assert.Equal("the first caller's", ambient.Value);
        }
        finally
        {
            release.TrySetResult();
        }
    }
}
