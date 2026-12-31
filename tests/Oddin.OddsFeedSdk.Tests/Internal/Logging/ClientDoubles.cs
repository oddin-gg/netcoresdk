using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Logging;

/// <summary>The SDK's log calls in a test, without the source generator's delegates.</summary>
internal static class TestLog
{
    internal static void Warning(this ILogger logger, string text)
        => logger.Log(LogLevel.Warning, new EventId(0), text, null, static (state, _) => state);

    internal static void Warning(this ILogger logger, Exception exception, string text)
        => logger.Log(LogLevel.Warning, new EventId(0), text, exception, static (state, _) => state);

    internal static void Information(this ILogger logger, string text)
        => logger.Log(LogLevel.Information, new EventId(0), text, null, static (state, _) => state);

    internal static void Debug(this ILogger logger, string text)
        => logger.Log(LogLevel.Debug, new EventId(0), text, null, static (state, _) => state);

    internal static void Error(this ILogger logger, string text)
        => logger.Log(LogLevel.Error, new EventId(0), text, null, static (state, _) => state);
}

/// <summary>One line the client's logger received, as it saw it.</summary>
internal sealed record ClientLine(
    string Category,
    LogLevel Level,
    EventId EventId,
    object State,
    Exception? Exception,
    string Text,
    string StateText,
    string? ThreadName,
    bool IsBackground,
    bool IsThreadPoolThread,
    int ThreadId,
    string? ActivityName,
    string? Scope);

/// <summary>A gate a test opens: the client's logger enters and waits until the test lets it go.</summary>
internal sealed class Gate : IDisposable
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _release = new(false);

    internal Task Entered => _entered.Task;

    internal void Enter(CancellationToken cancellation)
    {
        _entered.TrySetResult();
        _release.Wait(cancellation);
    }

    internal void Release() => _release.Set();

    public void Dispose() => _release.Dispose();
}

/// <summary>
/// The client's side of the logger: records each line the client's logger receives and lets a test
/// make the factory, IsEnabled or Log throw, block or call back into the SDK.
/// </summary>
internal sealed class ClientRecorder
{
    private readonly Channel<ClientLine> _lines = Channel.CreateUnbounded<ClientLine>();
    private readonly ConcurrentQueue<ClientLine> _history = new();
    private readonly object _waitLock = new();
    private readonly List<(int Count, TaskCompletionSource Tcs)> _lineWaiters = new();
    private readonly List<(int Count, TaskCompletionSource Tcs)> _callWaiters = new();
    private int _logCalls;
    private int _createCalls;
    private int _linesRecorded;

    internal Action<string>? OnCreate { get; set; }

    internal Func<string, ILogger>? Create { get; set; }

    internal Action<LogLevel>? OnIsEnabled { get; set; }

    internal Func<LogLevel, bool>? IsEnabled { get; set; }

    internal Action<int, string, LogLevel>? OnLog { get; set; }

    internal int LogCalls => Volatile.Read(ref _logCalls);

    internal int CreateCalls => Volatile.Read(ref _createCalls);

    internal IReadOnlyList<ClientLine> History => _history.ToArray();

    internal ChannelReader<ClientLine> Lines => _lines.Reader;

    internal Task<ClientLine> NextAsync(string what)
        => _lines.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang(what);

