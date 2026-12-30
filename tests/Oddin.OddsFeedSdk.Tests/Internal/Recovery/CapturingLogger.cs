using Microsoft.Extensions.Logging;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>Captures the recovery machine's log lines, one per harness: no shared state.</summary>
internal sealed class CapturingLogger : ILogger
{
    private readonly List<string> _lines = new();

    /// <summary>Each line as "LEVEL message", oldest first.</summary>
    internal IReadOnlyList<string> Lines => _lines;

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
        _lines.Add(LevelName(logLevel) + " " + formatter(state, exception));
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
