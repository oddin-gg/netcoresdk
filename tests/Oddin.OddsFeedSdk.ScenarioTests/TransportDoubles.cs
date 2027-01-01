using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>The connection events a transport reported, for a scenario test to wait for.</summary>
internal sealed class RecordedConnectionEvents : IConnectionEvents
{
    private readonly object _gate = new();
    private readonly List<string> _events = [];
    private readonly List<long> _waits = [];
    private readonly List<string> _reasons = [];
    private readonly List<string> _told = [];
    private readonly List<Exception?> _fatalCauses = [];
    private readonly List<(Func<string, bool> Match, TaskCompletionSource Signal)> _waiters = [];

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

    /// <summary>The reasons told with each recovering event.</summary>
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
            _waits.Add((long)wait.TotalMilliseconds);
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

    internal long Count(string name)
    {
        lock (_gate)
            return _events.Count(e => e == name);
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

    internal Task WhenCountAsync(string name, int count)
    {
        lock (_gate)
        {
            if (_events.Count(e => e == name) >= count)
                return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((e => e == name && _events.Count(x => x == name) >= count, signal));
            return signal.Task;
        }
    }

    /// <summary>The events came in this order, others between them or not; a down is meant with any reason.</summary>
    internal void AssertInOrder(params string[] expected)
    {
        IReadOnlyList<string> events = Events;
        int at = 0;
        foreach (string wanted in expected)
        {
            while (at < events.Count
                && events[at] != wanted
                && !(wanted == "down" && events[at].StartsWith("down:", StringComparison.Ordinal)))
            {
                at++;
            }

            Assert.True(at < events.Count, $"no '{wanted}' after the previous one in: {string.Join(", ", events)}");
            at++;
        }
    }

    private void Add(string text)
    {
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
        }
    }
}

/// <summary>A session's channel events that reports nothing.</summary>
internal sealed class NoSessionEvents : ISessionChannelEvents
{
}

/// <summary>What the transport logged, for a scenario test to look at.</summary>
internal sealed class RecordedLogger : ILogger
{
    private readonly object _gate = new();
    private readonly List<string> _lines = [];
    private readonly List<Exception> _exceptions = [];

    internal IReadOnlyList<string> Lines
    {
        get
        {
            lock (_gate)
                return [.. _lines];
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
            if (exception is not null)
                _exceptions.Add(exception);
        }
    }
}
