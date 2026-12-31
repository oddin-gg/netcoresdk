using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

internal static class RestTestSupport
{
    internal const string Token = "token";

    internal static FeedSettings Settings(
        string apiHost,
        TimeSpan? timeout = null,
        bool useApiSsl = true,
        int restConcurrencyLimit = 16,
        string accessToken = Token,
        int? nodeId = 7,
        bool apiCallLogging = false)
    {
        return new FeedSettings(
            accessToken,
            CultureInfo.GetCultureInfo("en"),
            ExceptionHandlingStrategy.THROW,
            "mq.invalid",
            apiHost,
            5671,
            true,
            useApiSsl,
            nodeId,
            timeout ?? TimeSpan.FromSeconds(30),
            20,
            360,
            null,
            null,
            new FeedOptions { RestConcurrencyLimit = restConcurrencyLimit, ApiCallLogging = apiCallLogging });
    }

    internal static RestTransport Transport(
        FeedSettings settings,
        TimeProvider? time = null,
        int maxBytes = RestTransport.MaxBytes,
        int maxErrorBytes = RestTransport.MaxErrorBytes,
        ILoggerFactory? loggerFactory = null)
    {
        return new RestTransport(
            settings,
            FeedClock.Following(time ?? new FakeTimeProvider()),
            loggerFactory ?? NullLoggerFactory.Instance,
            handler =>
            {
                handler.UseProxy = false;
                handler.SslOptions = new SslClientAuthenticationOptions
                {
                    CertificateChainPolicy = TestCertificates.CreateChainPolicy(),
                };
            },
            maxBytes,
            maxErrorBytes);
    }

    internal static RestTransport Transport(
        FeedSettings settings,
        FeedClock clock,
        ILoggerFactory? loggerFactory = null,
        int maxBytes = RestTransport.MaxBytes,
        int maxErrorBytes = RestTransport.MaxErrorBytes)
    {
        return new RestTransport(
            settings,
            clock,
            loggerFactory ?? NullLoggerFactory.Instance,
            handler =>
            {
                handler.UseProxy = false;
                handler.SslOptions = new SslClientAuthenticationOptions
                {
                    CertificateChainPolicy = TestCertificates.CreateChainPolicy(),
                };
            },
            maxBytes,
            maxErrorBytes);
    }

    internal static RestTransport TransportWith(
        FeedSettings settings,
        HttpMessageHandler handler,
        TimeProvider? time = null,
        int maxBytes = RestTransport.MaxBytes,
        int maxErrorBytes = RestTransport.MaxErrorBytes,
        ILoggerFactory? loggerFactory = null)
    {
        return new RestTransport(
            settings,
            FeedClock.Following(time ?? new FakeTimeProvider()),
            loggerFactory ?? NullLoggerFactory.Instance,
            handler,
            maxBytes,
            maxErrorBytes);
    }

    internal static RestTransport TransportWith(
        FeedSettings settings,
        HttpMessageHandler handler,
        FeedClock clock,
        ILoggerFactory? loggerFactory = null,
        int maxBytes = RestTransport.MaxBytes,
        int maxErrorBytes = RestTransport.MaxErrorBytes)
    {
        return new RestTransport(
            settings,
            clock,
            loggerFactory ?? NullLoggerFactory.Instance,
            handler,
            maxBytes,
            maxErrorBytes);
    }

    /// <summary>The transport with the TLS settings production builds: the machine's trust store decides on the server.</summary>
    internal static RestTransport TransportWithProductionTls(
        FeedSettings settings,
        TimeProvider? time = null)
    {
        return new RestTransport(
            settings,
            FeedClock.Following(time ?? new FakeTimeProvider()),
            NullLoggerFactory.Instance,
            static handler => handler.UseProxy = false);
    }

    internal static SocketsHttpHandler FakeHandler()
    {
        return new SocketsHttpHandler
        {
            UseProxy = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = TestCertificates.CreateChainPolicy(),
            },
        };
    }

    internal static string Route(string path) => "/v1" + path;
}

