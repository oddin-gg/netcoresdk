using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.TestFakes;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

internal static class Wait
{
    internal static async Task UntilAsync(Func<bool> condition, string what)
    {
        int stop = 0;
        Task waiting = Task.Run(async () =>
        {
            while (Volatile.Read(ref stop) == 0 && !condition())
                await Task.Yield();
        });
        try
        {
            await waiting.OrHang(what);
        }
        finally
        {
            Volatile.Write(ref stop, 1);
        }
    }
}

internal sealed class RecordingConnectionEvents : IConnectionEvents
{
    private readonly object _gate = new();
    private readonly List<string> _events = [];
    private readonly List<long> _waits = [];
    private readonly List<int> _attempts = [];
    private readonly List<string> _reasons = [];
    private readonly List<string> _told = [];
    private readonly List<Exception?> _fatalCauses = [];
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

    /// <summary>The waits told with each recovering event, in milliseconds.</summary>
    internal IReadOnlyList<long> Waits
    {
        get
        {
            lock (_gate)
                return [.. _waits];
        }
    }

    /// <summary>The attempt number told with each recovering event.</summary>
    internal IReadOnlyList<int> Attempts
    {
        get
        {
            lock (_gate)
                return [.. _attempts];
        }
    }

    /// <summary>The reasons told with each down, recovering and fatal event.</summary>
    internal IReadOnlyList<string> Reasons
    {
        get
        {
            lock (_gate)
                return [.. _reasons];
        }
    }

    /// <summary>Every reason told: of each down, recovering and fatal.</summary>
    internal IReadOnlyList<string> Told
    {
        get
        {
            lock (_gate)
                return [.. _told];
        }
    }

    internal IReadOnlyList<Exception?> FatalCauses
    {
        get
        {
            lock (_gate)
                return [.. _fatalCauses];
        }
    }

    public void Connecting() => Add("connecting");

    public void Up() => Add("up");

    public void Down(string reason)
    {
        lock (_gate)
            _told.Add(reason);
        Add("down:" + reason);
    }

    public void Recovering(int attempt, TimeSpan wait, string reason)
    {
        lock (_gate)
        {
            _waits.Add((long)Math.Round(wait.TotalMilliseconds));
            _attempts.Add(attempt);
            _reasons.Add(reason);
            _told.Add(reason);
        }

        Add("recovering");
    }

    public void Fatal(string reason, Exception? cause)
    {
        lock (_gate)
        {
            _told.Add(reason);
            _fatalCauses.Add(cause);
        }

        Add("fatal: " + reason);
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
    private readonly List<LogLevel> _levels = [];
    private readonly List<Exception> _exceptions = [];

    internal IReadOnlyList<string> Lines
    {
        get
        {
            lock (_gate)
                return [.. _lines];
        }
    }

    internal IReadOnlyList<LogLevel> Levels
    {
        get
        {
            lock (_gate)
                return [.. _levels];
        }
    }

    internal IReadOnlyList<Exception> Exceptions
    {
        get
        {
            lock (_gate)
                return [.. _exceptions];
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
        {
            _lines.Add(formatter(state, exception));
            _levels.Add(logLevel);
            if (exception is not null)
                _exceptions.Add(exception);
        }
    }
}
