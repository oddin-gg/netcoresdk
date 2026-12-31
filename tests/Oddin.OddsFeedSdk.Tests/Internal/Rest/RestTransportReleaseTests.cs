using System.Runtime.CompilerServices;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

/// <summary>A disposed transport is let go: nothing a call or an abandoned attempt keeps leads back to it.</summary>
public class RestTransportReleaseTests
{
    [Fact]
    public async Task ATransportThatMadeACallIsCollectedOnceItIsDisposed()
    {
        await using var api = await FakeRestServer.StartAsync();
        var weak = CallAndDispose(api);

        AssertCollected(weak);
    }

    [Fact]
    public void ATransportWithAnAbandonedCallIsCollectedOnceItIsDisposed()
    {
        var handler = new HangingHandler();
        try
        {
            var weak = AbandonAndDispose(handler);

            AssertCollected(weak);
        }
        finally
        {
            handler.Release();
        }
    }

#pragma warning disable VSTHRD002 // The helper must not keep the transport in an async state machine while the test checks it can be collected.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CallAndDispose(FakeRestServer api)
    {
        var transport = RestTestSupport.Transport(RestTestSupport.Settings(api.ApiHost));
        var result = transport.CallAsync(HttpMethod.Get, Pool.Catalog, "/users/whoami", true, true, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
        Assert.True(result.Succeeded);
        transport.Dispose();
        return new WeakReference(transport);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference AbandonAndDispose(HangingHandler handler)
    {
        var transport = RestTestSupport.TransportWith(RestTestSupport.Settings("api.invalid"), handler);
        using var cancellation = new CancellationTokenSource();
        var call = transport.CallAsync(HttpMethod.Get, Pool.Catalog, "/users/whoami", true, true, cancellation.Token);
        handler.Entered.Task.GetAwaiter().GetResult();
        cancellation.Cancel();
        var result = call.GetAwaiter().GetResult();
        Assert.Equal(RestEnd.Cancelled, result.End);
        transport.Dispose();
        return new WeakReference(transport);
    }
#pragma warning restore VSTHRD002

    private static void AssertCollected(WeakReference weak)
    {
        for (var i = 0; i < 50 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.False(weak.IsAlive, "the disposed transport is collected");
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource<HttpResponseMessage> _never =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            return _never.Task;
        }

        internal void Release() => _never.TrySetException(new IOException("released"));
    }
}