/// <summary>Signals when the transport starts to read the body of an answer: by then it holds the status.</summary>
internal sealed class SignalingHandler : DelegatingHandler
{
    private readonly object _lock = new();
    private readonly List<(int Count, TaskCompletionSource Signal)> _waiters = new();
    private int _bodyReads;

    internal SignalingHandler(SocketsHttpHandler inner)
        : base(inner)
    {
    }

    internal Task WaitForBodyReadsAsync(int count)
    {
        lock (_lock)
        {
            if (_bodyReads >= count)
                return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((count, signal));
            return signal.Task;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.Content = new SignalingContent(response.Content, BodyReadStarts);
        return response;
    }

    private void BodyReadStarts()
    {
        List<TaskCompletionSource>? ready = null;
        lock (_lock)
        {
            _bodyReads++;
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Count <= _bodyReads)
                {
                    ready ??= new List<TaskCompletionSource>();
                    ready.Add(_waiters[i].Signal);
                    _waiters.RemoveAt(i);
                }
            }
        }

        if (ready is not null)
        {
            foreach (var signal in ready)
                signal.TrySetResult();
        }
    }

    private sealed class SignalingContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly Action _readStarts;

        internal SignalingContent(HttpContent inner, Action readStarts)
        {
            _inner = inner;
            _readStarts = readStarts;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            _inner.CopyToAsync(stream, context);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            _readStarts();
            return _inner.ReadAsStreamAsync();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}

/// <summary>A clock whose timers never fire, so a test can move the clock past a deadline without cancelling its token.</summary>
internal sealed class SilentTimeProvider : TimeProvider
{
    private readonly DateTimeOffset _start;
    private long _elapsed;
    private long _wallStep;
    private int _timestamps;

    internal SilentTimeProvider(DateTimeOffset start) => _start = start;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    internal TimeSpan? DueTime { get; private set; }

    /// <summary>Runs on each read of the monotonic clock with the number of the read, starting at 1.</summary>
    internal Action<int>? OnTimestamp { get; set; }

    public override long GetTimestamp()
    {
        var read = Interlocked.Increment(ref _timestamps);
        OnTimestamp?.Invoke(read);
        return Volatile.Read(ref _elapsed);
    }

    public override DateTimeOffset GetUtcNow() =>
        _start.AddTicks(Volatile.Read(ref _elapsed) + Volatile.Read(ref _wallStep));

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        DueTime = dueTime;
        return new SilentTimer();
    }

    internal void Advance(TimeSpan by) => Interlocked.Add(ref _elapsed, by.Ticks);

    /// <summary>Sets the wall clock forward or back, as a correction of the computer's time does.</summary>
    internal void StepWallClock(TimeSpan by) => Interlocked.Add(ref _wallStep, by.Ticks);

    private sealed class SilentTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>A fake clock that counts the timers nobody has disposed and signals when one is created.</summary>
internal sealed class TimerCountingClock : FakeTimeProvider
{
    private readonly object _lock = new();
    private readonly List<TimeSpan> _dueTimes = new();
    private readonly List<(int Index, TaskCompletionSource<TimeSpan> Signal)> _waiters = new();
    private int _live;

    internal TimerCountingClock(DateTimeOffset start)
        : base(start)
    {
    }

    internal int LiveTimers => Volatile.Read(ref _live);

    /// <summary>The due time of the timer with this 0-based index, once it has been created.</summary>
    internal Task<TimeSpan> WaitForTimerAsync(int index)
    {
        lock (_lock)
        {
            if (_dueTimes.Count > index)
                return Task.FromResult(_dueTimes[index]);
            var signal = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((index, signal));
            return signal.Task;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Interlocked.Increment(ref _live);
        // The timer has to run before a test hears of it, or the test moves the clock too early.
        var timer = new CountedTimer(this, base.CreateTimer(callback, state, dueTime, period));
        lock (_lock)
        {
            _dueTimes.Add(dueTime);
            var count = _dueTimes.Count;
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Index < count)
                {
                    _waiters[i].Signal.TrySetResult(_dueTimes[_waiters[i].Index]);
                    _waiters.RemoveAt(i);
                }
            }
        }

