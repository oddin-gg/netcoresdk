using System.Net;
using System.Net.Http.Headers;
using Oddin.OddsFeedSdk.Internal.Configuration;

namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>
/// Makes one API call: one attempt, one permit, one deadline. A call returns what came of it
/// rather than throwing for what the network, the API, a cancellation, the deadline or a dispose did.
/// </summary>
internal sealed class RestTransport : IDisposable
{
    internal const int MaxBytes = 32 * 1024 * 1024;
    internal const int MaxErrorBytes = 1 << 20;
    internal const int ProducerPermits = 2;
    internal const int RecoveryPermits = 2;
    internal const int CatalogPermits = 2;

    private static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    private readonly HttpClient _http;
    private readonly string _base;
    private readonly string _accessToken;
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _producerPermits = new(ProducerPermits, ProducerPermits);
    private readonly SemaphoreSlim _recoveryPermits = new(RecoveryPermits, RecoveryPermits);
    private readonly SemaphoreSlim _catalogPermits = new(CatalogPermits, CatalogPermits);
    private readonly SemaphoreSlim _dataPermits;
    private readonly CancellationTokenSource _closing = new();
    private readonly int _maxBytes;
    private readonly int _maxErrorBytes;
    private int _closed;

    internal RestTransport(FeedSettings settings, TimeProvider time)
        : this(settings, time, static _ => { }, MaxBytes, MaxErrorBytes)
    {
    }

    internal RestTransport(
        FeedSettings settings,
        TimeProvider time,
        Action<SocketsHttpHandler> adjustHandler,
        int maxBytes = MaxBytes,
        int maxErrorBytes = MaxErrorBytes)
        : this(settings, time, CreateHandler(settings, adjustHandler), maxBytes, maxErrorBytes)
    {
    }

