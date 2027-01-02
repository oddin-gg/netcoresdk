using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Logging;

/// <summary>
/// The queue in front of the client's logger: a call of the SDK to its logger returns in bounded
/// time and never throws, whatever the client's factory and logger do. One background thread hands
/// the queued lines to the client's logger, in the order of the calls. The formatter and the state
/// are the SDK's own and run on the calling thread; the categories are the SDK's own fixed names.
/// The one line already taken by the log thread is with the client and is not counted at a close
/// that times out.
/// </summary>
internal sealed class FeedLoggerFactory : ILoggerFactory
{
    /// <summary>The capacity of the queue.</summary>
    internal const int Capacity = 10_000;

    /// <summary>The category of the line that reports lost lines.</summary>
    private const string ReportCategory = "Oddin.OddsFeedSdk";

    /// <summary>The last tenth of the queue is reserved for Warning and above.</summary>
    private const int ReservedDivisor = 10;

    private readonly ILoggerFactory _client;
    private readonly TokenMask _mask;
    private readonly TimeProvider _time;
    private readonly int _capacity;
    private readonly int _lowerCapacity;
    private readonly ConcurrentDictionary<string, FeedLogger> _loggers = new();
    private readonly Queue<QueuedLine> _queue = new();
    private readonly object _gate = new();
    private readonly Action<Thread> _start;
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The client's loggers by category; the log thread only.</summary>
    private readonly Dictionary<string, ILogger> _clientLoggers = new();

    /// <summary>The empty context of the log thread, for a line whose caller suppressed the flow; the log thread only.</summary>
    private ExecutionContext? _threadContext;

    private Thread? _thread;
    private bool _closed;
    private bool _running;
    private long _dropped;
    private long _failed;
    private long _unreported;
    private Task? _closeTask;

    internal FeedLoggerFactory(
        ILoggerFactory client,
        TokenMask mask,
        TimeProvider time,
        int capacity = Capacity,
        Action<Thread>? start = null)
    {
        _client = client;
        _mask = mask ?? throw new ArgumentNullException(nameof(mask));
        _time = time;
        _capacity = capacity;
        _lowerCapacity = capacity - (capacity / ReservedDivisor);
        _start = start ?? (thread => thread.UnsafeStart());
    }

    /// <summary>The factory for the client's factory, or <see cref="NullLoggerFactory.Instance"/> for none.</summary>
    internal static ILoggerFactory For(ILoggerFactory? client, string accessToken, TimeProvider time)
    {
        var mask = new TokenMask(accessToken);
        return client is null ? NullLoggerFactory.Instance : new FeedLoggerFactory(client, mask, time);
    }

    /// <summary>The lines dropped because the queue was full or the factory was closed.</summary>
    internal long Dropped
    {
        get
        {
            lock (_gate)
            {
                return _dropped;
            }
        }
    }

    /// <summary>The lines lost because the formatter, the mask or the client's logger threw.</summary>
    internal long Failed
    {
        get
        {
            lock (_gate)
            {
                return _failed;
            }
        }
    }

    /// <summary>Completes when no line will be handled any more.</summary>
#pragma warning disable VSTHRD003 // A test awaits the thread's end; the task is completed by the log thread, not by the caller.
    internal Task Drained => _drained.Task;
#pragma warning restore VSTHRD003

    /// <summary>Whether <paramref name="thread"/> is the log thread.</summary>
    internal bool IsOwnThread(Thread thread)
    {
        lock (_gate)
            return ReferenceEquals(_thread, thread);
    }

    /// <summary>A test's hook, run just before the log thread waits for a line.</summary>
    internal Action? BeforeWait { get; set; }

    public ILogger CreateLogger(string categoryName)
        => _loggers.GetOrAdd(categoryName, name => new FeedLogger(this, name));

    public void AddProvider(ILoggerProvider provider)
        => throw new NotSupportedException("The SDK's logger factory does not accept providers.");

