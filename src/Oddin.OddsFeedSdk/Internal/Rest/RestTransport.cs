using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Logging;

namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>
/// Makes one API call: a few attempts, each with a permit of its own, within one deadline. A call returns
/// what came of it rather than throwing for what the network, the API, a cancellation, the deadline or a
/// dispose did.
/// </summary>
internal sealed class RestTransport : IDisposable
{
    internal const int MaxBytes = 32 * 1024 * 1024;
    internal const int MaxErrorBytes = 1 << 20;
    internal const int ProducerPermits = 2;
    internal const int RecoveryPermits = 2;
    internal const int CatalogPermits = 2;
    internal const int MaxAttempts = 3;

    internal static readonly TimeSpan FirstBackoff = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    private readonly HttpClient _http;
    private readonly string _base;
    private readonly string _accessToken;
    private readonly TimeSpan _timeout;
    private readonly FeedClock _clock;
    private readonly TimeProvider _time;
    private readonly ApiCallLog _log;
    private readonly bool _logCalls;
    private readonly TokenMask _mask;
    private readonly SemaphoreSlim _producerPermits = new(ProducerPermits, ProducerPermits);
    private readonly SemaphoreSlim _recoveryPermits = new(RecoveryPermits, RecoveryPermits);
    private readonly SemaphoreSlim _catalogPermits = new(CatalogPermits, CatalogPermits);
    private readonly SemaphoreSlim _dataPermits;
    private readonly CancellationTokenSource _closing = new();
    private readonly int _maxBytes;
    private readonly int _maxErrorBytes;
    private int _closed;

    internal RestTransport(FeedSettings settings, FeedClock clock, ILoggerFactory loggerFactory)
        : this(settings, clock, loggerFactory, static _ => { }, MaxBytes, MaxErrorBytes)
    {
    }

    internal RestTransport(
        FeedSettings settings,
        FeedClock clock,
        ILoggerFactory loggerFactory,
        Action<SocketsHttpHandler> adjustHandler,
        int maxBytes = MaxBytes,
        int maxErrorBytes = MaxErrorBytes)
        : this(settings, clock, loggerFactory, CreateHandler(settings, adjustHandler), maxBytes, maxErrorBytes)
    {
    }

    internal RestTransport(
        FeedSettings settings,
        FeedClock clock,
        ILoggerFactory loggerFactory,
        HttpMessageHandler handler,
        int maxBytes = MaxBytes,
        int maxErrorBytes = MaxErrorBytes)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(handler);
        _base = (settings.UseApiSsl ? "https" : "http") + "://" + settings.ApiHost + "/v1";
        _accessToken = settings.AccessToken;
        _timeout = CutTimeout(settings.HttpClientTimeout);
        _clock = clock;
        _time = clock.Wall();
        _log = new ApiCallLog(loggerFactory.CreateLogger(ApiCallLog.Category));
        _logCalls = settings.Options.ApiCallLogging;
        _mask = new TokenMask(settings.AccessToken);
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

    /// <summary>Whether <see cref="Dispose"/> has begun: a lock-free read.</summary>
    internal bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>The wall clock the transport reads its times from.</summary>
    internal TimeProvider Time => _time;

    /// <summary>The permits of a pool that no attempt holds now.</summary>
    internal int FreePermits(Pool pool) => PermitFor(pool).CurrentCount;

    /// <summary>
    /// Makes a call at <paramref name="path"/>, which starts with '/' and is already encoded, after the
    /// version: up to <see cref="MaxAttempts"/> attempts within one deadline. Never throws for what the
    /// network, the API, a cancellation, the deadline or a dispose did.
    /// </summary>
    internal async Task<RestResult> CallAsync(
        HttpMethod method,
        Pool pool,
        string path,
        bool idempotent,
        bool needsBody,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(path);
        var result = await AttemptsAsync(method, pool, new Uri(_base + path), idempotent, needsBody, cancellation)
            .ConfigureAwait(false);
        // A cancellation completes what waits for it on the thread that cancels. Without this hop the
        // code of whoever awaits the call would run inside Dispose, the caller's Cancel or the timer of
        // the deadline. It has to be here and not in a method that is awaited: such a method can be
        // complete before its awaiter looks, and then nothing leaves the thread. The semaphore and the
        // delay of the framework leave the thread by themselves today, but do not promise it.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        return result;
    }

