using System.Net;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

/// <summary>Permits, status and dispose when two things happen to a call at once, and with an HTTP layer that misbehaves.</summary>
public class RestTransportRaceTests
{
    private const string Path = "/users/whoami";

    private static readonly DateTimeOffset Start = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);

    // Exactly the capacity of the pool, with the old exchanges still running.
    [Theory]
    [InlineData((int)Pool.Producer, 2)]
    [InlineData((int)Pool.Recovery, 2)]
    [InlineData((int)Pool.Catalog, 2)]
    [InlineData((int)Pool.Data, 3)]
    public async Task EveryPermitComesBackFromExchangesThatNeverEnd(int poolNumber, int size)
    {
        var pool = (Pool)poolNumber;
        var release = Signal();
        using var entered = new SemaphoreSlim(0);
        var handler = new StubHandler(async (_, _) =>
        {
            entered.Release();
            await release.Task;
            return Ok("late");
        });
        using var transport = New(handler, concurrency: 3);
        try
        {
            for (var round = 0; round < 3; round++)
            {
                var sources = Enumerable.Range(0, size).Select(_ => new CancellationTokenSource()).ToList();
                var calls = sources.Select(source => CancellableCall(transport, pool, Path, source.Token)).ToList();
                for (var i = 0; i < size; i++)
                    await entered.WaitAsync(TestContext.Current.CancellationToken).OrHang("all calls in flight at once");
                Assert.Equal(0, transport.FreePermits(pool));

                var next = Call(transport, pool);
                Assert.False(next.IsCompleted);
                await sources[0].CancelAsync();
                await entered.WaitAsync(TestContext.Current.CancellationToken).OrHang("the next call to be sent");

                foreach (var source in sources.Skip(1))
                    await source.CancelAsync();
                foreach (var call in calls)
                    Assert.Equal(RestEnd.Cancelled, (await call.OrHang("a cancelled call")).End);
                Assert.Equal(size - 1, transport.FreePermits(pool));
                sources.ForEach(source => source.Dispose());

                // The one still in flight keeps its permit until it is answered, or the transport is closed.
                if (round < 2)
                {
                    release.TrySetResult();
                    await next.OrHang("the next call");
                    release = Signal();
                    Assert.Equal(size, transport.FreePermits(pool));
                }
                else
                {
                    transport.Dispose();
                    Assert.Equal(RestEnd.Closed, (await next.OrHang("the next call")).End);
                    Assert.Equal(size, transport.FreePermits(pool));
                }
            }
        }
        finally
        {
            release.TrySetResult();
        }
    }

    // A waiter cancelled at the moment a permit is released.
    [Fact]
    public async Task CancellingAWaiterWhileAPermitIsHandedOverLosesNoPermit()
    {
        var answers = new Dictionary<string, TaskCompletionSource<HttpResponseMessage>>();
        var gate = new object();
        TaskCompletionSource<HttpResponseMessage> Answer(string path)
        {
            lock (gate)
            {
                if (!answers.TryGetValue(path, out var source))
                    answers[path] = source = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return source;
            }
        }

        var handler = new StubHandler((request, token) =>
            Answer(request.RequestUri!.AbsolutePath).Task.WaitAsync(token));
        using var transport = New(handler);
        for (var i = 0; i < 500; i++)
        {
            using var cancellation = new CancellationTokenSource();
            var first = Call(transport, Pool.Producer, $"/a{i}");
            var second = Call(transport, Pool.Producer, $"/b{i}");
            var waiter = CancellableCall(transport, Pool.Producer, $"/w{i}", cancellation.Token);
            var behind = Call(transport, Pool.Producer, $"/n{i}");

            await Task.WhenAll(
                Task.Run(() => Answer($"/v1/a{i}").TrySetResult(Ok("a")), TestContext.Current.CancellationToken),
                Task.Run(cancellation.Cancel, TestContext.Current.CancellationToken));
            Answer($"/v1/w{i}").TrySetResult(Ok("w"));
            Answer($"/v1/n{i}").TrySetResult(Ok("n"));
            Answer($"/v1/b{i}").TrySetResult(Ok("b"));

            await Task.WhenAll(first, second, waiter, behind).OrHang($"round {i}");
            Assert.Equal(2, transport.FreePermits(Pool.Producer));
        }
    }

    // Dispose racing with the start of calls, the permit hand-over and the end of exchanges.
    [Fact]
    public async Task DisposeRacingWithCallsEndsEveryCallAndKeepsEveryPermit()
    {
        for (var i = 0; i < 500; i++)
        {
            var release = Signal();
            var handler = new StubHandler(async (_, token) =>
            {
                await release.Task.WaitAsync(token);
                return Ok("x");
            });
            var transport = New(handler);
            var go = Signal();
            var calls = new Task<RestResult>[5];
            var starters = Enumerable.Range(0, calls.Length)
                .Select(n => Task.Run(
                    async () =>
                    {
                        await go.Task;
                        calls[n] = Call(transport, Pool.Producer);
                    },
                    TestContext.Current.CancellationToken))
                .ToList();
            var ender = Task.Run(
                async () =>
                {
                    await go.Task;
                    if (i % 2 == 0)
                        release.TrySetResult();
                    transport.Dispose();
                    release.TrySetResult();
                },
                TestContext.Current.CancellationToken);
            go.TrySetResult();
            await Task.WhenAll(starters.Append(ender)).OrHang("the starters");
            var results = await Task.WhenAll(calls).OrHang($"round {i}");

            Assert.All(results, result =>
            {
                Assert.True(result.End is RestEnd.Answered or RestEnd.Closed, result.ToString());
                if (result.End == RestEnd.Answered)
                    Assert.True(result.Succeeded, result.ToString());
            });
            Assert.Equal(2, transport.FreePermits(Pool.Producer));
        }
    }

    // Once the headers are held, a cancel racing with the end of the body never loses the status.
    [Fact]
    public async Task CancelRacingWithTheEndOfTheBodyKeepsTheStatus()
    {
        for (var i = 0; i < 500; i++)
        {
            var reading = Signal();
            var end = Signal();
            var handler = new StubHandler((_, _) => Task.FromResult(Streaming(new ScriptStream(async (_, token) =>
            {
                reading.TrySetResult();
                await end.Task.WaitAsync(token);
                return 0;
            }))));
            using var transport = New(handler);
            using var cancellation = new CancellationTokenSource();
            var call = CancellableCall(transport, Pool.Producer, Path, cancellation.Token);
            await reading.Task.OrHang("the body read");

            await Task.WhenAll(
                Task.Run(() => end.TrySetResult(), TestContext.Current.CancellationToken),
                Task.Run(cancellation.Cancel, TestContext.Current.CancellationToken));
            var result = await call.OrHang($"round {i}");

            Assert.Equal(200, result.Status);
            Assert.NotNull(result.Headers);
            Assert.True(result.Succeeded ? result.End == RestEnd.Answered : result.End == RestEnd.Cancelled, result.ToString());
            Assert.Equal(2, transport.FreePermits(Pool.Producer));
        }
    }

    // Not SocketsHttpHandler: a content that throws on dispose.
    [Fact]
    public async Task AContentThatThrowsOnDisposeDoesNotMakeTheCallThrow()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ThrowingDisposeContent() }));
        var clock = new TimerCountingClock(Start);
        using var transport = New(handler, clock);

        var call = Call(transport, Pool.Producer);
        for (var i = 1; i <= 2; i++)
        {
            var pause = await clock.WaitForTimerAsync(i).OrHang("the pause");
            clock.Advance(pause);
        }

        var result = await call.OrHang("the call");

        Assert.Equal(200, result.Status);
    }

    // Not SocketsHttpHandler: an HTTP layer whose cancellation callback throws.
    [Fact]
    public async Task ACancellationCallbackThatThrowsDoesNotKeepDisposeFromTheHandler()
    {
        var entered = Signal();
        var handler = new ThrowingCallbackHandler(entered);
        var transport = New(handler);
        var call = Call(transport, Pool.Producer);
        await entered.Task.OrHang("the send");

        _ = Record.Exception(transport.Dispose);

        await call.OrHang("the call");
        Assert.True(handler.WasDisposed, "the handler is disposed with the transport");
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static RestTransport New(
        HttpMessageHandler handler,
        TimeProvider? time = null,
        int concurrency = 16,
        int maxBytes = RestTransport.MaxBytes,
        int maxErrorBytes = RestTransport.MaxErrorBytes) =>
        RestTestSupport.TransportWith(
            RestTestSupport.Settings("api.invalid", restConcurrencyLimit: concurrency),
            handler,
            time ?? new FakeTimeProvider(Start),
            maxBytes,
            maxErrorBytes);

    private static Task<RestResult> Call(RestTransport transport, Pool pool, string path = Path) =>
        CancellableCall(transport, pool, path, CancellationToken.None);

    private static Task<RestResult> CancellableCall(
        RestTransport transport,
        Pool pool,
        string path,
        CancellationToken cancellation) =>
        transport.CallAsync(HttpMethod.Get, pool, path, true, true, cancellation);

    private static HttpResponseMessage Ok(string body) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes(body)) };

    private static HttpResponseMessage Streaming(Stream stream) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(stream) };

    private sealed class ScriptStream : Stream
    {
        private readonly Func<Memory<byte>, CancellationToken, Task<int>> _read;

        internal ScriptStream(Func<Memory<byte>, CancellationToken, Task<int>> read) => _read = read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(_read(buffer, cancellationToken));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ThrowingDisposeContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
                throw new InvalidOperationException("dispose failed");
        }
    }

    private sealed class ThrowingCallbackHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _entered;

        internal ThrowingCallbackHandler(TaskCompletionSource entered) => _entered = entered;

        internal bool WasDisposed { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var never = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Kept registered: the layer ignores the cancellation apart from this callback.
            _ = cancellationToken.Register(() => throw new InvalidOperationException("callback"));
            _entered.TrySetResult();
            return await never.Task.ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }
}