    internal Task WaitForLinesAsync(int count, string what)
    {
        lock (_waitLock)
        {
            if (_linesRecorded >= count)
            {
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _lineWaiters.Add((count, tcs));
            return tcs.Task.OrHang(what);
        }
    }

    internal Task WaitForLogCallsAsync(int count, string what)
    {
        lock (_waitLock)
        {
            if (_logCalls >= count)
            {
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _callWaiters.Add((count, tcs));
            return tcs.Task.OrHang(what);
        }
    }

    internal void CountCreate() => Interlocked.Increment(ref _createCalls);

    internal int CountLogCall()
    {
        int call = Interlocked.Increment(ref _logCalls);
        List<TaskCompletionSource>? ready = null;
        lock (_waitLock)
        {
            for (int i = _callWaiters.Count - 1; i >= 0; i--)
            {
                if (_callWaiters[i].Count <= call)
                {
                    ready ??= new List<TaskCompletionSource>();
                    ready.Add(_callWaiters[i].Tcs);
                    _callWaiters.RemoveAt(i);
                }
            }
        }

        if (ready != null)
        {
            foreach (var tcs in ready)
            {
                tcs.TrySetResult();
            }
        }

        return call;
    }

    internal void Record(ClientLine line)
    {
        _history.Enqueue(line);
        _lines.Writer.TryWrite(line);
        List<TaskCompletionSource>? ready = null;
        lock (_waitLock)
        {
            _linesRecorded++;
            for (int i = _lineWaiters.Count - 1; i >= 0; i--)
            {
                if (_lineWaiters[i].Count <= _linesRecorded)
                {
                    ready ??= new List<TaskCompletionSource>();
                    ready.Add(_lineWaiters[i].Tcs);
                    _lineWaiters.RemoveAt(i);
                }
            }
        }

        if (ready != null)
        {
            foreach (var tcs in ready)
            {
                tcs.TrySetResult();
            }
        }
    }
}

/// <summary>The client's ILoggerFactory, with the recorder's hooks.</summary>
internal sealed class TestClientFactory : ILoggerFactory
{
    private readonly ClientRecorder _recorder;
    private readonly ConcurrentDictionary<string, TestClientLogger> _loggers = new();
    private int _disposed;

    internal TestClientFactory(ClientRecorder recorder) => _recorder = recorder;

    internal bool Disposed => Volatile.Read(ref _disposed) != 0;

    public ILogger CreateLogger(string categoryName)
    {
        _recorder.CountCreate();
        _recorder.OnCreate?.Invoke(categoryName);
        if (_recorder.Create != null)
        {
            return _recorder.Create(categoryName);
        }

        return _loggers.GetOrAdd(categoryName, name => new TestClientLogger(name, _recorder));
    }

    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();

    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

    /// <summary>The client's logger of a category, for a test that begins a scope on it.</summary>
    internal TestClientLogger LoggerFor(string categoryName)
        => _loggers.GetOrAdd(categoryName, name => new TestClientLogger(name, _recorder));
}

/// <summary>The client's ILogger: records each line with the caller's scope and Activity.</summary>
internal sealed class TestClientLogger : ILogger
{
    private readonly string _category;
    private readonly ClientRecorder _recorder;
    private readonly AsyncLocal<string?> _scope = new();

    internal TestClientLogger(string category, ClientRecorder recorder)
    {
        _category = category;
        _recorder = recorder;
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
    {
        string? previous = _scope.Value;
        _scope.Value = state.ToString();
        return new ScopeReset(this, previous);
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        _recorder.OnIsEnabled?.Invoke(logLevel);
        return _recorder.IsEnabled?.Invoke(logLevel) ?? true;
    }

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        int call = _recorder.CountLogCall();
        _recorder.OnLog?.Invoke(call, _category, logLevel);
        string text = formatter(state, exception);
        string stateText = state is null ? string.Empty : state.ToString() ?? string.Empty;
        object stateValue = state is null ? stateText : state;
        var line = new ClientLine(
            _category,
            logLevel,
            eventId,
            stateValue,
            exception,
            text,
            stateText,
            Thread.CurrentThread.Name,
            Thread.CurrentThread.IsBackground,
            Thread.CurrentThread.IsThreadPoolThread,
            Environment.CurrentManagedThreadId,
            Activity.Current?.OperationName,
            _scope.Value);
        _recorder.Record(line);
    }

    private sealed class ScopeReset : IDisposable
    {
        private readonly TestClientLogger _logger;
        private readonly string? _previous;

        internal ScopeReset(TestClientLogger logger, string? previous)
        {
            _logger = logger;
            _previous = previous;
        }

        public void Dispose() => _logger._scope.Value = _previous;
    }
}