    /// <summary>The pause before the attempt after <paramref name="attempt"/>: doubled each time, with jitter.</summary>
    internal static TimeSpan Backoff(int attempt)
    {
        var doubled = FirstBackoff * Math.Pow(2, attempt - 1);
        var jitter = 0.7 + (Random.Shared.NextDouble() * 0.6);
        return (doubled < MaxBackoff ? doubled : MaxBackoff) * jitter;
    }

    private async Task<RestResult> AttemptsAsync(
        HttpMethod method,
        Pool pool,
        Uri uri,
        bool idempotent,
        bool needsBody,
        CancellationToken cancellation)
    {
        var limits = new CallLimits(_time, _timeout, cancellation, _closing.Token);
        var result = new RestResult(method, uri);
        if (limits.Reached() is not null)
            return Ended("before it was sent");

        if (!AccessTokens.IsVisibleAscii(_accessToken))
        {
            try
            {
                AccessTokens.Validate(_accessToken);
            }
            catch (ArgumentException e)
            {
                return new RestResult(method, uri) { Failure = e, Why = Describe(e) };
            }
        }

        var permit = PermitFor(pool);
        using var deadline = new CancellationTokenSource(_timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _closing.Token, deadline.Token);
        var token = linked.Token;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await permit.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Ended("waiting for its turn");
            }

            AttemptOutcome outcome;
            var started = _time.GetTimestamp();
            try
            {
                outcome = await AttemptAsync(method, uri, limits, token).ConfigureAwait(false);
            }
            finally
            {
                // The permit is for the attempt only, never for the pause before the next one.
                permit.Release();
            }

            if (outcome.Unsent)
                return Ended("waiting for its turn");

            var took = _time.GetElapsedTime(started);
            var cancelled = token.IsCancellationRequested;
            // The log line may not run on the thread that cancels either.
            if (cancelled)
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

            var status = outcome.Status;
            var success = status is >= 200 and < 300;
            var succeeded = success && (!needsBody || outcome.Completed);
            // Whatever broke the attempt off once the token was cancelled, the token's reason tells why
            // the call ended: the HTTP layer reports its cancellation with exceptions of several types.
            var answered = outcome.Headers is null ? RestEnd.NoAnswer : RestEnd.Answered;
            result = new RestResult(method, uri)
            {
                Status = status,
                Headers = outcome.Headers,
                Body = outcome.Body,
                End = cancelled && !outcome.Completed ? limits.Reached() ?? RestEnd.TimedOut : answered,
                Failure = succeeded ? null : outcome.Failure,
                Succeeded = succeeded,
                AtMono = outcome.AtMono,
                RetryAfter = status == 429 ? Rest.RetryAfter.Read(outcome.Headers, outcome.AtWall) : null,
                Attempts = attempt,
                Why = succeeded ? string.Empty : WhyFailed(status, outcome.Failure),
            };
            if (_logCalls)
                _log.Call(method.Method, uri.AbsoluteUri, status, (long)took.TotalMilliseconds, attempt, result.Why);
            if (succeeded)
                return result;

            var again = status switch
            {
                429 => true,
                0 or (>= 500 and < 600) => idempotent,
                _ => success && idempotent && outcome.Failure is not TooLargeException,
            };
            if (cancelled && (again || status == 0))
                return Ended("waiting for the answer");
            if (!again)
                return result;
            if (attempt == MaxAttempts)
                return result with { Why = $"gave up after {MaxAttempts} attempts" };

            var pause = Backoff(attempt);
            if (result.RetryAfter is { } asked && asked > pause)
                pause = asked;
            if (pause >= limits.Remaining())
                return result with { Why = Late("before it could try again") };
            try
            {
                await Task.Delay(pause, _time, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Ended("before it could try again");
            }
        }