    internal RestTransport(
        FeedSettings settings,
        TimeProvider time,
        HttpMessageHandler handler,
        int maxBytes = MaxBytes,
        int maxErrorBytes = MaxErrorBytes)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(handler);
        _base = (settings.UseApiSsl ? "https" : "http") + "://" + settings.ApiHost + "/v1";
        _accessToken = settings.AccessToken;
        _timeout = CutTimeout(settings.HttpClientTimeout);
        _time = time;
        _maxBytes = maxBytes;
        _maxErrorBytes = maxErrorBytes;
        _dataPermits = new SemaphoreSlim(settings.Options.RestConcurrencyLimit, settings.Options.RestConcurrencyLimit);
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        try
        {
            _closing.Cancel();
        }
        finally
        {
            _http.Dispose();
        }
    }

    /// <summary>The permits of a pool that no attempt holds now.</summary>
    internal int FreePermits(Pool pool) => PermitFor(pool).CurrentCount;

    /// <summary>
    /// Makes one attempt at <paramref name="path"/>, which starts with '/' and is already encoded,
    /// after the version. Never throws for what the network, the API, a cancellation, the deadline
    /// or a dispose did.
    /// </summary>
    internal async Task<RestResult> CallAsync(
        HttpMethod method,
        Pool pool,
        string path,
        bool needsBody,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(path);
        var result = await ExchangeAsync(method, pool, new Uri(_base + path), needsBody, cancellation)
            .ConfigureAwait(false);
        // A cancellation completes what waits for it on the thread that cancels. Without this hop the
        // code of whoever awaits the call would run inside Dispose, the caller's Cancel or the timer of
        // the deadline. It has to be here and not in a method that is awaited: such a method can be
        // complete before its awaiter looks, and then nothing leaves the thread.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        return result;
    }

    private async Task<RestResult> ExchangeAsync(
        HttpMethod method,
        Pool pool,
        Uri uri,
        bool needsBody,
        CancellationToken cancellation)
    {
        var limits = new CallLimits(_time, _timeout, cancellation, _closing.Token);
        if (limits.Reached() is { } reached)
            return Empty(method, uri, reached);

        if (!AccessTokens.IsVisibleAscii(_accessToken))
        {
            try
            {
                AccessTokens.Validate(_accessToken);
            }
            catch (ArgumentException e)
            {
                return Empty(method, uri, RestEnd.NoAnswer, e);
            }
        }

        var permit = PermitFor(pool);
        using var deadline = CreateDeadline();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _closing.Token, deadline.Token);
        var token = linked.Token;

        var acquired = false;
        try
        {
            try
            {
                await permit.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException e)
            {
                return Empty(method, uri, limits.Reached() ?? RestEnd.TimedOut, e);
            }

            acquired = true;

            var slot = new AttemptSlot();
            var http = _http;
            var accessToken = _accessToken;
            var maxBytes = _maxBytes;
            var maxErrorBytes = _maxErrorBytes;
            var attempt = Task.Run(
                () => AttemptAsync(http, method, uri, accessToken, maxBytes, maxErrorBytes, limits, slot, token),
                CancellationToken.None);

            AttemptOutcome outcome;
            try
            {
                outcome = await attempt.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException e)
            {
                outcome = OutcomeAfterCancel(attempt, slot, e);
            }

            // Whatever broke the attempt off once the token was cancelled, the token's reason tells why
            // the call ended: the HTTP layer reports its cancellation with exceptions of several types.
            RestEnd end;
            if (outcome.Unsent is { } unsent)
                end = unsent;
            else if (token.IsCancellationRequested && !outcome.Completed)
                end = limits.Reached() ?? RestEnd.TimedOut;
            else
                end = outcome.Headers is not null ? RestEnd.Answered : RestEnd.NoAnswer;

            var succeeded = outcome.Status is >= 200 and < 300 && (!needsBody || outcome.Completed);
            return new RestResult(
                method,
                uri,
                outcome.Status,
                outcome.Headers,
                outcome.Body,
                end,
                succeeded ? null : outcome.Failure,
                succeeded);
        }
        finally
        {
            if (acquired)
                permit.Release();
        }
    }

    private static RestResult Empty(HttpMethod method, Uri uri, RestEnd end, Exception? failure = null) =>
        new(method, uri, 0, null, Array.Empty<byte>(), end, failure, false);

    /// <summary>What is known of an attempt nobody waits for any more: all of it when it has ended, else its status if that came.</summary>
    private static AttemptOutcome OutcomeAfterCancel(
        Task<AttemptOutcome> attempt,
        AttemptSlot slot,
        OperationCanceledException cancelled)
    {
        // The attempt catches everything, so a completed one has a result.
#pragma warning disable VSTHRD002 // The task has completed.
        if (attempt.IsCompletedSuccessfully)
            return attempt.Result;
#pragma warning restore VSTHRD002
        var head = slot.Head;
        return new AttemptOutcome(head?.Status ?? 0, head?.Headers, Array.Empty<byte>(), cancelled, false);
    }

    private static async Task<AttemptOutcome> AttemptAsync(
        HttpClient http,
        HttpMethod method,
        Uri uri,
        string accessToken,
        int maxBytes,
        int maxErrorBytes,
        CallLimits limits,
        AttemptSlot slot,
        CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(method, uri)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.TryAddWithoutValidation("Accept", "application/xml");
            request.Headers.TryAddWithoutValidation("x-access-token", accessToken);
            request.Headers.TryAddWithoutValidation("User-Agent", SdkVersion.UserAgent);
            request.Headers.TryAddWithoutValidation("X-Oddin-SDK-Version", SdkVersion.Version);
            if (method != HttpMethod.Get)
            {
                // SocketsHttpHandler sends a request without content again by itself when the server
                // closes the connection without an answer. An empty content keeps it from doing that.
                request.Content = new ByteArrayContent(Array.Empty<byte>());
            }

            // The last look before the request goes out. The wait for a permit and for a pool thread can
            // take longer than the call has left, and the token may not know yet: it is cancelled by a
            // timer or a callback that needs a thread as well.
            if (limits.Reached() is { } reached)
                return AttemptOutcome.NotSent(reached);

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var headers = response.Headers;
            slot.Head = new AttemptHead(status, headers);
            var success = status is >= 200 and < 300;
            var (body, failure) = await ReadBodyAsync(
                    response,
                    success ? maxBytes : maxErrorBytes,
                    success,
                    token)
                .ConfigureAwait(false);
            return new AttemptOutcome(status, headers, body, failure, failure is null);
        }
        catch (Exception e)
        {
            var head = slot.Head;
            return new AttemptOutcome(head?.Status ?? 0, head?.Headers, Array.Empty<byte>(), e, false);
        }
    }

    private static async Task<(byte[] Body, Exception? Failure)> ReadBodyAsync(
        HttpResponseMessage response,
        int limit,
        bool success,
        CancellationToken token)
    {
        using var collected = new MemoryStream();
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var buffer = new byte[16 * 1024];
                while (true)
                {
                    var room = limit - (int)collected.Length;
                    // Read at most one byte past the limit so that a body of exactly the limit is told
                    // from one over it without reading further.
                    var toRead = Math.Min(buffer.Length, room + 1);
                    var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), token).ConfigureAwait(false);
                    if (read == 0)
                        return (collected.ToArray(), null);
                    if (read > room)
                    {
                        if (room > 0)
                            await collected.WriteAsync(buffer.AsMemory(0, room), token).ConfigureAwait(false);
                        if (success)
                            return (collected.ToArray(), new IOException($"the answer is over {limit} bytes"));
                        return (collected.ToArray(), null);
                    }

                    await collected.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception e)
        {
            return (collected.ToArray(), e);
        }
    }

    private static SocketsHttpHandler CreateHandler(FeedSettings settings, Action<SocketsHttpHandler> adjustHandler)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(adjustHandler);
        var timeout = CutTimeout(settings.HttpClientTimeout);
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ActivityHeadersPropagator = null,
            ConnectTimeout = timeout > TimeSpan.Zero ? timeout : TimeSpan.FromMilliseconds(1),
        };
        adjustHandler(handler);
        return handler;
    }

    private static TimeSpan CutTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero)
            return TimeSpan.Zero;
        return timeout > MaxTimeout ? MaxTimeout : timeout;
    }

    private SemaphoreSlim PermitFor(Pool pool) => pool switch
    {
        Pool.Producer => _producerPermits,
        Pool.Recovery => _recoveryPermits,
        Pool.Catalog => _catalogPermits,
        Pool.Data => _dataPermits,
        _ => throw new ArgumentOutOfRangeException(nameof(pool), pool, "unknown permit pool"),
    };

    private CancellationTokenSource CreateDeadline() => new(_timeout, _time);

    /// <summary>
    /// What ends a call, read from the source and not from the linked token. Holds nothing of the
    /// transport, so an attempt nobody waits for any more does not keep it alive.
    /// </summary>
    private sealed class CallLimits
    {
        private readonly TimeProvider _time;
        private readonly long _started;
        private readonly TimeSpan _timeout;
        private readonly CancellationToken _caller;
        private readonly CancellationToken _closing;

        internal CallLimits(TimeProvider time, TimeSpan timeout, CancellationToken caller, CancellationToken closing)
        {
            _time = time;
            _started = time.GetTimestamp();
            _timeout = timeout;
            _caller = caller;
            _closing = closing;
        }

        /// <summary>Why the call has to end now, or null when it may go on.</summary>
        internal RestEnd? Reached()
        {
            if (_closing.IsCancellationRequested)
                return RestEnd.Closed;
            if (_caller.IsCancellationRequested)
                return RestEnd.Cancelled;
            return _time.GetElapsedTime(_started) >= _timeout ? RestEnd.TimedOut : null;
        }
    }

    private sealed class AttemptSlot
    {
        private volatile AttemptHead? _head;

        internal AttemptHead? Head
        {
            get => _head;
            set => _head = value;
        }
    }

    private sealed class AttemptHead
    {
        internal AttemptHead(int status, HttpResponseHeaders headers)
        {
            Status = status;
            Headers = headers;
        }

        internal int Status { get; }

        internal HttpResponseHeaders Headers { get; }
    }

    private sealed class AttemptOutcome
    {
        internal AttemptOutcome(
            int status,
            HttpResponseHeaders? headers,
            byte[] body,
            Exception? failure,
            bool completed,
            RestEnd? unsent = null)
        {
            Unsent = unsent;
            Status = status;
            Headers = headers;
            Body = body;
            Failure = failure;
            Completed = completed;
        }

        internal int Status { get; }

        internal HttpResponseHeaders? Headers { get; }

        internal byte[] Body { get; }

        internal Exception? Failure { get; }

        internal bool Completed { get; }

        /// <summary>Why the request was not sent, or null when it was.</summary>
        internal RestEnd? Unsent { get; }

        internal static AttemptOutcome NotSent(RestEnd reason) =>
            new(0, null, Array.Empty<byte>(), null, false, reason);
    }
}