        return timer;
    }

    private sealed class CountedTimer : ITimer
    {
        private readonly TimerCountingClock _clock;
        private readonly ITimer _inner;
        private int _disposed;

        internal CountedTimer(TimerCountingClock clock, ITimer inner)
        {
            _clock = clock;
            _inner = inner;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => _inner.Change(dueTime, period);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Interlocked.Decrement(ref _clock._live);
            _inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Content that signals when the response disposes it.</summary>
internal sealed class DisposingContent : HttpContent
{
    private readonly TaskCompletionSource _disposed;

    internal DisposingContent(TaskCompletionSource disposed) => _disposed = disposed;

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return true;
    }

    protected override Task<Stream> CreateContentReadStreamAsync() =>
        Task.FromResult<Stream>(new MemoryStream(Array.Empty<byte>(), writable: false));

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        _disposed.TrySetResult();
    }
}

/// <summary>A response content that sends no headers of its own and a body of the given bytes.</summary>
internal sealed class BytesContent : HttpContent
{
    private readonly byte[] _bytes;
    private readonly bool _contentLength;
    private readonly CountingStream? _stream;

    internal BytesContent(byte[] bytes, bool contentLength, CountingStream? stream = null)
    {
        _bytes = bytes;
        _contentLength = contentLength;
        _stream = stream;
        if (contentLength)
            Headers.ContentLength = bytes.Length;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        stream.WriteAsync(_bytes, 0, _bytes.Length, CancellationToken.None);

    protected override bool TryComputeLength(out long length)
    {
        length = _contentLength ? _bytes.Length : 0;
        return _contentLength;
    }

    protected override Task<Stream> CreateContentReadStreamAsync() =>
        Task.FromResult<Stream>(_stream is not null ? _stream : new MemoryStream(_bytes, writable: false));
}

/// <summary>A non-seekable stream over bytes that counts what was read from it.</summary>
internal sealed class CountingStream : Stream
{
    private readonly byte[] _bytes;
    private int _position;
    private int _read;

    internal CountingStream(byte[] bytes) => _bytes = bytes;

    internal int BytesRead => Volatile.Read(ref _read);

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var take = Math.Min(count, _bytes.Length - _position);
        if (take <= 0)
            return 0;
        Array.Copy(_bytes, _position, buffer, offset, take);
        _position += take;
        Interlocked.Add(ref _read, take);
        return take;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var take = Math.Min(buffer.Length, _bytes.Length - _position);
        if (take <= 0)
            return ValueTask.FromResult(0);
        _bytes.AsSpan(_position, take).CopyTo(buffer.Span);
        _position += take;
        Interlocked.Add(ref _read, take);
        return ValueTask.FromResult(take);
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>A stream whose first read fails with the given message.</summary>
internal sealed class BrokenStream : MemoryStream
{
    private readonly string _message;

    internal BrokenStream(string message) => _message = message;

    public override bool CanSeek => false;

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.FromException<int>(new IOException(_message));
}

/// <summary>A stream that starts reading, then waits for the release or the cancellation.</summary>
internal sealed class BlockingStream : Stream
{
    private readonly TaskCompletionSource _readStarted;
    private readonly TaskCompletionSource _release;
    private readonly bool _ignoreCancellation;