        // The call ends because of its token: what the last attempt answered, and the reason.
        RestResult Ended(string when)
        {
            var end = limits.Reached() ?? RestEnd.TimedOut;
            return result with
            {
                End = end,
                Why = end switch
                {
                    RestEnd.Closed => "the feed is closed",
                    RestEnd.Cancelled => "the request was given up",
                    _ => Late(when),
                },
            };
        }
    }

    private string Late(string when) => string.Create(
        CultureInfo.InvariantCulture,
        $"not done within {(long)_timeout.TotalMilliseconds} ms, {when}");

    private string WhyFailed(int status, Exception? failure)
    {
        if (status == 0 || failure is TooLargeException)
            return failure is null ? "no answer" : Describe(failure);
        var answered = string.Create(CultureInfo.InvariantCulture, $"answered {status}");
        return failure is null || status is 401 or 403 ? answered : answered + ", then " + Describe(failure);
    }

    private string Describe(Exception exception) =>
        _mask.Text(exception is TooLargeException ? exception.Message : exception.GetType().FullName + ": " + exception.Message);

    /// <summary>
    /// One attempt on a task of its own. Ends with <paramref name="token"/> whatever the HTTP layer
    /// does; the task then cleans up after itself and holds nothing of the transport.
    /// </summary>
    private async Task<AttemptOutcome> AttemptAsync(
        HttpMethod method,
        Uri uri,
        CallLimits limits,
        CancellationToken token)
    {
        var slot = new AttemptSlot();
        var http = _http;
        var accessToken = _accessToken;
        var maxBytes = _maxBytes;
        var maxErrorBytes = _maxErrorBytes;
        var clock = _clock;
        var exchange = Task.Run(
            () => ExchangeAsync(http, method, uri, accessToken, maxBytes, maxErrorBytes, clock, limits, slot, token),
            CancellationToken.None);
        try
        {
            return await exchange.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e)
        {
            return OutcomeAfterCancel(exchange, slot, e, clock);
        }
    }

    /// <summary>What is known of an attempt nobody waits for any more: all of it when it has ended, else its status if that came.</summary>
    private static AttemptOutcome OutcomeAfterCancel(
        Task<AttemptOutcome> exchange,
        AttemptSlot slot,
        OperationCanceledException cancelled,
        FeedClock clock)
    {
        // The attempt catches everything, so a completed one has a result.
#pragma warning disable VSTHRD002 // The task has completed.
        if (exchange.IsCompletedSuccessfully)
            return exchange.Result;
#pragma warning restore VSTHRD002
        // Not sent yet: the exchange looks at the limits before it sends, and they are reached.
        return slot.Sent ? AttemptOutcome.Broken(slot, cancelled, clock) : AttemptOutcome.NotSent;
    }

    private static async Task<AttemptOutcome> ExchangeAsync(
        HttpClient http,
        HttpMethod method,
        Uri uri,
        string accessToken,
        int maxBytes,
        int maxErrorBytes,
        FeedClock clock,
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
            if (limits.Reached() is not null)
                return AttemptOutcome.NotSent;
            slot.Sent = true;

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
            return new AttemptOutcome
            {
                Status = status,
                Headers = headers,
                Body = body,
                Failure = failure,
                Completed = failure is null,
                AtMono = clock.MonoMillis(),
                AtWall = clock.Wall().GetUtcNow(),
            };
        }
        catch (Exception e)
        {
            return AttemptOutcome.Broken(slot, e, clock);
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
                            return (collected.ToArray(), new TooLargeException(limit));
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

    internal static TimeSpan CutTimeout(TimeSpan timeout)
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
            return Remaining() <= TimeSpan.Zero ? RestEnd.TimedOut : null;
        }

        internal TimeSpan Remaining() => _timeout - _time.GetElapsedTime(_started);
    }

    private sealed class AttemptSlot
    {
        private volatile AttemptHead? _head;
        private volatile bool _sent;

        /// <summary>The request went out, or was about to.</summary>
        internal bool Sent
        {
            get => _sent;
            set => _sent = value;
        }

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
        internal static readonly AttemptOutcome NotSent = new() { Unsent = true };

        internal int Status { get; init; }

        internal HttpResponseHeaders? Headers { get; init; }

        internal byte[] Body { get; init; } = Array.Empty<byte>();

        internal Exception? Failure { get; init; }

        /// <summary>The answer came whole.</summary>
        internal bool Completed { get; init; }

        internal bool Unsent { get; init; }

        /// <summary>The feed's monotonic clock as the attempt ended.</summary>
        internal long AtMono { get; init; }

        /// <summary>The wall clock at the same moment.</summary>
        internal DateTimeOffset AtWall { get; init; }

        internal static AttemptOutcome Broken(AttemptSlot slot, Exception failure, FeedClock clock)
        {
            var head = slot.Head;
            return new AttemptOutcome
            {
                Status = head?.Status ?? 0,
                Headers = head?.Headers,
                Failure = failure,
                AtMono = clock.MonoMillis(),
                AtWall = clock.Wall().GetUtcNow(),
            };
        }
    }

    /// <summary>The body of a success is over the limit: reading it again would end the same.</summary>
    private sealed class TooLargeException(int limit) : IOException($"the answer is over {limit} bytes");
}
