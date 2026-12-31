using Microsoft.Extensions.Logging;

namespace Oddin.OddsFeedSdk.Internal.Logging;

/// <summary>One line waiting for the client's logger, with the caller's execution context.</summary>
internal sealed class QueuedLine
{
    internal QueuedLine(
        string category,
        LogLevel level,
        EventId eventId,
        Exception? exception,
        LogState state,
        ExecutionContext? context)
    {
        Category = category;
        Level = level;
        EventId = eventId;
        Exception = exception;
        State = state;
        Context = context;
    }

    internal string Category { get; }

    internal LogLevel Level { get; }

    internal EventId EventId { get; }

    internal Exception? Exception { get; }

    internal LogState State { get; }

    /// <summary>The caller's execution context, or null when the caller suppressed its flow.</summary>
    internal ExecutionContext? Context { get; }
}
