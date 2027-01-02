using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Rest;

namespace Oddin.OddsFeedSdk.Internal.Composition;

/// <summary>
/// What opening the feed needs from the API before anything else: who the bookmaker is and which
/// producers there are. It keeps asking until the startup timeout, since an API that is briefly away at
/// startup should not stop the feed, then fails with an exception that says why. A refused access token
/// fails at once: asking again cannot change the answer. So does closing the feed.
///
/// <para>One start is shared by every caller that comes while it runs; a success is kept and every later
/// call returns the same core, also after <see cref="Stop"/>. A failure is not kept, so the next call
/// starts again with a new deadline. A caller's token ends only that caller's waiting; the shared start
/// goes on, bounded by the startup timeout and ended by the close.</para>
/// </summary>
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The token source is cancelled when the feed closes and left to the garbage collector; it holds no timer.")]
internal sealed class FeedStart<TCore>
    where TCore : class
{
    /// <summary>The pause between rounds, so a round that failed at once does not hammer the API.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    /// <summary>The longest deadline, as long as a timer can be; a longer startup timeout counts as this, about 24 days.</summary>
    private static readonly TimeSpan LongestTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    private readonly ApiClient _api;
    private readonly TimeSpan _timeout;
    private readonly FeedClock _clock;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Func<Bookmaker, producers, TCore> _build;
    private readonly Lock _lock = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TCore? _core;
    private Task<TCore>? _start;
    private CancellationTokenSource? _startCts;
    private bool _stopped;

    internal FeedStart(
        ApiClient api,
        TimeSpan timeout,
        FeedClock clock,
        ILoggerFactory loggerFactory,
        Func<Bookmaker, producers, TCore> build)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(build);
        _api = api;
        _timeout = timeout < LongestTimeout ? timeout : LongestTimeout;
        _clock = clock;
        _loggerFactory = loggerFactory;
        _build = build;
    }

    /// <summary>Completes when no start runs and none will run: at once at <see cref="Stop"/> when none was under way.</summary>
#pragma warning disable VSTHRD003 // The completion is set by Stop or the start's runner, not by the caller's context.
    internal Task Ended => _ended.Task;
#pragma warning restore VSTHRD003

    /// <summary>
    /// The core the start built, starting one if none is kept and none runs. Concurrent callers await the
    /// same start. A caller's token ends only its own waiting.
    /// </summary>
    internal async Task<TCore> GetAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StartState? state = null;
        Task<TCore> start;
        lock (_lock)
        {
            if (_core is not null)
                return _core;
            if (_stopped)
                throw Closed();
            if (_start is null)
                state = StartLocked();
            start = _start!;
        }

        if (state is not null)
            _ = RunAsync(state);
#pragma warning disable VSTHRD003 // The shared start is run by this class, not by the caller's context.
        return await AwaitAsync(start, cancellationToken).ConfigureAwait(false);