    /// <summary>Sets the factory closed and wakes the log thread, without waiting for it.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            SetClosed();
        }
    }

    /// <summary>
    /// Closes the factory: the log thread drains the queue and ends. The returned task completes when
    /// the thread has ended, or at <paramref name="timeout"/> when the client's logger holds it; then
    /// the rest of the queue is discarded and counted. Called on the log thread it returns completed
    /// at once. A later call returns the same task.
    /// </summary>
    internal Task CloseAsync(TimeSpan timeout)
    {
        bool onLogThread;
        Task task;
        lock (_gate)
        {
            onLogThread = Thread.CurrentThread == _thread;
            if (_closeTask is null)
            {
                SetClosed();
                _closeTask = WaitForDrainAsync(timeout);
            }

            task = _closeTask;
        }

        return onLogThread ? Task.CompletedTask : task;
    }

    internal void Log<TState>(
        string category,
        LogLevel level,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        LogState payload;
        try
        {
            string text = formatter(state, exception);
            payload = LogState.Copy(state, text);
        }
        catch (Exception)
        {
            lock (_gate)
            {
                _failed++;
            }

            return;
        }

        ExecutionContext? context = ExecutionContext.Capture();
        var line = new QueuedLine(category, level, eventId, exception, payload, context);
        bool start = false;
        lock (_gate)
        {
            if (_closed || _queue.Count >= Limit(level))
            {
                _dropped++;
                if (!_closed)
                {
                    _unreported++;
                }

                return;
            }

            _queue.Enqueue(line);
            if (!_running)
            {
                _running = true;
                start = true;
            }

            Monitor.Pulse(_gate);
        }

        if (start)
        {
            StartThread();
        }
    }

    /// <summary>No line is accepted from now on; the caller holds <see cref="_gate"/>.</summary>
    private void SetClosed()
    {
        _closed = true;
        Monitor.PulseAll(_gate);
        if (!_running)
        {
            DiscardQueued();
            _drained.TrySetResult();
        }
    }

    private int Limit(LogLevel level) => level < LogLevel.Warning ? _lowerCapacity : _capacity;

    private void StartThread()
    {
        try
        {
            var thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "oddsfeed-log"
            };
            lock (_gate)
            {
                _thread = thread;
            }

            _start(thread);
        }
        catch (Exception)
        {
            lock (_gate)
            {
                _running = false;
                long discarded = _queue.Count;
                DiscardQueued();
                if (_closed)
                {
                    _drained.TrySetResult();
                }
                else
                {
                    _unreported += discarded;
                }
            }
        }
    }

    private void Run()
    {
        _threadContext = ExecutionContext.Capture();
        while (true)
        {
            QueuedLine line;
            lock (_gate)
            {
                while (_queue.Count == 0 && !_closed)
                {
                    BeforeWait?.Invoke();
                    Monitor.Wait(_gate);
                }

                if (_queue.Count == 0)
                {
                    break;
                }

                line = _queue.Dequeue();
            }

            Handle(line);
            ReportLossIfDue();
        }

        _drained.TrySetResult();
    }

    private void Handle(QueuedLine line)
    {
        try
        {
            ILogger clientLogger = ClientLogger(line.Category);
            ExecutionContext.Run(
                line.Context ?? _threadContext!,
                static state =>
                {
                    var args = (WriteArgs)state!;
                    WriteIfEnabled(args.Logger, args.Line);
                },
                new WriteArgs(clientLogger, line));
        }
        catch (Exception)
        {
            lock (_gate)
            {
                _failed++;
            }
        }
    }

    private static void WriteIfEnabled(ILogger logger, QueuedLine line)
    {
        if (!logger.IsEnabled(line.Level))
        {
            return;
        }

        Write(logger, line);
    }

    private static void Write(ILogger logger, QueuedLine line)
        => logger.Log(
            line.Level,
            line.EventId,
            line.State,
            line.Exception,
            static (state, _) => state.ToString() ?? string.Empty);

    private ILogger ClientLogger(string category)
    {
        if (!_clientLoggers.TryGetValue(category, out ILogger? logger))
        {
            ILogger? created = null;
            InOwnContext(() => created = _client.CreateLogger(category));
            logger = new MaskingLogger(created!, _mask);
            _clientLoggers[category] = logger;
        }

        return logger;
    }

    /// <summary>
    /// Runs the client's code in the log thread's own context and drops what it leaves there: a scope
    /// that stays open must not show on a later line, nor pile up.
    /// </summary>
    private void InOwnContext(Action action)
        => ExecutionContext.Run(_threadContext!, static state => ((Action)state!)(), action);

    private void ReportLossIfDue()
    {
        long unreported;
        lock (_gate)
        {
            if (_unreported == 0 || (_queue.Count != 0 && _unreported < _capacity))
            {
                return;
            }

            unreported = _unreported;
            _unreported = 0;
        }

        try
        {
            ILogger clientLogger = ClientLogger(ReportCategory);
            InOwnContext(() => LossReportLog.Dropped(clientLogger, unreported));
        }
        catch (Exception)
        {
            lock (_gate)
            {
                _failed++;
            }
        }
    }

    private async Task WaitForDrainAsync(TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            // what is left of a shorter time may be negative; WaitAsync would refuse it
            timeout = TimeSpan.Zero;
        }

        try
        {
            await _drained.Task.WaitAsync(timeout, _time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            DiscardAfterTimeout();
        }
    }

    private void DiscardAfterTimeout()
    {
        lock (_gate)
        {
            DiscardQueued();
        }
    }

    /// <summary>Discards and counts the queued lines; the caller holds <see cref="_gate"/>.</summary>
    private void DiscardQueued()
    {
        if (_queue.Count > 0)
        {
            _dropped += _queue.Count;
            _queue.Clear();
        }
    }

    private sealed record WriteArgs(ILogger Logger, QueuedLine Line);

    /// <summary>
    /// The client's logger as the log thread hands lines to it: the text, every value and the exception
    /// are masked first, on the log thread, and an answer of the server and the text of the line are
    /// kept on one line. A mask that throws leaves the line unwritten, which the caller counts as
    /// failed.
    /// </summary>
    private sealed class MaskingLogger : ILogger
    {
        private readonly ILogger _inner;
        private readonly LogMask _mask;

        internal MaskingLogger(ILogger inner, TokenMask mask)
        {
            _inner = inner;
            _mask = new LogMask(mask);
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => _inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            LogState maskedState;
            if (state is LogState logState)
            {
                maskedState = logState.Mask(_mask);
            }
            else
            {
                string text = formatter(state, exception);
                maskedState = LogState.Copy(state, text).Mask(_mask);
            }

            Exception? maskedException = _mask.Exception(exception);
            _inner.Log(
                logLevel,
                eventId,
                maskedState,
                maskedException,
                static (masked, _) => masked.ToString() ?? string.Empty);
        }
    }
}
