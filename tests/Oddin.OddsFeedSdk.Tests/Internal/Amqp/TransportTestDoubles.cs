using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Internal.Amqp;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

internal sealed class RecordingConnectionEvents : IConnectionEvents
{
    private readonly object _gate = new();
    private readonly List<string> _events = [];
    private readonly List<(Func<string, bool> Match, TaskCompletionSource Signal)> _waiters = [];

    internal Action<string>? OnEvent { get; set; }

    internal IReadOnlyList<string> Events
    {
        get
        {
            lock (_gate)
                return [.. _events];
        }
    }

    public void Connecting() => Add("connecting");

    public void Up() => Add("up");

    public void Down(string reason) => Add("down:" + reason);

    internal Task WhenAsync(Func<string, bool> match)
    {
        lock (_gate)
        {
            if (_events.Any(match))
                return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((match, signal));
            return signal.Task;
        }
    }

    internal Task WhenCountAsync(int count)
    {
        lock (_gate)
        {
            if (_events.Count >= count)
                return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((_ => _events.Count >= count, signal));
            return signal.Task;
        }
    }

    private void Add(string text)
    {
        Action<string>? onEvent;
        lock (_gate)
        {
            _events.Add(text);
            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Match(text))
                {
                    _waiters[i].Signal.TrySetResult();
                    _waiters.RemoveAt(i);
                }
            }

            onEvent = OnEvent;
        }

        onEvent?.Invoke(text);
    }
}

internal sealed class RecordingSessionEvents : ISessionChannelEvents
{
    private readonly object _gate = new();
    private readonly List<string> _events = [];
    private readonly List<(Func<string, bool> Match, TaskCompletionSource Signal)> _waiters = [];

    internal Action<string>? OnEvent { get; set; }

    internal IReadOnlyList<string> Events
    {
        get
        {
            lock (_gate)
                return [.. _events];
        }
    }

    public void Lost(long epoch) => Add("lost:" + epoch);

    public void Reopened(long epoch) => Add("reopened:" + epoch);

    internal void Clear()
    {
        lock (_gate)
            _events.Clear();
    }

    internal Task WhenAsync(Func<string, bool> match)
    {
        lock (_gate)
        {
            if (_events.Any(match))
                return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((match, signal));
            return signal.Task;
        }
    }

    internal Task WhenCountAsync(int count)
    {
        lock (_gate)
        {
            if (_events.Count >= count)
                return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((_ => _events.Count >= count, signal));
            return signal.Task;
        }
    }

    private void Add(string text)
    {
        Action<string>? onEvent;
        lock (_gate)
        {
            _events.Add(text);
            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Match(text))
                {
                    _waiters[i].Signal.TrySetResult();
                    _waiters.RemoveAt(i);
                }
            }

            onEvent = OnEvent;
        }

        onEvent?.Invoke(text);
    }
}

internal sealed class RecordingLogger : ILogger
{
    private readonly object _gate = new();
    private readonly List<string> _lines = [];

    internal IReadOnlyList<string> Lines
    {
        get
        {
            lock (_gate)
                return [.. _lines];
        }
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (_gate)
            _lines.Add(formatter(state, exception));
    }
}