    internal BlockingStream(TaskCompletionSource readStarted, TaskCompletionSource release, bool ignoreCancellation = false)
    {
        _readStarted = readStarted;
        _release = release;
        _ignoreCancellation = ignoreCancellation;
    }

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

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _readStarted.TrySetResult();
        if (_ignoreCancellation)
            await _release.Task.ConfigureAwait(false);
        else
            await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return 0;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// A raw TLS server: answers the first GET on a connection, then reads the next request and closes the
/// connection without an answer. Counts the POSTs it reads, on the reused connection or a new one.
/// </summary>
internal sealed class RawRestServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _accepting;
    private readonly List<Task> _handlers = new();
    private int _posts;
    private int _postsOnAReusedConnection;

    internal RawRestServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        ApiHost = "127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accepting = Task.Run(AcceptAsync);
    }

    internal string ApiHost { get; }

    internal int Posts => Volatile.Read(ref _posts);

    internal int PostsOnAReusedConnection => Volatile.Read(ref _postsOnAReusedConnection);

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _accepting.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }

        Task[] handlers;
        lock (_handlers)
            handlers = _handlers.ToArray();
        await Task.WhenAll(handlers).ConfigureAwait(false);
        _shutdown.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }

            var handler = Task.Run(() => HandleAsync(client));
            lock (_handlers)
                _handlers.Add(handler);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            await using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsServerAsync(
                    TestCertificates.ServerCertificate,
                    clientCertificateRequired: false,
                    enabledSslProtocols: SslProtocols.None,
                    checkCertificateRevocation: false)
                .ConfigureAwait(false);
            var buffer = new byte[4096];
            var first = await ReadHeadersAsync(ssl, buffer).ConfigureAwait(false);
            if (first is null)
                return;
            if (first.StartsWith("GET ", StringComparison.Ordinal))
            {
                var response = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nContent-Type: application/xml\r\n\r\nok");
                await ssl.WriteAsync(response).ConfigureAwait(false);
                await ssl.FlushAsync().ConfigureAwait(false);
                var second = await ReadHeadersAsync(ssl, buffer).ConfigureAwait(false);
                if (second is not null && second.StartsWith("POST ", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _posts);
                    Interlocked.Increment(ref _postsOnAReusedConnection);
                }

                return;
            }

            if (first.StartsWith("POST ", StringComparison.Ordinal))
                Interlocked.Increment(ref _posts);
        }
    }

    private static async Task<string?> ReadHeadersAsync(SslStream ssl, byte[] buffer)
    {
        var collected = new StringBuilder();
        while (true)
        {
            var read = await ssl.ReadAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false);
            if (read == 0)
                return null;
            collected.Append(Encoding.ASCII.GetString(buffer, 0, read));
            if (collected.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                return collected.ToString();
        }
    }
}

/// <summary>A logger factory that records each line with the thread that logged it.</summary>
internal sealed class RecordingLoggerFactory : ILoggerFactory
{
    private readonly object _lock = new();
    private readonly List<RecordedLine> _lines = new();

    internal IReadOnlyList<RecordedLine> Lines
    {
        get
        {
            lock (_lock)
                return _lines.ToArray();
        }
    }

    public ILogger CreateLogger(string categoryName) => new RecordingLogger(this, categoryName);

    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();

    public void Dispose()
    {
    }

    private void Add(RecordedLine line)
    {
        lock (_lock)
            _lines.Add(line);
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly RecordingLoggerFactory _factory;
        private readonly string _category;

        internal RecordingLogger(RecordingLoggerFactory factory, string category)
        {
            _factory = factory;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => _factory.Add(new RecordedLine(
                _category,
                logLevel,
                formatter(state, exception),
                Environment.CurrentManagedThreadId,
                exception));
    }
}

internal sealed record RecordedLine(
    string Category,
    LogLevel Level,
    string Text,
    int ThreadId,
    Exception? Exception = null);

/// <summary>A handler whose answer is given by the test.</summary>
internal sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _answer;

    internal StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) =>
        _answer = answer;

    internal int Calls => Volatile.Read(ref _calls);

    private int _calls;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        return _answer(request, cancellationToken);
    }
}