#pragma warning restore VSTHRD003
    }

    /// <summary>
    /// Ends a start under way, its pause too, and refuses every later call unless a core was built
    /// before. Called once or more, from any thread; it never waits for the start and runs no
    /// continuation of a caller inline.
    /// </summary>
    internal void Stop()
    {
        CancellationTokenSource? stop;
        lock (_lock)
        {
            if (_stopped)
                return;
            _stopped = true;
            stop = _startCts;
            if (_start is null)
                _ended.TrySetResult();
        }

        if (stop is null)
            return;
        try
        {
            stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (AggregateException)
        {
        }
    }

    private StartState StartLocked()
    {
        var state = new StartState();
        _start = state.Completion.Task;
        _startCts = state.Stop;
        return state;
    }

    private static async Task<TCore> AwaitAsync(Task<TCore> start, CancellationToken cancellationToken)
    {
#pragma warning disable VSTHRD003 // The shared start is run by this class, not by the caller's context.
        if (!cancellationToken.CanBeCanceled)
            return await start.ConfigureAwait(false);
        return await start.WaitAsync(cancellationToken).ConfigureAwait(false);
#pragma warning restore VSTHRD003
    }

    private async Task RunAsync(StartState state)
    {
        TCore? core = null;
        Exception? failure = null;
        try
        {
            core = await StartCoreAsync(state).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception is CommunicationException or ObjectDisposedException
                ? exception
                : BuildFailure(exception);
        }

        lock (_lock)
        {
            _start = null;
            _startCts = null;
            if (_stopped)
            {
                core = null;
                failure = Closed();
            }
            else if (failure is null)
            {
                _core = core;
            }

            if (failure is null)
            {
                state.Completion.TrySetResult(core!);
            }
            else
            {
                state.Completion.TrySetException(failure);
                // A start with no caller left must not become an unobserved task exception.
                _ = state.Completion.Task.Exception;
            }

            if (_stopped)
                _ended.TrySetResult();
        }
    }

    private async Task<TCore> StartCoreAsync(StartState state)
    {
        var log = new FeedLog(_loggerFactory.CreateLogger(FeedLog.Category));
        Deadline deadline = Deadline.After(_clock, _timeout);
        using var deadlineCts = new CancellationTokenSource(_timeout, _clock.Wall());
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(state.Stop.Token, deadlineCts.Token);
        CancellationToken token = linked.Token;
        Exception? lastFailure = null;
        for (int round = 1; ; round++)
        {
            bookmakerDetail whoami;
            producers list;
            try
            {
                whoami = await _api.GetWhoAmIAsync(token).ConfigureAwait(false);
                list = await _api.GetProducersAsync(token).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                lastFailure = await FailedRoundAsync(
                        failure,
                        round,
                        lastFailure,
                        deadline,
                        state,
                        deadlineCts,
                        log,
                        token)
                    .ConfigureAwait(false);
                continue;
            }

            Bookmaker bookmaker = Bookmaker.From(whoami);
            if (bookmaker.ExpiresSoon(_clock.Wall().GetUtcNow()) && log.IsWarningEnabled)
                log.TokenExpiresSoon(ExpiryText(bookmaker.ExpireAt));

            lock (_lock)
            {
                if (_stopped)
                    throw Closed();
            }

            try
            {
                return _build(bookmaker, list);
            }
            catch (Exception failure)
            {
                throw BuildFailure(failure);
            }
        }
    }

    private async Task<Exception> FailedRoundAsync(
        Exception failure,
        int round,
        Exception? lastFailure,
        Deadline deadline,
        StartState state,
        CancellationTokenSource deadlineCts,
        FeedLog log,
        CancellationToken token)
    {
        if (failure is OperationCanceledException)
        {
            if (state.Stop.IsCancellationRequested)
                throw Closed();
            if (deadlineCts.IsCancellationRequested)
                throw Timeout(round, lastFailure);
        }

        if (state.Stop.IsCancellationRequested || _api.IsClosed)
            throw Closed();

        if (log.IsDebugEnabled)
            log.RoundFailed(round, failure.Message);

        if (failure is CommunicationException refused && IsRefused(refused))
            throw Refused(refused);

        lastFailure = failure;
        TimeSpan left = TimeSpan.FromTicks((deadline.Nanos - _clock.MonoNanos()) / 100);
        if (left <= Pause)
            throw Timeout(round, lastFailure);

        try
        {
            await Task.Delay(Pause, _clock.Wall(), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (state.Stop.IsCancellationRequested)
                throw Closed();
            throw Timeout(round, lastFailure);
        }

        return lastFailure;
    }

    private CommunicationException Timeout(int round, Exception? lastFailure)
    {
        long millis = (long)_timeout.TotalMilliseconds;
        string message = string.Create(
            CultureInfo.InvariantCulture,
            $"Failed to init odds feed: whoami and the producer list did not succeed within {millis} ms, {round} rounds");
        return Wrap(message, lastFailure);
    }

    private static CommunicationException Refused(CommunicationException failure)
    {
        int status = (int)failure.ResponseCode;
        string message = string.Create(
            CultureInfo.InvariantCulture,
            $"Failed to init odds feed: the API refused the access token ({status})");
        return Wrap(message, failure);
    }

    private static bool IsRefused(CommunicationException failure) =>
        failure.ResponseCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    private static CommunicationException BuildFailure(Exception failure)
    {
        string message = failure.Message.StartsWith("Failed to init odds feed", StringComparison.Ordinal)
            ? failure.Message
            : "Failed to init odds feed: " + failure.Message;
        return Wrap(message, failure);
    }

    private static CommunicationException Wrap(string message, Exception? lastFailure) =>
        lastFailure switch
        {
            null => new CommunicationException(message),
            CommunicationException communication => new CommunicationException(
                message,
                communication.Url,
                communication.ResponseCode,
                communication.Response,
                communication),
            _ => new CommunicationException(message, null, lastFailure),
        };

    private static ObjectDisposedException Closed() =>
        new(nameof(Feed), "Failed to init odds feed: the feed was closed");

    private static string ExpiryText(DateTime expireAt)
    {
        DateTime instant = expireAt.ToUniversalTime();
        return instant.Ticks % TimeSpan.TicksPerSecond == 0
            ? instant.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            : instant.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
    }

    private sealed class StartState
    {
        internal TaskCompletionSource<TCore> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal CancellationTokenSource Stop { get; } = new();
    }
}

/// <summary>The start of the feed's log lines.</summary>
internal sealed partial class FeedLog
{
    internal const string Category = "Oddin.OddsFeedSdk.Feed";

    private readonly ILogger _logger;

    internal FeedLog(ILogger logger) => _logger = logger;

    internal bool IsDebugEnabled => _logger.IsEnabled(LogLevel.Debug);

    internal bool IsWarningEnabled => _logger.IsEnabled(LogLevel.Warning);

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Access token will expire soon ({ExpireAt})")]
    internal partial void TokenExpiresSoon(string expireAt);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "The start's round {Round} failed: {Failure}")]
    internal partial void RoundFailed(int round, string failure);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "The {Part} did not end within the shutdown timeout of the feed's close")]
    internal partial void PartDidNotEnd(string part);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "A step of the feed's close failed ({Step}); the rest of the close goes on")]
    internal partial void CloseStepFailed(string step, Exception? exception);
}
