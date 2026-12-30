using Microsoft.Extensions.Logging;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>Captures the recovery machine's log lines, one per harness: no shared state.</summary>
internal sealed class CapturingLogger : ILogger
{
    private readonly Lock _lock = new();
    private readonly List<string> _lines = new();
    private readonly List<Exception?> _exceptions = new();

    /// <summary>Run after each line is captured, on the thread that logged it, for a test whose logger throws.</summary>
    internal Action<string> OnLine { get; set; } = _ => { };

    /// <summary>Each line as "LEVEL message", oldest first.</summary>
    internal IReadOnlyList<string> Lines
    {
        get
        {
            lock (_lock)
            {
                return _lines.ToArray();
            }
        }
    }

    /// <summary>The exception of each log call, in the same order as <see cref="Lines"/>.</summary>
    internal IReadOnlyList<Exception?> Exceptions
    {
        get
        {
            lock (_lock)
            {
                return _exceptions.ToArray();
            }
        }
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
    {
        string line = LevelName(logLevel) + " " + formatter(state, exception);
        lock (_lock)
        {
            _lines.Add(line);
            _exceptions.Add(exception);
        }

        OnLine(line);
    }

    private static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRACE",
        LogLevel.Debug => "DEBUG",
        LogLevel.Information => "INFO",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "ERROR",
        LogLevel.Critical => "ERROR",
        _ => "NONE"
    };
}
