using Microsoft.Extensions.Logging;

namespace Oddin.OddsFeedSdk.Internal.Logging;

/// <summary>The SDK's logger for one category: queues each line for the client's logger.</summary>
internal sealed class FeedLogger : ILogger
{
    private static readonly IDisposable NoScope = new Scope();

    private readonly FeedLoggerFactory _factory;
    private readonly string _category;

    internal FeedLogger(FeedLoggerFactory factory, string category)
    {
        _factory = factory;
        _category = category;
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
        => NoScope;

    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
        => _factory.Log(_category, logLevel, eventId, state, exception, formatter);

    private sealed class Scope : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
